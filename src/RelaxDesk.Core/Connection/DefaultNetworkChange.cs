namespace RelaxDesk.Core;

// The first observation establishes a baseline. An approved session may rebuild
// on a later default route, retaining its verified pin and using Relay if present.
public sealed class DefaultNetworkChange(long? initial)
{
    readonly Lock gate = new();
    long? current = initial;
    public static bool CanRetry(Exception failure, bool changeObserved, bool hasApprovedPin) =>
        changeObserved && hasApprovedPin && (failure is OperationCanceledException || ConnectionRecovery.IsTransient(failure));
    public bool Observe(long network, bool hasPresented)
    {
        lock (gate)
        {
            bool changed = current is { } previous && previous != network;
            current = network;
            return changed && hasPresented;
        }
    }
}
