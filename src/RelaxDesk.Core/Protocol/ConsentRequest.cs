namespace RelaxDesk.Core.Protocol;

public enum ConsentDecision { Deny, Allow }

// Fresh one-shot local approval. This is not a remote credential: its identifier
// prevents delayed UI/IPC actions from approving a different connection.
public sealed class ConsentRequest : IDisposable
{
    private readonly object _sync = new();
    private readonly TaskCompletionSource<ConsentDecision> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closed;
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public Task<ConsentDecision> Decision => _result.Task;
    public bool TryDecide(string id, ConsentDecision decision)
    {
        lock (_sync)
        {
            if (_closed || !Enum.IsDefined(decision) || !string.Equals(Id, id, StringComparison.Ordinal)) return false;
            _closed = true;
            return _result.TrySetResult(decision);
        }
    }
    public void Dispose()
    {
        lock (_sync) { _closed = true; _result.TrySetCanceled(); }
    }
}
