using RelaxDesk.SharedUI;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using RelaxDesk.Core.Localization;
using System.Diagnostics;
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
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow : Window
{
    private System.Windows.Threading.DispatcherTimer? _previewTimer;
    private bool _previewing;
    private WindowState _previousWindowState;
    private bool _fullScreen;
    private AccessGate? _sessionPermissions;
    private NativeVideoHost? _nativeView;
    private readonly PressedInputs _heldInputs = new();
    private TaskCompletionSource _connectionEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closing;
    private readonly OutgoingControlQueue _outgoing = new(256);
    private CancellationTokenSource? _session;
    private long _sequence;
    private Action<MediaFrame>? _pointerFrameForVerification;
    private Action<MediaDecoder, MediaFrame>? _decoderForVerification;
    private bool _chromaStageTimingForVerification;
    private Func<MediaFrame, bool>? _deferGpuPresentForVerification;
    private bool _requestPointerSyncForVerification = true;
    private bool _allowVideoScalingForVerification;
    private readonly ViewerSmokeSettings? _smoke;
    private int _smokeFrames;
    public ViewerWindow(ViewerSmokeSettings? smoke = null) : this(smoke, managed: false) { }

    internal ViewerWindow(ViewerSmokeSettings? smoke, bool managed)
    {
        _smoke = smoke;
        _managedComputer = managed;
        ConfigureInterface();
        connect.Click += async (_, _) =>
        {
            try
            {
                if (App.VerificationMode) ApplyInvitation();
                await ConnectVideo(fullControl: true);
            }
            catch (Exception error) { status.Text = error.Message; ShowConnectionError(error, "configuration"); }
        };
        disconnect.Click += (_, _) => { StopLocalPreview(); StopConnection(); };
        Closed += (_, _) => { StopLocalPreview(); StopConnection(); };
        ConfigurePointerInput();
        image.LostKeyboardFocus += (_, _) => ReleaseHeldInputs();
        Activated += (_, _) => FocusRemoteSurface();
        Deactivated += (_, _) => ReleaseHeldInputs();
        StateChanged+=(_,_)=>{if(WindowState==WindowState.Minimized)ReleaseHeldInputs();};
        Closing += async (_, e) =>
        {
            if (_session is null && _connectionRun is null) return;
            e.Cancel = true; if (_closing) return; _closing = true;
            StopConnection(); await _connectionEnded.Task; _closing = false; Close();
        };
        if (smoke is not null)
        {
            if (smoke.RequiredDisplayGeneration > 0)
                _sessionDeviceKeyForVerification = () => System.Security.Cryptography.ECDsa.Create(
                    System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            ShowActivated = false; Topmost = true; gpuRendering.IsChecked = smoke.Renderer == "gpu"; host.Text = smoke.Host; port.Text = smoke.Port.ToString(); fingerprint.Text = smoke.Fingerprint; token.Password = smoke.Token;
            if (smoke.VideoSettingsTest) pictureMode.SelectedIndex = 0;
            if (smoke.BitmapProbeCodec is { } probeCodec)
            {
                if (smoke.BitmapProbeRemoteMotion) Topmost = false;
                pictureMode.SelectedIndex = probeCodec switch { MediaCodec.DeflateBgra => 3, MediaCodec.H264444 => 4, _ => 0 };
                autoConnectionQuality.IsChecked = false;
                startFullScreen.IsChecked = false;
            }
            if (smoke.SavedUserName is { } savedUser)
            {
                loginName.Text = savedUser;
                token.Password = smoke.Token;
                if (smoke.GatewayAuto) networkMode.SelectedIndex = 0;
                else if (!smoke.RequireUdp && !smoke.AutoRecoveryTest) networkMode.SelectedIndex = 1;
            }
            pinnedConnection.IsChecked = smoke.SavedUserName is null && !string.IsNullOrEmpty(smoke.Fingerprint);
            if (smoke.ConnectionCode is not null) { invitation.Text = smoke.ConnectionCode; fingerprint.Clear(); token.Clear(); }
            Loaded += async (_, _) => { ApplyInvitation(); await ConnectVideo(); if(smoke.ReconnectTest)return; if (!smoke.FixedMediaBudget && _smokeFrames < smoke.Frames) { Console.Error.WriteLine("WPF render smoke incomplete: " + status.Text); Environment.ExitCode = 1; } Close(); };
        }
    }

    private void Send(int code, bool up, int x = 0, int y = 0) => Send(code, up, x, y, discardOnBacklog: false);

    private void Send(int code, bool up, int x, int y, bool discardOnBacklog)
    {
        if (_smoke is not null || !_inputAuthorized || !_viewportInputReady || _session is null || _session.IsCancellationRequested) return;
        if(_inputVersion==2){SendRich(code switch{0=>new("move",X:x,Y:y),256=>new("button",Button:1,Up:up),257=>new("button",Button:2,Up:up),258=>new("wheel",WheelY:120),259=>new("wheel",WheelY:-120),_=>new("key",VirtualKey:code,Up:up)}, discardOnBacklog);return;}
        if (!_outgoing.Writer.TryWrite(new Packet("input", ++_sequence, X: x, Y: y, Code: code, Up: up)))
        {
            if (discardOnBacklog) Interlocked.Increment(ref _droppedPointerMoves);
            else _session.Cancel();
            return;
        }
        _heldInputs.Update(code, up);
    }

    private void ReleaseMouseButtons()
    {
        foreach (var input in _richHeld.ReleaseButtons()) SendRich(input, discardOnBacklog: false, heldRelease: true);
        foreach (int code in _heldInputs.ReleaseButtons()) Send(code, true);
    }

    private void ReleaseHeldInputs()
    {
        _forwardingKeys.Clear();
        foreach (var input in _richHeld.ReleaseAll()) SendRich(input, discardOnBacklog: false, heldRelease: true);
        foreach (int code in _heldInputs.ReleaseAll()) Send(code, true);
        if (Mouse.Captured == image) Mouse.Capture(null);
        _nativeView?.ReleaseInputCapture();
    }

    private bool _gatewayStopRequested;

    private void ExerciseWindow(int count)
    {
        if (_smoke?.IdleSessionTest == true && count == 1)
        {
            var idle = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(_smoke.GatewayAuto ? 38 : 25) };
            var owner = _session;
            idle.Tick += (_, _) =>
            {
                idle.Stop();
                if (!ReferenceEquals(owner, _session)) return;
                _gatewayStopRequested = _smoke.GatewayProbe;
                Close();
            };
            idle.Start();
        }
        if (_smoke?.IdleRepaintTest == true && count == 1)
        {
            int step = 0; var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            timer.Tick += (_, _) => { step++; switch (step)
            {
                case 1:
                    Width = 960; Height = 640;
                    break;
                case 2:
                    WindowState = WindowState.Minimized;
                    break;
                case 3:
                    WindowState = WindowState.Normal;
                    break;
                case 4:
                    Width = 1280; Height = 800;
                    break;
                case 5:
                    timer.Stop(); Close();
                    break;
            }
            }; timer.Start();
        }
        if (_smoke?.ExerciseWindow == true)
        {
            switch (count)
            {
                case 10:
                    Width = 960; Height = 640;
                    break;
                case 20:
                {
                    WindowState = WindowState.Minimized;
                    var restore = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                    restore.Tick += (_, _) => { restore.Stop(); WindowState = WindowState.Normal; }; restore.Start();
                    break;
                }
                case 30:
                    Width = 1280; Height = 800;
                    break;
            }
        }
        if (_smoke?.CloseWhileStreaming == true && count >= _smoke.Frames) Close();
    }

    private SessionTrafficSnapshot? _lastChannelTraffic;

    private async Task<AttemptResult> ConnectVideoAttempt(ConnectionTarget target, string? previousPin, CancellationToken lifetime,
        Action onConnected, ViewerPreferences? connectionPreferences = null)
    {
        using var diagnosticScope=DiagnosticCorrelation.Begin();
        string diagnosticId = DiagnosticCorrelation.Current;
        long attemptStarted = Stopwatch.GetTimestamp();
        ViewerSessionLog.Record($"connect-start reconnect={previousPin is not null}", correlationId: diagnosticId);
        _lastChannelTraffic = null;
        _managedClipboardBusy = false;
        TrafficAccountingStream? controlTraffic = null, fileTraffic = null, clipboardTraffic = null, audioTraffic = null;
        var controlCounters = new TrafficAccountingCounters();
        var fileCounters = new TrafficAccountingCounters();
        if (_smoke?.GatewayProbe == true && previousPin is not null)
        {
            Console.WriteLine("gateway_reconnect");
            _smokeFrames = 0;
        }
        Task fileRecovery = Task.CompletedTask;
        Task fileFailureWatch = Task.CompletedTask;
        long videoReceivedBytes = 0;
        long videoResumeRequestedAt = 0;
        StopLocalPreview(); connectionCard.IsEnabled = false; disconnect.IsEnabled = true; connect.IsEnabled = false; using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime); _session = cancellation; _sequence = 0; ResetInputState();
        void OnControlFallback() => Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(_session, cancellation) && !cancellation.IsCancellationRequested) ReleaseHeldInputs();
        });
        ++_connectionGeneration; Exception? attemptError=null; bool established=false,restoreFullScreen=target.FullScreen; string[] retryFeatures=target.Features;long connectedAt=0;
        while (_outgoing.Reader.TryRead(out _)) { }
        int quicAttempts = 0, recoveryTcpFrames = 0, recoveryUdpFrames = 0;
        long firstRecoveryTcpFrame = 0;
        double? recoveryFrameIntervalMs = null;
        bool autoRecoveryTest = _smoke?.AutoRecoveryTest == true;
        bool videoSettingsTest = _smoke?.VideoSettingsTest == true;
        var bitmapProbe = _smoke?.BitmapProbeCodec is { } probeCodec
            ? new BitmapSessionProbe(probeCodec, _smoke.BitmapProbeMotion, _smoke.BitmapProbeRgbFullFrames,
                _smoke.BitmapProbeRgbRefresh, _smoke.BitmapProbeRemoteMotion, _smoke.BitmapProbeEncoder, _smoke.BitmapProbeSteadyState,
                _smoke.BitmapProbeChromaShortGop, _smoke.BitmapProbeChromaRecovery) : null;
        bool canOfferUdp = target.Network != NetworkMode.Tcp &&
            (_smoke is null || _smoke.RequireUdp || _smoke.GatewayAuto || autoRecoveryTest) &&
            WindowsQuicDatagrams.ReadTlsProvider() is not null;
        int confirmedPort = 0;
        IQuicDatagrams OpenQuic(IPEndPoint endpoint, X509Certificate2 certificate)
        {
            if (_smoke?.GatewayProbe == true && confirmedPort != endpoint.Port)
            {
                Console.WriteLine($"gateway_quic port={endpoint.Port}");
                Console.Out.Flush();
                if (Console.IsInputRedirected &&
                    !string.Equals(Task.Run(Console.ReadLine).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(),
                        "ready", StringComparison.Ordinal))
                    throw new IOException("Gateway did not confirm QUIC forwarding.");
                confirmedPort = endpoint.Port;
            }
            if (autoRecoveryTest && Interlocked.Increment(ref quicAttempts) == 1)
                throw new IOException("Injected initial UDP connection failure");
            return WindowsQuicDatagrams.Connect(endpoint, certificate);
        }
        using var relay = target.Relay is null ? null : new DeviceRelayTransport(target.Relay, target.DirectoryAliases);
        var highChroma = target.H264444
            ? await Task.Run(() => H264444Codec.Probe(decode: true, cancellation.Token), cancellation.Token)
            : null;
        bool negotiated444 = false;
        string? displayedMediaWarning = null;
        GpuMediaNotice? gpuMediaNotice = null;
        mediaNotice.Visibility = Visibility.Collapsed;
        bool localRelayFixture = App.VerificationMode && _relayControlMigrationForVerification && target.Relay is { Directory.Origin.IsLoopback: true, Directory.CertificateSha256: not null };
        connectionPreferences ??= _preferences;
        if (videoSettingsTest)
            connectionPreferences = connectionPreferences with { Gpu = true, DecodeMode = VideoDecodeMode.Auto, AutomaticVideoQuality = false };
        if (_smoke?.BitmapProbeFrameRate is int probeFrameRate)
            connectionPreferences = connectionPreferences with { FramesPerSecond = probeFrameRate };
        var encoderPreference = _smoke?.BitmapProbeEncoder ?? connectionPreferences.EncoderPreference;
        VideoProfile? requestedVideoProfile = !target.RgbLossless &&
            (encoderPreference != VideoEncoderPreference.Auto || connectionPreferences.VideoGopSeconds != 0 ||
                connectionPreferences.VideoRateControl != VideoRateControlPreference.Auto)
            ? new(encoderPreference, connectionPreferences.VideoGopSeconds, connectionPreferences.VideoRateControl,
                connectionPreferences.VideoQualityQp) : null;
        bool requestVideoScaling = !target.RgbLossless && highChroma is null && _requestPointerSyncForVerification &&
            (!App.VerificationMode || _allowVideoScalingForVerification);
        var initialVideo = PreferredVideoSettings(connectionPreferences, 1, requestVideoScaling, out int? initialAutomaticHeight);
        var codecPreference = _smoke is null && !target.RgbLossless && !target.H264444
            ? connectionPreferences.CodecPreference : VideoCodecPreference.Auto;
        bool offerHevc = _smoke is null && !target.RgbLossless && !target.H264444 &&
            codecPreference != VideoCodecPreference.H264 && encoderPreference != VideoEncoderPreference.SoftwareOnly &&
            connectionPreferences.DecodeMode != VideoDecodeMode.Software &&
            await Task.Run(H264Decoder.CanDecodeHevc, cancellation.Token);
        var keyRecovery = new KeyFrameRecovery();
        long lastPresentation = 0;
        bool videoPaused = false;
        bool protectVideo = target.Network == NetworkMode.Auto && !target.RgbLossless;
        var metrics = new PipelineMetrics();
        bool BootstrapStalled()
        {
            long last = Interlocked.Read(ref lastPresentation);
            return last != 0 && !Volatile.Read(ref videoPaused) &&
                keyRecovery.IsStalled(Stopwatch.GetElapsedTime(last));
        }
        void LargeFrameLost()
        {
            double seconds = metrics.ReadCounters().ElapsedSeconds;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(_session, cancellation) && !cancellation.IsCancellationRequested && !videoPaused)
                    ProtectLargeVideoFrames(seconds);
            });
        }
        using var connection = new SessionClient {
            VideoReceiveDiagnostic = DiagnosticLogSetting.Viewer.Detailed
                ? message => ViewerSessionLog.Record(message, correlationId: diagnosticId) : null,
            RequestKeyFrameRepair = !target.RgbLossless && (canOfferUdp || target.RecoverUdpAfterTcpReconnect),
            VideoBootstrapStalled = protectVideo ? BootstrapStalled : null,
            ProtectControlOnVideoFallback = target.Network == NetworkMode.Auto && relay is null,
            LargeVideoFrameLost = protectVideo && requestVideoScaling ? LargeFrameLost : null,
            RequestTcpVideoRebind = true, OfferHevc = offerHevc, RequestedInitialVideoSettings = initialVideo, RequestedVideoProfile = requestedVideoProfile, RequestEncoderStatus = true, RequestVideoPause = true, AllowLoopbackDirectCandidatesForTests = localRelayFixture, ClientPlatform = "Windows", OfferMicrophone = MicrophoneOpusEncoder.IsPackaged, SupportsSystemOpus = SystemAudioOpus.IsPackaged, RequestAudioDatagrams = true, AudioQuality = _preferences.AudioQuality, DeflateOnly = target.RgbLossless, OfferLosslessRgbTiles = target.RgbLossless && _smoke?.BitmapProbeRgbFullFrames != true, OfferH264444 = highChroma is not null, OfferH264444SixThreads = H264444Codec.CanUseSixThreads, OfferH264444ShortGop = _smoke?.BitmapProbeChromaShortGop == true, Transport = _smoke?.BitmapProbeTransport ?? relay, PathPreference = target.PathPreference, RequiredDirectEndpoint = target.RequiredDirectEndpoint, AdditionalDirectEndpoints = target.AdditionalDirectEndpoints, DeviceProfileId = target.DeviceProfileId, DirectPathCache = ApprovedDirectPathCache.Desktop, RequestTotp = RequestTotpCode, OpenIceVideo = relay is null ? null : () => LibjuiceIceVideoPath.TryOpen(), OpenRecoveryIceVideo = relay is null ? null : attempt => LibjuiceIceVideoPath.TryOpen(stunAttempt: attempt), RecoverDirectQuicAfterTcpReconnect = target.RecoverUdpAfterTcpReconnect && relay is null, RecoverIceAfterTcpReconnect = target.RecoverUdpAfterTcpReconnect && LibjuiceIceVideoPath.Available, RequestedFeatures = target.Features,RequestPointerCompression=true,RequestPointerSync=_requestPointerSyncForVerification,RequestVideoScaling=requestVideoScaling,RequestClipboardRecovery=true,RequestAudioRecovery=true,RequestFileRecovery=true,RequestControlFallback=true,RequestDirectControlMigration=true,ControlTrafficCounters=controlCounters,ControlFallbackCommitted=OnControlFallback,RequestClipboardImagePull=_fileClipboardVerificationFactory is null,RequestClipboardPull=_fileClipboardVerificationFactory is null,RequestQuicRecovery=_smoke is null || _smoke.GatewayAuto || autoRecoveryTest,RequestQuicFile=canOfferUdp,RequestQuicAttachments=canOfferUdp,RequestQuicControl=canOfferUdp && target.UserName is not null && _smoke is null,Network=target.Network,OpenDeviceKey=target.FullControl ? _sessionDeviceKeyForVerification ?? WindowsDeviceKey.Open : null,ConnectQuic=canOfferUdp || target.RecoverUdpAfterTcpReconnect && WindowsQuicDatagrams.ReadTlsProvider() is not null ? OpenQuic : null,RequestedDisplayVersion=target.DisplayVersion,RequestedVideoVersion=VideoSettingsProtocol.Version }; using var abort = cancellation.Token.Register(connection.Dispose);
        string attemptStage = "connect";
        connection.ConnectionStepChanged += step => ViewerSessionLog.Record($"connection_step={step}");
        connection.IceRecoveryDiagnostic += message => ViewerSessionLog.Record(message, correlationId: diagnosticId);
        connection.PhaseChanged+=phase=>{attemptStage=phase switch { ConnectionPhase.Authenticating=>"authenticating",ConnectionPhase.AwaitingApproval=>"awaiting-approval",ConnectionPhase.Negotiating=>"negotiating",ConnectionPhase.Connected=>"session-setup",_=>"connect" };if(ReferenceEquals(_session,cancellation)&&!cancellation.IsCancellationRequested)SetConnectionPhase(phase);};
        var decoded = new LatestQueue<(DecodedMedia Frame, string? Transport, long ReceivedAt)>(1, item => item.Frame.Dispose()); var cpu = new CpuBitmapRenderer(image);
        cpu.SetPointerVisible(_remotePointerVisible);
        long readbackBytes = 0, gpuFrames = 0, cpuFrames = 0, skipped = 0; int resizeCount = 0, simulatedLosses = 0, keyframeRequests = 0, rendererGenerations = 0, idleRepaints = 0;
        var roundTrip=new ControlRoundTrip();
        double latestControlRtt = -1;
        ulong hiddenPresents = 0, occludedPresents = 0, busyPresents = 0, lastHidden = 0, lastOccluded = 0, lastBusy = 0;
        bool softwareDecode = connectionPreferences.DecodeMode == VideoDecodeMode.Software;
        bool preferGpu = connectionPreferences.Gpu && !softwareDecode; nint hwnd = 0;
        using var repaintSignal = new AutoResetEvent(false);
        _displayGpuRepaint = () => repaintSignal.Set();
        _pointerPresentationChanged = visible => { cpu.SetPointerVisible(visible); repaintSignal.Set(); };
        int receivedFrames = 0; bool budgetComplete = false;
        int firstFrameLogged = 0;
        System.Windows.Media.Imaging.BitmapSource? reconnectFrame = null;
        var pipelineFailures = new FirstSessionFailure(); _lastPipelineFailure = null;
        var pipelineFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Failed(string worker, string stage, Exception error)
        {
            if (cancellation.IsCancellationRequested || !pipelineFailures.Record(worker, stage, Volatile.Read(ref receivedFrames), error)) return;
            _lastPipelineFailure = pipelineFailures.First;
            if (_smoke is null) ViewerSessionLog.Record($"pipeline-failure worker={worker} stage={stage} received_frames={_lastPipelineFailure!.CompletedFrames}", _lastPipelineFailure.Error);
            if (bitmapProbe is not null) Console.Error.WriteLine($"Bitmap probe failed at {stage}: {error.Message}");
            pipelineFailed.TrySetResult();
        }
        async Task Observe(Func<Task> work, string worker, string stage)
        { try { await work(); } catch (Exception error) { Failed(worker, stage, error); throw; } }
        var initialFileFailure = new TaskCompletionSource<IOException>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fileRecovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int fileOfferReceived = 0;
        async Task WatchFileFailure()
        {
            try
            {
                var error = await initialFileFailure.Task.WaitAsync(cancellation.Token);
                try { await fileRecovered.Task.WaitAsync(FileRecoveryProtocol.AttachTimeout + TimeSpan.FromSeconds(4), cancellation.Token); }
                catch (TimeoutException) { Failed("file", "file-read", error); }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        long heartbeatReplies = 0;
        var pacing = Stopwatch.StartNew(); double last = 0;
        System.Windows.Threading.DispatcherTimer? heartbeat = null;
        System.Windows.Threading.DispatcherTimer? routeHeartbeat = null;
        var networkProbe = new NetworkChangeProbe();
        var stall = new VideoStallRecovery();
        long lastVideoReceived = 0;
        long inputPackets = 0;
        void NetworkChanged(object? sender, EventArgs args) => networkProbe.Notify();
        async Task HideMediaNotice(string warning)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(8), cancellation.Token); }
            catch (OperationCanceledException) { return; }
            if (ReferenceEquals(_session, cancellation) && displayedMediaWarning == warning)
            {
                mediaNotice.Visibility = Visibility.Collapsed;
                gpuMediaNotice?.Close();
                gpuMediaNotice = null;
            }
        }

        int lastTimedCpuVideoGeneration = -1;
        int lastTimedGpuVideoGeneration = -1;
        Task? videoSettingsProbe = null;
        (VideoSettings Settings, int Width, int Height, long Started, int IdleFrames)? probeRequest = null;
        bool videoSettingsProbePassed = false;
        async Task ProbeVideoSettings(MediaFrame initial)
        {
            int beforeIdle = Volatile.Read(ref receivedFrames);
            try
            {
                await Task.Delay(1_500, cancellation.Token);
                if (_videoSettingsSession is not { Ready: true } model || !MediaProtocol.IsStandardVideo(_settingsCodec))
                    throw new IOException("Video settings probe requires a ready H.264 session");
                var current = model.Current;
                int minimum = VideoSettingsProtocol.MinimumBitrate;
                int bitrate = current.Bitrate > minimum ? Math.Max(minimum, current.Bitrate / 2) : minimum * 2;
                probeRequest = (current with { Generation = current.Generation + 1, Bitrate = bitrate },
                    initial.Width, initial.Height, Stopwatch.GetTimestamp(), Volatile.Read(ref receivedFrames) - beforeIdle);
                RequestVideoSettings(current.FramesPerSecond, bitrate, current.MaximumHeight);
                if (!model.Pending) throw new IOException("Video settings probe did not submit a request");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) { Failed("video-settings", "video-settings-probe", error); cancellation.Cancel(); }
        }
        SessionStatisticsWindow? statisticsProbe = null;
        void Presented(bool gpu, MediaFrame frame, double decodeMs,ViewportOptions? drawnViewport=null,string? transport=null,
            long receivedAt = 0, bool hardwareDecoded = false)
        {
            long presentedAt = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref lastPresentation, presentedAt);
            if (gpu) Interlocked.Increment(ref gpuFrames); else Interlocked.Increment(ref cpuFrames);
            switch (gpu)
            {
                case false when frame.Codec == MediaCodec.H264 && frame.VideoGeneration > lastTimedCpuVideoGeneration:
                    lastTimedCpuVideoGeneration = frame.VideoGeneration;
                    metrics.Add("decode_h264_generation_start", decodeMs);
                    break;
                case true when frame.Codec == MediaCodec.H264 && frame.VideoGeneration > lastTimedGpuVideoGeneration:
                {
                    lastTimedGpuVideoGeneration = frame.VideoGeneration;
                    metrics.Add("decode_h264_gpu_generation_start", decodeMs);
                    if (receivedAt != 0) metrics.Add("gpu_generation_first_submit", Stopwatch.GetElapsedTime(receivedAt).TotalMilliseconds);
                    break;
                }
            }

            if (connectedAt != 0 && Interlocked.Exchange(ref firstFrameLogged, 1) == 0)
            {
                var paths = connection.ReadSessionPaths();
                ViewerSessionLog.Record(FormattableString.Invariant(
                    $"first-frame after_connect_ms={Stopwatch.GetElapsedTime(connectedAt).TotalMilliseconds:F0} attempt_ms={Stopwatch.GetElapsedTime(attemptStarted).TotalMilliseconds:F0} reconnect={previousPin is not null} width={frame.Width} height={frame.Height} transport={transport ?? connection.Video.TransportName} video_path={paths.Video} control_path={paths.Control}"),
                    correlationId: diagnosticId);
            }
            metrics.Frame(0); double now = pacing.Elapsed.TotalMilliseconds; if (last > 0) metrics.Add("frame_interval", now - last); last = now;
            int count = _smoke?.RequiredDisplayGeneration is > 0 &&
                frame.DisplayGeneration < _smoke.RequiredDisplayGeneration ? 0 : Interlocked.Increment(ref _smokeFrames);
            void Update()
            {
                if(!ReferenceEquals(_session,cancellation)||cancellation.IsCancellationRequested)return;
                try
                {
                InjectPipelineFault("viewer-update");
                if(!AcceptVideoFrame(frame))return;
                if (count == 1 && _smoke?.RequiredDisplayGeneration is > 0)
                    Console.WriteLine($"WPF presented display generation {frame.DisplayGeneration}: {frame.Width}x{frame.Height}");
                SetViewportVideoSize(frame.Width,frame.Height);if(gpu&&drawnViewport is not null)ViewportDrawn(drawnViewport);
                LocalizedText.Bind(status,"Text","Viewer.StatusConnectedFormat",frame.Width,frame.Height,Strings.Get(gpu ? "Viewer.DisplayModeGpu" : "Viewer.DisplayModeCompat"));
                string? fallback = target.H264444 && frame.Codec != MediaCodec.H264444
                    ? highChroma is null ? "Viewer.Picture444LocalFallback" : negotiated444
                        ? "Viewer.Picture444RuntimeFallback" : "Viewer.Picture444HostFallback"
                    : null;
                DisplayPresented(frame);ExerciseWindow(count);
                if (_smoke?.GatewayProbe == true)
                    Console.WriteLine($"gateway_present utc_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
                _videoPresentedForPauseVerification?.Invoke(frame);
                if (videoResumeRequestedAt != 0 && receivedAt >= videoResumeRequestedAt && frame.KeyFrame)
                {
                    double resumeMs = Stopwatch.GetElapsedTime(videoResumeRequestedAt).TotalMilliseconds;
                    videoResumeRequestedAt = 0;
                    if (DiagnosticLogSetting.Viewer.Detailed)
                        ViewerSessionLog.Record(FormattableString.Invariant($"video_resume submit_ms={resumeMs:F2} sequence={frame.Sequence}"),
                            correlationId: diagnosticId);
                }
                _audioSession?.VideoPresented(frame.Timestamp100Ns);
                VideoSettingsPresented(frame);
                var runtimeFallback = _videoSettingsSession?.PresentedRuntimeFallback ?? EncoderFallbackReason.None;
                string? warning = runtimeFallback switch
                {
                    EncoderFallbackReason.HardwareFailed => "Viewer.HardwareEncoderFailed",
                    EncoderFallbackReason.QualityBudgetExceeded => frame.Codec == MediaCodec.H264
                        ? "Viewer.QualityBudgetExceeded" : "Viewer.SoftwareEncoderUnavailable",
                    _ => fallback
                };
                if (warning is not null && warning != displayedMediaWarning)
                {
                    displayedMediaWarning = warning;
                    gpuMediaNotice?.Close();
                    gpuMediaNotice = null;
                    if (gpu)
                    {
                        mediaNotice.Visibility = Visibility.Collapsed;
                        if (IsActive || App.VerificationMode)
                        {
                            gpuMediaNotice = new GpuMediaNotice(this, videoPanel, warning);
                            gpuMediaNotice.Closed += (_, _) => gpuMediaNotice = null;
                            gpuMediaNotice.Show();
                        }
                    }
                    else
                    {
                        LocalizedText.Bind(mediaNoticeText, "Text", warning);
                        mediaNotice.Visibility = Visibility.Visible;
                    }
                    _ = HideMediaNotice(warning);
                }
                else if (warning is null) mediaNotice.Visibility = Visibility.Collapsed;
                _sessionToolbar?.SetMediaPath(frame, gpu, fallback, hardwareDecoded, runtimeFallback);
                if (_smoke?.BitmapProbeStatistics == true && statisticsProbe is null)
                {
                    OpenStatistics(expandPerformance: true);
                    statisticsProbe = _statisticsWindow;
                }
                UpdateDisplayWindows(frame, gpu);
                if (_displaySession is not { Ready: false })
                {
                    FinishReconnectView(resumed: true);
                    RestoreReconnectDisplays();
                }
                if (videoSettingsTest)
                {
                    videoSettingsProbe ??= ProbeVideoSettings(frame);
                    if (probeRequest is { } sample && frame.VideoGeneration >= sample.Settings.Generation)
                    {
                        if (!gpu || receivedAt < sample.Started || frame.Codec != MediaCodec.H264 ||
                            frame.Width != sample.Width || frame.Height != sample.Height ||
                            _videoSettingsSession is not { Pending: false } model || model.Current != sample.Settings)
                            throw new IOException("Video settings probe did not present the requested generation at the original size");
                        Console.WriteLine(FormattableString.Invariant(
                            $"video_settings_probe generation={frame.VideoGeneration} size={frame.Width}x{frame.Height} bitrate={sample.Settings.Bitrate} idle_window_frames={sample.IdleFrames} request_to_present_ms={Stopwatch.GetElapsedTime(sample.Started, presentedAt).TotalMilliseconds:F2}"));
                        videoSettingsProbePassed = true;
                        cancellation.Cancel();
                    }
                }
                else if (autoRecoveryTest)
                {
                    switch (transport)
                    {
                        case "TCP/TLS":
                        {
                            if (recoveryTcpFrames++ == 0) firstRecoveryTcpFrame = Stopwatch.GetTimestamp();
                            break;
                        }
                        case "UDP":
                        {
                            if (recoveryUdpFrames++ == 0 && recoveryTcpFrames > 0)
                                recoveryFrameIntervalMs = Stopwatch.GetElapsedTime(firstRecoveryTcpFrame).TotalMilliseconds;
                            break;
                        }
                    }

                    if (recoveryTcpFrames >= 5 && recoveryUdpFrames >= 5 && Interlocked.Read(ref heartbeatReplies) >= 2)
                        cancellation.Cancel();
                }
                else if (_smoke is not null && !_smoke.ReconnectTest && !_smoke.IdleSessionTest && !_smoke.IdleRepaintTest && !_smoke.FixedMediaBudget &&
                    (bitmapProbe?.Complete ?? count >= _smoke.Frames) && !_smoke.CloseWhileStreaming) cancellation.Cancel();
                }
                catch (Exception error) { Failed("ui-state", "viewer-update", error); cancellation.Cancel(); }
            }
            if (Dispatcher.CheckAccess()) Update(); else Dispatcher.BeginInvoke(Update);
        }
        int bitmapSubmitPending = 0;
        Action submitBitmap = () =>
        {
            Interlocked.Exchange(ref bitmapSubmitPending, 0);
            SubmitDecodedFrame();
        };
        void QueueBitmapSubmit()
        {
            // Keep at most one queued notification. The dispatcher takes the newest decoded frame.
            if (Interlocked.Exchange(ref bitmapSubmitPending, 1) == 0)
                _ = Dispatcher.InvokeAsync(submitBitmap, System.Windows.Threading.DispatcherPriority.Render, cancellation.Token);
        }
        void RestorePendingBitmap()
        {
            if (image.IsVisible && WindowState != WindowState.Minimized && decoded.Depth != 0) QueueBitmapSubmit();
        }
        var independentPaused = new HashSet<DisplayWindow>();
        long videoPauseSequence = 0;
        long acknowledgedVideoPause = 0;
        void UpdateVideoPause()
        {
            if (_updateVideoPause is null || !connection.SupportsVideoPause || cancellation.IsCancellationRequested) return;
            independentPaused.RemoveWhere(view => view.IndependentStop is null || !view.IndependentFrame || view.Closing);
            foreach (var view in _displayWindows)
            {
                if (!view.IndependentFrame || view.IndependentStop is null || view.Closing) continue;
                bool hidden = view.Window.WindowState == WindowState.Minimized;
                if (hidden ? independentPaused.Add(view) : independentPaused.Remove(view))
                    SendVideoPause(hidden, view.Region.DisplayId, view.Region.Generation);
            }
            bool paused = WindowState == WindowState.Minimized &&
                !_displayWindows.Any(view => !view.Closing && !view.IndependentOnly && !view.IndependentFrame &&
                    view.Window.IsVisible && view.Window.WindowState != WindowState.Minimized);
            if (videoPaused == paused) return;
            Volatile.Write(ref videoPaused, paused);
            if (paused)
            {
                keyRecovery.Reset();
                Interlocked.Exchange(ref lastPresentation, 0);
            }
            videoResumeRequestedAt = paused ? 0 : Stopwatch.GetTimestamp();
            if (paused)
                while (decoded.TryRead(out var obsolete)) obsolete.Frame.Dispose();
            _audioPlaybackClock?.SetVideoPaused(paused);
            SendVideoPause(paused);
        }
        void SendVideoPause(bool paused, string? displayId = null, long displayGeneration = 0)
        {
            long revision = Interlocked.Increment(ref videoPauseSequence);
            if (displayId is null && DiagnosticLogSetting.Viewer.Detailed)
                ViewerSessionLog.Record($"video_pause requested={paused} revision={revision} video_rx_bytes={Interlocked.Read(ref videoReceivedBytes)}",
                    correlationId: diagnosticId);
            if (!_outgoing.TryWrite(VideoPauseProtocol.Change(revision, paused, displayId, displayGeneration)))
                cancellation.Cancel();
        }
        void BitmapWindowStateChanged(object? sender, EventArgs args)
        {
            UpdateVideoPause();
            RestorePendingBitmap();
        }
        void BitmapVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => RestorePendingBitmap();
        void RenderPendingBitmap(object? sender, EventArgs args) => SubmitDecodedFrame();
        void SubmitDecodedFrame()
        {
            if (cancellation.IsCancellationRequested || !image.IsVisible || WindowState == WindowState.Minimized) return;
            try
            {
            if (!decoded.TryRead(out var submission)) return;
            var frame = submission.Frame;
            try
            {
                if(!AcceptVideoFrame(frame.Frame)){Interlocked.Increment(ref skipped);return;}
                InjectPipelineFault("cpu-submit");
                double submitMilliseconds = cpu.Submit(frame);
                bitmapProbe?.Record(frame, connection.Video.TransportName, submission.ReceivedAt, submitMilliseconds, image.Source as System.Windows.Media.Imaging.BitmapSource);
                metrics.Add("render_submit", submitMilliseconds);
            }
            finally
            {
                if (!cpu.IsRetaining(frame)) frame.Dispose();
            }
            if(!_viewportInputReady)ApplyViewport(); metrics.Add("decode", frame.DecodeMilliseconds);
            if (frame.Timing.ConversionMs > 0) metrics.Add("decode_color_conversion", frame.Timing.ConversionMs);
            metrics.Add("readback", frame.Timing.ReadbackMs); metrics.Add("decode_to_render_submit", Stopwatch.GetElapsedTime(frame.DecodedAt).TotalMilliseconds);
            metrics.Add("video_submit_latency", Stopwatch.GetElapsedTime(submission.ReceivedAt).TotalMilliseconds);
            Presented(false, frame.Frame, frame.DecodeMilliseconds, transport: submission.Transport,
                receivedAt: submission.ReceivedAt, hardwareDecoded: frame.HardwareDecoded);
            if (!_lockedConsoleInput && ThumbnailFrame is { } thumbnail)
            {
                ThumbnailFrame = null;
                thumbnail(frame);
            }
            if (budgetComplete && decoded.Depth == 0) cancellation.Cancel();
            }
            catch (Exception error) { Failed("cpu-render", "cpu-submit", error); cancellation.Cancel(); }
        }
        StateChanged += BitmapWindowStateChanged;
        image.IsVisibleChanged += BitmapVisibilityChanged;
        CompositionTarget.Rendering += RenderPendingBitmap;
        try
        {
            if (codecPreference == VideoCodecPreference.Hevc && !offerHevc)
                throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
            LocalizedText.Bind(status,"Text","Viewer.StatusConnecting");
            using(var connecting=CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token))
            {
                connecting.CancelAfter(TimeSpan.FromSeconds(75));
                try
                {
            if (target.UserName is not null)
            {
                string endpoint = new ConnectionEndpoint(target.Host, target.Port).ToString();
                string trustedPin = previousPin ?? target.Pin;
                if (target.Relay is { } relayRoute && trustedPin.Length != 0 && !relayRoute.MatchesFingerprint(trustedPin))
                    throw new AuthenticationException("The device directory fingerprint differs from the saved Host fingerprint.");
                string? credential = null;
                if (!App.VerificationMode && target.Relay is null)
                {
                    try { credential = PasswordLoginSettings.ReadDeviceCredential(endpoint); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { ViewerSessionLog.Record("device-credential-read-failed", error); }
                }
                async Task<bool> Confirm(string presented, CancellationToken ct)
                {
                    if (_smoke?.SavedUserName is not null) return false;
                    if (target.Relay is { } route && !route.MatchesFingerprint(presented)) return false;
                    if (!await ConfirmPasswordServer(presented, ct)) return false;
                    try { PasswordLoginSettings.SaveServerPin(target.Relay is { } device ? RelayStorageKey(device) : endpoint, presented); }
                    catch (Exception error) when (CredentialError(error)) { ViewerSessionLog.Record("server-pin-save-failed", error); }
                    return true;
                }
                await connection.ConnectWithPassword(target.Host, target.Port, trustedPin,
                    target.UserName, target.Token, Confirm, connecting.Token, reconnectOnly: previousPin is not null,
                    deviceCredential: credential, confirmTakeover: ct => bitmapProbe is null ? ConfirmSessionTakeover(ct) : Task.FromResult(false),
                    confirmRdpTakeover: ct => bitmapProbe is null ? ConfirmSessionTakeover(ct, "Admission.RdpTakeoverBody") : Task.FromResult(false));
                if (!App.VerificationMode && target.Relay is null && connection.IssuedDeviceCredential is { } issued)
                {
                    try { PasswordLoginSettings.SaveDeviceCredential(endpoint, issued); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { ViewerSessionLog.Record("device-credential-save-failed", error); }
                }
            }
            else if(previousPin is not null)await connection.ConnectByPinnedApproval(target.Host,target.Port,previousPin,connecting.Token);
            else if(target.Strict)await connection.Connect(target.Host,target.Port,target.Pin,target.Token,connecting.Token);
            else await connection.ConnectByApproval(target.Host,target.Port,connecting.Token);
            if (codecPreference == VideoCodecPreference.Hevc && !connection.Capabilities.Contains(MediaProtocol.Hevc) ||
                codecPreference == VideoCodecPreference.H264 && !connection.Capabilities.Contains("h264"))
                throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
                }
                catch(OperationCanceledException error)when(!cancellation.IsCancellationRequested)
                {throw new IOException("Timed out waiting for Host connection/approval",error);}
            }
            if (bitmapProbe?.ExpectsRgbDelta == true && !connection.SupportsLosslessRgbDelta)
                throw new InvalidDataException("The bitmap probe requires negotiated RGB delta support");
            if (_smoke?.BitmapProbeFrameRate is int requestedRate)
            {
                var agreed = connection.VideoSettings ?? throw new InvalidDataException("The bitmap probe requires negotiated video settings for --fps");
                Console.WriteLine($"bitmap_probe_rate requested_fps={requestedRate} negotiated_fps={agreed.FramesPerSecond} target_bitrate={agreed.Bitrate}");
            }
            if (_managedComputer) _managedSessionFingerprint = connection.VerifiedFingerprint;
            established=true;connectedAt=Stopwatch.GetTimestamp();onConnected();
            if (videoSettingsTest) cancellation.CancelAfter(TimeSpan.FromSeconds(12));
            if (bitmapProbe is not null) cancellation.CancelAfter(TimeSpan.FromSeconds(45));
            token.Clear();
            var permissionGate = new AccessGate(); permissionGate.Approve(connection.Features); _sessionPermissions = permissionGate; _inputVersion=connection.InputVersion;_inputAuthorized=true;
            if (bitmapProbe is not null)
            {
                _inputAuthorized = false;
                foreach (string feature in SessionCapabilities.All) permissionGate.RevokeFeature(feature);
            }
            _lockedConsoleInput = connection.SupportsLockedConsoleSas;
            if (_lockedConsoleInput) _reconnectCover?.ClearFrame();
            StartDisplaySession(connection);
            ViewerSessionLog.Record($"video_transport={connection.Video.TransportName} key_repair={connection.KeyFrameRepair}",
                correlationId: diagnosticId);
            BeginVideoSettings(connection, connectionPreferences with { RgbLossless = target.RgbLossless, H264444 = target.H264444 },
                initialAutomaticHeight);
            controlTraffic = new(connection.Control, leaveOpen: true, sharedCounters: controlCounters);
            fileTraffic = connection.Data is null ? null : new(connection.Data, sharedCounters: fileCounters);
            var clipboardCounters = new TrafficAccountingCounters();
            clipboardTraffic = connection.ClipboardData is null ? null : new(connection.ClipboardData, sharedCounters: clipboardCounters);
            var audioCounters = new TrafficAccountingCounters();
            audioTraffic = connection.AudioData is null ? null : new(connection.AudioData, sharedCounters: audioCounters);
            if (fileTraffic is not null && bitmapProbe is null)
            {
                await StartFileSession(connection, fileTraffic, cancellation.Token, error =>
                {
                    if (connection.SupportsFileRecovery) initialFileFailure.TrySetResult(error);
                    else Failed("file", "file-read", error);
                });
                if (connection.SupportsFileRecovery) fileFailureWatch = WatchFileFailure();
                if (App.VerificationMode) _fileConnectionForVerification?.Invoke(connection);
            }
            var clipboardOffers = clipboardTraffic is null || bitmapProbe is not null ? null :
                StartRichClipboard(connection,clipboardTraffic,clipboardCounters,permissionGate,cancellation.Token,localRelayFixture);
            StartAudio(connection,audioTraffic,permissionGate,metrics,cancellation.Token);
            _updateVideoPause = UpdateVideoPause;
            UpdateVideoPause();
            _sessionSupportsMicrophone = bitmapProbe is null && connection.SupportsMicrophone;
            _microphoneStatus = _sessionSupportsMicrophone ? "Microphone.Off" : StatusResource(connection.MicrophoneUnavailable);
            _microphoneConnection = connection;
            RefreshMicrophoneMenu();
            long initialCoalescedMoves = _outgoing.CoalescedMoves;
            long initialDroppedPointerMoves = Interlocked.Read(ref _droppedPointerMoves);
            string? AttachmentPaths()
            {
                bool files = _fileClient?.Active == true && permissionGate.Allows(SessionCapabilities.FileTransfer);
                bool clipboard = _richClipboardSession is { Completion.IsCompleted: false, FileFallbackActive: false } &&
                    ClipboardFormats.Granted(permissionGate).Any;
                bool audio = _audioSession is { Completion.IsCompleted: false } && permissionGate.Allows(SessionCapabilities.SystemAudio);
                if (!files && !clipboard && !audio) return null;
                string Label(SessionPath path) => SessionPaths.Label(path, Strings.Get("Viewer.PathDirect"), includeTransport: true);
                return Strings.Format("Viewer.AttachmentPaths", files ? Label(connection.FilePath) : "—",
                    clipboard ? Label(connection.ClipboardPath) : "—", audio ? Label(connection.AudioPath) : "—");
            }
            ViewerAudioStatistics? AudioStatistics()
            {
                if (_audioSession is not { Completion.IsCompleted: false } sound) return null;
                var udp = connection.AudioUsesDatagrams ? connection.AudioDatagrams?.ReadStatistics() : null;
                string protocol = udp is not null ? "QUIC Datagram" :
                    connection.AudioRecoveryCount == 0 && connection.AudioUsesQuic ? "QUIC Stream" : "TCP/TLS";
                return new(sound, connection.SystemAudioOpusBitrate == 0 ? "PCM" : "Opus", protocol,
                    sound.PayloadBytes, sound.Packets, sound.PlcFrames, sound.FecFrames, sound.LateFrames,
                    sound.BufferedFrames * 1000d / AudioProtocol.Rate + (udp?.BufferedMs ?? 0),
                    sound.DeviceRecoveries, connection.AudioRecoveryCount, udp, connection.HostAudioQueue);
            }
            BeginStatistics(() =>
            {
                string transport = connection.Video.TransportName;
                return new(metrics.Snapshot(decoded.Dropped+Interlocked.Read(ref skipped),decoded.Depth),(long)Volatile.Read(ref receivedFrames),Interlocked.Read(ref gpuFrames),Interlocked.Read(ref cpuFrames),Interlocked.Read(ref readbackBytes),Volatile.Read(ref rendererGenerations),transport,connection.VideoFallback,connection.ReadVideoNetworkStatistics(),connection.HostVideoQueue,_outgoing.Depth,_outgoing.CoalescedMoves-initialCoalescedMoves,connection.VideoTransportRevision,Interlocked.Read(ref _droppedPointerMoves)-initialDroppedPointerMoves,(int)Volatile.Read(ref _viewportVideoWidth),(int)Volatile.Read(ref _viewportVideoHeight),(SessionPaths?)connection.ReadSessionPaths(),AttachmentPaths(),AudioStatistics(),KeyframeRequests: Volatile.Read(ref keyframeRequests));
            }, new(connection.DirectControlEndpoint?.ToString() ?? SessionEndpoint, DateTimeOffset.UtcNow,
                    DiagnosticCorrelation.Current, (string)(target.UserName is null ? Strings.Get("Viewer.AuthModeApproval") : Strings.Get("Viewer.AuthModePassword")),
                    connection.InputVersion, connection.DisplayVersion, connection.VideoVersion, (string[])[.. connection.Features]));
            SessionPaths? observedPaths = null;
            _toolbarStatisticsSource = () =>
            {
                string transport = connection.Video.TransportName;
                var paths = connection.ReadSessionPaths();
                if (paths != observedPaths)
                {
                    observedPaths = paths;
                    ViewerSessionLog.Record(FormattableString.Invariant(
                        $"adaptive_path requested={target.Network} fallback={connection.VideoFallback ?? "none"} after_connect_ms={Stopwatch.GetElapsedTime(connectedAt).TotalMilliseconds:F0} video_path={paths.Video} control_path={paths.Control}"),
                        correlationId: diagnosticId);
                }
                return new(metrics.ReadCounters(), transport, connection.VideoTransportRevision,
                    Volatile.Read(ref latestControlRtt), (SessionPaths?)paths, AttachmentPaths());
            };

            void RequestKeyFrame()
            {
                if (!ReferenceEquals(_session, cancellation) || cancellation.IsCancellationRequested) return;
                Interlocked.Increment(ref keyframeRequests);
                if (!_outgoing.Writer.TryWrite(new Packet("keyframe-v2", ++_sequence))) cancellation.Cancel();
            }

            long? lastManualRefresh = null;
            void RequestManualRefresh()
            {
                long now = Stopwatch.GetTimestamp();
                if (lastManualRefresh is long last && Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromSeconds(1)) return;
                lastManualRefresh = now;
                RequestKeyFrame();
            }

            LocalizedText.Bind(status,"Text","Viewer.StatusAuthorized");
            ShowConnectedView(true);
            _sessionToolbar?.SetScreenRefresh(RequestManualRefresh);
            if(target.FullScreen&&!_fullScreen)ToggleFullScreen();
            if(previousPin is not null)_outgoing.TryWrite(new("keyframe-v2",++_sequence));
            heartbeat = new() { Interval = TimeSpan.FromSeconds(5) };
            heartbeat.Tick += (_, _) =>
            {
                if (cancellation.IsCancellationRequested) { heartbeat.Stop(); return; }
                var ping=new Packet("ping-v2",++_sequence,QueryVideoQueue:true);roundTrip.Sent(ping.Sequence);if (!_outgoing.Writer.TryWrite(ping)) cancellation.Cancel();
            };
            heartbeat.Start();
            if (_smoke is null && !App.VerificationMode)
            {
                routeHeartbeat = new() { Interval = TimeSpan.FromMilliseconds(250) };
                routeHeartbeat.Tick += (_, _) =>
                {
                    if (cancellation.IsCancellationRequested || Volatile.Read(ref receivedFrames) == 0) return;
                    var action = networkProbe.Poll();
                    if (action == NetworkProbeAction.Reconnect)
                    {
                        Failed("control", "control-read", new IOException("Host did not respond after the local network changed"));
                        routeHeartbeat.Stop();
                        return;
                    }
                    if (action != NetworkProbeAction.Ping)
                    {
                        bool enabled = !videoPaused && IsVisible && WindowState != WindowState.Minimized &&
                            !networkProbe.ChangePending && Volatile.Read(ref firstFrameLogged) != 0;
                        if (enabled)
                        {
                            if (connection.Video.TransportName == "UDP" && keyRecovery.TryRequest(timer: true))
                                RequestKeyFrame();
                            connection.PollVideoBootstrap();
                            if (_qualityRecovery.Active) PumpQualityRecovery(metrics.ReadCounters().ElapsedSeconds);
                        }
                        long received = Volatile.Read(ref receivedFrames);
                        long shown = Interlocked.Read(ref gpuFrames) + Interlocked.Read(ref cpuFrames);
                        var decision = stall.Poll(Environment.TickCount64, enabled, received, shown,
                            Interlocked.Read(ref inputPackets), _sequence + 1);
                        if (decision == VideoStallAction.None) return;
                        if (decision != VideoStallAction.Healthy)
                            ViewerSessionLog.Record($"weak_network action={decision} {stall.Report(received, shown)} transport={connection.Video.TransportName}",
                                correlationId: diagnosticId);
                        switch (decision)
                        {
                            case VideoStallAction.Probe:
                                if (!_outgoing.TryWrite(new Packet("ping-v2", ++_sequence, QueryVideoQueue: true,
                                    Text: connection.CanRebindVideo ? TcpVideoRebindProtocol.Capability : null)))
                                    stall.CancelProbe();
                                break;
                            case VideoStallAction.Refresh:
                                if (keyRecovery.Pending && !keyRecovery.TryRequest()) break;
                                // A full queue must not disconnect a session just for an optional refresh.
                                if (_outgoing.TryWrite(new Packet("keyframe-v2", ++_sequence)))
                                    Interlocked.Increment(ref keyframeRequests);
                                break;
                            case VideoStallAction.SlowReply:
                                ReduceVideoAfterStall(metrics.ReadCounters().ElapsedSeconds);
                                break;
                            case VideoStallAction.Rebind:
                                if (connection.BeginVideoRebind(_sequence + 1) &&
                                    !_outgoing.TryWrite(new Packet("keyframe-v2", ++_sequence, Text: TcpVideoRebindProtocol.Capability)))
                                    Failed("media", "media-read", new VideoStallException());
                                break;
                            case VideoStallAction.Reconnect:
                                routeHeartbeat.Stop();
                                Failed("control", "control-read", new VideoStallException());
                                break;
                        }
                        return;
                    }
                    stall.CancelProbe();
                    var ping = new Packet("ping-v2", ++_sequence, QueryVideoQueue: true);
                    networkProbe.Sent(ping.Sequence);
                    roundTrip.Sent(ping.Sequence);
                    if (!_outgoing.Writer.TryWrite(ping))
                    {
                        Failed("control", "control-write", new IOException("Could not queue the network recovery probe"));
                        routeHeartbeat.Stop();
                    }
                };
                NetworkChange.NetworkAddressChanged += NetworkChanged;
                NetworkChange.NetworkAvailabilityChanged += NetworkChanged;
                routeHeartbeat.Start();
            }
        negotiated444 = connection.Capabilities.Contains("h264-444");
        if (_smoke?.BitmapProbeCodec == MediaCodec.H264444)
        {
            Console.WriteLine($"bitmap_probe_444 six_threads={connection.SupportsH264444SixThreads}");
            if (_smoke.BitmapProbeChromaShortGop)
                Console.WriteLine($"bitmap_probe_444_short_gop enabled={connection.SupportsH264444ShortGop}");
        }
        if (negotiated444 || !connection.Capabilities.Contains("h264")) preferGpu = false;
        if (preferGpu)
        {
            try
            {
                _nativeView = new() { PointerRegionChanged = RefreshPointerPresentation, LocalPointerOverlay = (x,y) => IsLocalPointer(x,y), Input = Send, RichInput = _inputVersion==2?SendRich:null, PointerMove = SendPointerMove, PreparePointerAction = PreparePointerModifiers, LetWindowsHandleKey = LetWindowsHandleKey, InputBacklogExceeded = ()=>cancellation.Cancel(), InputFocusLost = ReleaseHeldInputs, InputCaptureLost = ReleaseMouseButtons, RenderInvalidated = () => repaintSignal.Set() }; videoPanel.Children.Add(_nativeView); _nativeView.SetViewport(CurrentViewport);renderPanel.UpdateLayout();
                _gpuViewportActive=true;hwnd = _nativeView.Handle; if (hwnd == 0) throw new InvalidOperationException("Render child HWND not available");
                image.Visibility = Visibility.Collapsed;
            }
            catch (Exception e)
            {
                if (_smoke is null) ViewerSessionLog.Record("gpu-recovery stage=gpu-child-init", e);
                preferGpu=false;_gpuViewportActive=false;
                if(_nativeView is not null){videoPanel.Children.Remove(_nativeView);try{_nativeView.Dispose();}catch(Exception cleanup){ViewerSessionLog.Record("gpu-child-cleanup",cleanup);}_nativeView=null;}
                image.Visibility=Visibility.Visible;LocalizedText.Bind(status,"Text",()=>Strings.Get("Viewer.GpuUnavailable")+e.Message);
            }
        }
        BeginRemotePointerSync(connection.SupportsPointerSync, cpu, connection.DiagnosticSessionId);
        RefreshPointerPresentation();
        FocusRemoteSurface();

            void ObserveQueue(Packet packet, double elapsed)
            {
                bool input = packet.Kind is "input" or "input-v2";
                if (input) Interlocked.Increment(ref inputPackets);
                metrics.Add(input ? "input_queue" : "control_queue", elapsed);
            }
            var writer = Task.Run(() => Observe(async () =>
            {
                await foreach (var packet in _outgoing.Reader.ReadAllAsync(cancellation.Token, ObserveQueue))
                    if (connection.SupportsControlFallback) await connection.WriteControl(packet, cancellation.Token);
                    else await Wire.Write(controlTraffic, packet, cancellation.Token);
            }, "control-write", "control-write"));
            Task recoveryProbe = Task.CompletedTask;
            Task audioRecovery = Task.CompletedTask;
            _independentDisplayClient = connection;
            _independentDisplayClock = Stopwatch.GetTimestamp();
            var control = Task.Run(() => Observe(async () =>
            {
                while (true)
                {
                    var packet = await (connection.SupportsControlFallback
                        ? connection.ReadControl(cancellation.Token) : SessionControl.Read(controlTraffic, cancellation.Token));
                    if(ConnectionRecovery.IsExplicitEnd(packet))throw new RemoteSessionEndedException(packet.EndReason);
                    switch (packet.Kind)
                    {
                        case DisplayVideoChannel.OfferKind or DisplayVideoChannel.UnavailableKind:
                            _ = Dispatcher.InvokeAsync(() => ReceiveIndependentDisplay(connection, packet, cancellation.Token));
                            continue;
                        case MicrophoneControl.Offer or MicrophoneControl.Status:
                        {
                            long request = Interlocked.Read(ref _microphoneReplySequence);
                            if (!MicrophoneControl.IsReply(packet, request, connection.SupportsMicrophone,
                                    connection.MicrophoneUnavailable is not null))
                                continue;
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                if (ReferenceEquals(_microphoneConnection, connection)) HandleMicrophoneReply(packet);
                            });
                            continue;
                        }
                        case TcpVideoRebindProtocol.Offer:
                            await connection.RebindVideo(packet, cancellation.Token);
                            ViewerSessionLog.Record("video_rebind attached", correlationId: diagnosticId);
                            break;
                        case "pong-v2":
                        {
                            Interlocked.Increment(ref heartbeatReplies);
                            long written = 0;
                            bool sampled = connection.CanRebindVideo && long.TryParse(packet.Text,
                                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out written);
                            bool validPong = packet == new Packet("pong-v2", packet.Sequence, Text: sampled ? packet.Text : null, QuicSend: packet.QuicSend,
                                VideoQueue: packet.VideoQueue, VideoFallbackReason: packet.VideoFallbackReason, AudioSendQueue: packet.AudioSendQueue);
                            if (validPong && stall.Acknowledge(packet.Sequence, Environment.TickCount64, packet.VideoQueue is { Depth: > 0 },
                                sampled && written > Interlocked.Read(ref lastVideoReceived)))
                                continue;
                            if (roundTrip.Reply(packet.Sequence) is { } rtt)
                            {
                                connection.ObserveControlPong(packet);
                                if (validPong) networkProbe.Acknowledge(packet.Sequence);
                                metrics.Add("control_rtt", rtt);
                                Volatile.Write(ref latestControlRtt, rtt);
                                var counters=metrics.ReadCounters();
                                var network = connection.ReadVideoNetworkStatistics();
                                if (_smoke?.GatewayProbe == true && network is { Quic: { } pathStats })
                                    Console.WriteLine($"gateway_native utc_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} revision={connection.VideoTransportRevision} rx={pathStats.ReceivedPackets} reordered={pathStats.ReorderedPackets} drops={pathStats.ReceiverQueueDrops} host_tx={network?.HostSend?.SentPackets} host_drops={network?.HostSend?.VideoQueueDrops}");
                                var quality=new ConnectionQualitySample(counters.ElapsedSeconds,rtt,Volatile.Read(ref receivedFrames),counters.ApplicationBytes,
                                    decoded.Dropped+Interlocked.Read(ref skipped),connection.VideoTransportRevision,connection.HostVideoQueue,network?.HostSend,
                                    UsesDatagramVideo: network is not null);
                                _ = Dispatcher.BeginInvoke(() =>
                                {
                                    if (!ReferenceEquals(_session, cancellation) || cancellation.IsCancellationRequested) return;
                                    if (!videoSettingsTest && !videoPaused) ObserveAutomaticVideoQuality(quality);
                                    ObserveMicrophoneQuality(rtt);
                                });
                            }
                            continue;
                        }
                        case ClipboardRecoveryProtocol.OfferKind:
                        {
                            if (!connection.AcceptClipboardRecoveryOffer(packet))
                                throw new InvalidDataException("Unexpected clipboard recovery offer");
                            if (ClipboardFormats.Granted(permissionGate).Any) clipboardOffers?.TryWrite(packet);
                            continue;
                        }
                        case AudioRecoveryProtocol.OfferKind:
                        {
                            if (connection.SupportsAudioRecovery && audioRecovery.IsCompleted &&
                                AudioRecoveryProtocol.IsOffer(packet, 0) && permissionGate.Allows(SessionCapabilities.SystemAudio))
                                audioRecovery = RecoverAudio(connection, packet, permissionGate, audioCounters, metrics, cancellation.Token);
                            continue;
                        }
                        case FileRecoveryProtocol.OfferKind:
                        {
                            if (!connection.SupportsFileRecovery || !FileRecoveryProtocol.IsOffer(packet) ||
                                Interlocked.Exchange(ref fileOfferReceived, 1) != 0)
                                throw new InvalidDataException("Unexpected file recovery offer");
                            if (permissionGate.Allows(SessionCapabilities.FileTransfer))
                            {
                                fileRecovery = Observe(() => Dispatcher.InvokeAsync(async () =>
                                {
                                    var replacement = await connection.ReattachFile(packet, cancellation.Token);
                                    cancellation.Token.ThrowIfCancellationRequested();
                                    _fileClient?.RetireTransportForRecovery();
                                    _pendingClipboardCopy = null;
                                    _activeClipboardCopy?.Cancel();
                                    if (_automaticClipboardCopy is { } copy) await copy;
                                    _fileClipboardTransfer = null;
                                    await EndFileSession(connection);
                                    cancellation.Token.ThrowIfCancellationRequested();
                                    fileTraffic = new(replacement, sharedCounters: fileCounters);
                                    await StartFileSession(connection, fileTraffic, cancellation.Token, error => Failed("file", "file-read", error));
                                    fileRecovered.TrySetResult();
                                }).Task.Unwrap(), "file", "file-read");
                            }
                            continue;
                        }
                        case QuicRecoveryProtocol.OfferKind or QuicRecoveryProtocol.IceOfferKind:
                        {
                            if (!connection.SupportsQuicRecovery || !recoveryProbe.IsCompletedSuccessfully)
                                throw new InvalidDataException("Unexpected QUIC recovery offer");
                            recoveryProbe = Task.Run(() => Observe(async () =>
                            {
                                var result = await connection.ProbeQuicRecovery(packet, cancellation.Token, description =>
                                {
                                    if (!_outgoing.TryWrite(description)) throw new IOException("ICE recovery description could not be queued");
                                });
                                if (!_outgoing.TryWrite(result)) throw new IOException("QUIC recovery result could not be queued");
                            }, "media", "quic-recovery"));
                            continue;
                        }
                    }

                    if (VideoSettingsProtocol.IsState(packet.Kind))
                    {
                        if (ReceiveVideoSettings(packet, cancellation.Token))
                            _ = Dispatcher.BeginInvoke((Action)RequestKeyFrame);
                        continue;
                    }
                    switch (packet.Kind)
                    {
                        case VideoEncoderStatusProtocol.Kind:
                        {
                            if (!VideoEncoderStatusProtocol.Valid(packet))
                                throw new InvalidDataException("Invalid video encoder status");
                            var encoder = packet.EncoderStatus!.Value;
                            if (_smoke?.BitmapProbeFrameRate is not null)
                                Console.WriteLine($"bitmap_probe_encoder sequence={packet.Sequence} rate_limit_fps={encoder.FrameRateLimit} software_pacing_limited={encoder.SoftwarePacingLimited} bitrate_pacing_limited={encoder.BitratePacingLimited}");
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                if (ReferenceEquals(_session, cancellation) && !cancellation.IsCancellationRequested)
                                    _sessionToolbar?.SetEncoderStatus(packet.Sequence, encoder);
                            });
                            continue;
                        }
                        case PointerProtocol.UpdateKind:
                        {
                            if (!connection.SupportsPointerSync || !PointerProtocol.ValidPacket(packet, connection.DisplayVersion != 0))
                            {
                                ViewerSessionLog.Cursor(connection.DiagnosticSessionId, "reject", detail: "reason=invalid_pointer_packet");
                                throw new InvalidDataException("Unnegotiated or malformed pointer update");
                            }
                            var pointerUpdate = packet.Pointer!;
                            ViewerSessionLog.Cursor(connection.DiagnosticSessionId, "receive", pointerUpdate);
                            byte[] rawShape = [];
                            if (pointerUpdate.Mode == RemoteCursorMode.Shape)
                            {
                                try { rawShape = PointerProtocol.ExpandShape(pointerUpdate, connection.DisplayVersion != 0); }
                                catch (InvalidDataException error)
                                {
                                    ViewerSessionLog.Cursor(connection.DiagnosticSessionId, "fallback", pointerUpdate,
                                        "reason=shape_decode effective_mode=Default", error);
                                    pointerUpdate = new RemotePointerUpdate(RemoteCursorMode.Default, DisplayGeneration: pointerUpdate.DisplayGeneration);
                                }
                            }
                            _pointerUpdateForVerification?.Invoke(pointerUpdate);
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                if (ReferenceEquals(_session, cancellation) && !cancellation.IsCancellationRequested)
                                    ApplySyncedPointerOnUi(pointerUpdate, rawShape);
                            }, System.Windows.Threading.DispatcherPriority.Send);
                            continue;
                        }
                    }

                    if (packet == new Packet("desktop-paused-v2"))
                    {
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (!ReferenceEquals(_session, cancellation) || cancellation.IsCancellationRequested) return;
                            ReleaseHeldInputs();
                            ResetSyncedPointerToDefault();
                        });
                        continue;
                    }
                    if (packet == new Packet("desktop-resumed-v2")) continue;
                    switch (packet.Kind)
                    {
                        case "display-state-v2" or "display-topology-v2":
                        {
                            if(_displaySession is null||packet.DisplayState is null||packet!=new Packet(packet.Kind,DisplayState:packet.DisplayState))throw new InvalidDataException("Unnegotiated or malformed display update");
                            if(packet.Kind=="display-topology-v2")
                            {
                                if(connection.DisplayVersion!=DisplayProtocol.TopologyVersion)throw new InvalidDataException("Unnegotiated topology update");_displaySession.ReceiveTopology(packet.DisplayState);
                                _=Dispatcher.BeginInvoke(()=>{if(ReferenceEquals(_session,cancellation)&&!cancellation.IsCancellationRequested)ApplyDisplayTopology(packet.DisplayState,cpu);});
                            }
                            else
                            {
                                _displaySession.Receive(packet.DisplayState);
                                _ = Dispatcher.BeginInvoke(()=>{
                                    if(!ReferenceEquals(_session,cancellation)||cancellation.IsCancellationRequested||_displaySession?.Generation!=packet.DisplayState.Generation)return;
                                    RefreshRemoteCursorDpi();
                                    if(connection.DisplayVersion==DisplayProtocol.TopologyVersion)ApplyDisplayTopology(packet.DisplayState,cpu);
                                    else{RefreshDisplayMenu();if(!_outgoing.TryWrite(new("keyframe-v2",++_sequence)))cancellation.Cancel();}
                                });
                            }

                            break;
                        }
                        case VideoPauseProtocol.Acknowledgement when connection.SupportsVideoPause:
                        {
                            if (!VideoPauseProtocol.ValidResponse(packet) ||
                                packet.Sequence <= acknowledgedVideoPause || packet.Sequence > Volatile.Read(ref videoPauseSequence))
                                throw new InvalidDataException("Invalid video pause acknowledgement");
                            acknowledgedVideoPause = packet.Sequence;
                            if (packet.DisplayId is null && DiagnosticLogSetting.Viewer.Detailed)
                                ViewerSessionLog.Record($"video_pause acknowledged={packet.Up} revision={packet.Sequence} video_rx_bytes={Interlocked.Read(ref videoReceivedBytes)}",
                                    correlationId: diagnosticId);
                            _videoPauseAcknowledgedForVerification?.Invoke(packet.Up);
                            break;
                        }
                        case "component-unavailable-v5" when packet.Features is [var feature] && connection.Features.Contains(feature):
                            permissionGate.RevokeFeature(feature);
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                if (!ReferenceEquals(_sessionPermissions, permissionGate)) return;
                                if(SessionCapabilities.IsClipboard(feature)){StopFileClipboard();SessionCapabilities.RevokeClipboard(permissionGate);_richClipboardSession?.Stop();}
                                else switch (feature)
                                {
                                    case SessionCapabilities.FileTransfer:
                                        StopFileClipboard();_fileQueue?.Interrupt();
                                        break;
                                    case SessionCapabilities.SystemAudio:
                                        _audioSession?.Stop();RefreshAudioToolbar();
                                        break;
                                }
                                LocalizedText.Bind(status,"Text","Session.ComponentUnavailable");
                            });
                            break;
                        default:
                            throw new InvalidDataException("Unexpected control response");
                    }
                }
            }, "control-read", "control-read"));
            var receiver = Task.Factory.StartNew(() =>
            {
                void KeyFrame() => Dispatcher.BeginInvoke((Action)RequestKeyFrame);
                bool hevcRejected = false;
                long hevcPendingSince = 0;
                void RejectHevc(string reason)
                {
                    if (codecPreference == VideoCodecPreference.Hevc)
                        throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
                    if (hevcRejected) return;
                    hevcRejected = true;
                    Diagnostic($"HEVC decode fallback to H.264: {reason}");
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!_outgoing.Writer.TryWrite(new Packet("keyframe-v2", ++_sequence, Hevc: true)))
                            cancellation.Cancel();
                    });
                }

                void TrackHevcOutput(MediaFrame frame, bool decoded)
                {
                    if (frame.Codec != MediaCodec.Hevc || decoded) hevcPendingSince = 0;
                    else if (hevcPendingSince == 0) hevcPendingSince = Stopwatch.GetTimestamp();
                }
                connection.MissingVideoTailDetected = () =>
                {
                    if (!keyRecovery.Pending || keyRecovery.TryRequest()) KeyFrame();
                };
                void Diagnostic(string message) => Dispatcher.BeginInvoke(() => {if(ReferenceEquals(_session,cancellation)&&!cancellation.IsCancellationRequested)status.Text = message;});
                bool detailedMetrics = DiagnosticLogSetting.Viewer.Detailed;
                MediaDecoder CreateDecoder(bool preferHardware)
                {
                    var result = new MediaDecoder(KeyFrame, Diagnostic, preferHardware, highChroma,
                        cancellation.Token, losslessRgbDelta: connection.SupportsLosslessRgbDelta,
                        allowChromaSixThreads: connection.SupportsH264444SixThreads, chromaShortGop: connection.SupportsH264444ShortGop) { Recovery = keyRecovery };
                    if (_chromaStageTimingForVerification || detailedMetrics)
                        result.EnableChromaStageTiming();
                    return result;
                }
                MediaDecoder decoder = CreateDecoder(_smoke?.HardwareDecode ?? !softwareDecode);
                D3D11Renderer? renderer = null;
                var sharedGpuMetrics = detailedMetrics || _sharedGpuMetricsForVerification is not null
                    ? new SharedGpuDisplayMetrics(report =>
                    {
                        _sharedGpuMetricsForVerification?.Invoke(report);
                        if (detailedMetrics) ViewerSessionLog.Record(report, correlationId: diagnosticId);
                    }) : null;
                using var gpuOutputs = new DisplayGpuOutput(action => Dispatcher.BeginInvoke(action), _displayGpuOutputForVerification);
                DecodedSurface? retained = null; Task<MediaFrame>? pendingRead = null; Task? ioNotification = null;
                bool retainedSubmitted = false;
                long retainedReceivedAt = 0;
                string? retainedTransport = null;
                using var ioReady = new AutoResetEvent(false);
                WaitHandle[] wake = [ioReady, repaintSignal, cancellation.Token.WaitHandle];
                void BudgetReached()
                {
                    if (_smoke?.FixedMediaBudget != true || receivedFrames < _smoke.Frames) return;
                    Dispatcher.BeginInvoke(() => { budgetComplete = true; if (decoded.Depth == 0) cancellation.Cancel(); });
                    cancellation.Token.WaitHandle.WaitOne();
                }
                int generation = -1, retries = 0, lastRendererResizes = 0; bool gpu = preferGpu; bool simulatedGap = false;
                bool reportedOcclusion = false;
                string stage = "media-read";
                void SubmitRetainedFrame(DecodedSurface surface, ViewportOptions viewport, D3D11Renderer output)
                {
                    retainedSubmitted = true;
                    var frame = surface.Frame;
                    if (frame.VideoGeneration > lastTimedGpuVideoGeneration)
                    {
                        metrics.Add("gpu_generation_first_draw", output.Timing.DrawMs);
                        metrics.Add("gpu_generation_first_present", output.Timing.PresentMs);
                    }
                    if (!connection.SupportsPointerSync)
                        _nativeView!.SetHostPointer(CaptureMetadataCodec.UsesHostPointer(frame.Metadata), surface.Metadata);
                    metrics.Add("video_submit_latency", Stopwatch.GetElapsedTime(retainedReceivedAt).TotalMilliseconds);
                    Presented(true, frame, surface.DecodeMilliseconds, viewport, retainedTransport, retainedReceivedAt, hardwareDecoded: true);
                }
                void CollectRenderState()
                {
                    if (renderer is null) return;
                    var timing = renderer.Timing;
                    hiddenPresents += timing.Hidden - lastHidden; occludedPresents += timing.Occluded - lastOccluded; busyPresents += timing.Busy - lastBusy;
                    lastHidden = timing.Hidden; lastOccluded = timing.Occluded; lastBusy = timing.Busy;
                    int sizes = checked((int)timing.Resizes); resizeCount += sizes - lastRendererResizes; lastRendererResizes = sizes;
                    if (!reportedOcclusion && timing.Occluded > 0)
                    {
                        reportedOcclusion = true;
                        if (_smoke is null) ViewerSessionLog.Record("gpu-occluded");
                        Diagnostic("GPU output occluded; waiting for visibility without rebuilding the device");
                        string details = "render_environment=" + renderer.Diagnostics();
                        if (_smoke is not null) Console.WriteLine(details); else Debug.WriteLine(details);
                    }
                }
                void RecoverGpu(Exception error)
                {
                    if (_smoke is null) ViewerSessionLog.Record("gpu-recovery stage=" + stage, error);
                    gpuOutputs.Reset();
                    sharedGpuMetrics?.Flush();
                    retained?.Dispose(); retained = null; renderer?.Dispose(); renderer = null; decoder.Dispose();
                    bool lost = error.HResult is unchecked((int)0x887A0005) or unchecked((int)0x887A0007) or unchecked((int)0x887A0026);
                    if (lost && retries++ < 2) { Diagnostic("GPU device lost; recreating decoder and swapchain"); decoder = CreateDecoder(preferHardware: true); generation = -1; KeyFrame(); return; }
                    if (_smoke?.RequireGpu == true) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                    gpu = false; decoder = CreateDecoder(preferHardware: false); KeyFrame();
                    Dispatcher.BeginInvoke(() => { if(!ReferenceEquals(_session,cancellation)||cancellation.IsCancellationRequested)return; _displayGpuRepaint=null; CloseDisplayWindows(clearFrame: true); _gpuViewportActive=false;if (_nativeView is not null) _nativeView.Visibility = Visibility.Collapsed; image.Visibility = Visibility.Visible; RefreshPointerPresentation(); FocusRemoteSurface(); LocalizedText.Bind(status,"Text",()=>Strings.Get("Viewer.CpuFallback") + error.Message); });
                }
                try
                {
                    var nativePointer = new CaptureMetadataCodec.NativePointerDecoder();
                    while (!cancellation.IsCancellationRequested)
                    {
                        if (pendingRead is null)
                        {
                            pendingRead = connection.Video.Read(cancellation.Token);
                            ioNotification = pendingRead.ContinueWith(_ => ioReady.Set(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        }
                        if (!hevcRejected && hevcPendingSince != 0 && Stopwatch.GetElapsedTime(hevcPendingSince).TotalSeconds >= 2)
                            RejectHevc("no decoded frames");
                        bool pollOutput = renderer?.OutputBlocked == true || gpuOutputs.HasBlockedOutput ||
                            (!hevcRejected && hevcPendingSince != 0);
                        int signal = WaitHandle.WaitAny(wake, pollOutput ? 100 : Timeout.Infinite);
                        if (signal == 2) break;
                        if (signal is 1 or WaitHandle.WaitTimeout)
                        {
                            try
                            {
                                stage = "gpu-present";
                                var idleViewport=CurrentViewport;
                                bool canDraw = renderer is not null && retained is not null && AcceptVideoFrame(retained.Frame);
                                gpuOutputs.Update(Volatile.Read(ref _displayGpuTargets), canDraw ? retained : null, connectionPreferences);
                                if (canDraw && renderer!.Present(retained!.Surface, retained.Frame.Metadata,idleViewport,showPointer:_remotePointerVisible,systemPointer:true))
                                {
                                    Interlocked.Increment(ref idleRepaints);
                                    if (!retainedSubmitted) SubmitRetainedFrame(retained, idleViewport, renderer);
                                    else _ = Dispatcher.BeginInvoke(()=>{if(ReferenceEquals(_session,cancellation)&&!cancellation.IsCancellationRequested)ViewportDrawn(idleViewport);});
                                }
                                CollectRenderState();
                            }
                            catch (System.Runtime.InteropServices.ExternalException e) { RecoverGpu(e); }
                        }
                        if (!pendingRead.IsCompleted) continue;
                        stage = "media-read";
                        var frame = pendingRead.GetAwaiter().GetResult(); ioNotification?.GetAwaiter().GetResult(); pendingRead = null; ioNotification = null;
                        if (_smoke?.GatewayProbe == true)
                            Console.WriteLine($"gateway_frame utc_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} transport={connection.Video.TransportName} sequence={frame.Sequence} key={frame.KeyFrame} bytes={frame.Data.Length}");
                        string? transport = autoRecoveryTest ? connection.Video.TransportName : null;
                        stage = "media-validate";
                        long receivedAt = Stopwatch.GetTimestamp();
                        _pointerFrameForVerification?.Invoke(frame);
                        Interlocked.Exchange(ref lastVideoReceived, frame.Sequence);
                        Interlocked.Increment(ref receivedFrames);
                        int frameBytes = MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length;
                        Interlocked.Add(ref videoReceivedBytes, frameBytes); metrics.Traffic(frameBytes);
                        metrics.Add("capture",frame.CaptureMicroseconds/1000d);metrics.Add("encode",frame.EncodeMicroseconds/1000d);
                        if(!AcceptVideoFrame(frame)){Interlocked.Increment(ref skipped);continue;}
                        string capability = frame.Codec switch { MediaCodec.H264 => "h264", MediaCodec.Hevc => MediaProtocol.Hevc, MediaCodec.H264444 => "h264-444", _ => "deflate" };
                        if (!connection.Capabilities.Contains(capability) ||
                            (frame.Codec == MediaCodec.DeflateBgraTiles && !connection.SupportsLosslessRgbTiles) ||
                            (frame.Codec == MediaCodec.DeflateBgraDelta && !connection.SupportsLosslessRgbDelta))
                            throw new InvalidDataException("Unnegotiated codec");
                        if (codecPreference == VideoCodecPreference.Hevc && frame.Codec != MediaCodec.Hevc ||
                            codecPreference == VideoCodecPreference.H264 && frame.Codec != MediaCodec.H264)
                            throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
                        if (connection.TakeRecoveredControlReady() is { } controlReady && !_outgoing.TryWrite(controlReady))
                            throw new IOException("QUIC control readiness could not be queued");
                        if (frame.Codec == MediaCodec.Hevc && hevcRejected) continue;
                        if (_smoke?.SimulateGap == true && !simulatedGap && receivedFrames == 15) { simulatedGap = true; continue; }
                        if (bitmapProbe?.SkipRgbReference(frame) == true) continue;
                        if (bitmapProbe?.SkipChromaReference(frame, receivedAt) == true) continue;
                        if (gpu)
                        {
                            byte[]? expectedPointerMetadata = _pointerFrameForVerification is null ? null : CaptureMetadataCodec.Encode(CaptureMetadataCodec.Decode(frame.Metadata));
                            frame = frame with { Metadata = nativePointer.Decode(frame.Metadata) };
                            if (expectedPointerMetadata is not null && !frame.Metadata.AsSpan().SequenceEqual(expectedPointerMetadata)) throw new InvalidDataException("GPU pointer metadata differs from CPU decode");
                            try
                            {
                                if (_smoke?.SimulateDeviceLoss == true && simulatedLosses < 3 && gpuFrames >= 10 * (simulatedLosses + 1)) { simulatedLosses++; throw new System.Runtime.InteropServices.ExternalException("Simulated device removal for recovery test", unchecked((int)0x887A0005)); }
                                retained?.Dispose(); retained = null;
                                stage = "gpu-decode"; InjectPipelineFault(stage);
                                var surface = decoder.DecodeSurface(frame);
                                TrackHevcOutput(frame, surface is not null);
                                if (surface is null) continue;
                                retained = surface;
                                if (decoder.ReusedFirstFrame) metrics.Add("decode_h264_generation_reuse", surface.DecodeMilliseconds);
                                retainedSubmitted = false;
                                retainedReceivedAt = receivedAt;
                                retainedTransport = transport;
                                if (generation != decoder.Generation)
                                {
                                    // A flushed decoder keeps its D3D11 device and the same output geometry.
                                    if (!decoder.ReusedFirstFrame)
                                    {
                                        gpuOutputs.Reset();
                                        renderer?.Dispose();
                                        renderer = null;
                                        lastRendererResizes = 0;
                                        lastHidden = lastOccluded = lastBusy = 0;
                                        reportedOcclusion = false;
                                    }
                                    generation = decoder.Generation;
                                }
                                stage = "gpu-renderer-init";
                                if (renderer is null)
                                {
                                    long rendererStarted = Stopwatch.GetTimestamp();
                                    renderer = new(surface.Surface, hwnd);
                                    renderer.SetOptions(connectionPreferences.VerticalSync, connectionPreferences.ScalingFilter);
                                    metrics.Add("gpu_renderer_init", Stopwatch.GetElapsedTime(rendererStarted).TotalMilliseconds);
                                    rendererGenerations++;
                                }
                                _nativeView!.SetVideoSize(frame.Width, frame.Height);
                                stage = "gpu-present"; InjectPipelineFault(stage);
                                var drawnViewport=CurrentViewport;
                                bool deferred = _deferGpuPresentForVerification?.Invoke(frame) == true;
                                var targets = Volatile.Read(ref _displayGpuTargets);
                                sharedGpuMetrics?.BeginFrame(surface, receivedAt, targets);
                                var canvasBefore = sharedGpuMetrics is null ? default : renderer.Timing;
                                bool shown = !deferred && renderer.Present(surface.Surface, frame.Metadata,drawnViewport,showPointer:_remotePointerVisible,systemPointer:true);
                                switch (deferred)
                                {
                                    case false:
                                        sharedGpuMetrics?.RecordCanvas(shown, canvasBefore, renderer.Timing);
                                        break;
                                    case true:
                                        repaintSignal.Set();
                                        break;
                                }

                                gpuOutputs.Update(targets, surface, connectionPreferences, sharedGpuMetrics);
                                sharedGpuMetrics?.EndFrame();
                                if(_smoke is not null && receivedFrames==1)Console.WriteLine("render_environment="+renderer.Diagnostics());
                                metrics.Add("decode", surface.DecodeMilliseconds); metrics.Add("gpu_draw_submit", renderer.Timing.DrawMs); metrics.Add("present_call", renderer.Timing.PresentMs);
                                metrics.Add("readback", surface.Timing.ReadbackMs); Interlocked.Add(ref readbackBytes, checked((long)surface.Timing.ReadbackBytes));
                                CollectRenderState();
                                if (shown) SubmitRetainedFrame(surface, drawnViewport, renderer);
                                else Interlocked.Increment(ref skipped);
                                BudgetReached(); continue;
                            }
                            catch (Exception e) when (e is System.Runtime.InteropServices.ExternalException or NotSupportedException)
                            {
                                if (frame.Codec == MediaCodec.Hevc && stage == "gpu-decode") RejectHevc(e.Message);
                                else RecoverGpu(e);
                                continue;
                            }
                        }
                        stage = "cpu-decode"; InjectPipelineFault(stage);
                        _decoderForVerification?.Invoke(decoder, frame);
                        DecodedMedia? pixels;
                        try { pixels = decoder.DecodePooled(frame); }
                        catch (System.Runtime.InteropServices.ExternalException error) when (frame.Codec == MediaCodec.Hevc)
                        {
                            RejectHevc(error.Message);
                            continue;
                        }
                        TrackHevcOutput(frame, pixels is not null);
                        if (pixels is not null)
                        {
                            bitmapProbe?.RecordChromaDecode(pixels, receivedAt);
                            if (decoder.ReusedFirstFrame) metrics.Add("decode_h264_generation_reuse", pixels.DecodeMilliseconds);
                            if (frame.Codec == MediaCodec.H264444)
                            {
                                metrics.Add("decode_h264_444", pixels.DecodeMilliseconds);
                                if (decoder.ChromaStageTiming is { } stages)
                                {
                                    metrics.Add("decode_h264_444_frame_header", stages.FrameHeaderMs);
                                    metrics.Add("decode_h264_444_pixel_pipe", stages.PixelPipeMs);
                                    metrics.Add("decode_h264_444_bgr_expand", stages.ExpandMs);
                                }
                            }
                            Interlocked.Add(ref readbackBytes, checked((long)pixels.Timing.ReadbackBytes));
                            if (!decoded.Write((pixels, transport, receivedAt))) pixels.Dispose();
                            else QueueBitmapSubmit();
                        }
                        BudgetReached();
                    }
                }
                catch (Exception error) { Failed("media", stage, error); throw; }
                finally
                {
                    // Close this reader without prematurely aborting the control
                    // socket: it may already carry an explicit Host-end notice.
                    try { connection.CloseVideo(); } catch (Exception error) { Failed("media", "media-close", error); }
                    if (pendingRead is not null) { try { pendingRead.GetAwaiter().GetResult(); } catch (Exception) { } }
                    if (ioNotification is not null) { try { ioNotification.GetAwaiter().GetResult(); } catch (Exception) { } }
                    if (_smoke is null && !lifetime.IsCancellationRequested && !_lockedConsoleInput &&
                        retainedSubmitted && retained is not null && renderer is not null &&
                        pipelineFailures.First is { } failure && ConnectionRecovery.IsTransient(failure.Error))
                        reconnectFrame = SnapshotVideo(renderer, retained.Surface, hwnd);
                    gpuOutputs.Dispose();
                    retained?.Dispose(); renderer?.Dispose(); decoder.Dispose();
                    sharedGpuMetrics?.Flush();
                }
            }, cancellation.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var first = await Task.WhenAny(writer, control, receiver, pipelineFailed.Task);
            if (_smoke is null) ViewerSessionLog.Record(first == pipelineFailed.Task ? "pipeline-failure-signaled" : first == writer ? "control-write-end" : first == control ? "control-read-end" : "media-decode-render-end", pipelineFailures.First?.Error ?? first.Exception?.GetBaseException());
            await ConnectionRecovery.AwaitTerminalNotice(control, pipelineFailures.First, cancellation.Token);
            cancellation.Cancel(); connection.Dispose();
            Exception? ended=null;
            try { await first; } catch(Exception error){ended=error;}
            try { await Task.WhenAll(writer,control,receiver); } catch(Exception) { }
            try { await recoveryProbe; } catch (Exception) { }
            try { await audioRecovery; } catch (Exception) { }
            try { await fileRecovery; } catch (Exception) { }
            await fileFailureWatch;
            // Independent sockets can deliver media EOF before the authorized
            // terminal notice. Preserve explicit Host stop over transport EOF,
            // while retaining an already captured decode/display fault.
            if(control.Exception?.GetBaseException() is RemoteSessionEndedException remoteEnd && PipelineAllowsReconnect)
            {
                ViewerSessionLog.Record($"session-ended reason={remoteEnd.Reason} first_stage={pipelineFailures.First?.Stage ?? "none"}");
                throw remoteEnd;
            }
            if (pipelineFailures.First is { } original) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original.Error).Throw();
            if(ended is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ended).Throw();
        }
        catch (OperationCanceledException error) when (cancellation.IsCancellationRequested) { attemptError=error; LocalizedText.Bind(status,"Text","Ui.App.Text223"); }
        catch (Exception error)
        {
            attemptError = error;
            var stage = _lastPipelineFailure?.Stage ?? attemptStage;
            if (Volatile.Read(ref firstFrameLogged) == 0)
                ViewerSessionLog.Record($"first-frame-failure stage={stage} reconnect={previousPin is not null}", error, diagnosticId);
            if (_smoke is null)
                ViewerSessionLog.Record("connection-error", error);
            if (error is not RemoteSessionEndedException) ShowConnectionError(error, stage);
            LocalizedText.Bind(status,"Text",()=>Strings.Get("Ui.App.Text484") + error.Message + Strings.Get("Ui.App.Text062"));
        }
        finally
        {
            if (routeHeartbeat is not null)
            {
                routeHeartbeat.Stop();
                NetworkChange.NetworkAddressChanged -= NetworkChanged;
                NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
            }
            if (_connectionRun is not null && established && !lifetime.IsCancellationRequested && PipelineAllowsReconnect &&
                attemptError is not null && ConnectionRecovery.IsTransient(attemptError))
            {
                var still = _lockedConsoleInput ? null : reconnectFrame ??
                    (image.Visibility == Visibility.Visible ? image.Source as System.Windows.Media.Imaging.BitmapSource : null);
                BeginReconnectView(still);
            }
            else if (attemptError is RemoteSessionEndedException or AuthenticationException &&
                attemptError is not HostAdmissionException { Reason: "admission-busy-v5" })
                _reconnectCover?.ClearFrame();
            decoded.Complete();
            while (decoded.TryRead(out var abandoned)) abandoned.Frame.Dispose();
            _sessionToolbar?.SetScreenRefresh(null);
            _displayGpuRepaint = null;
            _independentDisplayClient = null;
            gpuMediaNotice?.Close();
            _updateVideoPause = null;
            StateChanged -= BitmapWindowStateChanged;
            image.IsVisibleChanged -= BitmapVisibilityChanged;
            CompositionTarget.Rendering -= RenderPendingBitmap;
            heartbeat?.Stop(); cancellation.Cancel();EndStatistics();EndVideoSettings(); EndDisplaySession(); EndViewport(); ResetInputState(); ReleaseHeldInputs(); _pointerPresentationChanged=null; SetPointerPresentation(false); EndRemotePointerSync(); cpu.Clear(); image.Visibility = Visibility.Visible;
            try { await fileRecovery; } catch (Exception) { }
            await fileFailureWatch;
            restoreFullScreen=_fullScreen;
            if(established)retryFeatures=SessionCapabilities.All;
            long viewerFileTx = _fileClient?.UploadedBytes ?? 0, viewerFileRx = _fileClient?.DownloadedBytes ?? 0;
            long viewerAudioRx = _audioSession?.PayloadBytes ?? 0;
            _sessionPermissions?.Revoke(); _sessionPermissions = null;
            await EndRichClipboard();
            await EndAudio();
            await EndMicrophone();
            bool recoverFiles = established && !lifetime.IsCancellationRequested && PipelineAllowsReconnect &&
                attemptError is not null && ConnectionRecovery.IsTransient(attemptError);
            await EndFileSession(recoverFiles ? connection : null);
            _lastChannelTraffic = new(controlTraffic?.Snapshot() ?? new(0, 0), Interlocked.Read(ref videoReceivedBytes),
                fileTraffic?.Snapshot() ?? new(0, 0), clipboardTraffic?.Snapshot() ?? new(0, 0), audioTraffic?.Snapshot() ?? new(0, 0));
            if (established && _smoke is null) ViewerSessionLog.Record("channel_traffic " + _lastChannelTraffic.Report());
            if (established && _smoke is null && App.VerificationMode) Console.WriteLine("channel_traffic " + _lastChannelTraffic.Report());
            _gpuViewportActive=false;if (_nativeView is not null) { videoPanel.Children.Remove(_nativeView); _nativeView.Dispose(); _nativeView = null; }
            _session = null;
            if (_reconnectCover is null) ShowConnectedView(false);
            string report = $"renderer={(gpuFrames > 0 && cpuFrames == 0 ? "d3d11" : "cpu-or-fallback")} gpu_frames={gpuFrames} cpu_frames={cpuFrames} full_frame_readback_bytes={readbackBytes} received_frames={receivedFrames} resizes={resizeCount} renderer_generations={rendererGenerations} keyframe_requests={keyframeRequests} simulated_device_losses={simulatedLosses} idle_repaints={idleRepaints} hidden={hiddenPresents} occluded={occludedPresents} gpu_busy={busyPresents} file_tx_bytes={viewerFileTx} file_rx_bytes={viewerFileRx} audio_rx_bytes={viewerAudioRx} " + _lastChannelTraffic.Report() + " " + metrics.Report(decoded.Dropped + skipped, decoded.Depth);
            if (_smoke is { GatewayProbe: true, RequireUdp: true } && previousPin is null && established &&
                !lifetime.IsCancellationRequested && attemptError is not null && ConnectionRecovery.IsTransient(attemptError))
                Console.WriteLine("gateway_interrupted error=" + attemptError.GetType().Name);
            else if (_smoke is not null && !_smoke.ReconnectTest)
            {
                var resources = GraphicsDiagnostics.Resources();
                bool gatewayHealthy = !_smoke.GatewayProbe || (_gatewayStopRequested &&
                    _lastPipelineFailure is null && attemptError is null or OperationCanceledException);
                if (!gatewayHealthy)
                    Console.Error.WriteLine($"gateway_failure worker={_lastPipelineFailure?.Worker} stage={_lastPipelineFailure?.Stage} error={(_lastPipelineFailure?.Error ?? attemptError)?.GetType().Name}");
                bool faultsVerified = gatewayHealthy && (!_smoke.IdleSessionTest || (heartbeatReplies >= 4 && pacing.Elapsed.TotalSeconds >= 25 && (receivedFrames == 1 || _smoke.DesktopSample))) && (!_smoke.IdleRepaintTest || (idleRepaints >= 2 && resizeCount >= 2 && receivedFrames == 1)) && (!_smoke.SimulateDeviceLoss || (simulatedLosses == 3 && gpuFrames >= 30 && cpuFrames > 0)) && (!_smoke.SimulateGap || (keyframeRequests > 0 && rendererGenerations >= 2));
                bool visibilityVerified = !_smoke.FixedMediaBudget || !_smoke.RequireGpu || (gpuFrames >= _smoke.Frames * .9 && hiddenPresents == 0 && occludedPresents == 0);
                bool recoveryVerified = !autoRecoveryTest || recoveryTcpFrames >= 5 && recoveryUdpFrames >= 5 && heartbeatReplies >= 2 && recoveryFrameIntervalMs is > 0;
                bool statisticsVerified = _smoke.BitmapProbeStatistics != true || statisticsProbe is { Updates: >= 2 };
                if (bitmapProbe is not null)
                    Console.WriteLine($"bitmap_probe_statistics open={_smoke.BitmapProbeStatistics} updates={statisticsProbe?.Updates ?? 0}");
                bool settingsVerified = (!videoSettingsTest || videoSettingsProbePassed) && (bitmapProbe is null || bitmapProbe.Report(keyframeRequests));
                if (recoveryFrameIntervalMs is double recoveryMs)
                    Console.WriteLine(FormattableString.Invariant($"auto_recovery_first_tcp_to_first_udp_frame_ms={recoveryMs:F2}"));
                if ((_smoke.FixedMediaBudget ? receivedFrames == _smoke.Frames && _smokeFrames > 0 : _smokeFrames >= _smoke.Frames) && (!_smoke.RequireGpu || (gpuFrames > 0 && readbackBytes == 0 && cpuFrames == 0)) && resources.Empty && faultsVerified && visibilityVerified && recoveryVerified && settingsVerified && statisticsVerified && (_smoke.RequireUdp != true || connection.Video?.TransportName == "UDP")) Console.WriteLine("PASS WPF " + report + $" heartbeat_replies={heartbeatReplies} recovery_tcp_frames={recoveryTcpFrames} recovery_udp_frames={recoveryUdpFrames} native_live_resources=0");
                else { Environment.ExitCode = 1; Console.Error.WriteLine("FAIL WPF " + report + $" resources_empty={resources.Empty}"); }
            }
            else Debug.WriteLine("viewer " + report);
        }
        return new(attemptError,established,connection.VerifiedFingerprint,retryFeatures,restoreFullScreen,established&&receivedFrames>0&&Stopwatch.GetElapsedTime(connectedAt)>=TimeSpan.FromSeconds(30),connection.RequiresTcpRecovery,networkProbe.ChangePending);
    }
}
