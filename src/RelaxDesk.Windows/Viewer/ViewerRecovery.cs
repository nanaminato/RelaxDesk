using System.Diagnostics;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Windows.Viewer;

// Only the authenticated control path may carry a Windows sign-in grant.
internal sealed record SignInHandoff(Guid Grant, ConnectionEndpoint? Endpoint, DeviceRelayTarget? Relay)
{
    internal static SignInHandoff? From(SessionClient client) => client.SignInGrant is { } grant
        ? new(grant, client.DirectControlEndpoint, client.SignInRelay) : null;

    internal ConnectionPathPreference Preference => Relay is null
        ? ConnectionPathPreference.SpecifiedDirect : ConnectionPathPreference.RelayOnly;

    public override string ToString() => "SignInHandoff [redacted]";
}

// One outage budget includes all attempts, including handshakes. A transiently
// successful handshake does not reset the counter until the session stabilizes.
internal sealed class ViewerRecovery
{
    private Stopwatch? _outage;
    private int _pendingAdmissions;
    private bool _recoveringDesktop, _recoveringNetwork;
    internal int Retry { get; private set; }

    internal void Stable()
    {
        Retry = 0;
        _outage = null;
        _recoveringDesktop = _recoveringNetwork = false;
    }

    internal (TransportRecovery Transport, bool Allowed) Evaluate(Exception error, bool approved, bool password,
        bool signingIn = false, bool requiresTcp = false, bool routeChanged = false, bool relay = false)
    {
        var transport = ConnectionRecovery.EvaluateTransportFailure(error, approved, requiresTcp, _recoveringNetwork, routeChanged, relay);
        _recoveringNetwork = transport.RecoveringNetwork;
        bool desktop = password && ConnectionRecovery.CanRetryDesktop(error, _recoveringDesktop);
        _recoveringDesktop |= desktop;
        bool retry = signingIn ? ConnectionRecovery.CanRetrySignIn(error) : desktop || transport.Retry;
        return (transport, approved && retry);
    }

    internal TimeSpan Elapsed => _outage?.Elapsed ?? TimeSpan.Zero;

    internal TimeSpan? Schedule(Exception error, bool signingIn = false)
    {
        _outage ??= Stopwatch.StartNew();
        Retry++;
        if (signingIn && error is HostAdmissionException) _pendingAdmissions++;
        return signingIn ? ConnectionRecovery.SignInDelay(Retry, Elapsed, _pendingAdmissions)
            : ConnectionRecovery.Delay(Retry, Elapsed, Random.Shared.NextDouble());
    }
}
