namespace RelaxDesk.Core;

// The first observation establishes a baseline. An approved session may rebuild
// when that route changes or disappears, retaining its verified pin.
public sealed class DefaultNetworkChange(long? initial)
{
    readonly Lock _gate = new();
    long? _current = initial;
    bool _observed = initial is not null;
    HashSet<string>? _currentLink;
    public static bool CanRetry(Exception failure, bool changeObserved, bool hasApprovedPin) =>
        changeObserved && hasApprovedPin && (failure is OperationCanceledException || ConnectionRecovery.IsTransient(failure));
    public bool Observe(long network, bool hasPresented)
    {
        lock (_gate)
        {
            bool changed = _observed && _current != network;
            if (_current != network) _currentLink = null;
            _current = network;
            _observed = true;
            return changed && hasPresented;
        }
    }

    public bool Lose(long network, bool hasPresented)
    {
        lock (_gate)
        {
            if (_current != network) return false;
            _current = null;
            _currentLink = null;
            return hasPresented;
        }
    }

    public bool ObserveLink(long network, IEnumerable<string> linkEntries, bool hasPresented)
    {
        lock (_gate)
        {
            if (_current != network) return false;
            var snapshot = linkEntries.ToHashSet(StringComparer.Ordinal);
            bool changed = _currentLink is not null && !_currentLink.SetEquals(snapshot);
            _currentLink = snapshot;
            return changed && hasPresented;
        }
    }
}
