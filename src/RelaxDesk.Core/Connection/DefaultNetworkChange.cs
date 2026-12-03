namespace RelaxDesk.Core;

// The first observation establishes a baseline. An approved session may rebuild
// when that route changes or disappears, retaining its verified pin.
public sealed class DefaultNetworkChange(long? initial)
{
    readonly Lock gate = new();
    long? current = initial;
    bool observed = initial is not null;
    public static bool CanRetry(Exception failure, bool changeObserved, bool hasApprovedPin) =>
        changeObserved && hasApprovedPin && (failure is OperationCanceledException || ConnectionRecovery.IsTransient(failure));
    public bool Observe(long network, bool hasPresented)
    {
        lock (gate)
        {
            bool changed = observed && current != network;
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
            return hasPresented;
        }
    }
}
