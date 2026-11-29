using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

public sealed class IncomingTransferFile : IResumableIncomingTransferFile
{
    readonly string destination, temporary;
    readonly bool overwrite, transient;
    readonly IDisposable directoryLease;
    readonly Action checkSpace;
    readonly FileStream stream;
    readonly IncrementalHash hash;
    bool committed, disposed;
    public long ExpectedBytes { get; }
    public long ReceivedBytes { get; private set; }
    public string PrefixHash => Convert.ToHexString(hash.GetCurrentHash());
    internal IncomingTransferFile(string destination, long expectedBytes, bool overwrite, IDisposable directoryLease, Action checkSpace, bool transient)
    {
        this.destination = destination; ExpectedBytes = expectedBytes; this.overwrite = overwrite; this.directoryLease = directoryLease; this.checkSpace = checkSpace; this.transient = transient;
        temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".relaxdesk-" + Guid.NewGuid().ToString("N") + ".partial");
        var handle = WindowsFileRoot.Open(temporary, transient ? 0xC0010000u : 0xC0000000u, 0, 1, transient ? 0x4C200000u : 0x48200000u);
        try { stream = new FileStream(handle, FileAccess.ReadWrite, transient ? 1 : TransferLimits.ChunkBytes, true); hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); }
        catch { stream?.Dispose(); handle.Dispose(); File.Delete(temporary); throw; }
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DuplicateHandle(nint sourceProcess, SafeFileHandle source, nint targetProcess,
        out SafeFileHandle target, uint access, bool inherit, uint options);

    internal SafeFileHandle DuplicateReader()
    {
        if (!transient) throw new InvalidOperationException("Only transient downloads can be read during transfer");
        nint currentProcess = -1;
        const uint ReadAccess = 0x80000000;
        if (!DuplicateHandle(currentProcess, stream.SafeFileHandle, currentProcess, out var handle, ReadAccess, false, 0))
        {
            handle?.Dispose();
            throw new IOException("Unable to share the clipboard spool handle");
        }
        return handle;
    }

    public async Task Write(long offset, byte[] data, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed || committed, this);
        TransferLimits.ValidateChunk(ExpectedBytes, ReceivedBytes, offset, data.Length); ct.ThrowIfCancellationRequested(); checkSpace();
        try{await stream.WriteAsync(data, ct);}
        catch{stream.SetLength(ReceivedBytes);stream.Position=ReceivedBytes;throw;}
        hash.AppendData(data); ReceivedBytes = checked(ReceivedBytes + data.Length);
    }
    public async Task Commit(string expectedHash, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed || committed, this);
        if (ReceivedBytes != ExpectedBytes || expectedHash.Length != 64 || !expectedHash.All(char.IsAsciiHexDigit)) throw new InvalidDataException("Incomplete file or invalid SHA256");
        byte[] actual = hash.GetCurrentHash();
        if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expectedHash))) throw new InvalidDataException("File SHA256 mismatch");
        await stream.FlushAsync(ct);ct.ThrowIfCancellationRequested();await stream.DisposeAsync();
        if (transient) { committed = true; return; }
        if (File.Exists(destination) && (File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0) throw new IOException("Destination changed to reparse point");
        File.Move(temporary, destination, overwrite); committed = true;
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return; disposed = true;
        Exception? first = null;
        try { await stream.DisposeAsync(); } catch (Exception error) { first = error; }
        try { hash.Dispose(); } catch (Exception error) { first ??= error; }
        try { if (!committed && !transient) File.Delete(temporary); } catch (Exception error) { first ??= error; }
        finally { directoryLease.Dispose(); }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
}
