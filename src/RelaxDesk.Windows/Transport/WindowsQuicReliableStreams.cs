using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Windows.Transport;

public sealed partial class WindowsQuicDatagrams
{
    [DllImport(Library, EntryPoint = "rd_quic_stop", CallingConvention = CallingConvention.Cdecl)]
    private static extern void StopEndpoint(Handle endpoint);
    [DllImport(Library, EntryPoint = "rd_quic_enable_streams", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EnableStreams(Handle endpoint);
    [DllImport(Library, EntryPoint = "rd_quic_stream_accept", CallingConvention = CallingConvention.Cdecl)]
    private static extern int AcceptStream(Handle endpoint, out nint stream);
    [DllImport(Library, EntryPoint = "rd_quic_stream_open", CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenStream(Handle endpoint, out nint stream);
    [DllImport(Library, EntryPoint = "rd_quic_stream_read", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ReadStream(StreamHandle stream, [Out] byte[] data, uint capacity);
    [DllImport(Library, EntryPoint = "rd_quic_stream_write", CallingConvention = CallingConvention.Cdecl)]
    private static extern int WriteStream(StreamHandle stream, byte[] data, uint count);
    [DllImport(Library, EntryPoint = "rd_quic_stream_wait", CallingConvention = CallingConvention.Cdecl)]
    private static extern int WaitStream(StreamHandle stream, int writable, NativeQuicReadyCallback? callback, nint context);
    [DllImport(Library, EntryPoint = "rd_quic_stream_set_priority", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SetStreamPriority(StreamHandle stream, ushort priority);
    [DllImport(Library, EntryPoint = "rd_quic_stream_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern void CloseStream(nint stream);

    public void EnableReliableStreams() => RequireSuccess(EnableStreams(_handle), "enable reliable streams");

    public ValueTask<Stream> OpenReliableStream(CancellationToken cancellation, ushort? priority = null) => GetStream(accept: false, cancellation, priority);
    public ValueTask<Stream> AcceptReliableStream(CancellationToken cancellation, ushort? priority = null) => GetStream(accept: true, cancellation, priority);

    private async ValueTask<Stream> GetStream(bool accept, CancellationToken cancellation, ushort? priority)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            bool retained = false;
            try
            {
                _handle.DangerousAddRef(ref retained);
                int status = accept ? AcceptStream(_handle, out nint value) : OpenStream(_handle, out value);
                if (status != Retry)
                {
                    RequireSuccess(status, "get reliable stream");
                    var child = new StreamHandle(_handle, value);
                    retained = false;
                    try
                    {
                        if (WaitStream(child, 0, null, 0) != 0)
                            throw new IOException("QUIC stream readiness unavailable");
                        if (priority is { } streamPriority)
                        {
                            try
                            {
                                if (SetStreamPriority(child, streamPriority) != 0) throw new IOException("Could not set QUIC stream priority");
                            }
                            catch (EntryPointNotFoundException) { }
                        }
                    }
                    catch { child.Dispose(); throw; }
                    return new NativeQuicStream<StreamHandle>(child, ReadStream, WriteStream, WaitStream);
                }
            }
            finally { if (retained) _handle.DangerousRelease(); }
            await Task.Delay(5, cancellation).ConfigureAwait(false);
        }
    }

    private sealed class StreamHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly Handle _owner;
        public StreamHandle(Handle owner, nint value) : base(true) { this._owner = owner; SetHandle(value); }
        protected override bool ReleaseHandle()
        {
            try { CloseStream(handle); }
            finally { _owner.DangerousRelease(); }
            return true;
        }
    }
}
