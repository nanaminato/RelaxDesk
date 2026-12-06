using System.Buffers;
using System.Runtime.InteropServices;

namespace RelaxDesk.Core;

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate void NativeQuicReadyCallback(nint context);

public sealed class NativeQuicStream<THandle>(THandle stream, Func<THandle, byte[], uint, int> read,
    Func<THandle, byte[], uint, int> write, NativeQuicStream<THandle>.ArmWait armWait) : Stream where THandle : SafeHandle
{
    const int ChunkSize = 16 * 1024;

    public delegate int ArmWait(THandle handle, int writable, NativeQuicReadyCallback? callback, nint context);

    static readonly NativeQuicReadyCallback OnReady = context =>
        ((TaskCompletionSource)GCHandle.FromIntPtr(context).Target!).TrySetResult();

    readonly object sync = new();
    readonly TaskCompletionSource?[] waiters = new TaskCompletionSource?[2];
    bool disposed;

    async Task WaitReady(int direction, CancellationToken cancellation)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = GCHandle.Alloc(ready);
        bool armed = false;
        try
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (waiters[direction] is not null) throw new InvalidOperationException("Concurrent QUIC stream operations in the same direction");
                int result = armWait(stream, direction, OnReady, GCHandle.ToIntPtr(context));
                if (result > 0) return;
                if (result < 0) throw new IOException("QUIC stream readiness registration failed");
                waiters[direction] = ready;
                armed = true;
            }
            await ready.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            if (armed)
            {
                lock (sync)
                {
                    if (!disposed) armWait(stream, direction, null, 0);
                    waiters[direction] = null;
                }
            }
            context.Free();
        }
    }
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
                await WaitReady(0, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer.AsSpan(0, capacity));
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
    {
        if (source.IsEmpty) return;
        int capacity = Math.Min(ChunkSize, source.Length);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);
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
                    await WaitReady(1, cancellationToken).ConfigureAwait(false);
                }
                source = source[length..];
            }
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer.AsSpan(0, capacity));
            ArrayPool<byte>.Shared.Return(buffer);
        }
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
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (sync)
            {
                if (!disposed)
                {
                    // Unregister before closing even if another P/Invoke retains the SafeHandle.
                    for (int direction = 0; direction < waiters.Length; direction++)
                    {
                        if (waiters[direction] is not { } waiter) continue;
                        armWait(stream, direction, null, 0);
                        waiter.TrySetException(new ObjectDisposedException(GetType().Name));
                    }
                    disposed = true;
                    stream.Dispose();
                }
            }
        }
        base.Dispose(disposing);
    }
}
