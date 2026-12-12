using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private bool _relayControlMigrationForVerification;

    internal static void VerifyRelayDirectControl(Application app, bool reconnect = false, bool fileReattach = false,
        bool rejectApproval = false, bool baseline = false)
    {
        var route = JsonSerializer.Deserialize<DeviceRelayTarget>(
            Environment.GetEnvironmentVariable("RELAXDESK_TEST_RELAY_TARGET") ?? "null");
        string password = Environment.GetEnvironmentVariable("RELAXDESK_TEST_RELAY_PASSWORD") ?? "";
        if (route is not { Directory: { Origin: { IsLoopback: true, Scheme: "https" }, CertificateSha256.Length: 64 },
            HostFingerprint.Length: 64 } || password.Length == 0)
            throw new InvalidDataException("Expected a pinned loopback Relay fixture");

        var window = new ViewerWindow { ShowActivated = false, _relayControlMigrationForVerification = true };
        if (Environment.GetEnvironmentVariable("RELAXDESK_TEST_RELAY_LOG") is { } logPath)
            ViewerSessionLog.VerifyAt(new DiagnosticFileLog(logPath));
        window.ConfigureManagedSessionFixture();
        if (fileReattach) window.SelectFileRateForVerification(2);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var deviceKey = key.ExportParameters(true);
        window._sessionDeviceKeyForVerification = () => ECDsa.Create(deviceKey);
        window.gpuRendering.IsChecked = false;
        SessionClient? client = null;
        bool startedOnRelay = false;
        window._fileConnectionForVerification = observed =>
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
            bool reconnectCovered = false;
            Task<AttemptResult>? attempt = null;
            Task<AttemptResult> Connect(ConnectionTarget active, string? pin, CancellationToken token, Action connected)
            {
                if (++attempts > 1 && (active.Network != NetworkMode.Tcp || pin != route.HostFingerprint || active.Relay != route))
                    throw new IOException("WPF did not retry with the same pinned Relay identity and TCP");
                if (attempts > 1)
                    reconnectCovered |= window._desktopView && window._reconnectCover is { IsVisible: true, HasFrame: true } &&
                        !window._viewportInputReady;
                return attempt = window.ConnectVideoAttempt(active, pin, token, connected);
            }
            Task running = reconnect ? window.RunConnection(target, Connect) : Connect(target, null, ct, () => { });
            int exit = 0;
            try
            {
                if (rejectApproval)
                {
                    await running.WaitAsync(ct);
                    if (attempt?.Result.Error is not HostConsentRejectedException || window._smokeFrames != 0)
                        throw new IOException("Rejected approval did not stop the Viewer before its first frame");
                    Console.WriteLine("PASS WPF Host approval rejection stopped before the first frame");
                    return;
                }
                if (baseline)
                {
                    await Until(() => window._smokeFrames > 3 && client is not null && Shows(SessionPath.Relay));
                    if (!startedOnRelay || client?.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay) ||
                        client.Data is null || client.UsesMigratedDirectControl)
                        throw new IOException("WPF baseline did not retain direct video, Relay control and a file attachment");
                    Console.WriteLine("PASS WPF baseline presents direct video with Relay control");
                    return;
                }
                await Until(() => window._smokeFrames > 0 && client is { UsesMigratedDirectControl: true } && Shows(SessionPath.PeerTcp));
                if (!startedOnRelay || client is not { MigratedControlStream: { } direct, Data: { } files })
                    throw new IOException("Viewer did not start on Relay and migrate control");
                var video = client.Video;
                var relay = client.Control;
                string directLabel = window._sessionToolbar!.EndpointText;
                int before = window._smokeFrames;
                if (fileReattach)
                {
                    string source = Environment.GetEnvironmentVariable("RELAXDESK_TEST_RELAY_UPLOAD")
                        ?? throw new IOException("Missing fixture upload");
                    if (client.FilePath != SessionPath.PeerTcp)
                        throw new IOException("Fixture file attachment did not use direct TCP");
                    var queue = window._fileQueue ?? throw new IOException("Fixture session has no file queue");
                    var job = Enumerable.Single<Guid>((await queue.EnqueueUploads([source], "", ct)));
                    await Until(() => Enumerable.Any<TransferJobSnapshot>(queue.Snapshot(), item => item.Id == job && item.CompletedBytes >= 128 * 1024));
                    before = window._smokeFrames;
                    files.Dispose();
                    await Until(() => window._fileQueue is { } resumedQueue && !ReferenceEquals(resumedQueue, queue) &&
                        Enumerable.Any<TransferJobSnapshot>(resumedQueue.Snapshot(), item => item.Id == job && item.State == TransferJobState.Completed));
                    var resumed = Enumerable.Single<TransferJobSnapshot>(window._fileQueue!.Snapshot(), item => item.Id == job);
                    await Until(() => window._smokeFrames > before + 3 && Shows(SessionPath.PeerTcp));
                    if (resumed.ResumedFrom <= 0 || resumed.ResumedFrom >= new FileInfo(source).Length ||
                        !ReferenceEquals(client.Control, relay) || !ReferenceEquals(client.Video, video) ||
                        !ReferenceEquals(client.MigratedControlStream, direct) || !client.UsesMigratedDirectControl ||
                        client.FilePath != SessionPath.Relay)
                        throw new IOException("File recovery did not preserve the migrated control and video session");
                    Console.WriteLine($"PASS WPF reattached files through Relay at byte {resumed.ResumedFrom} while direct control and video remained active");
                    return;
                }
                if (reconnect)
                {
                    var original = client;
                    var originalToolbar = window._sessionToolbar;
                    var originalBounds = window.RestoreBounds;
                    Console.WriteLine("WPF_DIRECT_CONTROL_ACTIVE");
                    if (await Console.In.ReadLineAsync(ct) != "RELAY_STOPPED")
                        throw new IOException("Fixture did not confirm the Relay interruption");
                    before = window._smokeFrames;
                    await Until(() => window._smokeFrames > before + 3);
                    if (!ReferenceEquals(client, original) || !client.UsesMigratedDirectControl || attempts != 1)
                        throw new IOException("Standby loss interrupted the active WPF direct session");
                    before = window._smokeFrames;
                    await direct.ShutdownAsync().WaitAsync(ct);
                    await Until(() => client is not null && !ReferenceEquals(client, original) &&
                        client.ReadSessionPaths() == new SessionPaths(SessionPath.Relay, SessionPath.Relay) &&
                        Shows(SessionPath.Relay) && window._smokeFrames > before + 3 &&
                        window._sessionToolbar?.ConnectionTimingText.EndsWith(" ms", StringComparison.Ordinal) == true);
                    if (!reconnectCovered || window._reconnectCover is not null || !window._desktopView ||
                        originalToolbar != window._sessionToolbar || window.RestoreBounds != originalBounds)
                        throw new IOException("Reconnection did not preserve the original Viewer and frozen frame");
                    Console.WriteLine("PASS WPF automatically recovered video and control on pinned Relay after both control paths closed");
                    Console.WriteLine("PASS reconnect retained the frozen image, toolbar and original window bounds");
                    return;
                }
                long cut = Stopwatch.GetTimestamp();
                direct.Dispose();
                await Until(() => !client.UsesMigratedDirectControl && Shows(SessionPath.Relay));
                double elapsedMs = Stopwatch.GetElapsedTime(cut).TotalMilliseconds;
                await Until(() => window._smokeFrames > before + 3);
                if (!ReferenceEquals(client.Video, video) || !ReferenceEquals(client.Data, files) ||
                    !ReferenceEquals(client.Control, relay) || directLabel == window._sessionToolbar!.EndpointText)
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
                window._sessionToolbar?.EndpointText.StartsWith(paths.Describe() + " · ", StringComparison.Ordinal) == true;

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
