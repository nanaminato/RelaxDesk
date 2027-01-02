using RelaxDesk.Windows.Clipboard;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Session.Deployment;
using RelaxDesk.Smoke.Connection;
using RelaxDesk.Smoke.Display;
using RelaxDesk.Smoke.Media;
using RelaxDesk.Smoke.Network;
using RelaxDesk.Smoke.Packaging;
using RelaxDesk.Smoke.Session;
using RelaxDesk.Smoke.Support;
using RelaxDesk.Smoke.Transfers;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Verification;

switch (args)
{
    case ["--host-resolution-contracts"]:
        await HostResolutionSmoke.Contracts(); return;
    case ["--host-resolution-tls", var resolutionHost]:
        await DisplaySwitchSmoke.Run(resolutionHost, resolution: true); return;
    case ["--host-resolution-probe"] or ["--host-resolution-probe", "--apply-and-restore"]:
        HostResolutionSmoke.Probe(args.Length == 2); return;
    case ["--file-window-benchmark", var delayMs]:
        await FileWindowBenchmark.Run(int.Parse(delayMs, System.Globalization.CultureInfo.InvariantCulture)); return;
    case ["--totp-policy-store"]:
        TotpPolicyStoreSmoke.Run(); return;
    case ["--totp-policy-store-peer", var fixtureId, var policyRevision]:
        Environment.ExitCode = TotpPolicyStoreSmoke.ConsumeFromPeer(fixtureId, policyRevision); return;
    case ["--service-package-contract", var servicePackageRoot]:
        try { Console.WriteLine(MachineServiceSetup.ValidatePackage(servicePackageRoot)); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        return;
    case ["--collector-contracts",var collectorFixtures]:
        try{await PackageCollector.Contracts(collectorFixtures);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case ["--collector-output-fixture",var collectorLength]:
    {
        int length=int.Parse(collectorLength);if(length is <0 or >2*1024*1024)throw new ArgumentOutOfRangeException(nameof(args));Console.Write(new string('x',length));return;
    }
    case ["--office-suite-source", _, _] or ["--office-suite-source", _, _, "--core-dotnet", _]:
        try { Environment.ExitCode = await PackageCollector.SourceOffice(args[1], args[2], args.Length == 5 ? args[4] : null); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        return;
    case ["--diagnostic-log-contracts",var diagnosticFixtures]:
        try{await DiagnosticLogContracts.Run(diagnosticFixtures);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case [var networkHost,"--network-impairment",var networkMode]:
        try{await NetworkImpairmentSmoke.Run(networkHost,networkMode);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case ["--media-buffer-contracts"]:
        MediaBufferChecks.Run(); return;
    case ["--capture-refresh-contracts"]:
        try{CaptureRefreshContracts.Run();}catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}return;
    case [var videoHost,"--video-settings",var videoMode]:
        try{if(videoMode is not ("h264" or "deflate" or "static" or "initial-policy"))throw new ArgumentException("Video test codec");await VideoSettingsSmoke.Run(videoHost,videoMode=="deflate",videoMode=="static",videoMode=="initial-policy");}catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}return;
    case ["--history-store-contracts",var historyFixtures]:
        try{await ConnectionHistoryContracts.Run(historyFixtures);}catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}return;
    case ["--audio-device-contracts"]:
        try{await AudioDeviceContracts.Run().WaitAsync(TimeSpan.FromSeconds(15));}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case [var streamAudioHost, "--quic-stream-audio-recovery-smoke"]:
        await AudioRecoverySmoke.Run(streamAudioHost, opus: true, quicStream: true); return;
    case [var noUdpAudioHost, "--udp-unavailable-audio-smoke"]:
        await AudioRecoverySmoke.Run(noUdpAudioHost, opus: true, udpUnavailable: true); return;
    case [var audioOnRecoveredHost, "--audio-on-recovered-quic-smoke"]:
        await AudioRecoverySmoke.Run(audioOnRecoveredHost, opus: true, recoverVideoCarrier: true); return;
    case [var audioUpgradeHost, "--datagram-audio-upgrade-smoke"]:
        await AudioRecoverySmoke.Run(audioUpgradeHost, opus: true, datagrams: true, verifyUpgrade: true); return;
    case [var audioDropHost, "--datagram-audio-host-drop-smoke"]:
        await AudioRecoverySmoke.Run(audioDropHost, opus: true, datagrams: true, verifyUpgrade: true, hostDrop: true); return;
    case [var udpAudioHost, "--datagram-audio-recovery-smoke"]:
        await AudioRecoverySmoke.Run(udpAudioHost, opus: true, datagrams: true); return;
    case [var opusRecoveryHost, "--opus-audio-recovery-smoke"]:
        await AudioRecoverySmoke.Run(opusRecoveryHost, opus: true); return;
    case ["--system-audio-codec-benchmark"]:
        await SystemAudioCodecBenchmark.Run(); return;
    case [var audioRecoveryHost, "--audio-recovery-smoke"]:
        await AudioRecoverySmoke.Run(audioRecoveryHost); return;
    case [var reconnectHost, "--direct-quic-reconnect", "upgrade" or "legacy" or "tcp" or "cancel" or "probe-failure" or "rebind" or "rgb-udp" or "444-udp" or "rgb-fallback" or "444-fallback"]:
        await DirectQuicReconnectSmoke.Run(reconnectHost, args[2]);
        return;
    case ["--audio-stream-contracts"]:
        try{await AudioStreamContracts.Run();}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case ["--audio-signal-contracts"]:
        try{await AudioSignalContracts.Run().WaitAsync(TimeSpan.FromSeconds(15));}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case [var serviceSetupApplication,"--service-setup-contracts",var serviceSetupOutput]:
        try{await ServiceSetupSmoke.Run(serviceSetupApplication,serviceSetupOutput);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case [var brokerApplication,"--broker-contracts"]:
        try{await SessionBrokerSmoke.Run(brokerApplication);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case ["--signin-relay", var relayUrl, var relayServer, var relayCert] when new Uri(relayUrl).IsLoopback:
        await SignInContracts.Run(new(new Uri(relayUrl), Guid.Parse(relayServer), relayCert) { UseSystemProxy = false });
        return;
    case ["--signin-contracts"]:
        try { await SignInContracts.Run(); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        return;
    case ["--session-contracts"]:
        await WindowsSessionContracts.Run();return;
    case [var pausedHost,"--desktop-pause"]:
        await DesktopPauseSmoke.Run(pausedHost);return;
    case [var sessionHost,"--session-unavailable"]:
        await SessionUnavailableSmoke.Run(sessionHost);return;
    case [var lockHost,"--physical-lock-contract"]:
        await SessionUnavailableSmoke.VerifyPhysicalLock(lockHost);return;
    case [var physicalDeadlineHost, "--physical-session-limit", "idle" or "maximum"]:
        try { await PhysicalSessionLimitSmoke.Run(physicalDeadlineHost, args[2] == "maximum"); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        return;
    case [var topologyHost,"--topology-session",var topologyFixtures]:
        try{await TopologySmoke.Run(topologyHost,topologyFixtures);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case ["--viewport-contracts"]:
        try{ViewportContracts.Run();}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case [var switchHost,"--display-switch"]:
        try{await DisplaySwitchSmoke.Run(switchHost);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case ["--independent-display-tls"]:
        await IndependentDisplaySmoke.Run(); return;
    case ["--independent-display-quality-budget"]:
        IndependentDisplaySmoke.RunQualityBudget(); return;
    case ["--independent-display-capture"]:
        IndependentDisplaySmoke.RunPhysical(); return;
    case ["--independent-display-capture-scaled"]:
        IndependentDisplaySmoke.RunPhysical(softwareScaled: true); return;
    case ["--independent-display-capture-hardware-fallback"]:
        IndependentDisplaySmoke.RunPhysical(failHardware: true); return;
    case ["--independent-display-capture-runtime-fallback"]:
        IndependentDisplaySmoke.RunPhysical(failDuringEncode: true); return;
    case ["--independent-display-capture-scaled-runtime-fallback"]:
        IndependentDisplaySmoke.RunPhysical(softwareScaled: true, failDuringEncode: true); return;
    case ["--software-h264-encode-probe", var nativeCodec, "pixels" or "timing"]:
        SoftwareH264EncodeProbe.Run(nativeCodec, measureTiming: args[2] == "timing");
        return;
    case ["--physical-h264-444"]:
        PhysicalH264444Probe.Run(); return;
    case ["--physical-h264-444-tls"]:
        await PhysicalH264444Probe.RunTls(); return;
    case ["--physical-h264-444-tls-dxgi"]:
        await PhysicalH264444Probe.RunTls(dxgi: true); return;
    case ["--physical-retained-readback"]:
        PhysicalH264444Probe.MeasureRetainedReadback(); return;
    case ["--physical-retained-refresh"]:
        PhysicalH264444Probe.MeasureRetainedRefresh(); return;
    case ["--desktop-capture-cadence"]:
        DesktopCaptureCadenceProbe.Run(); return;
    case ["--desktop-capture-cadence", "--fps", "30" or "60"]:
        DesktopCaptureCadenceProbe.Run(args[2] == "60" ? 60 : 30); return;
    case ["--h264-444-compat"]:
        H264444FilterProbe.VerifyCompatibility(); return;
    case ["--h264-444-filter-threads"]:
        H264444FilterProbe.Run(); return;
    case ["--h264-444-encode-workload"]:
        H264444EncodeProbe.Run(); return;
    case ["--h264-444-output-format"]:
        H264444FilterProbe.Run(H264444FilterProbe.Comparison.OutputFormat); return;
    case ["--h264-444-output-pipe"]:
        H264444FilterProbe.Run(H264444FilterProbe.Comparison.OutputPipe); return;
    case ["--h264-444-resize"]:
        H264444FilterProbe.VerifySizeChanges(); return;
    case ["--h264-444-short-gop"]:
        H264444FilterProbe.VerifyShortGop(); return;
    case [var deadlineHost, var deadlineOption] when deadlineOption is "--session-idle" or "--session-maximum":
        try { await DisplaySwitchSmoke.Run(deadlineHost, deadlineOption == "--session-idle" ? "idle" : "maximum"); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        return;
    case [var displayHost,"--display-denied"]:
        try{await DisplaySmoke.Run(displayHost);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case ["--display-contracts"]:
        try{DisplayContracts.Run();}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case ["--windows-file-clipboard"] or ["--windows-file-clipboard", "--replace-current-clipboard"]:
        try { WindowsFileClipboardVerification.Run(args.Length == 2); }
        catch(Exception error) { Console.Error.WriteLine(error); Environment.ExitCode=1; }
        return;
    case ["--clipboard-pull", var pullFixtures]:
        try { await ClipboardPullVerification.Run(pullFixtures); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        return;
    case ["--file-clipboard-contracts",var fileClipboardFixtures]:
        try{await FileClipboardContracts.Run(fileClipboardFixtures);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case ["--virtual-microphone-producer"]:
        VirtualMicrophoneProducerChecks.Run(); return;
    case ["--virtual-microphone-authorization"]:
        await VirtualMicrophoneProducerChecks.VerifyBrokerDeviceProof(); return;
    case ["--virtual-microphone-lab-preflight"]:
        Environment.ExitCode = VirtualMicrophoneLabPolicy.Check(installing: false) ? 0 : 1;
        return;
    case ["--virtual-microphone-lab-install", var labInf]:
    {
        if (!VirtualMicrophoneLabPolicy.Check(installing: true)) { Environment.ExitCode = 1; return; }
        string verified = MicrophoneDriverPayload.VerifyInf(labInf, allowLabPublisher: true);
        Environment.ExitCode = VirtualMicrophoneInstall.Apply(verified) ? 3010 : 0;
        return;
    }
    case ["--virtual-microphone-lab-upgrade", var upgradeInf, var upgradeVersion]:
    {
        if (!VirtualMicrophoneLabPolicy.Check(installing: true)) { Environment.ExitCode = 1; return; }
        if (!Version.TryParse(upgradeVersion, out var version) || version.Revision < 0)
            throw new ArgumentException("Expected a four-part driver package version");
        string verified = MicrophoneDriverPayload.VerifyInf(upgradeInf, allowLabPublisher: true);
        if (MicrophoneDriverPayload.ReadInfVersion(verified) != version)
            throw new InvalidDataException("Virtual microphone upgrade version differs from the INF");
        Environment.ExitCode = VirtualMicrophoneInstall.Apply(verified, version) ? 3010 : 0;
        return;
    }
    case ["--virtual-microphone-lab-verify-inf", var checkInf]:
        try
        {
            MicrophoneDriverPayload.VerifyInf(checkInf, allowLabPublisher: true);
            Console.WriteLine("Virtual microphone INF trust verified");
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            Console.Error.WriteLine($"{error.Message} (0x{error.NativeErrorCode:X8})");
            Environment.ExitCode = 1;
        }
        return;
    case ["--microphone-opus", var microphoneFixture]:
        await MicrophoneSmoke.Run(microphoneFixture); return;
    case ["--microphone-opus"]:
        await MicrophoneSmoke.Run(); return;
    case ["--microphone-codec"]:
        await MicrophoneSmoke.Run(codecOnly: true); return;
    case ["--microphone-desktop-cost"]:
        MicrophoneSmoke.MeasureDesktopCheck(); return;
    case ["--microphone-codec", var codecFixture]:
        await MicrophoneSmoke.Run(codecFixture, codecOnly: true); return;
    case ["--microphone-devices"]:
        MicrophoneSmoke.ListDevices(); return;
    case ["--microphone-default-devices"]:
        MicrophoneSmoke.ListDevices(defaults: true); return;
    case ["--microphone-missing-device"]:
        await MicrophoneSmoke.CheckMissingDevice(); return;
    case ["--microphone-capture"] or ["--microphone-capture", _]:
        Environment.ExitCode = MicrophoneSmoke.CheckLocalEndpoint(args.Length == 2 ? args[1] : null) ? 0 : 1;
        return;
    case ["--virtual-microphone-driver-status"]:
        var (state, problem, driverVersion, publishedInf, _) = VirtualMicrophoneDevice.ReadState();
        Console.WriteLine($"Virtual microphone PnP state={state} problem={problem} version={driverVersion?.ToString() ?? "unknown"} inf={publishedInf ?? "unknown"}");
        Environment.ExitCode = state == VirtualMicrophoneDeviceState.Started ? 0 : 1;
        return;
    case ["--virtual-microphone-driver-status-json"] or ["--virtual-microphone-driver-status-json", "--include-non-present"]:
    {
        var device = VirtualMicrophoneDevice.ReadState(includeNonPresent: args.Length == 2);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            State = device.State.ToString(), device.PublishedInf, device.InstanceId
        }));
        return;
    }
    case ["--virtual-microphone-driver-action", var packagedDriverVersion]:
    {
        if (!Version.TryParse(packagedDriverVersion, out var version) || version.Revision < 0)
            throw new ArgumentException("Expected a four-part driver package version");
        var device = VirtualMicrophoneDevice.ReadState();
        Console.WriteLine($"Virtual microphone action={VirtualMicrophoneDevice.SelectAction(version, device.State, device.DriverVersion)}");
        return;
    }
    case ["--virtual-microphone-wasapi", "silence" or "signal"]:
        Environment.ExitCode = MicrophoneSmoke.CheckVirtualEndpoint(expectSignal: args[1] == "signal") ? 0 : 1;
        return;
    case ["--virtual-microphone-wasapi", "format"]:
        Environment.ExitCode = MicrophoneSmoke.CheckVirtualEndpoint(expectSignal: false, formatOnly: true) ? 0 : 1;
        return;
    case ["--virtual-microphone-wasapi", "silence" or "raw-silence" or "exclusive-silence", var silenceSeconds]:
    {
        if (!int.TryParse(silenceSeconds, out int duration) || duration is < 3 or > 300)
            throw new ArgumentException("Silence check duration must be between 3 and 300 seconds");
        Environment.ExitCode = MicrophoneSmoke.CheckVirtualEndpoint(expectSignal: false, seconds: duration,
            raw: args[1] == "raw-silence", exclusive: args[1] == "exclusive-silence") ? 0 : 1;
        return;
    }
}

if (args.Length is 3 or 4 && args[0] == "--virtual-microphone-wasapi" &&
    args[1] is "tone" or "raw-tone" or "exclusive-tone")
{
    if (!int.TryParse(args[2], out int frequency) || frequency is < 300 or > 3000)
        throw new ArgumentException("Test tone frequency must be between 300 and 3000 Hz");
    int duration = 3;
    if (args.Length == 4 && (!int.TryParse(args[3], out duration) || duration is < 3 or > 300))
        throw new ArgumentException("Tone check duration must be between 3 and 300 seconds");
    Environment.ExitCode = MicrophoneSmoke.CheckVirtualEndpoint(expectSignal: true, frequency, seconds: duration,
        raw: args[1] == "raw-tone", exclusive: args[1] == "exclusive-tone") ? 0 : 1;
    return;
}
switch (args)
{
    case ["--delayed-image-clipboard"] or ["--delayed-image-clipboard-if-empty"]:
        try{WindowsTextClipboard.VerifyDelayedImageClipboard(args[0].EndsWith("-if-empty", StringComparison.Ordinal));}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case ["--clipboard-image-contracts"]:
        try{ClipboardImageContracts.Run();}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;
    case ["--hdr-local"]:
        try { HdrMain10Verification.RunLocal(); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        return;
    case ["--hdr-main10"] or ["--hdr-main10", _]:
        try { HdrMain10Verification.Run(args.Length == 2 ? args[1] : null); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        return;
    case ["--input-contracts"]:
        InputContracts.Run();return;
    case ["--durable-upload", var uploadDirectory, var mode] when mode is "small" or "large":
        await FileResumeContracts.Durable(uploadDirectory, mode == "large"); return;
    case ["--file-resume-contracts",var resumeFixtures]:
        await FileResumeContracts.Run(resumeFixtures);return;
    case [var largeResumeHost,"--file-resume-large",var largeResumeFixtures]:
        await LargeFileResumeSmoke.Run(largeResumeHost,largeResumeFixtures);return;
    case ["--file-root-contracts", var fileFixture]:
        await FileTransferContracts.Run(fileFixture); return;
    case ["--mobile-downloads"]:
        await MobileDownloadSmoke.Run(); return;
    case [var mobileHost, "--mobile-uploads", var mobileFixtures]:
        await FileTransferSmoke.Run(mobileHost, mobileFixtures, mobile: true); return;
    case [var fileHost, var fileMode, var fileOutput] when fileMode is "--file-transfer":
        await FileTransferSmoke.Run(fileHost, fileOutput); return;
    case [var udpFileHost, "--file-transfer-udp", var udpFileOutput]:
        await FileTransferSmoke.Run(udpFileHost, udpFileOutput, udp: true); return;
    case [var autoFileHost, "--file-transfer-auto", var autoFileOutput]:
        await FileTransferSmoke.Run(autoFileHost, autoFileOutput, autoRecovery: true); return;
    case [var soakFileHost, "--file-transfer-auto-soak", var soakFileOutput, var soakRounds]:
    {
        if (!int.TryParse(soakRounds, out int rounds) || rounds is < 2 or > 8)
            throw new ArgumentException("Choose 2–8 mixed-load download rounds");
        await FileTransferSmoke.Run(soakFileHost, soakFileOutput, autoRecovery: true, downloadRounds: rounds);
        return;
    }
    case [var dataHost,"--reject-data",var dataFixtures]:
    {
        string root=Path.Combine(Path.GetFullPath(dataFixtures),"rejected-data-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);await SecuritySmoke.Run(dataHost,"--reject-data",root);return;
    }
    case ["--media-link-contracts"]:
        await MediaLinkContracts.Run(); return;
    case [var quicHost, "--quic-production"]:
        await ProductionQuicSmoke.Run(quicHost); return;
    case [var pacingHost, "--quic-bitrate-pacing"]:
        await ProductionQuicSmoke.VerifyBitratePacing(pacingHost); return;
    case [var delayedPacingHost, "--quic-delayed-bitrate-pacing"]:
        await ProductionQuicSmoke.VerifyBitratePacing(delayedPacingHost, delayed: true); return;
    case [var weakNetworkHost, "--quic-adaptive-quality", var weakProfile, var qualityMode, .. var qualityOptions] when
        qualityOptions is [] or ["--host-rtt"] or ["--auto"] or ["--auto", "--host-rtt"] or ["--host-rtt", "--auto"]:
        await QuicAdaptiveQualitySmoke.Run(weakNetworkHost, weakProfile, qualityMode,
            qualityOptions.Contains("--host-rtt"), qualityOptions.Contains("--auto"));
        return;
    case [var retainedQuicHost, "--quic-retained-recovery"]:
        await ProductionQuicSmoke.VerifyRetainedQuicRecovery(retainedQuicHost); return;
    case [var hostWithoutUdp, "--quic-host-unavailable"]:
        await ProductionQuicSmoke.VerifyUnavailableHost(hostWithoutUdp); return;
    case ["--quic-relay-probe", var relayNative]:
        await QuicRelaySmoke.Run(relayNative); return;
    case ["--quic-datagram-probe", var quicNative]:
        await QuicDatagramSmoke.Run(quicNative); return;
    case ["--quic-large-frames", var largeFrameNative]:
        await QuicDatagramSmoke.Run(largeFrameNative, largeFrames: true);
        return;
    case ["--quic-datagram-impairment", var impairedQuicNative]:
        await QuicDatagramSmoke.Run(impairedQuicNative, impairment: true); return;
    case ["--quic-datagram-send-queue", var queueNative]:
        await QuicDatagramSmoke.Run(queueNative, queueComparison: true); return;
    case ["--quic-datagram-mixed-media", var mixedNative]:
        await QuicDatagramSmoke.Run(mixedNative, mixedMedia: true); return;
    case ["--quic-datagram-pkcs12-probe", var pkcs12QuicNative]:
        await QuicDatagramSmoke.Run(pkcs12QuicNative, pkcs12: true); return;
    case [var accessHost, "--session-access"]:
        await SessionAccessSmoke.Run(accessHost); return;
    case [var approvalHost, "--deny-approval"]:
        await ApprovalSmoke.Denied(approvalHost); return;
    case ["--collect-package", var packageRoot, .. var collectorArguments]:
        Environment.ExitCode = await PackageCollector.Run(packageRoot, collectorArguments); return;
    case ["--windows-contracts"]:
        WindowsContracts.Run(); return;
    case [var budgetHost, "--wpf-budget", var budgetViewer, var budgetMode, var budgetFrames]:
        await WpfSmoke.Run(budgetHost, budgetViewer, budgetMode, int.Parse(budgetFrames), true); return;
    case [var idleDesktopHost, "--video-desktop-idle"]:
        await VideoSmoke.Run(idleDesktopHost, "--video-desktop-idle"); return;
    case [var renderHost, "--wpf", var renderViewer, var mode]:
        await WpfSmoke.Run(renderHost, renderViewer, mode); return;
    case [var matrixHost, "--wpf", var matrixViewer, var matrixMode, var renderFrames]:
        await WpfSmoke.Run(matrixHost, matrixViewer, matrixMode, int.Parse(renderFrames)); return;
    case [var hostPath, "--wpf", var viewerPath]:
        await WpfSmoke.Run(hostPath, viewerPath); return;
    case [var perfHost, "--video-hardware", var frames]:
        await VideoSmoke.Run(perfHost, "--video-hardware", int.Parse(frames)); return;
}

switch (args.Length)
{
    case 2 when args[1].StartsWith("--video-", StringComparison.Ordinal):
        await VideoSmoke.Run(args[0], args[1]); return;
    case 2 when args[1] is "--reject-pin" or "--deny-v2" or "--reject-media" or "--reject-video-version":
        await SecuritySmoke.Run(args[0], args[1]); return;
}

if (args is not [_, "--reject-token"]) throw new ArgumentException("Pass a Host path and a smoke test option");
var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
var start = ChildProcess.Create(args[0], "127.0.0.1", port.ToString(), "test-hardware");
using var host = Process.Start(start) ?? throw new Exception("Could not start host");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
try
{
    string fingerprint = (await host.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new Exception("No fingerprint")).Split(": ")[1];
    _ = await host.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new Exception("No token");
    await host.StandardOutput.ReadLineAsync(timeout.Token);
    using var client = new TcpClient { NoDelay = true };
    // Output can precede listener startup by a few milliseconds.
    for (int attempt = 0; ; attempt++) { try { await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token); break; } catch (SocketException) when (attempt < 20) { await Task.Delay(50, timeout.Token); } }
    using var tls = new SslStream(client.GetStream(), false, (_, cert, _, _) => cert?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, timeout.Token);
    await Wire.Write(tls, new Packet(FullControlProtocol.PinnedRequest, AddressFamilyPreference: "preferIPv6", Text: "wrong-token", Capabilities: ["deflate"],
        Features: SessionCapabilities.All, InputVersion: InputProtocol.Version, DisplayVersion: DisplayProtocol.TopologyVersion,
        VideoVersion: VideoSettingsProtocol.Version), timeout.Token);
    try { await Wire.Read(tls, timeout.Token); throw new IOException("Wrong token accepted"); }
    catch (EndOfStreamException) { }
    await host.WaitForExitAsync(timeout.Token);
    if (host.ExitCode != 0) throw new IOException("Host crashed");
    Console.WriteLine("PASS loopback test Host rejects wrong token on an otherwise current profile before approval/capture");
}
catch { await host.WaitForExitAsync(timeout.Token); if (host.HasExited) { Console.Error.WriteLine(await host.StandardOutput.ReadToEndAsync()); Console.Error.WriteLine(await host.StandardError.ReadToEndAsync()); } throw; }
finally { if (!host.HasExited) host.Kill(true); }

