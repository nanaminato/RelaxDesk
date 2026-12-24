using System.Net.Sockets;
using System.Security.Authentication;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Connection;

public enum ConnectionPhase { Idle, Connecting, Authenticating, AwaitingApproval, Negotiating, Connected, Reconnecting, Disconnected, Failed }
public sealed class HostAdmissionException(string reason) : AuthenticationException(reason)
{
    public string Reason { get; } = reason;
}
public sealed class HostConsentRejectedException() : AuthenticationException("Host declined this connection");
public sealed class FullControlInputUnavailableException() : AuthenticationException("Host could not start its administrator input worker");
public enum UdpMediaFailure { LocalUnavailable, HostUnavailable, AttachmentFailed }
public sealed class UdpMediaUnavailableException(UdpMediaFailure reason, Exception? cause = null) : IOException(
    reason switch
    {
        UdpMediaFailure.LocalUnavailable => "QUIC support is unavailable",
        UdpMediaFailure.HostUnavailable => "Host did not offer UDP media",
        _ => "UDP media attachment failed"
    }, cause)
{
    public UdpMediaFailure Reason { get; } = reason;
}
public enum SessionEndReason
{
    WindowsSessionUnavailable = 1, WindowsLocked = 2, WindowsSessionChanged = 3, WindowsDesktopUnavailable = 4,
    InputWorkerUnavailable = 5, ReplacedByViewer = 6, WindowsSessionDisconnected = 7, ExternalRdpTookOver = 8,
    MaximumDuration = 9, InputIdleTimeout = 10
}
public sealed class RemoteSessionEndedException(SessionEndReason? reason = null) : IOException("Host explicitly ended this session")
{
    public SessionEndReason? Reason { get; } = reason;
}

public readonly record struct TransportRecovery(bool Retry, bool ForceTcp, bool RecoveringNetwork);

public static class ConnectionRecovery
{
    public const int MaximumRetries = 5;
    public const int SignInRetries = 26;

    public static bool CanRetrySignIn(Exception error) =>
        IsTransient(error) || CanRetryDesktop(error, true) ||
        error is RequiredConnectionPathUnavailableException
            { Preference: ConnectionPathPreference.SpecifiedDirect, InnerException: { } cause } && IsTransient(cause);

    // A new user profile and the visible Host may take longer than normal
    // transport recovery. Keep the same wall-clock deadline, including TLS.
    public static TimeSpan? SignInDelay(int retry, TimeSpan elapsed, int pendingAdmissions = 0)
    {
        if (retry is < 1 or > SignInRetries || elapsed < TimeSpan.Zero || elapsed >= RecoveryWindow) return null;
        // Refused TCP connections cost no authentication attempts. Once a
        // listener replies, respect the Host's six logins per device per minute.
        int minimum = pendingAdmissions switch { <= 1 => 0, 2 => 6, 3 => 12, 4 => 16, _ => 20 };
        var delay = TimeSpan.FromSeconds(Math.Max(minimum, Math.Min(5, retry)));
        return elapsed + delay < RecoveryWindow ? delay : null;
    }
    // A different socket may close while the Host is still writing its
    // authenticated terminal notice (1 s budget, including standby handoff).
    public static async Task AwaitTerminalNotice(Task control, SessionFailure? failure, CancellationToken cancellation)
    {
        if (control.IsCompleted || cancellation.IsCancellationRequested ||
            failure is not { Stage: "media-read" or "file-read" or "control-write" } ||
            failure.Error is VideoStallException || !IsTransient(failure.Error)) return;
        await Task.WhenAny(control, Task.Delay(1200, cancellation)).ConfigureAwait(false);
    }
    public static readonly TimeSpan RecoveryWindow = TimeSpan.FromSeconds(120);
    public static bool CanRetryDesktop(Exception error, bool recoveringDesktop) =>
        error is RemoteSessionEndedException { Reason: SessionEndReason.WindowsSessionDisconnected or SessionEndReason.WindowsLocked } ||
        // A disconnected session is re-attached by the Host over a few seconds.
        // Treat the admission rejection as transient inside the bounded recovery
        // window instead of ending the connection on the first attempt.
        error is HostAdmissionException { Reason: "admission-desktop-unavailable-v5" or "admission-pending-v5" } ||
        // The previous media session can still be releasing input while the
        // Viewer's automatic reconnect arrives. Only a Viewer that is already
        // crossing a Windows desktop transition may wait out that short
        // occupied window; a fresh connection keeps failing fast on busy.
        recoveringDesktop && error is HostAdmissionException { Reason: "admission-busy-v5" };
    public static TransportRecovery EvaluateTransportFailure(Exception error, bool hasApprovedPin,
        bool requiresTcpRecovery, bool recoveringNetwork, bool routeChanged = false, bool usesRelay = false)
    {
        if (!hasApprovedPin) return default;
        bool transient = IsTransient(error);
        bool routeRecovery = DefaultNetworkChange.CanRetry(error, routeChanged, hasApprovedPin);
        bool carrierLost = requiresTcpRecovery && transient;
        bool recovering = recoveringNetwork || routeRecovery || carrierLost || error is VideoStallException;
        bool retryBusy = recovering && error is HostAdmissionException { Reason: "admission-busy-v5" };
        return new(transient || routeRecovery || retryBusy, carrierLost || routeRecovery && usesRelay, recovering);
    }

    public static bool IsTransient(Exception error)
    {
        while (error is AggregateException aggregate && aggregate.InnerExceptions.Count == 1) error = aggregate.InnerExceptions[0];
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
            if (cause is AuthenticationException or InvalidDataException or RemoteSessionEndedException ||
                cause is UdpMediaUnavailableException { Reason: UdpMediaFailure.LocalUnavailable or UdpMediaFailure.HostUnavailable }) return false;
        return error is IOException or SocketException;
    }
    // retry is one-based. The total outage budget includes consent/negotiation.
    public static TimeSpan? Delay(int retry, TimeSpan elapsed, double jitter)
    {
        if (jitter is < 0 or > 1 || !double.IsFinite(jitter) || elapsed < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(jitter));
        if (retry < 1 || retry > MaximumRetries || elapsed >= RecoveryWindow) return null;
        var delay = TimeSpan.FromSeconds(Math.Min(8, 1 << (retry - 1)) * (.8 + .4 * jitter));
        return elapsed + delay < RecoveryWindow ? delay : null;
    }
    public static bool IsExplicitEnd(Packet packet)
    {
        if (packet.Kind != "session-ended-v2") return false;
        if (packet.EndReason is { } reason && !Enum.IsDefined(reason) ||
            packet != new Packet("session-ended-v2", Text: "host-ended", EndReason: packet.EndReason))
            throw new InvalidDataException("Malformed session end response");
        return true;
    }
}
