using System.Buffers;
using System.Runtime.InteropServices;

namespace RelaxDesk.Core.Transport;

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate void NativeQuicReadyCallback(nint context);

public sealed class NativeQuicStream<THandle>(THandle stream, Func<THandle, byte[], uint, int> read,
    Func<THandle, byte[], uint, int> write, NativeQuicStream<THandle>.ArmWait armWait) : Stream where THandle : SafeHandle
{
    private const int ChunkSize = 16 * 1024;

    public delegate int ArmWait(THandle handle, int writable, NativeQuicReadyCallback? callback, nint context);

    private static readonly NativeQuicReadyCallback OnReady = context =>
        ((TaskCompletionSource)GCHandle.FromIntPtr(context).Target!).TrySetResult();

    private readonly object _sync = new();
    private readonly TaskCompletionSource?[] _waiters = new TaskCompletionSource?[2];
    private bool _disposed;

    private async Task WaitReady(int direction, CancellationToken cancellation)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = GCHandle.Alloc(ready);
        bool armed = false;
        try
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_waiters[direction] is not null) throw new InvalidOperationException("Concurrent QUIC stream operations in the same direction");
                int result = armWait(stream, direction, OnReady, GCHandle.ToIntPtr(context));
                switch (result)
                {
                    case > 0:
                        return;
                    case < 0:
                        throw new IOException("QUIC stream readiness registration failed");
                    default:
                        _waiters[direction] = ready;
                        armed = true;
                        break;
                }
            }
            await ready.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            if (armed)
            {
                lock (_sync)
                {
                    if (!_disposed) armWait(stream, direction, null, 0);
                    _waiters[direction] = null;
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
                switch (result)
                {
                    case -2:
                        return 0;
                    case < 0:
                        throw new IOException("QUIC reliable stream read failed");
                    case > 0:
                        buffer.AsMemory(0, result).CopyTo(destination); return result;
                    default:
                        await WaitReady(0, cancellationToken).ConfigureAwait(false);
                        break;
                }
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
            lock (_sync)
            {
                if (!_disposed)
                {
                    // Unregister before closing even if another P/Invoke retains the SafeHandle.
                    for (int direction = 0; direction < _waiters.Length; direction++)
                    {
                        if (_waiters[direction] is not { } waiter) continue;
                        armWait(stream, direction, null, 0);
                        waiter.TrySetException(new ObjectDisposedException(GetType().Name));
                    }
                    _disposed = true;
                    stream.Dispose();
                }
            }
        }
        base.Dispose(disposing);
    }
}
