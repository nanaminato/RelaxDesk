using System.Buffers;
using System.Runtime.InteropServices;

namespace RelaxDesk.Core;

public sealed class NativeQuicStream<THandle>(THandle stream, Func<THandle, byte[], uint, int> read,
    Func<THandle, byte[], uint, int> write) : Stream where THandle : SafeHandle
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
                int result = read(stream, buffer, (uint)capacity);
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
                    int result = write(stream, buffer, (uint)length);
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
