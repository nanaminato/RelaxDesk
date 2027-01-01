using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Diagnostics;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.SharedUI;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Viewer.Verification;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private sealed partial class ConnectionAttemptRunner(
        ViewerWindow window,
        ConnectionTarget target,
        string? previousPin,
        CancellationToken lifetime,
        Action onConnected,
        ViewerPreferences? initialPreferences)
    {
        private string _diagnosticId = "";
        private long _attemptStarted;
        private TrafficAccountingStream? _controlTraffic, _fileTraffic, _clipboardTraffic, _audioTraffic;
        private readonly TrafficAccountingCounters _controlCounters = new();
        private readonly TrafficAccountingCounters _fileCounters = new();
        private readonly TrafficAccountingCounters _audioCounters = new();
        private Task _fileRecovery = Task.CompletedTask;
        private Task _fileFailureWatch = Task.CompletedTask;
        private long _videoReceivedBytes;
        private long _videoResumeRequestedAt;
        private CancellationTokenSource _cancellation = null!;
        private Exception? _attemptError;
        private bool _established;
        private bool _restoreFullScreen = target.FullScreen;
        private string[] _retryFeatures = target.Features;
        private long _connectedAt;
        private int _quicAttempts, _recoveryTcpFrames, _recoveryUdpFrames;
        private long _firstRecoveryTcpFrame;
        private double? _recoveryFrameIntervalMs;
        private bool _autoRecoveryTest;
        private bool _videoSettingsTest;
        private BitmapSessionProbe? _bitmapProbe;
        private int _confirmedPort;
        private H264444Codec? _highChroma;
        private Hevc444Codec? _hevc444;
        private bool _negotiated444;
        private string? _displayedMediaWarning;
        private GpuMediaNotice? _gpuMediaNotice;
        private bool _localRelayFixture;
        private BlurPresentationTrace? _blurTrace;
        private ViewerPreferences _connectionPreferences = null!;
        private VideoCodecPreference _codecPreference;
        private bool _offerHevc, _offerHdr;
        private bool _offerAv1;
        private readonly KeyFrameRecovery _keyRecovery = new();
        private long _lastPresentation;
        private bool _videoPaused;
        private readonly PipelineMetrics _metrics = new();
        private SessionClient _connection = null!;
        private string _attemptStage = "connect";
        private readonly LatestQueue<(DecodedMedia Frame, string? Transport, long ReceivedAt)> _decoded = new(1, static item => item.Frame.Dispose());
        private CpuBitmapRenderer _cpu = null!;
        private long _readbackBytes, _gpuFrames, _cpuFrames, _skipped;
        private int _resizeCount, _simulatedLosses, _keyframeRequests, _rendererGenerations, _idleRepaints;
        private readonly ControlRoundTrip _roundTrip = new();
        private double _latestControlRtt = -1;
        private ulong _hiddenPresents, _occludedPresents, _busyPresents, _lastHidden, _lastOccluded, _lastBusy;
        private bool _softwareDecode;
        private bool _preferGpu;
        private nint _hwnd;
        private AutoResetEvent _repaintSignal = null!;
        private int _receivedFrames;
        private bool _budgetComplete;
        private int _firstFrameLogged;
        private BitmapSource? _reconnectFrame;
        private readonly FirstSessionFailure _pipelineFailures = new();
        private readonly TaskCompletionSource _pipelineFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<IOException> _initialFileFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _fileRecovered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _fileOfferReceived;
        private long _heartbeatReplies;
        private readonly Stopwatch _pacing = Stopwatch.StartNew();
        private double _lastFrameTime;
        private DispatcherTimer? _heartbeat;
        private DispatcherTimer? _routeHeartbeat;
        private readonly NetworkChangeProbe _networkProbe = new();
        private readonly NetworkDiagnosticRecorder _networkDiagnostics = new();
        private readonly VideoStallRecovery _stall = new();
        private long _lastVideoReceived;
        private long _inputPackets;
        private int _lastTimedCpuVideoGeneration = -1;
        private int _lastTimedGpuVideoGeneration = -1;
        private Task? _videoSettingsProbe;
        private (VideoSettings Settings, int Width, int Height, long Started, int IdleFrames)? _probeRequest;
        private bool _videoSettingsProbePassed;
        private SessionStatisticsWindow? _statisticsProbe;
        private int _bitmapSubmitPending;
        private Action _submitBitmap = null!;
        private readonly HashSet<DisplayWindow> _independentPaused = [];
        private long _videoPauseSequence;
        private long _acknowledgedVideoPause;
        private long? _lastManualRefresh;
        private AccessGate? _permissionGate;
        private System.Threading.Channels.ChannelWriter<Packet>? _clipboardOffers;

        public async Task<AttemptResult> RunAsync()
        {
            using var diagnosticScope = DiagnosticCorrelation.Begin();
            _diagnosticId = DiagnosticCorrelation.Current;
            _attemptStarted = Stopwatch.GetTimestamp();
            ViewerSessionLog.Record($"connect-start reconnect={previousPin is not null}", correlationId: _diagnosticId);
            window._lastChannelTraffic = null;
            window._managedClipboardBusy = false;
            if (window._smoke?.GatewayProbe == true && previousPin is not null)
            {
                Console.WriteLine("gateway_reconnect");
                window._smokeFrames = 0;
            }

            window.StopLocalPreview();
            window.connectionCard.IsEnabled = false;
            window.disconnect.IsEnabled = true;
            window.connect.IsEnabled = false;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _cancellation = cancellation;
            window._session = cancellation;
            window._sequence = 0;
            window.ResetInputState();
            ++window._connectionGeneration;
            while (window._outgoing.Reader.TryRead(out _)) { }

            _autoRecoveryTest = window._smoke?.AutoRecoveryTest == true;
            _videoSettingsTest = window._smoke?.VideoSettingsTest == true;
            _bitmapProbe = window._smoke?.BitmapProbeCodec is { } probeCodec
                ? new BitmapSessionProbe(probeCodec, window._smoke.BitmapProbeMotion, window._smoke.BitmapProbeRgbFullFrames,
                    window._smoke.BitmapProbeRgbRefresh, window._smoke.BitmapProbeRemoteMotion, window._smoke.BitmapProbeEncoder,
                    window._smoke.BitmapProbeSteadyState, window._smoke.BitmapProbeChromaShortGop, window._smoke.BitmapProbeChromaRecovery)
                : null;

            bool guestOnly = target.Relay is { } route && target.PathPreference == ConnectionPathPreference.Automatic &&
                await DeviceDirectoryClient.RequiresDirect(route.Directory, WindowsDeviceKey.OpenViewer, cancellation.Token);
            using var guest = guestOnly
                ? await GuestDirectTransport.Connect(target.Relay!, cancellation.Token, WindowsQuicDatagrams.Connect) : null;
            using var relay = guestOnly || target.Relay is null ? null : new DeviceRelayTransport(target.Relay, target.DirectoryAliases) { OpenViewerKey = WindowsDeviceKey.OpenViewer };
            var initialPrefs = initialPreferences ?? window._preferences;
            bool highChromaAuto = window._smoke is null && !target.RgbLossless && !target.H264444 && !target.Hevc444 &&
                !target.HybridTextRefinement && initialPrefs.CodecPreference == VideoCodecPreference.Auto &&
                initialPrefs.AutoCodecPriority == AutoCodecPriority.HighChromaFirst;
            _hevc444 = target.Hevc444 || highChromaAuto
                ? await Task.Run(() => Hevc444Codec.Probe(decodeOnly: true, cancellation.Token, target.ChromaBackend), cancellation.Token)
                : null;
            _highChroma = target.H264444 || target.Hevc444 || highChromaAuto
                ? await Task.Run(() => H264444Codec.Probe(decode: true, cancellation.Token, target.ChromaBackend), cancellation.Token)
                : null;
            window.mediaNotice.Visibility = Visibility.Collapsed;
            _localRelayFixture = App.VerificationMode && window._relayControlMigrationForVerification &&
                target.Relay is { Directory.Origin.IsLoopback: true, Directory.CertificateSha256: not null };

            _connectionPreferences = initialPreferences ?? window._preferences;
            if (_videoSettingsTest)
                _connectionPreferences = _connectionPreferences with { Gpu = true, DecodeMode = VideoDecodeMode.Auto, AutomaticVideoQuality = false };
            if (window._smoke?.BitmapProbeFrameRate is int probeFrameRate)
                _connectionPreferences = _connectionPreferences with { FramesPerSecond = probeFrameRate };

            var encoderPreference = window._smoke?.BitmapProbeEncoder ?? _connectionPreferences.EncoderPreference;
            var codecPriority = window._smoke is null ? _connectionPreferences.AutoCodecPriority : AutoCodecPriority.Av1HevcH264;
            bool qsvIntraRefresh = window._smoke is null && _connectionPreferences.QsvIntraRefresh;
            VideoProfile? requestedVideoProfile = !target.RgbLossless &&
                (qsvIntraRefresh || encoderPreference != VideoEncoderPreference.Auto || _connectionPreferences.VideoGopSeconds != 0 ||
                    _connectionPreferences.VideoRateControl != VideoRateControlPreference.Auto ||
                    codecPriority != AutoCodecPriority.Av1HevcH264)
                ? new(encoderPreference, _connectionPreferences.VideoGopSeconds, _connectionPreferences.VideoRateControl,
                    _connectionPreferences.VideoQualityQp, codecPriority, qsvIntraRefresh) : null;
            bool requestVideoScaling = !target.RgbLossless && _highChroma is null && _hevc444 is null && window._requestPointerSyncForVerification &&
                (!App.VerificationMode || window._allowVideoScalingForVerification);
            var initialVideo = PreferredVideoSettings(_connectionPreferences, 1, requestVideoScaling, out int? initialAutomaticHeight);
            string? blurGroup = Environment.GetEnvironmentVariable("RD_VIDEO_BLUR");
            if (blurGroup is "A" or "B" or "B2" or "C" or "D" or "E1" or "E2" or "E3" &&
                DiagnosticLogSetting.Viewer.Detailed && window._smoke is null && !target.RgbLossless &&
                !target.H264444 && !target.Hevc444 && !target.HybridTextRefinement && !highChromaAuto &&
                !_connectionPreferences.AutomaticVideoQuality)
            {
                (initialVideo, requestedVideoProfile) = BlurPresentationTrace.Request(blurGroup, initialVideo, requestedVideoProfile);
                _blurTrace = new(blurGroup, message => ViewerSessionLog.Record(message, correlationId: _diagnosticId));
            }
            _codecPreference = window._smoke is null && !target.RgbLossless && !target.H264444 && !target.Hevc444
                ? _connectionPreferences.CodecPreference : VideoCodecPreference.Auto;
            bool allowHardwareCodecs = window._smoke is null && !target.RgbLossless && !target.H264444 && !target.Hevc444 &&
                encoderPreference != VideoEncoderPreference.SoftwareOnly &&
                _connectionPreferences.DecodeMode != VideoDecodeMode.Software;
            _offerHevc = allowHardwareCodecs &&
                _codecPreference is VideoCodecPreference.Auto or VideoCodecPreference.Hevc &&
                await Task.Run(H264Decoder.CanDecodeHevc, cancellation.Token);
            _offerHdr = _offerHevc && _connectionPreferences.Gpu && !target.HybridTextRefinement &&
                H264Decoder.HasHdrOutput(new System.Windows.Interop.WindowInteropHelper(window).Handle) &&
                await Task.Run(H264Decoder.CanDecodeHdr, cancellation.Token);
            _offerAv1 = allowHardwareCodecs &&
                codecPriority is not (AutoCodecPriority.HevcH264 or AutoCodecPriority.H264Hevc) &&
                _codecPreference is VideoCodecPreference.Auto or VideoCodecPreference.Av1 &&
                await Task.Run(H264Decoder.CanDecodeAv1, cancellation.Token);

            using var connection = BuildSessionClient(relay, initialVideo, requestedVideoProfile, requestVideoScaling, guest);
            _connection = connection;
            using var abort = cancellation.Token.Register(connection.Dispose);

            _cpu = new CpuBitmapRenderer(window.image);
            _cpu.SetPointerVisible(window._remotePointerVisible);
            _softwareDecode = _connectionPreferences.DecodeMode == VideoDecodeMode.Software;
            _preferGpu = _connectionPreferences.Gpu && !_softwareDecode;
            using var repaintSignal = new AutoResetEvent(false);
            _repaintSignal = repaintSignal;
            window._displayGpuRepaint = () => repaintSignal.Set();
            window._pointerPresentationChanged = visible => { _cpu.SetPointerVisible(visible); repaintSignal.Set(); };
            window._lastPipelineFailure = null;
            _submitBitmap = () =>
            {
                Interlocked.Exchange(ref _bitmapSubmitPending, 0);
                SubmitDecodedFrame();
            };

            window.StateChanged += BitmapWindowStateChanged;
            window.image.IsVisibleChanged += BitmapVisibilityChanged;
            CompositionTarget.Rendering += RenderPendingBitmap;
            try
            {
                await ConnectSessionClientAsync();
                await StartSessionComponentsAsync(initialAutomaticHeight);
                StartHeartbeats();
                TryInitializeGpuView();
                window.BeginRemotePointerSync(_connection.SupportsPointerSync, _cpu, _connection.DiagnosticSessionId);
                window.RefreshPointerPresentation();
                window.FocusRemoteSurface();

                var writer = Task.Run(() => Observe(RunControlWriterAsync, "control-write", "control-write"));
                var control = Task.Run(() => Observe(RunControlReaderAsync, "control-read", "control-read"));
                var receiver = Task.Factory.StartNew(RunMediaReceiver, cancellation.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                var first = await Task.WhenAny(writer, control, receiver, _pipelineFailed.Task);
                if (window._smoke is null)
                    ViewerSessionLog.Record(first == _pipelineFailed.Task ? "pipeline-failure-signaled"
                        : first == writer ? "control-write-end"
                        : first == control ? "control-read-end"
                        : "media-decode-render-end", _pipelineFailures.First?.Error ?? first.Exception?.GetBaseException());

                await ConnectionRecovery.AwaitTerminalNotice(control, _pipelineFailures.First, cancellation.Token);
                cancellation.Cancel();
                _connection.Dispose();

                Exception? ended = null;
                try { await first; } catch (Exception error) { ended = error; }
                try { await Task.WhenAll(writer, control, receiver); } catch (Exception) { }
                try { await _recoveryProbe; } catch (Exception) { }
                try { await _audioRecovery; } catch (Exception) { }
                try { await _fileRecovery; } catch (Exception) { }
                await _fileFailureWatch;

                // Independent sockets can deliver media EOF before the authorized
                // terminal notice. Preserve explicit Host stop over transport EOF,
                // while retaining an already captured decode/display fault.
                if (control.Exception?.GetBaseException() is RemoteSessionEndedException remoteEnd && window.PipelineAllowsReconnect)
                {
                    ViewerSessionLog.Record($"session-ended reason={remoteEnd.Reason} first_stage={_pipelineFailures.First?.Stage ?? "none"}");
                    throw remoteEnd;
                }
                if (_pipelineFailures.First is { } original) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original.Error).Throw();
                if (ended is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ended).Throw();
            }
            catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
            {
                _attemptError = error;
                LocalizedText.Bind(window.status, "Text", "Ui.App.Text223");
            }
            catch (Exception error)
            {
                _attemptError = error;
                var stage = window._lastPipelineFailure?.Stage ?? _attemptStage;
                if (Volatile.Read(ref _firstFrameLogged) == 0)
                    ViewerSessionLog.Record($"first-frame-failure stage={stage} reconnect={previousPin is not null}", error, _diagnosticId);
                if (window._smoke is null) ViewerSessionLog.Record("connection-error", error);
                if (error is not RemoteSessionEndedException) window.ShowConnectionError(error, stage);
                LocalizedText.Bind(window.status, "Text", () => Strings.Get("Ui.App.Text484") + error.Message + Strings.Get("Ui.App.Text062"));
            }
            finally
            {
                await CleanupAsync();
            }

            return new(_attemptError, _established, _connection.VerifiedFingerprint, _retryFeatures, _restoreFullScreen,
                _established && _receivedFrames > 0 && Stopwatch.GetElapsedTime(_connectedAt) >= TimeSpan.FromSeconds(30),
                _connection.RequiresTcpRecovery, _networkProbe.ChangePending,
                _connection.SignInGrant is { } grant
                    ? new SignInHandoff(grant, _connection.DirectControlEndpoint, _connection.SignInRelay) : null,
                _connection.EndAfterSignIn);
        }

        private SessionClient BuildSessionClient(DeviceRelayTransport? relay, VideoSettings? initialVideo,
            VideoProfile? requestedVideoProfile, bool requestVideoScaling, GuestDirectTransport? guest)
        {
            bool temporaryTcp = target.RecoverUdpAfterTcpReconnect && target.Network == NetworkMode.Tcp &&
                previousPin is not null && target.UserName is not null && target.ResumeSignInGrant is null;
            bool recoveryAllowed = window._smoke is null || window._smoke.GatewayAuto || _autoRecoveryTest;
            bool available = guest is null && (target.Network != NetworkMode.Tcp || temporaryTcp) &&
                WindowsQuicDatagrams.ReadTlsProvider() is not null;
            bool canStartQuic = available && target.Network != NetworkMode.Tcp &&
                (recoveryAllowed || window._smoke?.RequireUdp == true);
            bool canRecoverQuic = available && temporaryTcp && recoveryAllowed;
            ViewerSessionLog.Record($"route_policy preferred={(target.RecoverUdpAfterTcpReconnect ? NetworkMode.Auto : target.Network)} network={target.Network} start={canStartQuic} recover={canRecoverQuic}", correlationId: _diagnosticId);
            bool protectVideo = target.Network == NetworkMode.Auto && !target.RgbLossless;

            IQuicDatagrams OpenQuic(IPEndPoint endpoint, X509Certificate2 certificate)
            {
                if (window._smoke?.GatewayProbe == true && _confirmedPort != endpoint.Port)
                {
                    Console.WriteLine($"gateway_quic port={endpoint.Port}");
                    Console.Out.Flush();
                    if (Console.IsInputRedirected &&
                        !string.Equals(Task.Run(Console.ReadLine).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(),
                            "ready", StringComparison.Ordinal))
                        throw new IOException("Gateway did not confirm QUIC forwarding.");
                    _confirmedPort = endpoint.Port;
                }
                if (_autoRecoveryTest && Interlocked.Increment(ref _quicAttempts) == 1)
                    throw new IOException("Injected initial UDP connection failure");
                return WindowsQuicDatagrams.Connect(endpoint, certificate);
            }

            bool BootstrapStalled()
            {
                long last = Interlocked.Read(ref _lastPresentation);
                return last != 0 && !Volatile.Read(ref _videoPaused) && _keyRecovery.IsStalled(Stopwatch.GetElapsedTime(last));
            }

            void LargeFrameLost()
            {
                double seconds = _metrics.ReadCounters().ElapsedSeconds;
                _ = window.Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested && !_videoPaused)
                        window.ProtectLargeVideoFrames(seconds);
                });
            }

            void OnControlFallback() => window.Dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested) window.ReleaseHeldInputs();
            });

            var reorderOption = Environment.GetEnvironmentVariable("RELAXDESK_VIDEO_REORDER_MS");
            bool adaptiveReorder = reorderOption is null ? _connectionPreferences.AdaptiveVideoReorder : reorderOption == "auto";
            int gapWindow = reorderOption is null
                ? (adaptiveReorder ? 10 : 0)
                : reorderOption switch
                {
                    "2" => 2, "5" => 5, "10" or "auto" => 10, _ => 0
                };
            int ReorderBudget(MediaFrame frame)
            {
                if (_keyRecovery.Pending || Volatile.Read(ref _videoPaused) ||
                    window._videoSettingsSession is not { Ready: true } model) return 0;
                var settings = model.Current;
                if (settings.Generation != frame.VideoGeneration) return 0;
                long last = Interlocked.Read(ref _lastPresentation);
                if (last == 0) return 0;
                int remaining = 100 - (int)Math.Ceiling(Stopwatch.GetElapsedTime(last).TotalMilliseconds);
                return Math.Min(remaining, Math.Min(gapWindow, 500 / settings.FramesPerSecond));
            }

            var client = new SessionClient
            {
                ReorderBudget = gapWindow == 0 ? null : ReorderBudget,
                AdaptiveReorder = adaptiveReorder,
                VideoReceiveDiagnostic = DiagnosticLogSetting.Viewer.Detailed
                    ? message => ViewerSessionLog.Record(message, correlationId: _diagnosticId) : null,
                RequestKeyFrameRepair = !target.RgbLossless && (canStartQuic || canRecoverQuic),
                RequestPredictionParityBudgetPercent = window._smoke is null && !target.RgbLossless && !target.H264444 && !target.Hevc444
                    ? _connectionPreferences.PredictionParityBudgetPercent : 0,
                VideoBootstrapStalled = protectVideo ? BootstrapStalled : null,
                ProtectControlOnVideoFallback = target.Network == NetworkMode.Auto && relay is null,
                LargeVideoFrameLost = protectVideo && requestVideoScaling ? LargeFrameLost : null,
                RequestTcpVideoRebind = true,
                OfferHevc = _offerHevc,
                OfferHevcHdr = _offerHdr,
                OfferAv1 = _offerAv1,
                AdaptRelayVideo = requestVideoScaling,
                AllowRelayResolutionReduction = requestVideoScaling && window._preferences.AutomaticVideoQuality && window._preferences.AutomaticResolutionReduction,
                RequestedInitialVideoSettings = initialVideo,
                RequestedVideoProfile = requestedVideoProfile,
                RequestEncoderStatus = true,
                RequestVideoPause = true,
                RequestWallpaperThumbnail = window._managedSession && window.ThumbnailMode == ThumbnailSourceMode.Wallpaper,
                AllowLoopbackDirectCandidatesForTests = _localRelayFixture,
                ClientPlatform = "Windows",
                OfferMicrophone = MicrophoneOpusEncoder.IsPackaged,
                SupportsSystemOpus = SystemAudioOpus.IsPackaged,
                RequestAudioDatagrams = true,
                AudioQuality = window._preferences.AudioQuality,
                DeflateOnly = target.RgbLossless,
                OfferLosslessRgbTiles = (target.RgbLossless || target.HybridTextRefinement) && window._smoke?.BitmapProbeRgbFullFrames != true,
                OfferH264444 = _highChroma is not null,
                OfferHevc444 = _hevc444 is not null,
                OfferChromaFfmpegBackend = target.ChromaBackend == ChromaBackendPreference.FfmpegSubprocess,
                OfferHybridTextRefinement = target.HybridTextRefinement && _highChroma is null && _hevc444 is null,
                OfferH264444SixThreads = H264444Codec.CanUseSixThreads,
                OfferH264444ShortGop = window._smoke?.BitmapProbeChromaShortGop == true,
                Transport = (ISessionTransport?)guest ?? window._smoke?.BitmapProbeTransport ?? relay,
                AddressPreference = guest is null ? target.AddressPreference : AddressFamilyPreference.PreferIPv6,
                PathPreference = guest is null ? target.PathPreference : ConnectionPathPreference.Automatic,
                RequiredDirectEndpoint = target.RequiredDirectEndpoint,
                ResumeSignInGrant = target.ResumeSignInGrant,
                AdditionalDirectEndpoints = guest is null ? target.AdditionalDirectEndpoints : [],
                DeviceProfileId = target.DeviceProfileId,
                DirectPathCache = guest is null ? ApprovedDirectPathCache.Desktop : null,
                RequestTotp = window.RequestTotpCode,
                OpenIceVideo = relay is null ? null : preference => LibjuiceIceVideoPath.TryOpen(preference),
                OpenRecoveryIceVideo = relay is null ? null : (preference, attempt) => LibjuiceIceVideoPath.TryOpen(preference, stunAttempt: attempt),
                RecoverDirectQuicAfterTcpReconnect = canRecoverQuic,
                RecoverIceAfterTcpReconnect = canRecoverQuic && relay is not null && LibjuiceIceVideoPath.Available,
                RequestedFeatures = target.Features,
                RequestPointerCompression = true,
                RequestPointerSync = window._requestPointerSyncForVerification,
                RequestClipboardTextWrite = true,
                RequestTextInjectionPolicy = true,
                RequestVideoScaling = requestVideoScaling,
                RequestClipboardRecovery = true,
                RequestAudioRecovery = true,
                RequestFileRecovery = true,
                RequestControlFallback = true,
                RequestDirectControlMigration = true,
                ControlTrafficCounters = _controlCounters,
                ControlFallbackCommitted = OnControlFallback,
                RequestClipboardImagePull = window._fileClipboardVerificationFactory is null,
                RequestClipboardPull = window._fileClipboardVerificationFactory is null,
                RequestQuicRecovery = recoveryAllowed,
                RequestQuicFile = canStartQuic,
                RequestQuicAttachments = canStartQuic,
                RequestQuicControl = (canStartQuic || canRecoverQuic) && target.UserName is not null && window._smoke is null,
                Network = guest is null ? target.Network : NetworkMode.Tcp,
                OpenDeviceKey = target.FullControl ? window._sessionDeviceKeyForVerification ?? WindowsDeviceKey.Open : null,
                ConnectRelayQuic = canStartQuic && guest is null ? WindowsQuicDatagrams.ConnectRelay : null,
                ConnectQuic = canStartQuic || canRecoverQuic ? OpenQuic : null,
                RequestedDisplayVersion = target.DisplayVersion,
                RequestedVideoVersion = VideoSettingsProtocol.Version
            };
            client.ConnectionStepChanged += step =>
            {
                _networkDiagnostics.RecordConnectionStep(step);
                ViewerSessionLog.Record($"connection_step={step}", correlationId: _diagnosticId);
            };
            client.IceRecoveryDiagnostic += message =>
            {
                _networkDiagnostics.RecordIceDiagnostic(message);
                ViewerSessionLog.Record(message, correlationId: _diagnosticId);
            };
            client.PhaseChanged += phase =>
            {
                _attemptStage = phase switch
                {
                    ConnectionPhase.Authenticating => "authenticating",
                    ConnectionPhase.AwaitingApproval => "awaiting-approval",
                    ConnectionPhase.Negotiating => "negotiating",
                    ConnectionPhase.Connected => "session-setup",
                    _ => "connect"
                };
                if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested)
                    window.SetConnectionPhase(phase);
            };
            return client;
        }

        private async Task ConnectSessionClientAsync()
        {
            if (_codecPreference == VideoCodecPreference.Hevc && !_offerHevc ||
                _codecPreference == VideoCodecPreference.Av1 && !_offerAv1)
                throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
            LocalizedText.Bind(window.status, "Text", "Viewer.StatusConnecting");
            using var connecting = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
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
                        if (window._smoke?.SavedUserName is not null) return false;
                        if (target.Relay is { } route && !route.MatchesFingerprint(presented)) return false;
                        if (!await window.ConfirmPasswordServer(presented, ct)) return false;
                        try { PasswordLoginSettings.SaveServerPin(target.Relay is { } device ? RelayStorageKey(device) : endpoint, presented); }
                        catch (Exception error) when (CredentialError(error)) { ViewerSessionLog.Record("server-pin-save-failed", error); }
                        return true;
                    }
                    await _connection.ConnectWithPassword(target.Host, target.Port, trustedPin,
                        target.UserName, target.Token, Confirm, connecting.Token, reconnectOnly: previousPin is not null,
                        deviceCredential: credential,
                        confirmTakeover: ct => _bitmapProbe is null ? window.ConfirmSessionTakeover(ct) : Task.FromResult(false),
                        confirmRdpTakeover: ct => _bitmapProbe is null ? window.ConfirmSessionTakeover(ct, "Admission.RdpTakeoverBody") : Task.FromResult(false));
                    if (!App.VerificationMode && target.Relay is null && _connection.IssuedDeviceCredential is { } issued)
                    {
                        try { PasswordLoginSettings.SaveDeviceCredential(endpoint, issued); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                        { ViewerSessionLog.Record("device-credential-save-failed", error); }
                    }
                }
                else if (previousPin is not null) await _connection.ConnectByPinnedApproval(target.Host, target.Port, previousPin, connecting.Token);
                else if (target.Strict) await _connection.Connect(target.Host, target.Port, target.Pin, target.Token, connecting.Token);
                else await _connection.ConnectByApproval(target.Host, target.Port, connecting.Token);

                if (_codecPreference == VideoCodecPreference.Av1 && !_connection.Capabilities.Contains(MediaProtocol.Av1) ||
                    _codecPreference == VideoCodecPreference.Hevc && !_connection.Capabilities.Contains(MediaProtocol.Hevc) ||
                    _codecPreference == VideoCodecPreference.H264 && !_connection.Capabilities.Contains("h264"))
                    throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
            }
            catch (OperationCanceledException error) when (!_cancellation.IsCancellationRequested)
            {
                throw new IOException("Timed out waiting for Host connection/approval", error);
            }
        }

        private async Task StartSessionComponentsAsync(int? initialAutomaticHeight)
        {
            if (_bitmapProbe?.ExpectsRgbDelta == true && !_connection.SupportsLosslessRgbDelta)
                throw new InvalidDataException("The bitmap probe requires negotiated RGB delta support");
            if (window._smoke?.BitmapProbeFrameRate is int requestedRate)
            {
                var agreed = _connection.VideoSettings ?? throw new InvalidDataException("The bitmap probe requires negotiated video settings for --fps");
                Console.WriteLine($"bitmap_probe_rate requested_fps={requestedRate} negotiated_fps={agreed.FramesPerSecond} target_bitrate={agreed.Bitrate}");
            }
            if (window._managedComputer) window._managedSessionFingerprint = _connection.VerifiedFingerprint;
            _established = true;
            _connectedAt = Stopwatch.GetTimestamp();
            onConnected();
            if (_videoSettingsTest) _cancellation.CancelAfter(TimeSpan.FromSeconds(12));
            if (_bitmapProbe is not null) _cancellation.CancelAfter(TimeSpan.FromSeconds(45));
            window.token.Clear();

            var permissionGate = new AccessGate();
            permissionGate.Approve(_connection.Features);
            _permissionGate = permissionGate;
            window._sessionPermissions = permissionGate;
            window._inputVersion = _connection.InputVersion;
            window._inputAuthorized = true;
            if (_bitmapProbe is not null)
            {
                window._inputAuthorized = false;
                foreach (string feature in SessionCapabilities.All) permissionGate.RevokeFeature(feature);
            }
            window._lockedConsoleInput = _connection.SupportsLockedConsoleSas;
            if (window._lockedConsoleInput || _connection.SignInGrant.HasValue) window._reconnectCover?.ClearFrame();
            window.StartDisplaySession(_connection);
            ViewerSessionLog.Record($"video_transport={_connection.Video.TransportName} key_repair={_connection.KeyFrameRepair} striped_parity={_connection.PredictionParityBudgetPercent} adaptive_reorder={_connection.AdaptiveReorder}",
                correlationId: _diagnosticId);
            window.BeginVideoSettings(_connection, _connectionPreferences with { RgbLossless = target.RgbLossless, H264444 = target.H264444 },
                initialAutomaticHeight);

            _controlTraffic = new(_connection.Control, leaveOpen: true, sharedCounters: _controlCounters);
            _fileTraffic = _connection.Data is null ? null : new(_connection.Data, sharedCounters: _fileCounters);
            var clipboardCounters = new TrafficAccountingCounters();
            _clipboardTraffic = _connection.ClipboardData is null ? null : new(_connection.ClipboardData, sharedCounters: clipboardCounters);
            _audioTraffic = _connection.AudioData is null ? null : new(_connection.AudioData, sharedCounters: _audioCounters);
            if (_fileTraffic is not null && _bitmapProbe is null)
            {
                await window.StartFileSession(_connection, _fileTraffic, _cancellation.Token, error =>
                {
                    if (_connection.SupportsFileRecovery) _initialFileFailure.TrySetResult(error);
                    else Failed("file", "file-read", error);
                });
                if (_connection.SupportsFileRecovery) _fileFailureWatch = WatchFileFailureAsync();
                if (App.VerificationMode) window._fileConnectionForVerification?.Invoke(_connection);
            }
            _clipboardOffers = _clipboardTraffic is null || _bitmapProbe is not null ? null :
                window.StartRichClipboard(_connection, _clipboardTraffic, clipboardCounters, permissionGate, _cancellation.Token, _localRelayFixture);
            window.StartAudio(_connection, _audioTraffic, permissionGate, _metrics, _cancellation.Token);
            window._updateVideoPause = UpdateVideoPause;
            UpdateVideoPause();
            window._sessionSupportsMicrophone = _bitmapProbe is null && _connection.SupportsMicrophone;
            window._microphoneStatus = window._sessionSupportsMicrophone ? "Microphone.Off" : StatusResource(_connection.MicrophoneUnavailable);
            window._microphoneConnection = _connection;
            window.RefreshMicrophoneMenu();

            long initialCoalescedMoves = window._outgoing.CoalescedMoves;
            long initialDroppedPointerMoves = Interlocked.Read(ref window._droppedPointerMoves);
            string? AttachmentPaths()
            {
                bool files = window._fileClient?.Active == true && permissionGate.Allows(SessionCapabilities.FileTransfer);
                bool clipboard = window._richClipboardSession is { Completion.IsCompleted: false, FileFallbackActive: false } &&
                    ClipboardFormats.Granted(permissionGate).Any;
                bool audio = window._audioSession is { Completion.IsCompleted: false } && permissionGate.Allows(SessionCapabilities.SystemAudio);
                if (!files && !clipboard && !audio) return null;
                string Label(SessionPath path) => SessionPaths.Label(path, Strings.Get("Viewer.PathDirect"), includeTransport: true);
                return Strings.Format("Viewer.AttachmentPaths", files ? Label(_connection.FilePath) : "—",
                    clipboard ? Label(_connection.ClipboardPath) : "—", audio ? Label(_connection.AudioPath) : "—");
            }
            ViewerAudioStatistics? AudioStatistics()
            {
                if (window._audioSession is not { Completion.IsCompleted: false } sound) return null;
                var udp = _connection.AudioUsesDatagrams ? _connection.AudioDatagrams?.ReadStatistics() : null;
                string protocol = udp is not null ? "QUIC Datagram" :
                    _connection.AudioRecoveryCount == 0 && _connection.AudioUsesQuic ? "QUIC Stream" : "TCP/TLS";
                return new(sound, _connection.SystemAudioOpusBitrate == 0 ? "PCM" : "Opus", protocol,
                    sound.PayloadBytes, sound.LateFrames,
                    sound.BufferedFrames * 1000d / AudioProtocol.Rate + (udp?.BufferedMs ?? 0),
                    sound.DeviceRecoveries, _connection.AudioRecoveryCount, _connection.HostAudioQueue);
            }

            window.BeginStatistics(() =>
            {
                string transport = _connection.Video.TransportName;
                return new(_metrics.Snapshot(_decoded.Dropped + Interlocked.Read(ref _skipped), _decoded.Depth),
                    Volatile.Read(ref _receivedFrames), Interlocked.Read(ref _gpuFrames), Interlocked.Read(ref _cpuFrames),
                    Interlocked.Read(ref _readbackBytes), Volatile.Read(ref _rendererGenerations), transport, _connection.VideoFallback,
                    _connection.ReadVideoNetworkStatistics(), _connection.HostVideoQueue, window._outgoing.Depth,
                    window._outgoing.CoalescedMoves - initialCoalescedMoves, _connection.VideoTransportRevision,
                    Interlocked.Read(ref window._droppedPointerMoves) - initialDroppedPointerMoves,
                    Volatile.Read(ref window._viewportVideoWidth), Volatile.Read(ref window._viewportVideoHeight),
                    _connection.ReadConfirmedPaths(), AttachmentPaths(), AudioStatistics(), KeyframeRequests: Volatile.Read(ref _keyframeRequests), Latency: _connection.Latency,
                    PacketLossPercent: _connection.PacketLossPercent,
                    NetworkDiagnostics: _networkDiagnostics.Snapshot(_connection.ReadSessionPaths(), _connection.ReadConfirmedPaths(), _connection.VideoFallback));
            }, new(_connection.DirectControlEndpoint?.ToString() ?? window.SessionEndpoint, DateTimeOffset.UtcNow,
                DiagnosticCorrelation.Current, target.UserName is null ? Strings.Get("Viewer.AuthModeApproval") : Strings.Get("Viewer.AuthModePassword"),
                _connection.InputVersion, _connection.DisplayVersion, _connection.VideoVersion, [.. _connection.Features]));

            SessionPaths? observedPaths = null, confirmedPaths = null;
            window._toolbarStatisticsSource = () =>
            {
                string transport = _connection.Video.TransportName;
                var paths = _connection.ReadSessionPaths();
                var confirmed = _connection.ReadConfirmedPaths();
                if (paths != observedPaths || confirmed != confirmedPaths)
                {
                    confirmedPaths = confirmed;
                    observedPaths = paths;
                    ViewerSessionLog.Record(FormattableString.Invariant(
                        $"adaptive_path requested={target.Network} fallback={_connection.VideoFallback ?? "none"} after_connect_ms={Stopwatch.GetElapsedTime(_connectedAt).TotalMilliseconds:F0} video_path={confirmed?.Video.ToString() ?? "unknown"} control_path={paths.Control} current_video={paths.Video}"),
                        correlationId: _diagnosticId);
                }
                return new(_metrics.ReadCounters(), transport, _connection.VideoTransportRevision,
                    Volatile.Read(ref _latestControlRtt), paths, AttachmentPaths(), _connection.Latency, _connection.PacketLossPercent);
            };

            LocalizedText.Bind(window.status, "Text", "Viewer.StatusAuthorized");
            window.ShowConnectedView(true);
            window._sessionToolbar?.SetScreenRefresh(RequestManualRefresh);
            window._sessionToolbar?.SetCaptureThumbnail(_connection.SignInGrant.HasValue || window.ManualThumbnailFrame is null
                ? null
                : () =>
                {
                    Interlocked.Exchange(ref window._captureManualThumbnailPending, 1);
                    RequestManualRefresh();
                });
            window._supportsTextInjectionPolicy = _connection.SupportsTextInjectionPolicy;
            if (_connection.SupportsWallpaperThumbnail && window.ThumbnailMode == ThumbnailSourceMode.Wallpaper)
                window._outgoing.TryWrite(WallpaperThumbnailProtocol.Request(Interlocked.Increment(ref window._sequence), window.KnownWallpaperSha256));
            if (target.FullScreen && !window._fullScreen) window.ToggleFullScreen();
            if (previousPin is not null) window._outgoing.TryWrite(new("keyframe-v2", ++window._sequence));
            window._independentDisplayClient = _connection;
            window._independentDisplayClock = Stopwatch.GetTimestamp();
        }

        private void StartHeartbeats()
        {
            TimeSpan HeartbeatInterval() => TimeSpan.FromSeconds(_connection.Video.TransportName == "UDP" ? 1 : 5);
            _heartbeat = new() { Interval = HeartbeatInterval() };
            _heartbeat.Tick += (_, _) =>
            {
                _heartbeat.Interval = HeartbeatInterval();
                _blurTrace?.Flush();
                if (_cancellation.IsCancellationRequested) { _heartbeat.Stop(); return; }
                var ping = new Packet("ping-v2", ++window._sequence, QueryVideoQueue: true);
                _roundTrip.Sent(ping.Sequence);
                if (!window._outgoing.Writer.TryWrite(ping)) _cancellation.Cancel();
            };
            _heartbeat.Start();

            if (window._smoke is null && !App.VerificationMode)
            {
                _routeHeartbeat = new() { Interval = TimeSpan.FromMilliseconds(250) };
                _routeHeartbeat.Tick += OnRouteHeartbeatTick;
                NetworkChange.NetworkAddressChanged += NetworkChanged;
                NetworkChange.NetworkAvailabilityChanged += NetworkChanged;
                _routeHeartbeat.Start();
            }
        }

        private void NetworkChanged(object? sender, EventArgs args) => _networkProbe.Notify();

        private void OnRouteHeartbeatTick(object? sender, EventArgs args)
        {
            if (_cancellation.IsCancellationRequested || Volatile.Read(ref _receivedFrames) == 0) return;
            var action = _networkProbe.Poll();
            if (action == NetworkProbeAction.Ping) _connection.NetworkChanged();
            if (action == NetworkProbeAction.Reconnect)
            {
                Failed("control", "control-read", new IOException("Host did not respond after the local network changed"));
                _routeHeartbeat!.Stop();
                return;
            }
            if (action != NetworkProbeAction.Ping)
            {
                bool enabled = !_videoPaused && window.IsVisible && window.WindowState != WindowState.Minimized &&
                    !_networkProbe.ChangePending && Volatile.Read(ref _firstFrameLogged) != 0;
                if (enabled)
                {
                    if (_connection.Video.TransportName == "UDP" && _keyRecovery.TryRequest(timer: true))
                        RequestKeyFrame();
                    _connection.PollVideoBootstrap();
                    if (_connection.ReadSessionPaths().Video is SessionPath.Relay or SessionPath.RelayQuic) window.RestoreRelayQuality();
                    if (window._qualityRecovery.Active) window.PumpQualityRecovery(_metrics.ReadCounters().ElapsedSeconds);
                }
                long received = Volatile.Read(ref _receivedFrames);
                long shown = Interlocked.Read(ref _gpuFrames) + Interlocked.Read(ref _cpuFrames);
                var decision = _stall.Poll(Environment.TickCount64, enabled, received, shown,
                    Interlocked.Read(ref _inputPackets), window._sequence + 1);
                if (decision == VideoStallAction.None) return;
                if (decision != VideoStallAction.Healthy)
                    ViewerSessionLog.Record($"weak_network action={decision} {_stall.Report(received, shown)} transport={_connection.Video.TransportName}",
                        correlationId: _diagnosticId);
                switch (decision)
                {
                    case VideoStallAction.Probe:
                        if (!window._outgoing.TryWrite(new Packet("ping-v2", ++window._sequence, QueryVideoQueue: true,
                            Text: _connection.CanRebindVideo ? TcpVideoRebindProtocol.Capability : null)))
                            _stall.CancelProbe();
                        break;
                    case VideoStallAction.Refresh:
                        if (_keyRecovery.Pending && !_keyRecovery.TryRequest()) break;
                        // A full queue must not disconnect a session just for an optional refresh.
                        if (window._outgoing.TryWrite(new Packet("keyframe-v2", ++window._sequence)))
                            Interlocked.Increment(ref _keyframeRequests);
                        break;
                    case VideoStallAction.SlowReply:
                        window.ReduceVideoAfterStall(_metrics.ReadCounters().ElapsedSeconds);
                        break;
                    case VideoStallAction.Rebind:
                        if (_connection.BeginVideoRebind(window._sequence + 1) &&
                            !window._outgoing.TryWrite(new Packet("keyframe-v2", ++window._sequence, Text: TcpVideoRebindProtocol.Capability)))
                            Failed("media", "media-read", new VideoStallException());
                        break;
                    case VideoStallAction.Reconnect:
                        _routeHeartbeat!.Stop();
                        Failed("control", "control-read", new VideoStallException());
                        break;
                }
                return;
            }
            _stall.CancelProbe();
            var ping = new Packet("ping-v2", ++window._sequence, QueryVideoQueue: true);
            _networkProbe.Sent(ping.Sequence);
            _roundTrip.Sent(ping.Sequence);
            if (!window._outgoing.Writer.TryWrite(ping))
            {
                Failed("control", "control-write", new IOException("Could not queue the network recovery probe"));
                _routeHeartbeat!.Stop();
            }
        }

        private void TryInitializeGpuView()
        {
            _negotiated444 = _connection.Capabilities.Contains("h264-444") || _connection.Capabilities.Contains(MediaProtocol.Hevc444);
            bool negotiatedHybrid = _connection.Capabilities.Contains(MediaProtocol.HybridTextRefinement);
            if (window._smoke?.BitmapProbeCodec == MediaCodec.H264444)
            {
                Console.WriteLine($"bitmap_probe_444 six_threads={_connection.SupportsH264444SixThreads}");
                if (window._smoke.BitmapProbeChromaShortGop)
                    Console.WriteLine($"bitmap_probe_444_short_gop enabled={_connection.SupportsH264444ShortGop}");
            }
            if (_negotiated444 || negotiatedHybrid || !_connection.Capabilities.Contains("h264")) _preferGpu = false;
            if (!_preferGpu) return;
            try
            {
                window._nativeView = new()
                {
                    PointerRegionChanged = window.RefreshPointerPresentation,
                    LocalPointerOverlay = (x, y) => window.IsLocalPointer(x, y),
                    Input = window.Send,
                    RichInput = window._inputVersion == 2 ? window.SendRich : null,
                    PointerMove = window.SendPointerMove,
                    PreparePointerAction = window.PreparePointerModifiers,
                    LetWindowsHandleKey = window.LetWindowsHandleKey,
                    InputBacklogExceeded = () => _cancellation.Cancel(),
                    InputFocusLost = window.ReleaseHeldInputs,
                    InputCaptureLost = window.ReleaseMouseButtons,
                    RenderInvalidated = () => _repaintSignal.Set()
                };
                window.videoPanel.Children.Add(window._nativeView);
                window._nativeView.SetViewport(window.CurrentViewport);
                window.renderPanel.UpdateLayout();
                window._gpuViewportActive = true;
                _hwnd = window._nativeView.Handle;
                if (_hwnd == 0) throw new InvalidOperationException("Render child HWND not available");
                window.image.Visibility = Visibility.Collapsed;
            }
            catch (Exception e)
            {
                if (window._smoke is null) ViewerSessionLog.Record("gpu-recovery stage=gpu-child-init", e);
                _preferGpu = false;
                window._gpuViewportActive = false;
                if (window._nativeView is not null)
                {
                    window.videoPanel.Children.Remove(window._nativeView);
                    try { window._nativeView.Dispose(); }
                    catch (Exception cleanup) { ViewerSessionLog.Record("gpu-child-cleanup", cleanup); }
                    window._nativeView = null;
                }
                window.image.Visibility = Visibility.Visible;
                LocalizedText.Bind(window.status, "Text", () => Strings.Get("Viewer.GpuUnavailable") + e.Message);
            }
        }

        private async Task CleanupAsync()
        {
            if (_routeHeartbeat is not null)
            {
                _routeHeartbeat.Stop();
                NetworkChange.NetworkAddressChanged -= NetworkChanged;
                NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
            }
            if (window._connectionRun is not null && _established && !lifetime.IsCancellationRequested && window.PipelineAllowsReconnect &&
                _attemptError is not null && ConnectionRecovery.IsTransient(_attemptError))
            {
                var still = window._lockedConsoleInput || _connection.SignInGrant.HasValue ? null : _reconnectFrame ??
                    (window.image.Visibility == Visibility.Visible ? window.image.Source as BitmapSource : null);
                window.BeginReconnectView(still, signingIn: _connection.SignInGrant.HasValue);
            }
            else if (_attemptError is RemoteSessionEndedException or AuthenticationException &&
                _attemptError is not HostAdmissionException { Reason: "admission-busy-v5" })
                window._reconnectCover?.ClearFrame();

            _decoded.Complete();
            while (_decoded.TryRead(out var abandoned)) abandoned.Frame.Dispose();
            window._sessionToolbar?.SetScreenRefresh(null);
            window._sessionToolbar?.SetCaptureThumbnail(null);
            window._displayGpuRepaint = null;
            window._independentDisplayClient = null;
            _gpuMediaNotice?.Close();
            window._updateVideoPause = null;
            window.StateChanged -= BitmapWindowStateChanged;
            window.image.IsVisibleChanged -= BitmapVisibilityChanged;
            CompositionTarget.Rendering -= RenderPendingBitmap;
            _blurTrace?.Flush();
            _heartbeat?.Stop();
            _cancellation.Cancel();
            window.EndStatistics();
            window.EndVideoSettings();
            window.EndDisplaySession();
            window.EndViewport();
            window.ResetInputState();
            window.ReleaseHeldInputs();
            window._pointerPresentationChanged = null;
            window.SetPointerPresentation(false);
            window.EndRemotePointerSync();
            _cpu.Clear();
            window.image.Visibility = Visibility.Visible;
            try { await _fileRecovery; } catch (Exception) { }
            await _fileFailureWatch;
            _restoreFullScreen = window._fullScreen;
            if (_established) _retryFeatures = SessionCapabilities.All;
            long viewerFileTx = window._fileClient?.UploadedBytes ?? 0, viewerFileRx = window._fileClient?.DownloadedBytes ?? 0;
            long viewerAudioRx = window._audioSession?.PayloadBytes ?? 0;
            window._sessionPermissions?.Revoke();
            window._sessionPermissions = null;
            await window.EndRichClipboard();
            await window.EndAudio();
            await window.EndMicrophone();
            bool recoverFiles = _established && !lifetime.IsCancellationRequested && window.PipelineAllowsReconnect &&
                _attemptError is not null && ConnectionRecovery.IsTransient(_attemptError);
            await window.EndFileSession(recoverFiles ? _connection : null);
            window._lastChannelTraffic = new(_controlTraffic?.Snapshot() ?? new(0, 0), Interlocked.Read(ref _videoReceivedBytes),
                _fileTraffic?.Snapshot() ?? new(0, 0), _clipboardTraffic?.Snapshot() ?? new(0, 0), _audioTraffic?.Snapshot() ?? new(0, 0));
            if (_established && window._smoke is null) ViewerSessionLog.Record("channel_traffic " + window._lastChannelTraffic.Report());
            if (_established && window._smoke is null && App.VerificationMode) Console.WriteLine("channel_traffic " + window._lastChannelTraffic.Report());
            window._gpuViewportActive = false;
            if (window._nativeView is not null) { window.videoPanel.Children.Remove(window._nativeView); window._nativeView.Dispose(); window._nativeView = null; }
            window._session = null;
            if (window._reconnectCover is null) window.ShowConnectedView(false);

            ReportSmokeResult(viewerFileTx, viewerFileRx, viewerAudioRx);
        }

        private void ReportSmokeResult(long viewerFileTx, long viewerFileRx, long viewerAudioRx)
        {
            string report = $"renderer={(_gpuFrames > 0 && _cpuFrames == 0 ? "d3d11" : "cpu-or-fallback")} gpu_frames={_gpuFrames} cpu_frames={_cpuFrames} full_frame_readback_bytes={_readbackBytes} received_frames={_receivedFrames} resizes={_resizeCount} renderer_generations={_rendererGenerations} keyframe_requests={_keyframeRequests} simulated_device_losses={_simulatedLosses} idle_repaints={_idleRepaints} hidden={_hiddenPresents} occluded={_occludedPresents} gpu_busy={_busyPresents} file_tx_bytes={viewerFileTx} file_rx_bytes={viewerFileRx} audio_rx_bytes={viewerAudioRx} " + window._lastChannelTraffic!.Report() + " " + _metrics.Report(_decoded.Dropped + _skipped, _decoded.Depth);
            if (window._smoke is { GatewayProbe: true, RequireUdp: true } && previousPin is null && _established &&
                !lifetime.IsCancellationRequested && _attemptError is not null && ConnectionRecovery.IsTransient(_attemptError))
                Console.WriteLine("gateway_interrupted error=" + _attemptError.GetType().Name);
            else if (window._smoke is not null && !window._smoke.ReconnectTest)
            {
                var resources = GraphicsDiagnostics.Resources();
                bool gatewayHealthy = !window._smoke.GatewayProbe || (window._gatewayStopRequested &&
                    window._lastPipelineFailure is null && _attemptError is null or OperationCanceledException);
                if (!gatewayHealthy)
                    Console.Error.WriteLine($"gateway_failure worker={window._lastPipelineFailure?.Worker} stage={window._lastPipelineFailure?.Stage} error={(window._lastPipelineFailure?.Error ?? _attemptError)?.GetType().Name}");
                bool faultsVerified = gatewayHealthy && (!window._smoke.IdleSessionTest || (_heartbeatReplies >= 4 && _pacing.Elapsed.TotalSeconds >= 25 && (_receivedFrames == 1 || window._smoke.DesktopSample))) && (!window._smoke.IdleRepaintTest || (_idleRepaints >= 2 && _resizeCount >= 2 && _receivedFrames == 1)) && (!window._smoke.SimulateDeviceLoss || (_simulatedLosses == 3 && _gpuFrames >= 30 && _cpuFrames > 0)) && (!window._smoke.SimulateGap || (_keyframeRequests > 0 && _rendererGenerations >= 2));
                bool visibilityVerified = !window._smoke.FixedMediaBudget || !window._smoke.RequireGpu || (_gpuFrames >= window._smoke.Frames * .9 && _hiddenPresents == 0 && _occludedPresents == 0);
                bool recoveryVerified = !_autoRecoveryTest || _recoveryTcpFrames >= 5 && _recoveryUdpFrames >= 5 && _heartbeatReplies >= 2 && _recoveryFrameIntervalMs is > 0;
                bool statisticsVerified = window._smoke.BitmapProbeStatistics != true || _statisticsProbe is { Updates: >= 2 };
                if (_bitmapProbe is not null)
                    Console.WriteLine($"bitmap_probe_statistics open={window._smoke.BitmapProbeStatistics} updates={_statisticsProbe?.Updates ?? 0}");
                bool settingsVerified = (!_videoSettingsTest || _videoSettingsProbePassed) && (_bitmapProbe is null || _bitmapProbe.Report(_keyframeRequests));
                if (_recoveryFrameIntervalMs is double recoveryMs)
                    Console.WriteLine(FormattableString.Invariant($"auto_recovery_first_tcp_to_first_udp_frame_ms={recoveryMs:F2}"));
                Console.WriteLine("viewer_result " + System.Text.Json.JsonSerializer.Serialize(new
                {
                    client = "wpf", pid = Environment.ProcessId, scenario = window._smoke.Renderer,
                    renderer = _gpuFrames > 0 && _cpuFrames == 0 ? "d3d11" : "cpu-or-fallback",
                    received = _receivedFrames, submitted = _gpuFrames + _cpuFrames
                }));
                if ((window._smoke.FixedMediaBudget ? _receivedFrames == window._smoke.Frames && window._smokeFrames > 0 : window._smokeFrames >= window._smoke.Frames) && (!window._smoke.RequireGpu || (_gpuFrames > 0 && _readbackBytes == 0 && _cpuFrames == 0)) && resources.Empty && faultsVerified && visibilityVerified && recoveryVerified && settingsVerified && statisticsVerified && (window._smoke.RequireUdp != true || _connection.Video?.TransportName == "UDP"))
                    Console.WriteLine("PASS WPF " + report + $" heartbeat_replies={_heartbeatReplies} recovery_tcp_frames={_recoveryTcpFrames} recovery_udp_frames={_recoveryUdpFrames} native_live_resources=0");
                else
                {
                    Environment.ExitCode = 1;
                    Console.Error.WriteLine("FAIL WPF " + report + $" resources_empty={resources.Empty}");
                }
            }
            else Debug.WriteLine("viewer " + report);
        }

        private void Failed(string worker, string stage, Exception error)
        {
            if (_cancellation.IsCancellationRequested || !_pipelineFailures.Record(worker, stage, Volatile.Read(ref _receivedFrames), error)) return;
            window._lastPipelineFailure = _pipelineFailures.First;
            if (window._smoke is null)
                ViewerSessionLog.Record($"pipeline-failure worker={worker} stage={stage} received_frames={window._lastPipelineFailure!.CompletedFrames}", window._lastPipelineFailure.Error);
            if (_bitmapProbe is not null) Console.Error.WriteLine($"Bitmap probe failed at {stage}: {error.Message}");
            _pipelineFailed.TrySetResult();
        }

        private async Task Observe(Func<Task> work, string worker, string stage)
        {
            try { await work(); }
            catch (Exception error) { Failed(worker, stage, error); throw; }
        }

        private async Task WatchFileFailureAsync()
        {
            try
            {
                var error = await _initialFileFailure.Task.WaitAsync(_cancellation.Token);
                try { await _fileRecovered.Task.WaitAsync(FileRecoveryProtocol.AttachTimeout + TimeSpan.FromSeconds(4), _cancellation.Token); }
                catch (TimeoutException) { Failed("file", "file-read", error); }
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        }
    }
}
