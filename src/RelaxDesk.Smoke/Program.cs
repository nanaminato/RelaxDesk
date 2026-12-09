using RelaxDesk.Windows.Clipboard;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core;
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
using RelaxDesk.Windows;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Verification;

if (args is ["--totp-policy-store"]) { TotpPolicyStoreSmoke.Run(); return; }
if (args is ["--totp-policy-store-peer", var fixtureId, var policyRevision])
{ Environment.ExitCode = TotpPolicyStoreSmoke.ConsumeFromPeer(fixtureId, policyRevision); return; }
if (args is ["--service-package-contract", var servicePackageRoot])
{
    try { Console.WriteLine(MachineServiceSetup.ValidatePackage(servicePackageRoot)); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if(args is ["--collector-contracts",var collectorFixtures]){try{await PackageCollector.Contracts(collectorFixtures);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if(args is ["--collector-output-fixture",var collectorLength]){int length=int.Parse(collectorLength);if(length is <0 or >2*1024*1024)throw new ArgumentOutOfRangeException(nameof(args));Console.Write(new string('x',length));return;}
if (args is ["--office-suite-source", _, _] or ["--office-suite-source", _, _, "--core-dotnet", _])
{
    try { Environment.ExitCode = await PackageCollector.SourceOffice(args[1], args[2], args.Length == 5 ? args[4] : null); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if(args is ["--diagnostic-log-contracts",var diagnosticFixtures]){try{await DiagnosticLogContracts.Run(diagnosticFixtures);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if(args is [var networkHost,"--network-impairment",var networkMode]){try{await NetworkImpairmentSmoke.Run(networkHost,networkMode);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if (args is ["--media-buffer-contracts"]) { MediaBufferChecks.Run(); return; }
if(args is ["--capture-refresh-contracts"]){try{CaptureRefreshContracts.Run();}catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}return;}
if(args is [var videoHost,"--video-settings",var videoMode]){try{if(videoMode is not ("h264" or "deflate" or "static" or "initial-policy"))throw new ArgumentException("Video test codec");await VideoSettingsSmoke.Run(videoHost,videoMode=="deflate",videoMode=="static",videoMode=="initial-policy");}catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}return;}
if(args is ["--history-store-contracts",var historyFixtures]){try{await ConnectionHistoryContracts.Run(historyFixtures);}catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}return;}
if(args is ["--audio-device-contracts"]){try{await AudioDeviceContracts.Run().WaitAsync(TimeSpan.FromSeconds(15));}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if (args is [var streamAudioHost, "--quic-stream-audio-recovery-smoke"]) { await AudioRecoverySmoke.Run(streamAudioHost, opus: true, quicStream: true); return; }
if (args is [var noUdpAudioHost, "--udp-unavailable-audio-smoke"]) { await AudioRecoverySmoke.Run(noUdpAudioHost, opus: true, udpUnavailable: true); return; }
if (args is [var audioOnRecoveredHost, "--audio-on-recovered-quic-smoke"]) { await AudioRecoverySmoke.Run(audioOnRecoveredHost, opus: true, recoverVideoCarrier: true); return; }
if (args is [var audioUpgradeHost, "--datagram-audio-upgrade-smoke"]) { await AudioRecoverySmoke.Run(audioUpgradeHost, opus: true, datagrams: true, verifyUpgrade: true); return; }
if (args is [var audioDropHost, "--datagram-audio-host-drop-smoke"]) { await AudioRecoverySmoke.Run(audioDropHost, opus: true, datagrams: true, verifyUpgrade: true, hostDrop: true); return; }
if (args is [var udpAudioHost, "--datagram-audio-recovery-smoke"]) { await AudioRecoverySmoke.Run(udpAudioHost, opus: true, datagrams: true); return; }
if (args is [var opusRecoveryHost, "--opus-audio-recovery-smoke"]) { await AudioRecoverySmoke.Run(opusRecoveryHost, opus: true); return; }
if (args is ["--system-audio-codec-benchmark"]) { await SystemAudioCodecBenchmark.Run(); return; }
if (args is [var audioRecoveryHost, "--audio-recovery-smoke"]) { await AudioRecoverySmoke.Run(audioRecoveryHost); return; }
if (args is [var reconnectHost, "--direct-quic-reconnect", "upgrade" or "legacy" or "tcp" or "cancel" or "probe-failure"])
{
    await DirectQuicReconnectSmoke.Run(reconnectHost, args[2]);
    return;
}
if(args is ["--audio-stream-contracts"]){try{await AudioStreamContracts.Run();}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if(args is ["--audio-signal-contracts"]){try{await AudioSignalContracts.Run().WaitAsync(TimeSpan.FromSeconds(15));}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if(args is [var serviceSetupApplication,"--service-setup-contracts",var serviceSetupOutput]){try{await ServiceSetupSmoke.Run(serviceSetupApplication,serviceSetupOutput);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if(args is [var brokerApplication,"--broker-contracts"]){try{await SessionBrokerSmoke.Run(brokerApplication);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if(args is ["--session-contracts"]){await WindowsSessionContracts.Run();return;}
if(args is [var pausedHost,"--desktop-pause"]){await DesktopPauseSmoke.Run(pausedHost);return;}
if(args is [var sessionHost,"--session-unavailable"]){await SessionUnavailableSmoke.Run(sessionHost);return;}
if(args is [var lockHost,"--physical-lock-contract"]){await SessionUnavailableSmoke.VerifyPhysicalLock(lockHost);return;}
if (args is [var physicalDeadlineHost, "--physical-session-limit", "idle" or "maximum"])
{
    try { await PhysicalSessionLimitSmoke.Run(physicalDeadlineHost, args[2] == "maximum"); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if(args is [var topologyHost,"--topology-session",var topologyFixtures]){try{await TopologySmoke.Run(topologyHost,topologyFixtures);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if(args is ["--viewport-contracts"]){try{ViewportContracts.Run();}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if(args is [var switchHost,"--display-switch"]){try{await DisplaySwitchSmoke.Run(switchHost);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if (args is ["--independent-display-tls"]) { await IndependentDisplaySmoke.Run(); return; }
if (args is ["--independent-display-quality-budget"]) { IndependentDisplaySmoke.RunQualityBudget(); return; }
if (args is ["--independent-display-capture"]) { IndependentDisplaySmoke.RunPhysical(); return; }
if (args is ["--independent-display-capture-scaled"]) { IndependentDisplaySmoke.RunPhysical(softwareScaled: true); return; }
if (args is ["--independent-display-capture-hardware-fallback"]) { IndependentDisplaySmoke.RunPhysical(failHardware: true); return; }
if (args is ["--independent-display-capture-runtime-fallback"]) { IndependentDisplaySmoke.RunPhysical(failDuringEncode: true); return; }
if (args is ["--independent-display-capture-scaled-runtime-fallback"]) { IndependentDisplaySmoke.RunPhysical(softwareScaled: true, failDuringEncode: true); return; }
if (args is ["--software-h264-encode-probe", var nativeCodec, "pixels" or "timing"])
{
    SoftwareH264EncodeProbe.Run(nativeCodec, measureTiming: args[2] == "timing");
    return;
}
if (args is ["--physical-h264-444"]) { PhysicalH264444Probe.Run(); return; }
if (args is ["--physical-h264-444-tls"]) { await PhysicalH264444Probe.RunTls(); return; }
if (args is ["--physical-h264-444-tls-dxgi"]) { await PhysicalH264444Probe.RunTls(dxgi: true); return; }
if (args is ["--physical-retained-readback"]) { PhysicalH264444Probe.MeasureRetainedReadback(); return; }
if (args is ["--physical-retained-refresh"]) { PhysicalH264444Probe.MeasureRetainedRefresh(); return; }
if (args is ["--desktop-capture-cadence"]) { DesktopCaptureCadenceProbe.Run(); return; }
if (args is ["--desktop-capture-cadence", "--fps", "30" or "60"])
{ DesktopCaptureCadenceProbe.Run(args[2] == "60" ? 60 : 30); return; }
if (args is ["--h264-444-filter-threads"]) { H264444FilterProbe.Run(); return; }
if (args is ["--h264-444-encode-workload"]) { H264444EncodeProbe.Run(); return; }
if (args is ["--h264-444-output-format"]) { H264444FilterProbe.Run(H264444FilterProbe.Comparison.OutputFormat); return; }
if (args is ["--h264-444-output-pipe"]) { H264444FilterProbe.Run(H264444FilterProbe.Comparison.OutputPipe); return; }
if (args is ["--h264-444-resize"]) { H264444FilterProbe.VerifySizeChanges(); return; }
if (args is ["--h264-444-short-gop"]) { H264444FilterProbe.VerifyShortGop(); return; }
if (args is [var deadlineHost, var deadlineOption] && deadlineOption is "--session-idle" or "--session-maximum")
{
    try { await DisplaySwitchSmoke.Run(deadlineHost, deadlineOption == "--session-idle" ? "idle" : "maximum"); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if(args is [var displayHost,"--display-denied"]){try{await DisplaySmoke.Run(displayHost);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if(args is ["--display-contracts"]){try{DisplayContracts.Run();}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if(args is ["--windows-file-clipboard"] or ["--windows-file-clipboard", "--replace-current-clipboard"])
{
    try { WindowsFileClipboardVerification.Run(args.Length == 2); }
    catch(Exception error) { Console.Error.WriteLine(error); Environment.ExitCode=1; }
    return;
}
if (args is ["--clipboard-pull", var pullFixtures])
{
    try { await ClipboardPullVerification.Run(pullFixtures); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if(args is["--file-clipboard-contracts",var fileClipboardFixtures]){try{await FileClipboardContracts.Run(fileClipboardFixtures);}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if (args is ["--virtual-microphone-producer"]) { VirtualMicrophoneProducerChecks.Run(); return; }
if (args is ["--virtual-microphone-authorization"]) { await VirtualMicrophoneProducerChecks.VerifyBrokerDeviceProof(); return; }
if (args is ["--virtual-microphone-lab-preflight"])
{
    Environment.ExitCode = VirtualMicrophoneLabPolicy.Check(installing: false) ? 0 : 1;
    return;
}
if (args is ["--virtual-microphone-lab-install", var labInf])
{
    if (!VirtualMicrophoneLabPolicy.Check(installing: true)) { Environment.ExitCode = 1; return; }
    string verified = MicrophoneDriverPayload.VerifyInf(labInf, allowLabPublisher: true);
    Environment.ExitCode = VirtualMicrophoneInstall.Apply(verified) ? 3010 : 0;
    return;
}
if (args is ["--virtual-microphone-lab-upgrade", var upgradeInf, var upgradeVersion])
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
if (args is ["--virtual-microphone-lab-verify-inf", var checkInf])
{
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
}
if (args is ["--microphone-opus", var microphoneFixture]) { await MicrophoneSmoke.Run(microphoneFixture); return; }
if (args is ["--microphone-opus"]) { await MicrophoneSmoke.Run(); return; }
if (args is ["--microphone-codec"]) { await MicrophoneSmoke.Run(codecOnly: true); return; }
if (args is ["--microphone-desktop-cost"]) { MicrophoneSmoke.MeasureDesktopCheck(); return; }
if (args is ["--microphone-codec", var codecFixture]) { await MicrophoneSmoke.Run(codecFixture, codecOnly: true); return; }
if (args is ["--microphone-devices"]) { MicrophoneSmoke.ListDevices(); return; }
if (args is ["--microphone-default-devices"]) { MicrophoneSmoke.ListDevices(defaults: true); return; }
if (args is ["--microphone-missing-device"]) { await MicrophoneSmoke.CheckMissingDevice(); return; }
if (args is ["--microphone-capture"] or ["--microphone-capture", _])
{
    Environment.ExitCode = MicrophoneSmoke.CheckLocalEndpoint(args.Length == 2 ? args[1] : null) ? 0 : 1;
    return;
}
if (args is ["--virtual-microphone-driver-status"])
{
    var (state, problem, driverVersion, publishedInf, _) = VirtualMicrophoneDevice.ReadState();
    Console.WriteLine($"Virtual microphone PnP state={state} problem={problem} version={driverVersion?.ToString() ?? "unknown"} inf={publishedInf ?? "unknown"}");
    Environment.ExitCode = state == VirtualMicrophoneDeviceState.Started ? 0 : 1;
    return;
}
if (args is ["--virtual-microphone-driver-status-json"] or ["--virtual-microphone-driver-status-json", "--include-non-present"])
{
    var device = VirtualMicrophoneDevice.ReadState(includeNonPresent: args.Length == 2);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
    {
        State = device.State.ToString(), device.PublishedInf, device.InstanceId
    }));
    return;
}
if (args is ["--virtual-microphone-driver-action", var packagedDriverVersion])
{
    if (!Version.TryParse(packagedDriverVersion, out var version) || version.Revision < 0)
        throw new ArgumentException("Expected a four-part driver package version");
    var device = VirtualMicrophoneDevice.ReadState();
    Console.WriteLine($"Virtual microphone action={VirtualMicrophoneDevice.SelectAction(version, device.State, device.DriverVersion)}");
    return;
}
if (args is ["--virtual-microphone-wasapi", "silence" or "signal"])
{
    Environment.ExitCode = MicrophoneSmoke.CheckVirtualEndpoint(expectSignal: args[1] == "signal") ? 0 : 1;
    return;
}
if (args is ["--virtual-microphone-wasapi", "format"])
{
    Environment.ExitCode = MicrophoneSmoke.CheckVirtualEndpoint(expectSignal: false, formatOnly: true) ? 0 : 1;
    return;
}
if (args is ["--virtual-microphone-wasapi", "silence" or "raw-silence" or "exclusive-silence", var silenceSeconds])
{
    if (!int.TryParse(silenceSeconds, out int duration) || duration is < 3 or > 300)
        throw new ArgumentException("Silence check duration must be between 3 and 300 seconds");
    Environment.ExitCode = MicrophoneSmoke.CheckVirtualEndpoint(expectSignal: false, seconds: duration,
        raw: args[1] == "raw-silence", exclusive: args[1] == "exclusive-silence") ? 0 : 1;
    return;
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
if(args is ["--delayed-image-clipboard"] or ["--delayed-image-clipboard-if-empty"]){try{WindowsTextClipboard.VerifyDelayedImageClipboard(args[0].EndsWith("-if-empty", StringComparison.Ordinal));}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if(args is ["--clipboard-image-contracts"]){try{ClipboardImageContracts.Run();}catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}return;}
if(args is ["--input-contracts"]){InputContracts.Run();return;}
if(args is ["--file-resume-contracts",var resumeFixtures]){await FileResumeContracts.Run(resumeFixtures);return;}
if(args is [var largeResumeHost,"--file-resume-large",var largeResumeFixtures]){await LargeFileResumeSmoke.Run(largeResumeHost,largeResumeFixtures);return;}
if (args is ["--file-root-contracts", var fileFixture]) { await FileTransferContracts.Run(fileFixture); return; }
if (args is [var fileHost, var fileMode, var fileOutput] && fileMode is "--file-transfer") { await FileTransferSmoke.Run(fileHost, fileOutput); return; }
if (args is [var udpFileHost, "--file-transfer-udp", var udpFileOutput]) { await FileTransferSmoke.Run(udpFileHost, udpFileOutput, udp: true); return; }
if (args is [var autoFileHost, "--file-transfer-auto", var autoFileOutput]) { await FileTransferSmoke.Run(autoFileHost, autoFileOutput, autoRecovery: true); return; }
if (args is [var soakFileHost, "--file-transfer-auto-soak", var soakFileOutput, var soakRounds])
{
    if (!int.TryParse(soakRounds, out int rounds) || rounds is < 2 or > 8)
        throw new ArgumentException("Choose 2–8 mixed-load download rounds");
    await FileTransferSmoke.Run(soakFileHost, soakFileOutput, autoRecovery: true, downloadRounds: rounds);
    return;
}
if(args is [var dataHost,"--reject-data",var dataFixtures]){string root=Path.Combine(Path.GetFullPath(dataFixtures),"rejected-data-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);await SecuritySmoke.Run(dataHost,"--reject-data",root);return;}
if (args is [var quicHost, "--quic-production"]) { await ProductionQuicSmoke.Run(quicHost); return; }
if (args is [var pacingHost, "--quic-bitrate-pacing"]) { await ProductionQuicSmoke.VerifyBitratePacing(pacingHost); return; }
if (args is [var delayedPacingHost, "--quic-delayed-bitrate-pacing"]) { await ProductionQuicSmoke.VerifyBitratePacing(delayedPacingHost, delayed: true); return; }
if (args is [var weakNetworkHost, "--quic-adaptive-quality", var weakProfile, var qualityMode, .. var qualityOptions] &&
    qualityOptions is [] or ["--host-rtt"] or ["--auto"] or ["--auto", "--host-rtt"] or ["--host-rtt", "--auto"])
{
    await QuicAdaptiveQualitySmoke.Run(weakNetworkHost, weakProfile, qualityMode,
        qualityOptions.Contains("--host-rtt"), qualityOptions.Contains("--auto"));
    return;
}
if (args is [var retainedQuicHost, "--quic-retained-recovery"]) { await ProductionQuicSmoke.VerifyRetainedQuicRecovery(retainedQuicHost); return; }
if (args is [var hostWithoutUdp, "--quic-host-unavailable"]) { await ProductionQuicSmoke.VerifyUnavailableHost(hostWithoutUdp); return; }
if (args is ["--quic-datagram-probe", var quicNative]) { await QuicDatagramSmoke.Run(quicNative); return; }
if (args is ["--quic-datagram-impairment", var impairedQuicNative]) { await QuicDatagramSmoke.Run(impairedQuicNative, impairment: true); return; }
if (args is ["--quic-datagram-send-queue", var queueNative]) { await QuicDatagramSmoke.Run(queueNative, queueComparison: true); return; }
if (args is ["--quic-datagram-mixed-media", var mixedNative]) { await QuicDatagramSmoke.Run(mixedNative, mixedMedia: true); return; }
if (args is ["--quic-datagram-pkcs12-probe", var pkcs12QuicNative]) { await QuicDatagramSmoke.Run(pkcs12QuicNative, pkcs12: true); return; }
if (args is [var accessHost, "--session-access"]) { await SessionAccessSmoke.Run(accessHost); return; }
if (args is [var approvalHost, "--deny-approval"]) { await ApprovalSmoke.Denied(approvalHost); return; }
if (args is ["--collect-package", var packageRoot, .. var collectorArguments]) { Environment.ExitCode = await PackageCollector.Run(packageRoot, collectorArguments); return; }
if (args is ["--windows-contracts"]) { WindowsContracts.Run(); return; }
if (args is [var budgetHost, "--wpf-budget", var budgetViewer, var budgetMode, var budgetFrames]) { await WpfSmoke.Run(budgetHost, budgetViewer, budgetMode, int.Parse(budgetFrames), true); return; }
if (args is [var idleDesktopHost, "--video-desktop-idle"]) { await VideoSmoke.Run(idleDesktopHost, "--video-desktop-idle"); return; }
if (args is [var renderHost, "--wpf", var renderViewer, var mode]) { await WpfSmoke.Run(renderHost, renderViewer, mode); return; }
if (args is [var matrixHost, "--wpf", var matrixViewer, var matrixMode, var renderFrames]) { await WpfSmoke.Run(matrixHost, matrixViewer, matrixMode, int.Parse(renderFrames)); return; }
if (args is [var hostPath, "--wpf", var viewerPath]) { await WpfSmoke.Run(hostPath, viewerPath); return; }
if (args is [var perfHost, "--video-hardware", var frames]) { await VideoSmoke.Run(perfHost, "--video-hardware", int.Parse(frames)); return; }
if (args.Length == 2 && args[1].StartsWith("--video-", StringComparison.Ordinal)) { await VideoSmoke.Run(args[0], args[1]); return; }
if (args.Length == 2 && args[1] is "--reject-pin" or "--deny-v2" or "--reject-media" or "--reject-video-version") { await SecuritySmoke.Run(args[0], args[1]); return; }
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
    await Wire.Write(tls, new Packet(FullControlProtocol.PinnedRequest, Text: "wrong-token", Capabilities: ["deflate"],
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

