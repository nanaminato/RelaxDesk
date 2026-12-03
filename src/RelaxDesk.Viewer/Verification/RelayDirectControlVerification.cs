using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using RelaxDesk.Core;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    bool relayControlMigrationForVerification;

    internal static void VerifyRelayDirectControl(Application app)
    {
        var route = JsonSerializer.Deserialize<DeviceRelayTarget>(
            Environment.GetEnvironmentVariable("RELAXDESK_TEST_RELAY_TARGET") ?? "null");
        string password = Environment.GetEnvironmentVariable("RELAXDESK_TEST_RELAY_PASSWORD") ?? "";
        if (route is not { Directory: { Origin: { IsLoopback: true, Scheme: "https" }, CertificateSha256.Length: 64 },
            HostFingerprint.Length: 64 } || password.Length == 0)
            throw new InvalidDataException("Expected a pinned loopback Relay fixture");

        var window = new ViewerWindow { ShowActivated = false, relayControlMigrationForVerification = true };
        window.ConfigureManagedSessionFixture();
        window.gpuRendering.IsChecked = false;
        SessionClient? client = null;
        bool startedOnRelay = false;
        window.fileConnectionForVerification = observed =>
        {
            client = observed;
            startedOnRelay = observed.ReadSessionPaths().Control == SessionPath.Relay;
        };
        window.Loaded += async (_, _) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var ct = deadline.Token;
            var target = new ConnectionTarget(route.DeviceId, 48200, true, route.HostFingerprint, password,
                SessionCapabilities.All, FullControl: true, UserName: "relay-fixture", Relay: route, RgbLossless: true);
            var running = window.ConnectVideoAttempt(target, null, ct, () => { });
            int exit = 0;
            try
            {
                await Until(() => window.smokeFrames > 0 && client is { UsesMigratedDirectControl: true } && Shows(SessionPath.PeerTcp));
                if (!startedOnRelay || client is not { MigratedControlStream: { } direct, Data: { } files })
                    throw new IOException("Viewer did not start on Relay and migrate control");
                var video = client.Video;
                var relay = client.Control;
                string directLabel = window.sessionToolbar!.EndpointText;
                int before = window.smokeFrames;
                long cut = Stopwatch.GetTimestamp();
                direct.Dispose();
                await Until(() => !client.UsesMigratedDirectControl && Shows(SessionPath.Relay));
                double elapsedMs = Stopwatch.GetElapsedTime(cut).TotalMilliseconds;
                await Until(() => window.smokeFrames > before + 3);
                if (!ReferenceEquals(client.Video, video) || !ReferenceEquals(client.Data, files) ||
                    !ReferenceEquals(client.Control, relay) || directLabel == window.sessionToolbar!.EndpointText)
                    throw new IOException("Fallback changed the session attachments or left a stale toolbar label");
                Console.WriteLine($"PASS WPF Relay direct control returned to the same Relay session in {elapsedMs:F1} ms (including toolbar refresh), with video still presenting");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                exit = 1;
            }
            finally
            {
                window.StopConnection();
                await running;
                window.Close();
                app.Shutdown(exit);
            }

            bool Shows(SessionPath path) => client?.ReadSessionPaths() is { } paths && paths.Control == path &&
                window.sessionToolbar?.EndpointText.StartsWith(paths.Describe() + " · ", StringComparison.Ordinal) == true;

            async Task Until(Func<bool> ready)
            {
                while (!ready())
                {
                    if (running.IsCompleted)
                        throw new IOException("Viewer stopped before control migration or fallback completed", (await running).Error);
                    await Task.Delay(15, ct);
                }
            }
        };
        window.Show();
        app.Run();
    }
}
