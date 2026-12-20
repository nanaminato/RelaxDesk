namespace RelaxDesk.Mobile.Media;

// One logical owner across UI attachments. Each physical connection has its own cancellation scope.
public sealed class SessionLifetime : IDisposable
{
    readonly CancellationTokenSource stop = new();
    long generation;
    public Guid SessionId { get; } = Guid.NewGuid();
    public CancellationToken Token => stop.Token;
    public long Generation => Interlocked.Read(ref generation);
    public bool Current(long id) => id == Generation && !stop.IsCancellationRequested;
    public long Advance() => Interlocked.Increment(ref generation);
    public CancellationTokenSource Attempt() => CancellationTokenSource.CreateLinkedTokenSource(Token);
    public void Stop() => stop.Cancel();
    public void Dispose() { Stop(); stop.Dispose(); }
}

public sealed class SessionSlot<T> where T : class
{
    readonly Lock sync = new();
    T? current;
    public T? Current { get { lock (sync) return current; } }
    public T Acquire(Func<T> create)
    {
        lock (sync) return current ??= create();
    }
    public bool Release(T owner)
    {
        lock (sync)
        {
            if (!ReferenceEquals(current, owner)) return false;
            current = null;
            return true;
        }
    }
}
