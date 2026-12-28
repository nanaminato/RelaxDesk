using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Mobile;

internal sealed class GuestSignalingException(Exception cause) : Exception("Guest P2P signaling failed", cause);
internal sealed class VideoCodecUnavailableException() : NotSupportedException("Video codec unavailable");
internal sealed class ConnectStepTimeoutException(string step) : TimeoutException
{
    public string Step { get; } = step;
}
internal sealed class ReconnectExhaustedException(Exception? cause = null) : TimeoutException("Reconnect limit reached", cause);

// Only local IDs reach the UI. Peer text, exception messages and connection details are not translations.
internal readonly record struct SessionMessage(string Id, string? ArgumentId = null,
    bool CredentialsRejected = false, bool Replaced = false);

internal static class SessionMessages
{
    internal static string Step(string step) => step switch
    {
        "control-tcp" => "status_step_tcp",
        "control-tls" => "status_step_tls",
        "certificate-confirmation" => "status_step_cert",
        "device-key" or "device-challenge" or "device-challenge-received" or "device-proof" => "status_step_device",
        "password-request" => "status_step_password",
        "host-approval" => "status_step_approval",
        _ => "status_step_channels"
    };

    internal static SessionMessage Resolve(Exception error, bool cancelled = false)
    {
        while (error is AggregateException { InnerExceptions.Count: 1 } group)
            error = group.InnerExceptions[0];

        return error switch
        {
            OperationCanceledException when cancelled => new("disconnected"),
            GuestSignalingException => new("Devices.GuestSignalingFailed"),
            RequiredConnectionPathUnavailableException { InnerException: RelayTransportException relay } => Resolve(relay),
            DirectAddressFamilyUnavailableException => new("Devices.FamilyUnavailable"),
            RequiredConnectionPathUnavailableException => new("Devices.RequiredPathUnavailable"),
            HostConsentRejectedException => new("err_host_rejected"),
            PasswordLoginRejectedException => new("err_invalid_credentials", CredentialsRejected: true),
            FullControlInputUnavailableException => new("err_input_unavailable"),
            HostAdmissionException ex => new(Admission(ex.Reason)),
            RemoteSessionEndedException ex => new(End(ex.Reason), Replaced: ex.Reason == SessionEndReason.ReplacedByViewer),
            UdpMediaUnavailableException => new("video_transport_unavailable"),
            VideoCodecUnavailableException => new("video_codec_unavailable"),
            ConnectStepTimeoutException { Step: "host-approval" } => new("err_timeout_approval"),
            ConnectStepTimeoutException ex => new("err_timeout_step", Step(ex.Step)),
            ReconnectExhaustedException => new("err_reconnect_exhausted"),
            RelayTransportException ex => new(ex.Failure switch
            {
                RelayFailure.Unavailable => "err_relay_unavailable",
                RelayFailure.Timeout => "err_relay_timeout",
                RelayFailure.Closed => "err_relay_closed",
                _ => "err_relay_connect"
            }),
            AuthenticationException => new("err_tls_auth_failed"),
            TimeoutException or OperationCanceledException => new("err_timeout"),
            SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } => new("err_host_not_found"),
            SocketException { SocketErrorCode: SocketError.ConnectionRefused } => new("err_connection_refused"),
            SocketException { SocketErrorCode: SocketError.TimedOut } => new("err_timeout"),
            InvalidDataException => new("err_protocol"),
            UnauthorizedAccessException => new("err_access_denied"),
            IOException { InnerException: RelayTransportException inner } => Resolve(inner),
            IOException { InnerException: SocketException inner } => Resolve(inner),
            IOException { InnerException: WebSocketException } or WebSocketException => new("err_relay_closed"),
            SocketException or IOException or HttpRequestException => new("err_network"),
            _ => new("err_unexpected")
        };
    }

    private static string Admission(string reason) => reason switch
    {
        AdmissionFeedback.Locked => "err_windows_locked",
        AdmissionFeedback.SignInDenied => "err_signin_denied",
        AdmissionFeedback.ApprovalTimeout => "err_timeout_approval",
        AdmissionFeedback.DisplayUnavailable => "err_display_unavailable",
        AdmissionFeedback.SessionInactive => "err_session_inactive",
        AdmissionFeedback.DesktopUnavailable => "err_desktop_unavailable",
        FullControlProtocol.LockedConsoleUnsupported => "err_unlock_unsupported",
        FullControlProtocol.LockedConsoleOccupied => "err_unlock_occupied",
        "admission-pending-v5" => "err_admission_pending",
        "admission-busy-v5" => "err_admission_busy",
        "admission-rate-limited-v5" => "err_admission_rate_limited",
        "takeover-cancel-v5" => "err_takeover_cancelled",
        TotpExchange.Cancelled => "err_totp_cancelled",
        TotpExchange.Rejected => "err_totp_rejected",
        FullControlProtocol.InvalidAddressPolicy => "Devices.FamilyInvalid",
        FullControlProtocol.UpdateRequired => "err_update_required",
        VideoSettingsProtocol.PolicyUnavailableKind => "err_video_policy",
        "admission-rdp-taken-over-v1" => "err_rdp_took_over",
        "admission-rdp-takeover-failed-v1" => "err_rdp_takeover_failed",
        _ => "err_session_state_changed"
    };

    private static string End(SessionEndReason? reason) => reason switch
    {
        SessionEndReason.WindowsLocked => "err_session_locked",
        SessionEndReason.WindowsSessionUnavailable or SessionEndReason.WindowsSessionDisconnected => "err_session_inactive",
        SessionEndReason.WindowsSessionChanged => "err_session_state_changed",
        SessionEndReason.WindowsDesktopUnavailable => "err_desktop_unavailable",
        SessionEndReason.InputWorkerUnavailable => "err_input_unavailable",
        SessionEndReason.ReplacedByViewer => "err_session_replaced",
        SessionEndReason.ExternalRdpTookOver => "err_rdp_took_over",
        SessionEndReason.MaximumDuration => "err_session_maximum_duration",
        SessionEndReason.InputIdleTimeout => "err_session_input_idle_timeout",
        _ => "err_session_ended"
    };
}
