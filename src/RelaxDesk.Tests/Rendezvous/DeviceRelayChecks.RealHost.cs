using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Rendezvous;

internal static partial class DeviceRelayChecks
{
    internal static string? SampleMode { get; set; }
    private const int RelayControlDelayMs = 180;

    private static async Task VerifyRealHost(string hostPath, string folder, DeviceDirectorySettings settings,
        Func<SocketsHttpHandler> handler, HttpMessageInvoker sockets, HttpClient wire, DeviceDirectoryClient directory, CancellationToken ct,
        IceRelayFixture? ice, bool relayOnly)
    {
        await using var harness = await RealHostHarness.StartAsync(hostPath, folder, settings, handler, sockets, wire, directory, ct, ice, relayOnly);
        await harness.RunAsync();
        if (ice is null)
        {
            if (!harness.AssociationVerified) throw new IOException("Missing post-approval Control association");
            Console.WriteLine("PASS WSS Control response, authenticated Host child and media proxy association");
        }
    }

    private sealed partial class RealHostHarness : IAsyncDisposable
    {
        internal bool AssociationVerified { get; private set; }
        private readonly string _folder;
        private readonly string _root;
        private readonly string _backend;
        private readonly string _user = "relay-fixture";
        private readonly string _password;
        private readonly IPEndPoint _endpoint;
        private readonly DeviceDirectorySettings _settings;
        private readonly Func<SocketsHttpHandler> _handler;
        private readonly HttpMessageInvoker _sockets;
        private readonly HttpClient _wire;
        private readonly DeviceDirectoryClient _directory;
        private readonly CancellationToken _ct;
        private readonly IceRelayFixture? _ice;
        private readonly bool _relayOnly;
        private readonly Process _process;
        private readonly Task<string> _errors;
        private readonly ECDsa _hostKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly ECDsa _viewerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly Func<CancellationToken, Task>? _delayViewerWrite;
        private readonly Func<CancellationToken, Task>? _delayHostWrite;

        private string _fingerprint = "";
        private DeviceRelayTarget _route = null!;
        private ECParameters _hostPrivateKey;
        private CancellationTokenSource? _bridgeStop;
        private Task? _bridge;

        private int _inputCount;
        private bool _inputReachedHost, _heldInputsReleased, _hostIceCancelled, _handoffReleased;
        private bool? _nativeResourcesReleased;
        private bool? _hardwareVideoEncoder;
        private bool _migrationDisabledByHost;
        private int _delayRelayControl;
        private int _delayedViewerWrites, _delayedHostWrites;
        private string? _hostSessionEnd;

        private RealHostHarness(string folder, string root, string backend, string password, IPEndPoint endpoint,
            DeviceDirectorySettings settings, Func<SocketsHttpHandler> handler, HttpMessageInvoker sockets, HttpClient wire,
            DeviceDirectoryClient directory, CancellationToken ct, IceRelayFixture? ice, bool relayOnly, Process process)
        {
            _folder = folder;
            _root = root;
            _backend = backend;
            _password = password;
            _endpoint = endpoint;
            _settings = settings;
            _handler = handler;
            _sockets = sockets;
            _wire = wire;
            _directory = directory;
            _ct = ct;
            _ice = ice;
            _relayOnly = relayOnly;
            _process = process;
            _errors = process.StandardError.ReadToEndAsync();
            _delayViewerWrite = ice?.DelayRelayControlFallback == true ? token => DelayControlWrite(token, viewerSide: true) : null;
            _delayHostWrite = ice?.DelayRelayControlFallback == true ? token => DelayControlWrite(token, viewerSide: false) : null;
        }

        public static async Task<RealHostHarness> StartAsync(string hostPath, string folder, DeviceDirectorySettings settings,
            Func<SocketsHttpHandler> handler, HttpMessageInvoker sockets, HttpClient wire, DeviceDirectoryClient directory, CancellationToken ct,
            IceRelayFixture? ice, bool relayOnly)
        {
#if WINDOWS
            bool mobileLab = NetLabPath == "DirectQuic" && Environment.GetEnvironmentVariable("RD_LAB_VIDEO") == "motion" &&
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RD_LAB_TABLET"));
#else
            bool mobileLab = false;
#endif
            using var reservation = new TcpListener(IPAddress.Loopback, mobileLab ? 49327 : 0);
            reservation.Start();
            var endpoint = (IPEndPoint)reservation.LocalEndpoint;
            reservation.Stop();

            string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            string root = Path.Combine(folder, "host");
            Directory.CreateDirectory(Path.Combine(root, "host-copy"));
            await File.WriteAllTextAsync(Path.Combine(root, "host-copy", "remote.txt"), "relay clipboard fixture", ct);

            string hostApplication = Path.GetFullPath(hostPath);
            bool managedHost = hostApplication.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
            var start = new ProcessStartInfo(managedHost ? "dotnet" : hostApplication)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            string backend = SampleMode is not null ? "test-deflate" :
                NatMode == "idle" ? "test-video-settings-static" :
                ice?.SequentialCodec == "software" ? "test-software" :
                ice?.WpfDirectControlViewer is null ? "test-clipboard-files" : "test-udp-unavailable";
            if (managedHost) start.ArgumentList.Add(hostApplication);
            using var approvedKey = ice?.PathScenario is null ? null : ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string port = endpoint.Port.ToString(CultureInfo.InvariantCulture);
            string[] arguments = approvedKey is null ? ["--shell", "--file-root", root, "127.0.0.1", port, backend] :
                ["--path-recovery-fixture", DeviceIdentity.Fingerprint(approvedKey), port,
                    ice!.PathScenario == "refused" ? "test-udp-unavailable" : "test-deflate"];
            foreach (string arg in arguments) start.ArgumentList.Add(arg);
            start.Environment.Remove("RD_LAB_TOKEN");
            start.Environment.Remove("RD_LAB_USB_TICKET");
            if (ice?.PathScenario == "no-ice") start.Environment["RELAXDESK_ICE_LIBRARY"] = Path.Combine(folder, "missing.dll");
            if (mobileLab) start.Environment["RELAXDESK_QUIC_PORT_RANGE"] = "48200";
            start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(PasswordVerifier.Create("relay-fixture", password));
            if (ice?.InterruptHostProbe == true) start.Environment["RELAXDESK_TEST_ICE_NETWORK_CHANGE"] = "1";
            if (ice?.DropDirectControlBinding == true) start.Environment["RELAXDESK_TEST_DROP_DIRECT_CONTROL_BIND"] = "1";
            start.Environment["RELAXDESK_DISABLE_DIRECT_CONTROL_MIGRATION"] = ice?.DisableDirectControlMigration == true ? "1" : "0";
            start.Environment["RELAXDESK_DISABLE_BACKGROUND_ICE"] = ice?.DisableBackgroundIce == true ? "1" : "0";

            var process = Process.Start(start) ?? throw new IOException("Could not start synthetic Windows Host");
            var harness = new RealHostHarness(folder, root, backend, password, endpoint, settings, handler, sockets, wire, directory, ct, ice, relayOnly, process);
            try
            {
                if (approvedKey is not null) harness._viewerKey.ImportParameters(approvedKey.ExportParameters(true));
                harness._fingerprint = (await harness.EventAsync("listening")).GetProperty("serverFingerprint").GetString()!;
                var registration = await directory.Register(harness._hostKey, harness._fingerprint, ct);
                var lookup = await directory.Lookup(registration!.DeviceId, ct);
                harness._route = new DeviceRelayTarget(settings, lookup!.DeviceId, lookup.HostFingerprint);
                harness._hostPrivateKey = harness._hostKey.ExportParameters(true);
                await harness.StartBridgeAsync();
                return harness;
            }
            catch
            {
                await harness.DisposeAsync();
                throw;
            }
        }

        public async Task RunAsync()
        {
            if (_ice?.PathScenario is { } scenario)
            {
                await RunPathScenarioAsync(scenario);
                return;
            }
            if (_ice is { SequentialDirectControlSessions: > 0 })
            {
                await RunSequentialDirectControlAsync();
                return;
            }
            if (_ice?.WpfDirectControlViewer is { } viewerPath)
            {
                await RunWpfDirectControlAsync(viewerPath);
                return;
            }
            await RunPrimarySessionScenariosAsync();
        }

        private Task DelayControlWrite(CancellationToken token, bool viewerSide)
        {
            if (Volatile.Read(ref _delayRelayControl) == 0) return Task.CompletedTask;
            if (viewerSide) Interlocked.Increment(ref _delayedViewerWrites);
            else Interlocked.Increment(ref _delayedHostWrites);
            return Task.Delay(RelayControlDelayMs, token);
        }

        private async Task StartBridgeAsync()
        {
            _bridgeStop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            _bridge = DeviceRelayHost.Run(_directory, _settings, _endpoint, () => ECDsa.Create(_hostPrivateKey), _bridgeStop.Token, _sockets, _delayHostWrite,
                _ice is null ? new RelayHostProcess(_process.Id, SendAsync) : null);
            for (int attempt = 0; ; attempt++)
            {
                using var probe = await _wire.PostAsJsonAsync(DeviceRelayProtocol.SessionPath,
                    new DeviceRelayRequest(_settings.ServerId, _route.DeviceId, DeviceIdentity.Export(_viewerKey)), _ct);
                if (probe.IsSuccessStatusCode) break;
                if (attempt == 40) throw new IOException("Host relay bridge did not become available");
                await Task.Delay(100, _ct);
            }
        }

        private async Task StopBridgeAsync()
        {
            if (_bridgeStop is null) return;
            await _bridgeStop.CancelAsync();
            try { if (_bridge is not null) await _bridge; }
            finally { _bridgeStop.Dispose(); _bridgeStop = null; _bridge = null; }
        }

        private async Task<JsonElement> EventAsync(string kind, bool rejectApproval = false)
        {
            while (await _process.StandardOutput.ReadLineAsync(_ct) is { } line)
            {
                if (line.StartsWith("relay_media_association result=verified", StringComparison.Ordinal))
                {
                    if (rejectApproval && !AssociationVerified) throw new IOException("Rejected connection received relay capability");
                    AssociationVerified = true;
                }
                if (line.Contains("test_display_input generation=", StringComparison.Ordinal))
                {
                    _inputReachedHost = true;
                    _inputCount++;
                }
                if (line.Contains("test_input_cleanup before=2 after=0", StringComparison.Ordinal)) _heldInputsReleased = true;
                if (line.Contains("test_control_handoff_release before=2 after=0", StringComparison.Ordinal)) _handoffReleased = true;
                if (line.Contains("ice_recovery_probe result=network-changed", StringComparison.Ordinal)) _hostIceCancelled = true;
                if (line.StartsWith("session_end worker=", StringComparison.Ordinal)) _hostSessionEnd = line;
                if (line.StartsWith("direct_control_migration result=disabled ", StringComparison.Ordinal)) _migrationDisabledByHost = true;
                if (line.StartsWith("session_cleanup native_live_resources=", StringComparison.Ordinal))
                    _nativeResourcesReleased = line.StartsWith("session_cleanup native_live_resources=0 ", StringComparison.Ordinal);
                if (line.StartsWith("backend=", StringComparison.Ordinal) && line.Contains(" hardware_encode=", StringComparison.Ordinal))
                    _hardwareVideoEncoder = line.Contains(" hardware_encode=True ", StringComparison.OrdinalIgnoreCase);
                if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                using var json = JsonDocument.Parse(line[9..]);
                string? actual = json.RootElement.GetProperty("type").GetString();
                if (rejectApproval && actual == "approval-request") throw new IOException("Inner certificate mismatch reached Host consent");
                if (actual == kind) return json.RootElement.Clone();
            }
            throw new IOException("Host did not publish the expected fixture event");
        }

        private HostResourceSample ReadHostResources()
        {
            _process.Refresh();
            return new(_process.TotalProcessorTime.TotalMilliseconds, _process.WorkingSet64, _process.PrivateMemorySize64,
                _process.HandleCount, _process.Threads.Count);
        }

        private Dictionary<TcpState, int> ReadHostTcpStates() => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
            .Where(connection => connection.LocalEndPoint.Equals(_endpoint))
            .GroupBy(static connection => connection.State)
            .ToDictionary(static group => group.Key, static group => group.Count());

        private async Task SendAsync(string command)
        {
            await _process.StandardInput.WriteLineAsync(command.AsMemory(), _ct);
            await _process.StandardInput.FlushAsync(_ct);
        }

        private async Task StopAndVerifyProcessAsync()
        {
            await SendAsync("STOP");
            await _process.WaitForExitAsync(_ct);
            if (_process.ExitCode != 0) throw new IOException(await _errors);
        }

        private async Task RunSequentialDirectControlAsync()
        {
            var sequential = _ice!;
            int sessions = sequential.SequentialDirectControlSessions;
            var idle = ReadHostResources();
            string scenario = sequential.MoveControlToDirectTcp ? "direct-control-migration" : "relay-control";
            MediaCodec? requestedCodec = sequential.SequentialCodec switch
            {
                "deflate" => MediaCodec.DeflateBgra,
                "software" => MediaCodec.H264,
                _ => null
            };
            MediaCodec? codec = null;
            var deviceKey = _viewerKey.ExportParameters(true);
            for (int iteration = 1; iteration <= sessions; iteration++)
            {
                using var sessionLimit = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                sessionLimit.CancelAfter(TimeSpan.FromSeconds(10));
                var token = sessionLimit.Token;
                using var sessionTransport = new DeviceRelayTransport(_route, _handler(), _sockets);
                using var client = new SessionClient
                {
                    Transport = sessionTransport,
                    RequestDirectTcp = true,
                    RequestDirectControlMigration = sequential.MoveControlToDirectTcp,
                    DeflateOnly = requestedCodec == MediaCodec.DeflateBgra,
                    AllowLoopbackDirectCandidatesForTests = true,
                    OpenDeviceKey = () => ECDsa.Create(deviceKey)
                };
                _nativeResourcesReleased = null;
                _hardwareVideoEncoder = null;
                var sessionConnect = client.ConnectWithPassword(_route.DeviceId, 48200, _fingerprint, _user, _password,
                    (_, _) => throw new IOException("A pinned session requested fresh trust"), token);
                var consent = await EventAsync("approval-request");
                await SendAsync("APPROVE " + consent.GetProperty("sessionId").GetString());
                await sessionConnect;
                var video = client.Video;
                var data = client.Data ?? throw new IOException("Sequential session has no file attachment");
                var oldControl = client.Control;
                var firstFrame = await video.Read(token);
                codec ??= firstFrame.Codec;
                if (firstFrame.Codec != codec || requestedCodec is { } required && firstFrame.Codec != required)
                    throw new IOException("Sequential sessions did not retain the requested codec");
                if (firstFrame.Data.Length == 0 || client.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay))
                    throw new IOException("Sequential session did not start on Relay with direct video");
                var pending = client.ReadControl(token);
                if (sequential.MoveControlToDirectTcp)
                {
                    while (!client.UsesMigratedDirectControl)
                    {
                        if (pending.IsCompleted) { await pending; pending = client.ReadControl(token); }
                        else await Task.Delay(5, token);
                    }
                    (client.MigratedControlStream ?? throw new IOException("Direct control stream missing")).Dispose();
                    while (client.UsesMigratedDirectControl)
                    {
                        if (pending.IsCompleted) { await pending; pending = client.ReadControl(token); }
                        else await Task.Delay(5, token);
                    }
                }
                await client.WriteControl(new("ping-v2", Sequence: 1), token);
                var reply = await pending;
                while (reply is not { Kind: "pong-v2", Sequence: 1 }) reply = await client.ReadControl(token);
                if (client.ReadSessionPaths().Control != SessionPath.Relay || !ReferenceEquals(client.Control, oldControl) ||
                    !ReferenceEquals(client.Video, video) || !ReferenceEquals(client.Data, data) ||
                    (await video.Read(token)).Sequence <= firstFrame.Sequence)
                    throw new IOException("Sequential session did not preserve the original Relay control, video and file attachment");

                client.Dispose();
                await EventAsync("session-ended", rejectApproval: true);
                await EventAsync("listening", rejectApproval: true);
                if (_nativeResourcesReleased != true)
                    throw new IOException($"Host did not confirm native resource cleanup after session {iteration}");
                Console.WriteLine("ADAPTIVE_CONTROL_CLEANUP " + JsonSerializer.Serialize(new
                {
                    Scenario = scenario, Codec = codec.ToString(), HostBackend = _backend,
                    Session = iteration, HostIdle = idle, HostAfterDisconnect = ReadHostResources(),
                    HostNativeResourcesReleased = _nativeResourcesReleased,
                    HostHardwareVideoEncoder = _hardwareVideoEncoder,
                    HostTcpStates = ReadHostTcpStates()
                }));
            }
            await StopBridgeAsync();
            int idleSeconds = sessions > 10 ? 20 : 3;
            await Task.Delay(TimeSpan.FromSeconds(idleSeconds), _ct);
            var tcpAfterIdle = ReadHostTcpStates();
            if (tcpAfterIdle.Keys.Any(static state => state is not (TcpState.TimeWait or TcpState.Closed)))
                throw new IOException("A connected Host TCP socket remained after the sequential sessions ended");
            Console.WriteLine("ADAPTIVE_CONTROL_IDLE " + JsonSerializer.Serialize(new
            {
                Scenario = scenario, Codec = codec.ToString(), HostBackend = _backend, IdleSeconds = idleSeconds,
                HostIdle = idle, HostAfterIdle = ReadHostResources(),
                HostTcpStates = tcpAfterIdle
            }));
            await StopAndVerifyProcessAsync();
            Console.WriteLine(sequential.MoveControlToDirectTcp
                ? $"PASS {sessions} sequential direct control migrations and Relay fallbacks on one Host process"
                : $"PASS {sessions} sequential Relay control sessions on one Host process");
        }

        private async Task RunWpfDirectControlAsync(string viewerPath)
        {
            var ice = _ice!;
            string executable = Path.GetFullPath(viewerPath);
            bool managed = executable.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
            var viewerStart = new ProcessStartInfo(managed ? "dotnet" : executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                RedirectStandardInput = ice.WpfReconnectAfterControlLoss
            };
            if (managed) viewerStart.ArgumentList.Add(executable);
            viewerStart.ArgumentList.Add("--relay-direct-control-contracts");
            if (ice.WpfReconnectAfterControlLoss) viewerStart.ArgumentList.Add("reconnect");
            if (ice.WpfRejectApproval) viewerStart.ArgumentList.Add("reject-approval");
            if (ice.DisableDirectControlMigration) viewerStart.ArgumentList.Add("baseline");
            string? uploadSource = null;
            if (ice.WpfFileReattachWithDirectControl)
            {
                viewerStart.ArgumentList.Add("file-reattach");
                uploadSource = Path.Combine(_folder, "direct-control-upload.bin");
                await File.WriteAllBytesAsync(uploadSource, RandomNumberGenerator.GetBytes(3 * 1024 * 1024), _ct);
                viewerStart.Environment["RELAXDESK_TEST_RELAY_UPLOAD"] = uploadSource;
            }
            viewerStart.Environment["RELAXDESK_TEST_RELAY_TARGET"] = JsonSerializer.Serialize(_route);
            viewerStart.Environment["RELAXDESK_TEST_RELAY_PASSWORD"] = _password;
            string viewerLog = Path.Combine(_folder, "wpf-adaptive.log");
            viewerStart.Environment["RELAXDESK_TEST_RELAY_LOG"] = viewerLog;

            using var wpf = Process.Start(viewerStart) ?? throw new IOException("Could not start WPF Viewer");
            try
            {
                var viewerErrors = wpf.StandardError.ReadToEndAsync(_ct);
                var wpfApproval = EventAsync("approval-request");
                if (await Task.WhenAny(wpfApproval, wpf.WaitForExitAsync(_ct)) != wpfApproval)
                    throw new IOException($"WPF Viewer exited before Host approval: {await viewerErrors}");
                var initialConsent = await wpfApproval;
                if (ice.WpfRejectApproval)
                {
                    await SendAsync("DENY " + initialConsent.GetProperty("sessionId").GetString());
                    var deniedOutput = wpf.StandardOutput.ReadToEndAsync(_ct);
                    await wpf.WaitForExitAsync(_ct);
                    if (wpf.ExitCode != 0 || !(await deniedOutput).Contains("PASS WPF Host approval rejection stopped before the first frame", StringComparison.Ordinal))
                        throw new IOException(await viewerErrors);
                    var lines = await File.ReadAllLinesAsync(viewerLog, _ct);
                    var startLine = lines.Single(static line => line.Contains("operation=connect-start reconnect=False", StringComparison.Ordinal));
                    var failureLine = lines.Single(static line => line.Contains("operation=first-frame-failure stage=awaiting-approval reconnect=False error_type=HostConsentRejectedException", StringComparison.Ordinal));
                    string correlation = startLine.Split(' ').Single(static field => field.StartsWith("correlation_id=", StringComparison.Ordinal));
                    if (!failureLine.Split(' ').Contains(correlation) || correlation == "correlation_id=none" ||
                        lines.Any(line => line.Contains("operation=first-frame ", StringComparison.Ordinal) ||
                                          line.Contains(_password, StringComparison.Ordinal) || line.Contains(_route.DeviceId, StringComparison.Ordinal)))
                        throw new IOException("WPF rejection diagnostic contained private data or did not match its attempt");
                    Console.WriteLine(startLine);
                    Console.WriteLine(failureLine);
                    await StopAndVerifyProcessAsync();
                    return;
                }
                await SendAsync("APPROVE " + initialConsent.GetProperty("sessionId").GetString());
                string passMarker = ice.DisableDirectControlMigration
                    ? "PASS WPF baseline presents direct video with Relay control"
                    : ice.WpfFileReattachWithDirectControl
                        ? "PASS WPF reattached files through Relay"
                        : "PASS WPF Relay direct control";
                if (ice.WpfReconnectAfterControlLoss)
                {
                    string? line;
                    while ((line = await wpf.StandardOutput.ReadLineAsync(_ct)) is not null && line != "WPF_DIRECT_CONTROL_ACTIVE")
                        Console.WriteLine(line);
                    if (line is null) throw new IOException($"WPF exited before migrating control: {await viewerErrors}");
                    await StopBridgeAsync();
                    await wpf.StandardInput.WriteLineAsync("RELAY_STOPPED");
                    await wpf.StandardInput.FlushAsync(_ct);
                    await EventAsync("session-ended", rejectApproval: true);
                    await EventAsync("listening", rejectApproval: true);
                    await StartBridgeAsync();
                    var recoveringConsent = EventAsync("approval-request");
                    if (await Task.WhenAny(recoveringConsent, wpf.WaitForExitAsync(_ct)) != recoveringConsent)
                        throw new IOException($"WPF exited before requesting reconnect: {await viewerErrors}");
                    var reconnectConsent = await recoveringConsent;
                    if (!reconnectConsent.GetProperty("reconnectOnly").GetBoolean() ||
                        reconnectConsent.GetProperty("deviceFingerprint").GetString() != initialConsent.GetProperty("deviceFingerprint").GetString())
                        throw new IOException("WPF recovery changed the device identity or requested fresh approval");
                    await SendAsync("APPROVE " + reconnectConsent.GetProperty("sessionId").GetString());
                    passMarker = "PASS WPF automatically recovered video and control";
                }
                var output = wpf.StandardOutput.ReadToEndAsync(_ct);
                await wpf.WaitForExitAsync(_ct);
                string report = await output;
                Console.Write(report);
                if (wpf.ExitCode != 0 || !report.Contains(passMarker, StringComparison.Ordinal))
                    throw new IOException(await viewerErrors);
                var diagnosticLines = await File.ReadAllLinesAsync(viewerLog, _ct);
                static string Correlation(string line) => line.Split(' ').Single(static field => field.StartsWith("correlation_id=", StringComparison.Ordinal));
                var firstFrameIds = diagnosticLines.Where(static line => line.Contains("operation=first-frame ", StringComparison.Ordinal)).Select(Correlation).ToHashSet();
                var routeIds = diagnosticLines.Where(static line => line.Contains("operation=adaptive_path ", StringComparison.Ordinal)).Select(Correlation).ToHashSet();
                if (firstFrameIds.Count != (ice.WpfReconnectAfterControlLoss ? 2 : 1) ||
                    firstFrameIds.Contains("correlation_id=none") || !firstFrameIds.IsSubsetOf(routeIds))
                    throw new IOException("Viewer first-frame records did not correlate with their attempt routes");
                if (!diagnosticLines.Any(static line => line.Contains("operation=first-frame after_connect_ms=", StringComparison.Ordinal) && line.Contains(" attempt_ms=", StringComparison.Ordinal)) ||
                    !diagnosticLines.Any(line => line.Contains("operation=adaptive_path ", StringComparison.Ordinal) &&
                        line.Contains(ice.DisableDirectControlMigration ? "video_path=PeerTcp control_path=Relay" : "video_path=PeerTcp control_path=PeerTcp", StringComparison.Ordinal)) ||
                    diagnosticLines.Any(line => line.Contains(_password, StringComparison.Ordinal) || line.Contains(_route.DeviceId, StringComparison.Ordinal)))
                    throw new IOException("Viewer diagnostic log omitted the first frame or migrated route, or included private fixture data");
                if (!ice.WpfFileReattachWithDirectControl && !diagnosticLines.Any(line =>
                        line.Contains("operation=adaptive_path ", StringComparison.Ordinal) &&
                        line.Contains(ice.WpfReconnectAfterControlLoss ? "video_path=Relay control_path=Relay" : "video_path=PeerTcp control_path=Relay", StringComparison.Ordinal)))
                    throw new IOException("Viewer diagnostic log omitted the recovered route");
                foreach (string line in diagnosticLines.Where(static line =>
                    line.Contains("operation=first-frame ", StringComparison.Ordinal) ||
                    line.Contains("operation=connect-start reconnect=", StringComparison.Ordinal) ||
                    line.Contains("operation=adaptive_path ", StringComparison.Ordinal)))
                    Console.WriteLine(line);
                Console.WriteLine("PASS WPF diagnostics record first-frame timing and active routes without the fixture password or device ID");
                if (uploadSource is not null)
                {
                    await using var source = File.OpenRead(uploadSource);
                    await using var destination = File.OpenRead(Path.Combine(_root, Path.GetFileName(uploadSource)));
                    byte[] expectedHash = await SHA256.HashDataAsync(source, _ct);
                    byte[] actualHash = await SHA256.HashDataAsync(destination, _ct);
                    if (!expectedHash.AsSpan().SequenceEqual(actualHash))
                        throw new IOException("WPF upload resumed with a different content hash");
                    Console.WriteLine("PASS WPF reattached upload matches the original SHA-256");
                }
                await EventAsync("session-ended", rejectApproval: true);
                await StopAndVerifyProcessAsync();
            }
            finally
            {
                if (!wpf.HasExited) wpf.Kill(entireProcessTree: true);
                await wpf.WaitForExitAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopBridgeAsync();
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
            _ = await _errors;
            _process.Dispose();
            _hostKey.Dispose();
            _viewerKey.Dispose();
        }
    }
}
