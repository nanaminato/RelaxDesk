using RelaxDesk.Viewer.Devices;
using RelaxDesk.Viewer.Connection;
using RelaxDesk.SharedUI;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Threading.Channels;
using RelaxDesk.Core;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows;
using System.Diagnostics;
using System.Text.Json;
using System.Net;
using System.Net.NetworkInformation;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Viewer.Verification;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Session;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Viewer;

public sealed record ViewerSmokeSettings(string Host, int Port, string Fingerprint, string Token, string Renderer = "cpu", bool HardwareDecode = true, int Frames = 60, bool ExerciseWindow = false, bool RequireGpu = false, bool CloseWhileStreaming = false, bool FixedMediaBudget = false, bool SimulateDeviceLoss = false, bool SimulateGap = false, bool IdleRepaintTest = false, bool IdleSessionTest = false, string? ConnectionCode = null, bool ReconnectTest = false, bool RequireUdp=false, bool DesktopSample=false, bool AutoRecoveryTest=false)
{
    [System.Text.Json.Serialization.JsonInclude]
    internal string? SavedUserName { get; init; }
    public long RequiredDisplayGeneration { get; init; }
    internal MediaCodec? BitmapProbeCodec { get; init; }
    internal VideoEncoderPreference? BitmapProbeEncoder { get; init; }
    internal int? BitmapProbeFrameRate { get; init; }
    internal bool BitmapProbeRgbFullFrames { get; init; }
    internal bool BitmapProbeRgbRefresh { get; init; }
    internal bool BitmapProbeChromaShortGop { get; init; }
    internal bool BitmapProbeChromaRecovery { get; init; }
    internal bool BitmapProbeRemoteMotion { get; init; }
    internal bool BitmapProbeSteadyState { get; init; }
    internal bool BitmapProbeStatistics { get; init; }
    internal ProductionMotionSource? BitmapProbeMotion { get; init; }
    internal ISessionTransport? BitmapProbeTransport { get; init; }
    public bool VideoSettingsTest { get; init; }
}
public sealed class App : Application
{
    internal static bool VerificationMode{get;private set;}
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);
    [STAThread]
    public static void Main(string[] args)
    {
        VerificationMode=args.Any(value=>value.StartsWith("--",StringComparison.Ordinal));
        if (args is ["--version"]) { Console.WriteLine(BuildIdentity.Version); return; }
        if (args is ["--ice-runtime-check"])
        {
            LibjuiceIceVideoPath.VerifyRuntime().GetAwaiter().GetResult();
            Console.WriteLine("PASS libjuice loopback gathering");
            return;
        }
        if (args is ["--h264-444-probe"])
        {
            Environment.ExitCode = H264444Codec.Probe(decode: true, CancellationToken.None) is null ? 1 : 0;
            return;
        }
        ViewerSmokeSettings? smoke = null;
        if (args is ["--render-smoke"])
        {
            smoke = JsonSerializer.Deserialize<ViewerSmokeSettings>(Console.ReadLine() ?? "") ?? throw new InvalidDataException("Smoke configuration missing");
            if (!IPAddress.TryParse(smoke.Host, out var address) || !IPAddress.IsLoopback(address)) throw new InvalidDataException("Render smoke is loopback-only");
        }
        bool bitmapStatistics = args.FirstOrDefault() == "--remote-bitmap-probe" && args[^1] == "--statistics-on";
        if (bitmapStatistics) args = args[..^1];
        int? motionFrameRate = null;
        if (args.FirstOrDefault() is ("--office-motion-target" or "--remote-bitmap-probe" or "--physical-host-bitmap-motion-tls") &&
            args.Length >= 3 && args[^2] == "--fps")
        {
            if (args[^1] is not ("30" or "60"))
            {
                Console.Error.WriteLine("The office motion frame rate must be 30 or 60 FPS.");
                Environment.ExitCode = 2;
                return;
            }
            motionFrameRate = args[^1] == "60" ? 60 : OfficeMotionClock.DefaultFrameRate;
            args = args[..^2];
        }
        bool steadyBitmap = args.FirstOrDefault() is ("--remote-bitmap-probe" or "--physical-host-bitmap-motion-tls" or "--bitmap-probe-contracts") &&
            args.Length >= 2 && args[^1] == "--steady-state";
        if (steadyBitmap) args = args[..^1];
        bool remoteGpu = args is ["--remote-gpu-probe", _, _, _, "tcp" or "udp" or "auto-recovery" or "tcp-settings"];
        bool markedMotion = args is ["--remote-bitmap-probe", _, _, _, _, "--office-motion"];
        bool remoteBitmap = (args.Length == 5 || markedMotion) && args[0] == "--remote-bitmap-probe" &&
            args[4] is "h264" or "h264-hardware" or "h264-software" or "h264-444" or "h264-444-gop" or
                "h264-444-recovery" or "h264-444-gop-recovery" or "rgb" or "rgb-full";
        if (args.FirstOrDefault() == "--remote-bitmap-probe" && !remoteBitmap)
        {
            Console.Error.WriteLine("Usage: --remote-bitmap-probe <IP> <port> <user> <h264|h264-hardware|h264-software|h264-444|h264-444-gop|h264-444-recovery|h264-444-gop-recovery|rgb|rgb-full> [--office-motion] [--steady-state] [--fps <30|60>] [--statistics-on]");
            Environment.ExitCode = 2;
            return;
        }
        if (remoteGpu || remoteBitmap)
        {
            if (!IPAddress.TryParse(args[1], out var address) || !int.TryParse(args[2], out int port) ||
                !ConnectionHistory.TryEndpoint(address.ToString(), port, out var endpoint))
            {
                Console.Error.WriteLine("A valid Host IP address and port are required.");
                Environment.ExitCode = 2;
                return;
            }
            var saved = new ViewerCredentialStore().Read(endpoint.ToString());
            var savedPin = PasswordLoginSettings.ReadServerPin(endpoint.ToString());
            if (saved is null || saved.UserName != args[3] || string.IsNullOrEmpty(savedPin))
            {
                Console.Error.WriteLine("Matching saved credentials and a verified Host fingerprint are required.");
                Environment.ExitCode = 2;
                return;
            }
            string mode = args[4];
            bool udp = mode == "udp";
            bool recovery = mode == "auto-recovery";
            smoke = remoteBitmap
                ? new(endpoint.Address, port, savedPin, saved.Password, Frames: BitmapSessionProbe.RequiredFrames)
                {
                    SavedUserName = saved.UserName,
                    BitmapProbeCodec = mode switch
                    {
                        "rgb" or "rgb-full" => MediaCodec.DeflateBgra,
                        "h264-444" or "h264-444-gop" or "h264-444-recovery" or "h264-444-gop-recovery" => MediaCodec.H264444,
                        _ => MediaCodec.H264
                    },
                    BitmapProbeEncoder = BitmapSessionProbe.EncoderPreference(mode),
                    BitmapProbeFrameRate = motionFrameRate,
                    BitmapProbeRgbFullFrames = mode == "rgb-full",
                    BitmapProbeChromaShortGop = mode is "h264-444-gop" or "h264-444-gop-recovery",
                    BitmapProbeChromaRecovery = mode is "h264-444-recovery" or "h264-444-gop-recovery",
                    BitmapProbeRemoteMotion = markedMotion,
                    BitmapProbeSteadyState = steadyBitmap,
                    BitmapProbeStatistics = bitmapStatistics
                }
                : new(endpoint.Address, port, savedPin, saved.Password, Renderer: "gpu", Frames: 1, RequireGpu: true,
                    RequireUdp: udp, IdleSessionTest: udp, DesktopSample: udp, AutoRecoveryTest: recovery)
                    { SavedUserName = saved.UserName, VideoSettingsTest = mode == "tcp-settings" };
        }
        nint previousDpi = SetThreadDpiAwarenessContext(-4);
        try
        {
            var app = new App();
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/RelaxDesk.Viewer;component/Themes/ViewerTheme.xaml", UriKind.Relative)
            });
            if (args is ["--desktop-input-probe"] or ["--elevated-key-probe"] or ["--elevated-mouse-probe"])
            {
                WindowsSessionAccess.EnsureAllowed();
                bool keyProbe = args[0] == "--elevated-key-probe";
                bool mouseProbe = args[0] == "--elevated-mouse-probe";
                if (keyProbe || mouseProbe) WindowsInputPrivilege.EnsureElevatedProcess();
                var probe = new DesktopInputProbe(WindowsInputPrivilege.ReadProcessToken(), finishOnKey: keyProbe, finishOnMouse: mouseProbe);
                app.Run(probe);
                Console.WriteLine(JsonSerializer.Serialize(probe.Result));
                if (keyProbe) Environment.ExitCode = probe.Result switch
                {
                    { KeyDowns: 1, KeyUps: 1 } => 0,
                    { KeyDowns: 0, KeyUps: 0 } => 1,
                    _ => 2
                };
                if (mouseProbe) Environment.ExitCode = probe.Result switch
                {
                    { ButtonDowns: 1, ButtonUps: 1 } => 0,
                    { ButtonDowns: 0, ButtonUps: 0 } => 1,
                    _ => 2
                };
            }
            else if (args is ["--input-latency-target"])
                app.Run(new InputLatencyTarget());
            else if (args.FirstOrDefault() == "--office-motion-target")
            {
                if (args.Length == 1) OfficeMotionTarget.Run(app, motionFrameRate ?? OfficeMotionClock.DefaultFrameRate);
                else
                {
                    Console.Error.WriteLine("Usage: --office-motion-target [--fps <30|60>]");
                    Environment.ExitCode = 2;
                }
            }
            else if(args is ["--error-details-contracts",var errorFixtures])ViewerWindow.VerifyErrorDetails(app,errorFixtures);
            else if (args is ["--directory-ui-contracts"]) DeviceDirectoryWindow.Verify(app, new ViewerWindow(), "openDirectory", viewer: true);
            else if(args is ["--office-text-quality", "software" or "hardware"])OfficeTextQuality.Run(args[1] == "hardware");
            else if (args is ["--multi-display-encoding-probe", "software" or "hardware"]) MultiDisplayEncodingProbe.Run(args[1] == "hardware");
            else if(args is ["--office-motion-quality", "software" or "hardware"])OfficeTextQuality.Run(args[1] == "hardware", scrolling: true);
            else if(args is ["--office-codec-reference", var codecReference])OfficeTextQuality.ExportReference(codecReference);
            else if(args is ["--text-quality-suite", var textQualityDir])OfficeTextQuality.RunSuite(textQualityDir);
            else if (args is ["--quic-recovery-lifecycle"]) ViewerWindow.VerifyQuicRecoveryLifecycle(app);
            else if (args is ["--quic-recovery-lifecycle", "maximum-duration" or "input-idle"])
                ViewerWindow.VerifyQuicRecoveryLifecycle(app, endReason: args[1] == "maximum-duration"
                    ? SessionEndReason.MaximumDuration : SessionEndReason.InputIdleTimeout);
            else if (args is ["--network-change-recovery-lifecycle"]) ViewerWindow.VerifyQuicRecoveryLifecycle(app, routeChanged: true);
            else if(args is ["--pipeline-failure-contracts",var pipelineHost,var pipelineStage])ViewerWindow.VerifyPipelineFailure(app,pipelineHost,pipelineStage);
            else if(args is ["--diagnostic-log-contracts",var diagnosticFixtures])DiagnosticLogVerification.Run(app,diagnosticFixtures);
            else if(args is ["--viewport-contracts"])ViewerWindow.VerifyViewport(app);
            else if (args is ["--physical-444-bitmap-contracts"]) PhysicalChromaVerification.Run(app);
            else if (args is ["--physical-444-bitmap-tls"]) PhysicalChromaVerification.Run(app, tlsLoopback: true);
            else if (args.FirstOrDefault() == "--physical-bitmap-motion-tls")
            {
                if (args is ["--physical-bitmap-motion-tls", "h264" or "h264-444"])
                    PhysicalChromaVerification.Run(app, tlsLoopback: true, motionCodec: args[1] == "h264" ? MediaCodec.H264 : MediaCodec.H264444);
                else
                {
                    Console.Error.WriteLine("Usage: --physical-bitmap-motion-tls <h264|h264-444>");
                    Environment.ExitCode = 2;
                }
            }
            else if (args is ["--bitmap-probe-contracts", var bitmapHost, "h264" or "h264-444" or "h264-444-1440p" or "h264-444-policy" or "h264-hardware-policy" or "rgb"])
                ViewerWindow.VerifyBitmapProbe(app, bitmapHost, args[^1], steadyState: steadyBitmap);
            else if (args.FirstOrDefault() == "--physical-host-bitmap-motion-tls")
            {
                if (args is ["--physical-host-bitmap-motion-tls", var motionHost, "h264" or "h264-hardware" or "h264-software" or "h264-444" or "rgb" or "rgb-full" or "rgb-refresh"])
                    ViewerWindow.VerifyBitmapProbe(app, motionHost, args[^1], physicalMotion: true, framesPerSecond: motionFrameRate, steadyState: steadyBitmap);
                else if (args is ["--physical-host-bitmap-motion-tls", var shapedHost, "h264" or "h264-hardware" or "h264-software" or "h264-444" or "rgb" or "rgb-full", "--downstream-mbps", var rate] &&
                    int.TryParse(rate, out int mbps) && mbps is > 0 and <= 1000)
                    ViewerWindow.VerifyBitmapProbe(app, shapedHost, args[2], physicalMotion: true, downstreamMbps: mbps, framesPerSecond: motionFrameRate, steadyState: steadyBitmap);
                else
                {
                    Console.Error.WriteLine("Usage: --physical-host-bitmap-motion-tls <Host.exe|Host.dll> <h264|h264-hardware|h264-software|h264-444|rgb|rgb-full> [--downstream-mbps <1-1000>] [--steady-state] [--fps <30|60>] or <Host.exe|Host.dll> rgb-refresh [--steady-state] [--fps <30|60>]");
                    Environment.ExitCode = 2;
                }
            }
            else if (args is ["--physical-444-decoder-restart"]) PhysicalChromaVerification.Run(app, restartDecoder: true);
            else if(args is ["--unified-session-contracts",var unifiedHost,var unifiedOutput])ViewerWindow.VerifyUnifiedSession(app,unifiedHost,unifiedOutput);
            else if (args is ["--file-reattach-contracts", var fileReattachHost, var fileReattachOutput])
                ViewerWindow.VerifyFileReattach(app, fileReattachHost, fileReattachOutput);
            else if (args is ["--control-fallback-contracts", var controlFallbackHost, var controlFallbackOutput])
                ViewerWindow.VerifyFileReattach(app, controlFallbackHost, controlFallbackOutput, controlFallback: true);
            else if (args is ["--file-reattach-contracts" or "--control-fallback-contracts", var ipv6Host, var ipv6Output, "ipv6"])
                ViewerWindow.VerifyFileReattach(app, ipv6Host, ipv6Output, controlFallback: args[0] == "--control-fallback-contracts", ipv6: true);
            else if (args is ["--relay-direct-control-contracts"])
                ViewerWindow.VerifyRelayDirectControl(app);
            else if (args is ["--relay-direct-control-contracts", "reconnect"])
                ViewerWindow.VerifyRelayDirectControl(app, reconnect: true);
            else if (args is ["--relay-direct-control-contracts", "reject-approval"])
                ViewerWindow.VerifyRelayDirectControl(app, rejectApproval: true);
            else if (args is ["--relay-direct-control-contracts", "baseline"])
                ViewerWindow.VerifyRelayDirectControl(app, baseline: true);
            else if (args is ["--relay-direct-control-contracts", "file-reattach"])
                ViewerWindow.VerifyRelayDirectControl(app, fileReattach: true);
            else if(args is ["--audio-session-contracts",var audioHost])ViewerWindow.VerifyAudioSession(app,audioHost);
            else if(args is ["--remote-audio-probe",var audioAddress,var audioPort,var audioUser])ViewerWindow.VerifyRemoteAudio(app,audioAddress,int.Parse(audioPort),audioUser);
            else if(args is ["--history-contracts",var historyHost,var historyFixtures])ViewerWindow.VerifyConnectionHistory(app,historyHost,historyFixtures);
            else if(args is ["--statistics-contracts",var statisticsHost,var statisticsFixtures])ViewerWindow.VerifyStatistics(app,statisticsHost,statisticsFixtures);
            else if(args is ["--statistics-contracts",var udpStatisticsHost,var udpStatisticsFixtures,"udp"])ViewerWindow.VerifyStatistics(app,udpStatisticsHost,udpStatisticsFixtures,udp:true);
            else if(args is ["--statistics-contracts",var fallbackStatisticsHost,var fallbackStatisticsFixtures,"oversized"])ViewerWindow.VerifyStatistics(app,fallbackStatisticsHost,fallbackStatisticsFixtures,oversized:true);
            else if(args is ["--statistics-contracts",var tcpOnlyStatisticsHost,var tcpOnlyStatisticsFixtures,"host-without-udp"])ViewerWindow.VerifyStatistics(app,tcpOnlyStatisticsHost,tcpOnlyStatisticsFixtures,hostWithoutUdp:true);
            else if(args is ["--statistics-contracts",var missingUdpHost,var missingUdpFixtures,"viewer-without-udp"])ViewerWindow.VerifyStatistics(app,missingUdpHost,missingUdpFixtures,viewerWithoutUdp:true);
            else if(args is ["--localization-contracts",var languageOutput])ViewerWindow.VerifyLocalization(app,languageOutput);
            else if(args is ["--automatic-quality-contracts",var qualityFixtures])ViewerWindow.VerifyAutomaticQuality(app,qualityFixtures);
            else if(args is ["--pointer-contracts"])ViewerWindow.VerifyPointerPresentation(app);
            else if(args is ["--pointer-sync-contracts",var pointerSyncHost])ViewerWindow.VerifyPointerSync(app,pointerSyncHost);
            else if(args is ["--remote-pointer-probe",var pointerAddress,var pointerPort,var pointerUser,var pointerOutput,"gpu" or "cpu"])ViewerWindow.VerifyRemotePointer(app,pointerAddress,int.Parse(pointerPort),pointerUser,pointerOutput,args[^1]=="gpu");
            else if(args is ["--video-settings-contracts",var settingsHost,var settingsMode])ViewerWindow.VerifyVideoSettings(app,settingsHost,settingsMode);
            else if(args is ["--topology-race-contracts",var raceHost])ViewerWindow.VerifyDisplaySession(app,raceHost,initializationRace:true);
            else if(args is ["--topology-session-contracts",var topologyHost])ViewerWindow.VerifyDisplaySession(app,topologyHost,true);
            else if(args is ["--display-session-contracts",var displayHost])ViewerWindow.VerifyDisplaySession(app,displayHost);
            else if (args is ["--independent-display-window-contracts", var independentDisplayHost])
                ViewerWindow.VerifyDisplaySession(app, independentDisplayHost, independent: true);
            else if (args is ["--dual-4k-display-window-contracts", var dual4KDisplayHost])
                ViewerWindow.VerifyDisplaySession(app, dual4KDisplayHost, independent: true, oversized: true);
            else if (args is ["--dual-4k-display-window-contracts", var sustainedBitmapHost, "sustained"])
                ViewerWindow.VerifyDisplaySession(app, sustainedBitmapHost, independent: true, oversized: true, sustainedBitmap: true);
            else if (args is ["--dual-4k-display-window-contracts", var bitmapDecodeHost, "sustained-software" or "sustained-hardware" or "sustained-hardware-fallback"])
                ViewerWindow.VerifyDisplaySession(app, bitmapDecodeHost, independent: true, oversized: true, sustainedBitmap: true,
                    bitmapDecodeMode: args[^1] == "sustained-software" ? VideoDecodeMode.Software : VideoDecodeMode.HardwarePreferred,
                    bitmapDecodeFallback: args[^1] == "sustained-hardware-fallback");
            else if (args is ["--dual-4k-gpu-window-contracts", var dual4KGpuHost])
                ViewerWindow.VerifyDisplaySession(app, dual4KGpuHost, gpu: true, independent: true, oversized: true);
            else if (args is ["--dual-4k-gpu-fallback-contracts", var dual4KFallbackHost])
                ViewerWindow.VerifyDisplaySession(app, dual4KFallbackHost, gpu: true, independent: true, oversized: true, gpuFallback: true);
            else if (args is ["--dual-4k-stream-recovery-contracts", var dual4KRecoveryHost])
                ViewerWindow.VerifyDisplaySession(app, dual4KRecoveryHost, gpu: true, independent: true, oversized: true, recoverStream: true);
            else if (args is ["--dual-4k-first-frame-timeout-contracts", var dual4KStallHost])
                ViewerWindow.VerifyDisplaySession(app, dual4KStallHost, gpu: true, independent: true, oversized: true, stallFirstFrame: true);
            else if (args is ["--dual-4k-first-frame-timeout-contracts", var dual4KStallBitmapHost, "bitmap"])
                ViewerWindow.VerifyDisplaySession(app, dual4KStallBitmapHost, independent: true, oversized: true, stallFirstFrame: true);
            else if (args is ["--dual-4k-bitrate-budget-contracts", var dual4KBudgetHost])
                ViewerWindow.VerifyDisplaySession(app, dual4KBudgetHost, independent: true, oversized: true, capped: true);
            else if(args is ["--gpu-display-session-contracts",var gpuDisplayHost])ViewerWindow.VerifyDisplaySession(app,gpuDisplayHost,gpu:true);
            else if(args is ["--input-ui-contracts"])ViewerWindow.VerifyInputUi(app);
            else if (args is ["--display-pointer-input-contracts"]) ViewerWindow.VerifyDisplayPointerInput(app);
            else if (args is ["--hwnd-contracts"]) HwndLifecycleVerification.Run(app);
            else if (args is ["--toolbar-contracts"]) ToolbarVerification.Run(app);
            else if (args is ["--interaction-preview", var interactionOutput]) ViewerWindow.RunInteractionPreview(app, interactionOutput);
            else if (args is ["--fullscreen-contracts", var fullscreenOutput]) ViewerWindow.VerifyFullscreenInteraction(app, fullscreenOutput);
            else if (args is ["--device-session-contracts", var sessionHost, var sessionOutput]) ComputerManagerWindow.VerifySessions(app, sessionHost, sessionOutput);
            else if (args is ["--device-manager-contracts", var statusHost, var deviceOutput]) ComputerManagerWindow.Verify(app, statusHost, deviceOutput);
            else if (args is ["--credential-contracts"]) ViewerWindow.VerifySavedCredentials(app);
            else if (args is ["--connection-file-contracts"]) ConnectionFileVerification.Run();
            else if (args is ["--connection-file-ui-contracts", var connectionOutput]) ComputerManagerWindow.VerifyConnectionFileImport(app, connectionOutput);
            else if (args is ["--design-contracts", var designOutput]) ViewerWindow.VerifyDesign(app, designOutput);
            else if (args is ["--clipboard-paste-window"]) ClipboardPasteWindowVerification.Run(app);
            else if (args is ["--keyboard-contracts"]) KeyboardFocusVerification.Run(app);
            else if (args is ["--ui-contracts"]) ViewerUiVerification.Run(app, null);
            else if (args is ["--ui-contracts", var output]) ViewerUiVerification.Run(app, output);
            else if (smoke is not null) app.Run(new ViewerWindow(smoke));
            else app.Run(new ComputerManagerWindow());
        }
        finally { ViewerSessionLog.Close(); if (previousDpi != 0) SetThreadDpiAwarenessContext(previousDpi); }
    }
}
