using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Windows.Transfers;

public sealed class IncomingTransferFile : IResumableIncomingTransferFile
{
    private readonly string _destination, _temporary;
    private readonly bool _overwrite, _transient;
    private readonly IDisposable _directoryLease;
    private readonly Action _checkSpace;
    private readonly FileStream _stream;
    private readonly IncrementalHash _hash;
    private bool _committed, _disposed;
    public long ExpectedBytes { get; }
    public long ReceivedBytes { get; private set; }
    public string PrefixHash => Convert.ToHexString(_hash.GetCurrentHash());
    internal IncomingTransferFile(string destination, long expectedBytes, bool overwrite, IDisposable directoryLease, Action checkSpace, bool transient)
    {
        this._destination = destination; ExpectedBytes = expectedBytes; this._overwrite = overwrite; this._directoryLease = directoryLease; this._checkSpace = checkSpace; this._transient = transient;
        _temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".relaxdesk-" + Guid.NewGuid().ToString("N") + ".partial");
        var handle = WindowsFileRoot.Open(_temporary, transient ? 0xC0010000u : 0xC0000000u, 0, 1, transient ? 0x4C200000u : 0x48200000u);
        try { _stream = new FileStream(handle, FileAccess.ReadWrite, transient ? 1 : TransferLimits.ChunkBytes, true); _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); }
        catch { _stream?.Dispose(); handle.Dispose(); File.Delete(_temporary); throw; }
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(nint sourceProcess, SafeFileHandle source, nint targetProcess,
        out SafeFileHandle target, uint access, bool inherit, uint options);

    internal SafeFileHandle DuplicateReader()
    {
        if (!_transient) throw new InvalidOperationException("Only transient downloads can be read during transfer");
        nint currentProcess = -1;
        const uint readAccess = 0x80000000;
        if (!DuplicateHandle(currentProcess, _stream.SafeFileHandle, currentProcess, out var handle, readAccess, false, 0))
        {
            handle?.Dispose();
            throw new IOException("Unable to share the clipboard spool handle");
        }
        return handle;
    }

    public async Task Write(long offset, byte[] data, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed || _committed, this);
        TransferLimits.ValidateChunk(ExpectedBytes, ReceivedBytes, offset, data.Length); ct.ThrowIfCancellationRequested(); _checkSpace();
        try{await _stream.WriteAsync(data, ct);}
        catch{_stream.SetLength(ReceivedBytes);_stream.Position=ReceivedBytes;throw;}
        _hash.AppendData(data); ReceivedBytes = checked(ReceivedBytes + data.Length);
    }
    public async Task Commit(string expectedHash, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed || _committed, this);
        if (ReceivedBytes != ExpectedBytes || expectedHash.Length != 64 || !expectedHash.All(char.IsAsciiHexDigit)) throw new InvalidDataException("Incomplete file or invalid SHA256");
        byte[] actual = _hash.GetCurrentHash();
        if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expectedHash))) throw new InvalidDataException("File SHA256 mismatch");
        await _stream.FlushAsync(ct);ct.ThrowIfCancellationRequested();await _stream.DisposeAsync();
        if (_transient) { _committed = true; return; }
        if (File.Exists(_destination) && (File.GetAttributes(_destination) & FileAttributes.ReparsePoint) != 0) throw new IOException("Destination changed to reparse point");
        File.Move(_temporary, _destination, _overwrite); _committed = true;
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return; _disposed = true;
        Exception? first = null;
        try { await _stream.DisposeAsync(); } catch (Exception error) { first = error; }
        try { _hash.Dispose(); } catch (Exception error) { first ??= error; }
        try { if (!_committed && !_transient) File.Delete(_temporary); } catch (Exception error) { first ??= error; }
        finally { _directoryLease.Dispose(); }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
}
