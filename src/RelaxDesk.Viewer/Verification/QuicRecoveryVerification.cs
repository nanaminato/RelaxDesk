using System.IO;
using System.Windows;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    internal static void VerifyQuicRecoveryLifecycle(Application app, bool routeChanged = false,
        SessionEndReason endReason = SessionEndReason.ReplacedByViewer)
    {
        var pin = new string('A', 64);
        var route = new DeviceRelayTarget(new(new Uri("https://localhost"), Guid.NewGuid()), "123456789", pin);
        var window = new ViewerWindow { ShowActivated = false };
        var initial = new ViewerWindow.ConnectionTarget(route.DeviceId, 48200, true, pin, "synthetic-password",
            SessionCapabilities.All, FullControl: true, UserName: "fixture", Relay: route);
        int attempts = 0;
        window.Loaded += async (_, _) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task running = window.RunConnection(initial, (target, previousPin, ct, _) =>
            {
                ct.ThrowIfCancellationRequested();
                int attempt = ++attempts;
                if (target.Relay != route || target.UserName != "fixture")
                    throw new IOException("Retry changed the device route or login identity");
                if (attempt == 1)
                {
                    if (target.Network != NetworkMode.Auto || previousPin is not null)
                        throw new IOException("Initial attempt did not start in automatic mode");
                    return Task.FromResult(new ViewerWindow.AttemptResult(new EndOfStreamException(), true, pin,
                        SessionCapabilities.All, false, false, !routeChanged, routeChanged));
                }
                if (target.Network != NetworkMode.Tcp || previousPin != pin || window._connectionPhase != ConnectionPhase.Reconnecting)
                    throw new IOException("Recovery did not use pinned TCP with the original Relay route");
                return Task.FromResult(attempt switch
                {
                    2 => new ViewerWindow.AttemptResult(new HostAdmissionException("admission-busy-v5"), false, pin,
                        SessionCapabilities.All, false, false, false),
                    3 => new ViewerWindow.AttemptResult(new RemoteSessionEndedException(endReason), true, pin,
                        SessionCapabilities.All, false, false, false),
                    _ => throw new IOException("Viewer retried an explicit Host end")
                });
            });
            try
            {
                await running.WaitAsync(deadline.Token);
                if (attempts != 3 || window._connectionRun is not null || window._connectionPhase != ConnectionPhase.Disconnected)
                    throw new IOException($"Viewer recovery lifecycle ended after {attempts} attempts in {window._connectionPhase}");
                string noticeKey = endReason switch
                {
                    SessionEndReason.MaximumDuration => "Session.MaximumDurationReached",
                    SessionEndReason.InputIdleTimeout => "Session.InputIdleTimeoutReached",
                    _ => "Admission.Replaced"
                };
                if (window.status.Text != Strings.Get(noticeKey))
                    throw new IOException($"Viewer did not display the end message for {endReason}");
                string trigger = routeChanged ? "network probe failure" : "QUIC EOF";
                Console.WriteLine($"PASS WPF recovery lifecycle: {trigger} selects pinned TCP Relay, busy retries, {endReason} sets the status and stops recovery");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Environment.ExitCode = 1;
            }
            finally
            {
                window.StopConnection();
                try { await running; } catch { }
                window.Close();
            }
        };
        app.Run(window);
    }
}
