using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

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
                    return new ReliableStream(child);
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

    sealed class ReliableStream(StreamHandle stream) : Stream
    {
        const int ChunkSize = 16 * 1024;
        public override bool CanRead => !stream.IsClosed;
        public override bool CanWrite => !stream.IsClosed;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (destination.IsEmpty) return 0;
            int capacity = Math.Min(ChunkSize, destination.Length);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int result = ReadStream(stream, buffer, (uint)capacity);
                    if (result == -2) return 0;
                    if (result < 0) throw new IOException("QUIC reliable stream read failed");
                    if (result > 0) { buffer.AsMemory(0, result).CopyTo(destination); return result; }
                    await Task.Delay(3, cancellationToken).ConfigureAwait(false);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        {
            if (source.IsEmpty) return;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(ChunkSize, source.Length));
            try
            {
                while (!source.IsEmpty)
                {
                    int length = Math.Min(ChunkSize, source.Length);
                    source[..length].CopyTo(buffer);
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int result = WriteStream(stream, buffer, (uint)length);
                        if (result < 0) throw new IOException("QUIC reliable stream write failed");
                        if (result > 0) break;
                        await Task.Delay(3, cancellationToken).ConfigureAwait(false);
                    }
                    source = source[length..];
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) stream.Dispose(); base.Dispose(disposing); }
    }
}
