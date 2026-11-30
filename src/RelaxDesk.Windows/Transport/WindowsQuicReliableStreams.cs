using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

public sealed partial class WindowsQuicDatagrams
{
    [DllImport(Library, EntryPoint = "rd_quic_stop", CallingConvention = CallingConvention.Cdecl)]
    static extern void StopEndpoint(Handle endpoint);
    [DllImport(Library, EntryPoint = "rd_quic_enable_streams", CallingConvention = CallingConvention.Cdecl)]
    static extern int EnableStreams(Handle endpoint);
    [DllImport(Library, EntryPoint = "rd_quic_stream_accept", CallingConvention = CallingConvention.Cdecl)]
    static extern int AcceptStream(Handle endpoint, out nint stream);
    [DllImport(Library, EntryPoint = "rd_quic_stream_open", CallingConvention = CallingConvention.Cdecl)]
    static extern int OpenStream(Handle endpoint, out nint stream);
    [DllImport(Library, EntryPoint = "rd_quic_stream_read", CallingConvention = CallingConvention.Cdecl)]
    static extern int ReadStream(StreamHandle stream, [Out] byte[] data, uint capacity);
    [DllImport(Library, EntryPoint = "rd_quic_stream_write", CallingConvention = CallingConvention.Cdecl)]
    static extern int WriteStream(StreamHandle stream, byte[] data, uint count);
    [DllImport(Library, EntryPoint = "rd_quic_stream_close", CallingConvention = CallingConvention.Cdecl)]
    static extern void CloseStream(nint stream);

    public void EnableReliableStreams() => RequireSuccess(EnableStreams(handle), "enable reliable streams");

    public ValueTask<Stream> OpenReliableStream(CancellationToken cancellation) => GetStream(accept: false, cancellation);
    public ValueTask<Stream> AcceptReliableStream(CancellationToken cancellation) => GetStream(accept: true, cancellation);

    async ValueTask<Stream> GetStream(bool accept, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            bool retained = false;
            try
            {
                handle.DangerousAddRef(ref retained);
                int status = accept ? AcceptStream(handle, out nint value) : OpenStream(handle, out value);
                if (status != Retry)
                {
                    RequireSuccess(status, "get reliable stream");
                    var child = new StreamHandle(handle, value);
                    retained = false;
                    return new NativeQuicStream<StreamHandle>(child, ReadStream, WriteStream);
                }
            }
            finally { if (retained) handle.DangerousRelease(); }
            await Task.Delay(5, cancellation).ConfigureAwait(false);
        }
    }

    sealed class StreamHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        readonly Handle owner;
        public StreamHandle(Handle owner, nint value) : base(true) { this.owner = owner; SetHandle(value); }
        protected override bool ReleaseHandle()
        {
            try { CloseStream(handle); }
            finally { owner.DangerousRelease(); }
            return true;
        }
    }
}
