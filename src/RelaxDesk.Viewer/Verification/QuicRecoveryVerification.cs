using System.IO;
using System.Windows;
using RelaxDesk.Core;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    internal static void VerifyQuicRecoveryLifecycle(Application app, bool routeChanged = false)
    {
        var pin = new string('A', 64);
        var route = new DeviceRelayTarget(new(new Uri("https://localhost"), Guid.NewGuid()), "123456789", pin);
        var window = new ViewerWindow { ShowActivated = false };
        var initial = new ConnectionTarget(route.DeviceId, 48200, true, pin, "synthetic-password",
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
                    return Task.FromResult(new AttemptResult(new EndOfStreamException(), true, pin,
                        SessionCapabilities.All, false, false, !routeChanged, routeChanged));
                }
                if (target.Network != NetworkMode.Tcp || previousPin != pin || window.connectionPhase != ConnectionPhase.Reconnecting)
                    throw new IOException("Recovery did not use pinned TCP with the original Relay route");
                return Task.FromResult(attempt switch
                {
                    2 => new AttemptResult(new HostAdmissionException("admission-busy-v5"), false, pin,
                        SessionCapabilities.All, false, false, false),
                    3 => new AttemptResult(new RemoteSessionEndedException(SessionEndReason.ReplacedByViewer), true, pin,
                        SessionCapabilities.All, false, false, false),
                    _ => throw new IOException("Viewer retried an explicit Host end")
                });
            });
            try
            {
                await running.WaitAsync(deadline.Token);
                if (attempts != 3 || window.connectionRun is not null || window.connectionPhase != ConnectionPhase.Disconnected)
                    throw new IOException($"Viewer recovery lifecycle ended after {attempts} attempts in {window.connectionPhase}");
                Console.WriteLine(routeChanged
                    ? "PASS WPF recovery lifecycle: network probe failure selects pinned TCP Relay, busy retries, explicit Host end stops"
                    : "PASS WPF recovery lifecycle: QUIC EOF selects pinned TCP Relay, busy retries, explicit Host end stops");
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
