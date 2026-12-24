using System.Net.Sockets;
using System.Security.Authentication;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Tests.Media;

internal static class RecoveryChecks
{
    public static int Run()
    {
        int count = 0;
        void Check(bool value) { if (!value) throw new InvalidDataException($"Recovery assertion {count + 1}"); count++; }
        Check(!ConnectionRecovery.IsTransient(new UdpMediaUnavailableException(UdpMediaFailure.LocalUnavailable)));
        Check(!ConnectionRecovery.IsTransient(new UdpMediaUnavailableException(UdpMediaFailure.HostUnavailable)));
        Check(ConnectionRecovery.IsTransient(new UdpMediaUnavailableException(UdpMediaFailure.AttachmentFailed)));
        Check(ConnectionRecovery.CanRetryDesktop(new RemoteSessionEndedException(SessionEndReason.WindowsSessionDisconnected), false));
        Check(ConnectionRecovery.CanRetryDesktop(new RemoteSessionEndedException(SessionEndReason.WindowsLocked), false));
        Check(!ConnectionRecovery.CanRetryDesktop(new RemoteSessionEndedException(SessionEndReason.ReplacedByViewer), true));
        Check(!ConnectionRecovery.CanRetryDesktop(new RemoteSessionEndedException(SessionEndReason.ExternalRdpTookOver), true));
        Check(!ConnectionRecovery.IsTransient(new RemoteSessionEndedException(SessionEndReason.ExternalRdpTookOver)));
        Check(!ConnectionRecovery.CanRetryDesktop(new HostAdmissionException("admission-rdp-taken-over-v1"), true));
        Check(ConnectionRecovery.CanRetryDesktop(new HostAdmissionException("admission-desktop-unavailable-v5"), false));
        Check(ConnectionRecovery.CanRetryDesktop(new HostAdmissionException("admission-desktop-unavailable-v5"), true));
        Check(ConnectionRecovery.CanRetryDesktop(new HostAdmissionException("admission-pending-v5"), false));
        Check(ConnectionRecovery.CanRetryDesktop(new HostAdmissionException("admission-pending-v5"), true));
        Check(!ConnectionRecovery.CanRetryDesktop(new HostAdmissionException("admission-busy-v5"), false));
        Check(ConnectionRecovery.CanRetryDesktop(new HostAdmissionException("admission-busy-v5"), true));
        var stale = new HostAdmissionException("admission-stale-v5");
        Check(!ConnectionRecovery.EvaluateTransportFailure(stale, true, true, true).Retry);
        Check(!ConnectionRecovery.CanRetryDesktop(new HostAdmissionException("admission-stale-v5"), true));
        Check(!ConnectionRecovery.CanRetryDesktop(new HostAdmissionException("admission-rate-limited-v5"), true));
        Check(!ConnectionRecovery.CanRetryDesktop(new HostAdmissionException(FullControlProtocol.LockedConsoleUnsupported), true));
        foreach (Exception error in new Exception[] { new IOException(), new EndOfStreamException(), new SocketException(), new AggregateException(new IOException()), new IOException("control silence timeout", new OperationCanceledException()) }) Check(ConnectionRecovery.IsTransient(error));
        foreach (Exception error in new Exception[] { new AuthenticationException(), new HostConsentRejectedException(), new RemoteSessionEndedException(), new InvalidDataException(), new OperationCanceledException(), new InvalidOperationException(), new AggregateException(new InvalidDataException()), new AuthenticationException("TLS", new IOException()), new IOException("wrapped TLS", new AuthenticationException()) }) Check(!ConnectionRecovery.IsTransient(error));
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            double seconds = Math.Min(8, Math.Pow(2, attempt - 1));
            Check(ConnectionRecovery.Delay(attempt, TimeSpan.Zero, 0) == TimeSpan.FromSeconds(seconds * .8));
            Check(ConnectionRecovery.Delay(attempt, TimeSpan.Zero, 1) == TimeSpan.FromSeconds(seconds * 1.2));
        }
        var pending = new RequiredConnectionPathUnavailableException(ConnectionPathPreference.SpecifiedDirect,
            new SocketException((int)SocketError.ConnectionRefused));
        Check(ConnectionRecovery.CanRetrySignIn(pending));
        Check(ConnectionRecovery.CanRetrySignIn(new EndOfStreamException()));
        Check(ConnectionRecovery.CanRetrySignIn(new HostAdmissionException("admission-desktop-unavailable-v5")));
        Check(ConnectionRecovery.CanRetrySignIn(new HostAdmissionException("admission-busy-v5")));
        foreach (Exception error in new Exception[] { new AuthenticationException(), new PasswordLoginRejectedException(),
            new HostConsentRejectedException(), new RemoteSessionEndedException(SessionEndReason.ReplacedByViewer),
            new HostAdmissionException("admission-rate-limited-v5"), new OperationCanceledException(), new InvalidDataException(),
            new RequiredConnectionPathUnavailableException(ConnectionPathPreference.SpecifiedDirect, new AuthenticationException()) })
            Check(!ConnectionRecovery.CanRetrySignIn(error));
        Check(ConnectionRecovery.SignInDelay(1, TimeSpan.Zero) == TimeSpan.FromSeconds(1));
        Check(ConnectionRecovery.SignInDelay(10, TimeSpan.FromSeconds(50)) == TimeSpan.FromSeconds(5));
        Check(ConnectionRecovery.SignInDelay(6, TimeSpan.FromSeconds(40), 5) == TimeSpan.FromSeconds(20));
        Check(ConnectionRecovery.SignInDelay(9, TimeSpan.FromSeconds(116)) is null);
        Check(ConnectionRecovery.SignInDelay(ConnectionRecovery.SignInRetries + 1, TimeSpan.Zero) is null);
        Check(ConnectionRecovery.Delay(0, TimeSpan.Zero, .5) is null);
        Check(ConnectionRecovery.Delay(6, TimeSpan.Zero, .5) is null);
        Check(ConnectionRecovery.Delay(1, ConnectionRecovery.RecoveryWindow, .5) is null);
        Check(ConnectionRecovery.Delay(1, TimeSpan.FromSeconds(119.5), .5) is null);
        Check(ConnectionRecovery.IsExplicitEnd(new("session-ended-v2", Text: "host-ended")));
        Check(!ConnectionRecovery.IsExplicitEnd(new("pong-v2", 1)));
        foreach (var packet in new[] { new Packet("session-ended-v2"), new Packet("session-ended-v2", Text: "unknown"), new Packet("session-ended-v2", Text: "host-ended", Features: [SessionCapabilities.FileTransfer]), new Packet("session-ended-v2", 1, Text: "host-ended") })
        {
            bool rejected = false; try { ConnectionRecovery.IsExplicitEnd(packet); } catch (InvalidDataException) { rejected = true; }
            Check(rejected);
        }
        return count;
    }
}