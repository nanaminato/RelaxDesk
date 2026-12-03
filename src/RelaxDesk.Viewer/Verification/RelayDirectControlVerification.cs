using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using RelaxDesk.Core;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    bool relayControlMigrationForVerification;

    internal static void VerifyRelayDirectControl(Application app, bool reconnect = false)
    {
        var route = JsonSerializer.Deserialize<DeviceRelayTarget>(
            Environment.GetEnvironmentVariable("RELAXDESK_TEST_RELAY_TARGET") ?? "null");
        string password = Environment.GetEnvironmentVariable("RELAXDESK_TEST_RELAY_PASSWORD") ?? "";
        if (route is not { Directory: { Origin: { IsLoopback: true, Scheme: "https" }, CertificateSha256.Length: 64 },
            HostFingerprint.Length: 64 } || password.Length == 0)
            throw new InvalidDataException("Expected a pinned loopback Relay fixture");

        var window = new ViewerWindow { ShowActivated = false, relayControlMigrationForVerification = true };
        window.ConfigureManagedSessionFixture();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var deviceKey = key.ExportParameters(true);
        window.sessionDeviceKeyForVerification = () => ECDsa.Create(deviceKey);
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
            int attempts = 0;
            Task<AttemptResult>? attempt = null;
            Task<AttemptResult> Connect(ConnectionTarget active, string? pin, CancellationToken token, Action connected)
            {
                if (++attempts > 1 && (active.Network != NetworkMode.Tcp || pin != route.HostFingerprint || active.Relay != route))
                    throw new IOException("WPF did not retry with the same pinned Relay identity and TCP");
                return attempt = window.ConnectVideoAttempt(active, pin, token, connected);
            }
            Task running = reconnect ? window.RunConnection(target, Connect) : Connect(target, null, ct, () => { });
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
                if (reconnect)
                {
                    var original = client;
                    Console.WriteLine("WPF_DIRECT_CONTROL_ACTIVE");
                    if (await Console.In.ReadLineAsync(ct) != "RELAY_STOPPED")
                        throw new IOException("Fixture did not confirm the Relay interruption");
                    before = window.smokeFrames;
                    await Until(() => window.smokeFrames > before + 3);
                    if (!ReferenceEquals(client, original) || !client.UsesMigratedDirectControl || attempts != 1)
                        throw new IOException("Standby loss interrupted the active WPF direct session");
                    before = window.smokeFrames;
                    await direct.ShutdownAsync().WaitAsync(ct);
                    await Until(() => client is not null && !ReferenceEquals(client, original) &&
                        client.ReadSessionPaths() == new SessionPaths(SessionPath.Relay, SessionPath.Relay) &&
                        Shows(SessionPath.Relay) && window.smokeFrames > before + 3 &&
                        window.sessionToolbar?.ConnectionTimingText.EndsWith(" ms", StringComparison.Ordinal) == true);
                    Console.WriteLine("PASS WPF automatically recovered video and control on pinned Relay after both control paths closed");
                    return;
                }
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
                try { await running; }
                catch (Exception error) { Console.Error.WriteLine(error); exit = 1; }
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
                        throw new IOException("Viewer stopped before control migration or recovery completed",
                            attempt?.IsCompletedSuccessfully == true ? attempt.Result.Error : running.Exception);
                    await Task.Delay(15, ct);
                }
            }
        };
        try { window.Show(); app.Run(); }
        finally { CryptographicOperations.ZeroMemory(deviceKey.D!); }
    }
}
