namespace RelaxDesk.Core;

// The first observation establishes a baseline. An approved session may rebuild
// when that route changes or disappears, retaining its verified pin.
public sealed class DefaultNetworkChange(long? initial)
{
    readonly Lock gate = new();
    long? current = initial;
    bool observed = initial is not null;
    HashSet<string>? currentAddresses;
    public static bool CanRetry(Exception failure, bool changeObserved, bool hasApprovedPin) =>
        changeObserved && hasApprovedPin && (failure is OperationCanceledException || ConnectionRecovery.IsTransient(failure));
    public bool Observe(long network, bool hasPresented)
    {
        lock (gate)
        {
            bool changed = observed && current != network;
            if (current != network) currentAddresses = null;
            current = network;
            observed = true;
            return changed && hasPresented;
        }
    }

    public bool Lose(long network, bool hasPresented)
    {
        lock (gate)
        {
            if (current != network) return false;
            current = null;
            currentAddresses = null;
            return hasPresented;
        }
    }

    public bool ObserveAddresses(long network, IEnumerable<string> addresses, bool hasPresented)
    {
        lock (gate)
        {
            if (current != network) return false;
            var snapshot = addresses.ToHashSet(StringComparer.Ordinal);
            bool changed = currentAddresses is not null && !currentAddresses.SetEquals(snapshot);
            currentAddresses = snapshot;
            return changed && hasPresented;
        }
    }
}
