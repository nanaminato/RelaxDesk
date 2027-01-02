using RelaxDesk.Windows.Viewer;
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
        private ViewerNetworkSubscription? _networkEvents;
        private readonly NetworkChangeProbe _networkProbe = new();
        private readonly NetworkDiagnosticRecorder _networkDiagnostics = new();
        private readonly VideoStallRecovery _stall = new();
        private long _lastVideoReceived;
        private readonly ViewerControlWriter _writer = new();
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

            using var guest = await ViewerGuestRoute.Open(target.Relay, target.PathPreference,
                WindowsDeviceKey.OpenViewer, cancellation.Token);
            using var relay = guest is not null || target.Relay is null ? null :
                new DeviceRelayTransport(target.Relay, target.DirectoryAliases) { OpenViewerKey = WindowsDeviceKey.OpenViewer };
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
                window._weakProbe?.Interrupted(error);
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
                SignInHandoff.From(_connection),
                _connection.EndAfterSignIn);
        }

    }
}
