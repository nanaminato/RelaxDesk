using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Principal;
using RelaxDesk.Core;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Diagnostics;
using RelaxDesk.Host.Media;
using RelaxDesk.Host.Session;
using RelaxDesk.Host.Verification;
using RelaxDesk.Session.Deployment;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Session;
using RelaxDesk.Windows.Transfers;
using RelaxDesk.Windows.Transport;
using RelaxDesk.Windows.Verification;

#if DEBUG
DebugRuntimeSync.SyncAndVerify(out _);
#endif
if (args is [ProducerStackProbe.ChildMode])
{
    ProducerStackProbe.ReadParent();
    return;
}
if (args is ["--verify-producer-stack"])
{
    ProducerStackProbe.Verify();
    return;
}

bool shellMode = args.Length > 0 && args[0] == "--shell";
if (shellMode) args = args[1..];
bool listenMode = args.Length > 0 && args[0] == "--listen";
if (listenMode) args = args[1..];
string? selectedFileRoot = null,selectedDisplay=null,displayIdentity=null,browseScope=null;
while(args is [var option,var value,.. var remaining]&&option is "--file-root" or "--browse-scope" or "--display" or "--display-identity")
{
    switch (option)
    {
        case "--file-root":
            selectedFileRoot = Path.GetFullPath(value);
            break;
        case "--browse-scope":
            browseScope = value;
            break;
        case "--display":
            selectedDisplay = value;
            break;
        default:
            displayIdentity = value;
            break;
    }

    args = remaining;
}
if (browseScope != null && (!shellMode || selectedFileRoot == null || browseScope.Length != 32 || !browseScope.All(char.IsAsciiHexDigit)))
    throw new ArgumentException("Browsing requires a selected Host Shell transfer directory.");
if (displayIdentity is not null && (!shellMode || selectedDisplay is null or "all" ||
    displayIdentity.Length != 64 || !displayIdentity.All(char.IsAsciiHexDigit)))
    throw new ArgumentException("Virtual display identity requires an explicit display in Host Shell mode.");
switch (args)
{
    case ["--list-displays"]:
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(WindowsDisplays.Enumerate()));return;
    case ["--status-fixture"]:
        await HostStatusFixture.Run(); return;
#if RELAXDESK_TABLET_ACCEPTANCE
    case ["--tablet-transfer-fixture", "--browse"]:
        await PhysicalMotionHostFixture.Run(transfers: true, browse: true); return;
    case ["--tablet-transfer-fixture"]:
        await PhysicalMotionHostFixture.Run(transfers: true); return;
#endif
    case ["--physical-motion-host-fixture"]:
        await PhysicalMotionHostFixture.Run(); return;
    case ["--physical-motion-host-fixture", "--session-limits"]:
        await PhysicalMotionHostFixture.Run(verifySessionLimits: true); return;
    case ["--physical-motion-host-fixture", "--lan", var fixtureAddress, var fixturePort, var fixtureViewer, .. var fixtureOptions] when
        fixtureOptions is [] or ["--short-gop"]:
        await PhysicalMotionHostFixture.RunLan(fixtureAddress, fixturePort, fixtureViewer, shortGop: fixtureOptions.Length != 0);
        return;
    case ["--session-duration-contract"]:
        await HostSessionDuration.Verify(); return;
    case ["--quic-port-range-contract"]:
        HostMediaPorts.Verify(); return;
    case ["--path-recovery-fixture", var device, var pathPort, "test-deflate" or "test-udp-unavailable"]
        when int.TryParse(pathPort, out int fixtureListener) && fixtureListener is > 0 and <= 65535:
        await HostStatusFixture.Run(device, fixtureListener, args[3]); return;
    case ["--candidate-relay-fixture", var candidateFixtureDevice]:
        await HostStatusFixture.Run(candidateFixtureDevice); return;
    case ["--candidate-query-check"]:
        await HostStatusFixture.CheckCandidateQuery(); return;
    case ["--desktop-trust-contract"]:
        await DesktopTrustContract.Run(); return;
    case ["--direct-control-ticket-contract"]:
        await DirectControlTicketContract.Run(); return;
    case ["--tcp-mapping-contract"]:
    {
        var valid = new ExistingTcpMappings.Mapping(true, "TCP", "192.168.1.4", 48200, "203.0.113.44", 8443);
        var selected = ExistingTcpMappings.Select([
            valid with { InternalClient = "192.168.1.5" }, valid with { InternalPort = 48201 }, valid with { Enabled = false },
            valid with { Protocol = "UDP" }, valid with { ExternalAddress = "127.0.0.1" }, valid with { ExternalPort = 0 }, valid, valid
        ], [IPAddress.Parse("192.168.1.4")], 48200);
        if (!selected.SequenceEqual([IPEndPoint.Parse("203.0.113.44:8443")]))
            throw new InvalidOperationException("Existing TCP mappings must match the local listening endpoint");
        Console.WriteLine("PASS existing gateway mapping matches enabled TCP, local address and internal port");
        return;
    }
    case ["--session-capability-report", var capabilityReport]:
        try { SessionCapabilityReport.Write(capabilityReport); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        return;
    case ["--rdp-session-client", ..]:
    {
        int relayPort = 0, maxSeconds = 900, width = 0, height = 0; string placement = "offscreen"; string? clientLog = null, credentialFile = null;
        bool useRdpFile = false;
        for (int index = 1; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--rdp-file": useRdpFile = true; break;
                case "--relay-port": relayPort = int.Parse(args[++index], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--placement": placement = args[++index]; break;
                case "--log": clientLog = args[++index]; break;
                case "--credential-file": credentialFile = args[++index]; break;
                case "--width": width = int.Parse(args[++index], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--height": height = int.Parse(args[++index], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--max-seconds": maxSeconds = int.Parse(args[++index], System.Globalization.CultureInfo.InvariantCulture); break;
                default: throw new ArgumentException("Unknown RDP session client option " + args[index]);
            }
        }
        Environment.ExitCode = await RdpSessionClient.RunAsync(relayPort, placement, clientLog, width > 0 ? width : null, height > 0 ? height : null, maxSeconds, useRdpFile, credentialFile);
        return;
    }
    case ["--locked-console-transport-contract"] or ["--locked-console-transport-contract", "--quic"]:
        try { await LockedConsoleTransportContract.Run(args.Length == 2); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        return;
    case ["--diagnose-session"]:
    {
        var snapshot = WindowsSessionAccess.Read();
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            version = BuildIdentity.Version,
            snapshot.SessionId,
            snapshot.ConsoleSessionId,
            snapshot.ConnectionState,
            snapshot.Locked,
            snapshot.VisibleWindowStation,
            snapshot.ThreadDesktop,
            snapshot.InputDesktop,
            snapshot.InputDesktopOpenError,
            snapshot.IsActiveLockedConsole,
            snapshot.Denial
        }));
        return;
    }
    case ["--hdr-producer-probe"]:
        try { await VideoHostSession.CheckHdrProducer(); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        return;
    case ["--secure-desktop-transport-probe",var secureTransportOutput]:
        try{await SecureDesktopTransportProbe.Run(secureTransportOutput);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}
        return;
}

bool interactiveLaunch = args.Length == 0;
switch (args)
{
    case ["--version"]:
        Console.WriteLine(BuildIdentity.Display); return;
    case ["--ice-runtime-check"]:
        await LibjuiceIceVideoPath.VerifyRuntime();
        Console.WriteLine("PASS libjuice loopback gathering");
        return;
}

if (args.Length == 0)
{
    Console.WriteLine("RelaxDesk Host " + BuildIdentity.Display);
    Console.Write("Listen address (0.0.0.0 = all IPv4 interfaces, :: = all IPv6 interfaces): "); string localIp = Console.ReadLine()?.Trim() ?? "";
    Console.Write("Port [48200]: "); string localPort = Console.ReadLine()?.Trim() ?? "";
    args = [localIp, string.IsNullOrEmpty(localPort) ? "48200" : localPort, "dxgi"];
}
switch (args)
{
    case ["--h264-444-probe"]:
        Environment.ExitCode = H264444Codec.Probe(decode: false, CancellationToken.None) is null ? 1 : 0;
        return;
    case ["--deployment-info"]:
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {
            process = Environment.ProcessPath,
            runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(),
            framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            version = BuildIdentity.Version,
            quicTlsProvider = WindowsQuicDatagrams.ReadTlsProvider()?.ToString().ToLowerInvariant(),
            x64 = Environment.Is64BitProcess
        }));
        return;
    case ["--virtual-microphone-verify-host-package" or "--virtual-microphone-install" or "--virtual-microphone-uninstall", _] or
        ["--virtual-microphone-uninstall", _, _]:
        try
        {
            bool apply = args[0] != "--virtual-microphone-verify-host-package";
            switch (apply)
            {
                case true when !VirtualMicrophoneDevice.PlatformSupported:
                    throw new PlatformNotSupportedException("The virtual microphone driver requires Windows x64 build 19041 or later");
                case true when (shellMode || listenMode || !WindowsServiceRegistrationStore.Administrator):
                    throw new UnauthorizedAccessException("Virtual microphone maintenance requires an explicitly elevated local administrator");
            }

            var driver = apply ? MicrophoneDriverPayload.VerifyProtectedRelease(args[1]) :
                MicrophoneDriverPayload.VerifyRelease(args[1]);
            if (args[0] == "--virtual-microphone-uninstall")
            {
                var removal = VirtualMicrophoneInstall.Remove(driver.VerifyInstalledCopy, driver.FindResidualPublishedInf,
                    args.Length == 3 ? args[2] : null);
                if (removal.RebootRequired)
                {
                    Console.WriteLine($"Restart Windows, then rerun removal with published INF {removal.PublishedInf}");
                    Environment.ExitCode = 3010;
                }
                else Console.WriteLine(removal.PublishedInf is null ? "Virtual microphone device was not found" :
                    $"Removed virtual microphone driver {removal.PublishedInf}");
                return;
            }
            var device = VirtualMicrophoneDevice.ReadState(includeNonPresent: true);
            var action = VirtualMicrophoneDevice.SelectAction(driver.Version, device.State, device.DriverVersion);
            Console.WriteLine($"Host microphone driver package integrity and INF trust verified: {driver.Version}");
            Console.WriteLine($"Virtual microphone PnP state={device.State} installed_version={device.DriverVersion?.ToString() ?? "unknown"} action={action}");
            if (!apply) return;
            switch (action)
            {
                case VirtualMicrophoneDriverAction.NewerInstalled:
                {
                    if (device.State != VirtualMicrophoneDeviceState.Started)
                        throw new IOException("A newer virtual microphone driver is installed but Windows did not start it");
                    return;
                }
                case VirtualMicrophoneDriverAction.AlreadyCurrent:
                    driver.VerifyInstalledCopy(device.PublishedInf ?? throw new IOException("Installed virtual microphone INF unavailable"));
                    return;
            }

            if (action is not (VirtualMicrophoneDriverAction.Install or VirtualMicrophoneDriverAction.Upgrade))
                throw new IOException($"Virtual microphone installation is unavailable: {action}");
            if (VirtualMicrophoneInstall.Apply(driver.InfPath, action == VirtualMicrophoneDriverAction.Upgrade ? driver.Version : null))
            {
                Console.WriteLine("Virtual microphone installation requires a Windows restart");
                Environment.ExitCode = 3010;
                return;
            }
            var installed = VirtualMicrophoneDevice.ReadState();
            if (installed.State != VirtualMicrophoneDeviceState.Started || installed.DriverVersion != driver.Version)
                throw new IOException("Windows did not start the requested virtual microphone driver version");
            driver.VerifyInstalledCopy(installed.PublishedInf ?? throw new IOException("Installed virtual microphone INF unavailable"));
            Console.WriteLine($"Virtual microphone driver {driver.Version} is active");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                                          PlatformNotSupportedException or
                                          System.ComponentModel.Win32Exception or System.Security.SecurityException or
                                          System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
        {
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 1;
        }
        return;
    case ["--input-token-diagnose" or "--restricted-host-desktop-diagnose"]:
        try
        {
            WindowsInputPrivilege.EnsureOrdinaryProcess();
            if (args[0] == "--restricted-host-desktop-diagnose") WindowsSessionAccess.EnsureAllowed();
            Console.WriteLine("ordinary_input_token=allowed");
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"input_token_session={process.SessionId}");
        }
        catch (IOException error)
        {
            Console.WriteLine($"ordinary_input_token=denied reason={error.Message}");
            Environment.ExitCode = 2;
        }
        return;
    case ["--admin-readiness"]:
    {
        bool ordinaryInputToken;
        try { WindowsInputPrivilege.EnsureOrdinaryProcess(); ordinaryInputToken = true; }
        catch (IOException) { ordinaryInputToken = false; }
        var desktop = WindowsSessionAccess.Read();
        using var identity = WindowsIdentity.GetCurrent();
        var deployment = identity.User is { } owner
            ? ServiceDeploymentTrust.InspectElevatedInput(owner.Value) : AdminWorkerDeployment.RepairRequired;
        bool readyForLocalApproval = ordinaryInputToken && desktop.Denial is null && deployment == AdminWorkerDeployment.Verified;
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            version = BuildIdentity.Version,
            ordinaryInputToken,
            desktopDenial = desktop.Denial,
            workerDeployment = deployment.ToString(),
            readyForLocalApproval
        }));
        Environment.ExitCode = readyForLocalApproval ? 0 : 2;
        return;
    }
    case ["--session-diagnose"]:
    {
        var snapshot=WindowsSessionAccess.Read();
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(snapshot));
        Environment.ExitCode=snapshot.Denial is null?0:2;return;
    }
    case ["--session-diagnose-watch", var seconds]:
    {
        if (!int.TryParse(seconds, out int duration) || duration is < 1 or > 300)
            throw new ArgumentException("Session observation duration must be 1–300 seconds");
        var clock = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        WindowsSessionSnapshot? previous = null;
        do
        {
            var snapshot = WindowsSessionAccess.Read();
            if (snapshot != previous)
            {
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
                {
                    utc = DateTimeOffset.UtcNow, elapsedMs = clock.ElapsedMilliseconds, snapshot
                }));
                previous = snapshot;
            }
        } while (clock.Elapsed.TotalSeconds < duration && await timer.WaitForNextTickAsync());
        return;
    }
    case ["--admin-input-diagnose"]:
    {
        var interactive = WindowsSessionAccess.Read();
        bool ordinaryCoordinator = false;
        WindowsInputToken? inputToken = null;
        try { inputToken = WindowsInputPrivilege.ReadProcessToken(); WindowsInputPrivilege.EnsureOrdinaryProcess(); ordinaryCoordinator = true; }
        catch (IOException) { }
        using var owner = WindowsIdentity.GetCurrent();
        var deployment = owner.User is { } sid ? ServiceDeploymentTrust.InspectElevatedInput(sid.Value) : (AdminWorkerDeployment?)null;
        bool protectedWorker = deployment == AdminWorkerDeployment.Verified;
        string deploymentStatus = deployment switch
        {
            AdminWorkerDeployment.Verified => "verified",
            AdminWorkerDeployment.AccessDenied => "access-denied",
            AdminWorkerDeployment.RepairRequired => "repair-required",
            _ => "unavailable"
        };
        bool readyForLocalApproval = ordinaryCoordinator && protectedWorker && interactive.Denial is null;
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            ordinaryCoordinator, inputToken, protectedWorker, deploymentStatus, interactive, readyForLocalApproval,
            uac = "NOT_TESTED", elevatedWindowInput = "NOT_TESTED"
        }));
        Environment.ExitCode = readyForLocalApproval ? 0 : 2;
        return;
    }
    case ["--dxgi-idle-sample", var sampleSeconds, ..] when args.Length <= 3:
    {
        if (!int.TryParse(sampleSeconds, out int sampleDuration) || sampleDuration is < 1 or > 60)
            throw new ArgumentException("DXGI idle sample duration must be 1–60 seconds");
        int waitMilliseconds = 100;
        if (args.Length == 3 && (!int.TryParse(args[2], out waitMilliseconds) || waitMilliseconds is < 1 or > 1000))
            throw new ArgumentException("DXGI idle capture wait must be 1–1000 milliseconds");
        DxgiIdleSample.Run(TimeSpan.FromSeconds(sampleDuration), waitMilliseconds);
        return;
    }
    case ["--capture-diagnose"]:
        try { Console.WriteLine(GraphicsDiagnostics.CaptureJson()); }
        catch (Exception e) { Console.Error.WriteLine(e.Message); Environment.ExitCode = 1; }
        return;
    case ["--gpu-scale-probe"]:
        GpuScaleProbe.Run();
        return;
    case ["--codec-benchmark"]:
        try { CodecVerification.Compare1080P(); }
        catch (Exception e) { Console.Error.WriteLine(e.Message); Environment.ExitCode = 1; }
        return;
    case ["--static-blur-contracts", "software" or "hardware"]:
        try { await VideoHostSession.CheckStaticBlur(args[1] == "hardware"); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); Environment.ExitCode = 1; }
        return;
    case ["--codec-blur-contracts", "software" or "hardware"]:
        try { PeriodicBlurProbe.Run(args[1] == "hardware"); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); Environment.ExitCode = 1; }
        return;
    case ["--codec-runtime-bitrate", "software" or "hardware"]:
        try { CodecVerification.MeasureRuntimeBitrate(args[1] == "hardware"); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); Environment.ExitCode = 1; }
        return;
    case ["--codec-paced-1080p" or "--codec-paced-1440p", "software" or "hardware"]:
    {
        bool fullHd = args[0] == "--codec-paced-1080p";
        try { CodecVerification.MeasurePaced(args[1] == "hardware", fullHd ? 1920 : 2560, fullHd ? 1080 : 1440); }
        catch (Exception e) { Console.Error.WriteLine(e.Message); Environment.ExitCode = 1; }
        return;
    }
    case ["--codec-test", "hevc"]:
        try { CodecVerification.Run(hardware: true, hevc: true); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); Environment.ExitCode = 1; }
        return;
    case ["--codec-test", var mode]:
        try { if (mode is not ("hardware" or "software")) throw new ArgumentException("Use hardware or software"); CodecVerification.Run(mode == "hardware"); }
        catch (Exception e) { Console.Error.WriteLine(e.Message); Environment.ExitCode = 1; }
        return;
    case ["--codec-lifetime", "create" or "submit", "same-thread-keep-runtime"]:
        await CodecVerification.MeasureEncoderLifetimeWithRuntime(args[1] == "submit");
        return;
    case ["--codec-lifetime", "create" or "submit"] or ["--codec-lifetime", "create" or "submit", "same-thread"]:
        await CodecVerification.MeasureEncoderLifetime(submitFrames: args[1] == "submit", sameThread: args.Length == 3);
        return;
    case ["--capture-test"]:
        try
        {
            using var desktop = new Desktop(); var times = new List<double>(); long bytes = 0;
            for (int i = 0; i < 30; i++) { var timer = Stopwatch.StartNew(); var pixels = desktop.Capture(); times.Add(timer.Elapsed.TotalMilliseconds); using var buffer = new MemoryStream(); using (var zip = new DeflateStream(buffer, CompressionLevel.Fastest, true)) zip.Write(pixels); bytes += buffer.Length; }
            times.Sort(); Console.WriteLine($"capture_samples=30 resolution={desktop.Width}x{desktop.Height} capture_p50_ms={times[14]:F2} capture_p95_ms={times[28]:F2} mean_compressed_bytes={bytes / 30} OS={Environment.OSVersion}"); return;
        }
        catch (IOException e) { Console.Error.WriteLine($"Capture test failed: {e.Message}"); Environment.ExitCode = 1; return; }
}

if (args.Length is < 2 or > 3 || !HostListenAddress.TryParseSelection(args[0], out var address, out bool automatic) || !int.TryParse(args[1], out int port) || port is < 1 or > 65535)
{ Console.WriteLine("Usage: RelaxDesk.Host [--listen] [--file-root <local directory>] [--display <device name|all>] <auto|local IP|0.0.0.0|::> <port> [backend]"); return; }
string backend = args.Length == 3 ? args[2] : "auto";
if (backend is not ("auto" or "dxgi" or "gdi" or "test-software" or "test-software-pressure" or "test-software-resolution-pressure" or "test-hardware" or "test-deflate" or "test-oversized-udp" or "test-udp-unavailable" or "test-resolution" or "test-idle" or "test-producer-failure" or "test-runtime-fallback" or "test-pending-encoder-fallback" or "test-h264-444-runtime-fallback" or "test-h264-444-backpressure" or "test-capture-recovery" or "test-capture-exhausted" or "test-clipboard" or "test-clipboard-failure" or "test-clipboard-rich" or "test-clipboard-rich-failure" or "test-clipboard-files" or "test-displays" or "test-topology" or "test-topology-init-race" or "test-session-unavailable" or "test-session-locked" or "test-session-switched" or "test-session-desktop" or "test-desktop-pause" or "test-desktop-pause-expiry" or "test-admin-lifecycle" or "test-admin-worker-loss" or "test-full-control" or "test-audio" or "test-audio-failure" or "test-microphone" or "test-video-settings-static" or "test-video-policy" or "test-window-resolution" or "test-video-codec-policy" or "test-quality-budget" or "test-pointer-sync")) throw new ArgumentException("Unknown capture backend");
bool syntheticBackend = backend.StartsWith("test-", StringComparison.Ordinal);
switch (syntheticBackend)
{
    case true when !IPAddress.IsLoopback(address):
        throw new ArgumentException("Synthetic test is loopback-only");
    case false:
        try { WindowsInputPrivilege.EnsureOrdinaryProcess(); }
        catch (IOException error)
        {
            if (shellMode) ShellBridge.Emit("desktop-unavailable", desktopReason: "host-input-token-denied");
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 2;
            return;
        }

        break;
}

PasswordVerifier? verifier = syntheticBackend ? null : PasswordLoginSettings.Read();
switch (syntheticBackend)
{
    case true when shellMode && Environment.GetEnvironmentVariable("RELAXDESK_TEST_PASSWORD_VERIFIER") is { } fixture:
        Environment.SetEnvironmentVariable("RELAXDESK_TEST_PASSWORD_VERIFIER", null);
        verifier = System.Text.Json.JsonSerializer.Deserialize<PasswordVerifier>(fixture) is { IsValid: true } candidate
            ? candidate : throw new InvalidDataException("Invalid password login test fixture");
        break;
    case false when verifier is null:
        Console.Error.WriteLine("Set a Host user name and password in the Host window before starting sharing.");
        Environment.ExitCode = 2;
        return;
    case false when !shellMode:
        Console.Error.WriteLine("Start password sharing from the Host window so the first device can be approved.");
        Environment.ExitCode = 2;
        return;
}

// Keep the platform initialized between sessions while native codecs still own their per-thread scopes.
using var mediaRuntime = MediaFoundationLifetime.TryStart();
using var mediaIdentity = new HostMediaIdentity(persistent: !syntheticBackend,
    mediaPorts: HostMediaPorts.Parse(Environment.GetEnvironmentVariable(HostMediaPorts.Variable)),
    mediaDscp: HostMediaPorts.ParseDscp(Environment.GetEnvironmentVariable(HostMediaPorts.DscpVariable)));
var cert = mediaIdentity.Certificate;
bool persistent = shellMode || listenMode || interactiveLaunch;
using var listener = syntheticBackend ? HostListenAddress.CreateListener(address, port) : null;
using var stop = new CancellationTokenSource();
using var shell = shellMode ? new ShellBridge(stop) : null;
await using var diagnosticLifetime=HostSessionLog.Lifetime;
await using var fileResumes=selectedFileRoot is null?null:new FileTransferResumeStore(selectedFileRoot,diagnostic:HostSessionLog.Write,browseScope:browseScope);
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    HostSessionLog.Write("host_cancel source=console_cancel");
    stop.Cancel();
    listener?.Stop();
};
try
{
    if (!syntheticBackend)
    {
        var limits = HostSessionLimitsStore.CurrentUser().Load();
        var maximumSessionDuration = HostSessionDuration.Resolve(HostSessionDuration.Variable, limits.MaximumMinutes);
        var idleSessionDuration = HostSessionDuration.Resolve(HostSessionDuration.IdleVariable, limits.IdleMinutes);
        using var admissionStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        await new HostAdmission(mediaIdentity, shell!, verifier!, backend, selectedFileRoot,
            fileResumes, selectedDisplay, admissionStop.Token, maximumSessionDuration: maximumSessionDuration,
            idleSessionDuration: idleSessionDuration, expectedDisplayIdentity: displayIdentity)
            .Run(address, port, automatic, admissionStop);
        return;
    }
    do
    {
        string token = syntheticBackend ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) : "";
        if (syntheticBackend && !shellMode) Console.WriteLine($"SHA256 fingerprint: {cert.GetCertHashString(HashAlgorithmName.SHA256)}\nOne-session pairing token: {token}\nConnection code: {new ConnectionInvitation(address.ToString(), port, cert.GetCertHashString(HashAlgorithmName.SHA256), token).Encode()}");
        listener!.Start(1);
        if (shellMode) ShellBridge.Emit("listening", address.ToString(), port,
            serverFingerprint: verifier is null ? null : cert.GetCertHashString(HashAlgorithmName.SHA256));
        try
        {
            using var client = await listener.AcceptTcpClientAsync(stop.Token); client.NoDelay = true;
            using var diagnosticScope=DiagnosticCorrelation.Begin();
            using var scope = shell?.Begin();
            try { await HostConnection.Run(listener, client, mediaIdentity, token, backend, selectedFileRoot, scope, scope?.Token ?? stop.Token,fileResumes,selectedDisplay,verifier); }
            finally { if (shellMode) ShellBridge.Emit("session-ended", sessionId: scope!.Id); }
        }
        catch (Exception e) when (e is IOException or AuthenticationException or OperationCanceledException or SocketException or InvalidDataException or System.Runtime.InteropServices.ExternalException or System.Threading.Channels.ChannelClosedException)
        { if(shellMode&&e is WindowsSessionUnavailableException desktop)ShellBridge.Emit("desktop-unavailable", desktopReason: desktop.Reason); Console.WriteLine($"Session ended: {e.Message}"); }
        finally { listener.Stop(); }
        // Do not spin on repeated failed handshakes; STOP remains immediately cancellable.
        if (persistent && !stop.IsCancellationRequested) await Task.Delay(250, stop.Token);
    } while (persistent && !stop.IsCancellationRequested);
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
catch (SocketException) when (stop.IsCancellationRequested) { }
finally
{
    listener?.Stop();
    if (shellMode) ShellBridge.Emit("ended");
}
