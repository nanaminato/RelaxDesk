using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;

namespace RelaxDesk.Core.Transport;

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate void NativeQuicReadyCallback(nint context);

public sealed class NativeQuicStream<THandle> : Stream where THandle : SafeHandle
{
    private const int ChunkSize = 16 * 1024;

    public delegate int ArmWait(THandle handle, int writable, NativeQuicReadyCallback? callback, nint context);

    private static readonly NativeQuicReadyCallback OnReady = context =>
        ((DirectionWaiter)GCHandle.FromIntPtr(context).Target!).Signal();

    private sealed class DirectionWaiter : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        private GCHandle _handle;
        private bool _armed;
        private int _pending;

        public DirectionWaiter() => _handle = GCHandle.Alloc(this);

        public nint Context => GCHandle.ToIntPtr(_handle);
        public bool IsArmed => _armed;

        public short BeginArm()
        {
            // Both native unregistration and cancellation registration disposal
            // join the previous callbacks before this waiter can be reused.
            _core.Reset();
            _armed = true;
            Volatile.Write(ref _pending, 1);
            return _core.Version;
        }

        public void Disarm() => _armed = false;

        // Native readiness runs under ReliableStream::gate. Taking _sync here
        // would deadlock with the opposite direction registering under _sync.
        // Only one of readiness, cancellation and disposal may complete the wait.
        private bool TryComplete() => Interlocked.Exchange(ref _pending, 0) == 1;

        public void Signal()
        {
            if (TryComplete()) _core.SetResult(true);
        }

        public void Cancel(CancellationToken token)
        {
            if (TryComplete()) _core.SetException(new OperationCanceledException(token));
        }

        public void FailDisposed(string objectName)
        {
            if (TryComplete()) _core.SetException(new ObjectDisposedException(objectName));
        }

        public void FreeHandle()
        {
            if (_handle.IsAllocated) _handle.Free();
        }

        void IValueTaskSource.GetResult(short token) => _core.GetResult(token);
        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);
        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }

    private readonly THandle _stream;
    private readonly Func<THandle, byte[], uint, int> _read;
    private readonly Func<THandle, byte[], uint, int> _write;
    private readonly ArmWait _armWait;
    private readonly bool _zeroBuffers;
    private readonly Lock _sync = new();
    private readonly DirectionWaiter[] _waiters;
    private bool _disposed;

    public NativeQuicStream(THandle stream, Func<THandle, byte[], uint, int> read,
        Func<THandle, byte[], uint, int> write, ArmWait armWait, bool zeroBuffers = false)
    {
        _stream = stream;
        _read = read;
        _write = write;
        _armWait = armWait;
        _zeroBuffers = zeroBuffers;
        _waiters = [new DirectionWaiter(), new DirectionWaiter()];
    }

    private async ValueTask WaitReady(int direction, CancellationToken cancellation)
    {
        var waiter = _waiters[direction];
        bool armed = false;
        short version = 0;
        try
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (waiter.IsArmed) throw new InvalidOperationException("Concurrent QUIC stream operations in the same direction");
                version = waiter.BeginArm();
                int result = _armWait(_stream, direction, OnReady, waiter.Context);
                switch (result)
                {
                    case > 0:
                        waiter.Disarm();
                        return;
                    case < 0:
                        waiter.Disarm();
                        throw new IOException("QUIC stream readiness registration failed");
                    default:
                        armed = true;
                        break;
                }
            }
            using var reg = cancellation.CanBeCanceled
                ? cancellation.UnsafeRegister(static (state, ct) => ((DirectionWaiter)state!).Cancel(ct), waiter)
                : default;
            await new ValueTask(waiter, version).ConfigureAwait(false);
        }
        finally
        {
            if (armed)
            {
                lock (_sync)
                {
                    if (!_disposed) _armWait(_stream, direction, null, 0);
                    waiter.Disarm();
                }
            }
        }
    }

    public override bool CanRead => !_stream.IsClosed;
    public override bool CanWrite => !_stream.IsClosed;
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
                int result = _read(_stream, buffer, (uint)capacity);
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
            if (_zeroBuffers)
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
                    int result = _write(_stream, buffer, (uint)length);
                    if (result < 0) throw new IOException("QUIC reliable stream write failed");
                    if (result > 0) break;
                    await WaitReady(1, cancellationToken).ConfigureAwait(false);
                }
                source = source[length..];
            }
        }
        finally
        {
            if (_zeroBuffers)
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
            bool freeHandles = false;
            lock (_sync)
            {
                if (!_disposed)
                {
                    // Unregister before closing even if another P/Invoke retains the SafeHandle.
                    for (int direction = 0; direction < _waiters.Length; direction++)
                    {
                        var waiter = _waiters[direction];
                        if (!waiter.IsArmed) continue;
                        _armWait(_stream, direction, null, 0);
                        waiter.FailDisposed(GetType().Name);
                        waiter.Disarm();
                    }
                    _disposed = true;
                    _stream.Dispose();
                    freeHandles = true;
                }
            }
            if (freeHandles)
            {
                for (int direction = 0; direction < _waiters.Length; direction++)
                    _waiters[direction].FreeHandle();
            }
        }
        base.Dispose(disposing);
    }
}
