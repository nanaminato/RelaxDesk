using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Audio;

namespace RelaxDesk.Windows.Audio;

// Only the broker may open the producer handle. The kernel dispatcher must
// verify the handle context and must revoke the epoch on file cleanup.
internal sealed class VirtualMicrophoneProducer : IDisposable
{
    internal delegate void Request(ReadOnlySpan<byte> bytes);

    // CTL_CODE(FILE_DEVICE_UNKNOWN, 0x840, METHOD_BUFFERED, FILE_WRITE_ACCESS).
    internal const uint SubmitControlCode = 0x0022A100;

    private readonly Request _submit;
    private readonly IDisposable _owner;
    private readonly ulong _generation;
    private readonly Lock _sync = new();

    private readonly byte[] _request = new byte[VirtualMicrophoneProducerProtocol.HeaderBytes +
                                                MicrophoneProtocol.SamplesPerFrame * sizeof(short)];

    private bool _disposed;

    internal VirtualMicrophoneProducer(SafeFileHandle brokerHandle, ulong generation)
        : this(bytes => Send(brokerHandle, bytes), brokerHandle, generation) { }

    internal VirtualMicrophoneProducer(Request submit, IDisposable owner, ulong generation)
    {
        this._submit = submit;
        this._owner = owner;
        this._generation = generation;
        try { Lifecycle(VirtualMicrophoneProducerProtocol.Bind); }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    internal void Write(ReadOnlySpan<short> samples)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            VirtualMicrophoneProducerProtocol.Frame(_request, samples, _generation);
            try { _submit(_request); }
            catch
            {
                // Closing the broker handle revokes its grant in file cleanup.
                // A rejected write ends this epoch, including after device resume.
                _disposed = true;
                _request.AsSpan().Clear();
                _owner.Dispose();
                throw;
            }
            finally { _request.AsSpan().Clear(); }
        }
    }

    private void Lifecycle(byte operation)
    {
        var header = _request.AsSpan(0, VirtualMicrophoneProducerProtocol.HeaderBytes);
        VirtualMicrophoneProducerProtocol.Lifecycle(header, operation, _generation);
        try { _submit(header); }
        finally { header.Clear(); }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            try { Lifecycle(VirtualMicrophoneProducerProtocol.Revoke); }
            finally { _owner.Dispose(); }
        }
    }

    private static unsafe void Send(SafeFileHandle handle, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* payload = bytes)
        {
            if (!DeviceIoControl(handle, SubmitControlCode, payload, (uint)bytes.Length, 0, 0, out uint returned, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (returned != 0) throw new IOException("Unexpected microphone producer reply");
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool DeviceIoControl(SafeFileHandle handle, uint code, byte* input, uint inputBytes,
        nint output, uint outputBytes, out uint returned, nint overlapped);
}
