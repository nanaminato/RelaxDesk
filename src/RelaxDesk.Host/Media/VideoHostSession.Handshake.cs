using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Diagnostics;
using RelaxDesk.Host.Session;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Session;
using RelaxDesk.Windows.Transfers;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Host.Media;

internal static partial class VideoHostSession
{
    private sealed partial class SessionRunner(
        TcpListener listener,
        TcpClient controlSocket,
        SslStream control,
        HostMediaIdentity identity,
        Packet hello,
        string backend,
        CancellationToken stop,
        string[]? grantedFeatures,
        string? selectedFileRoot,
        FileTransferResumeStore? fileResumes,
        string? selectedDisplay,
        AdminInputConnection? elevated,
        string? shellSessionId,
        AttachmentRouter? attachments,
        SingleSessionAdmission.Lease? lease,
        SingleSessionAdmission? admission,
        WindowsDisplaySelection? testDisplay,
        WindowsDisplaySelection? lockedDisplay,
        ShellBridge.Session? shellSession,
        Func<string?>? commitAdmission,
        HostMicrophoneDriver? microphoneDriver,
        bool splitStack,
        string? deviceFingerprint,
        HostSessionDeadline? sessionDeadline,
        bool chromaShortGopFixture,
        string? expectedDisplayIdentity) : IAsyncDisposable
    {
        private const int MaximumIndependentDisplays = 2;

        private readonly Action? _recordInputActivity = sessionDeadline?.RecordInput;
        private readonly X509Certificate2 _certificate = identity.Certificate;
        private readonly bool _synthetic = backend.StartsWith("test-", StringComparison.Ordinal);

        // Negotiated session configuration
        private string[] _capabilities = [];
        private bool _microphoneFixture;
        private VideoPolicy _videoPolicy = new();
        private WindowsSessionSnapshot? _originalDesktop;
        private bool _lockedConsole;
        private bool _independentOnly;
        private WindowsDisplaySelection? _displaySelection;
        private string? _fixtureDisplayMode;
        private bool _fixtureSustainedDisplay;
        private bool _fixtureOversizedDisplays;
        private bool _fixtureDisplays;
        private int _fixtureDisplayDrops;
        private bool _sharedVideoBudget;
        private HostDisplaySession? _displays;
        private HostResolutionLease? _resolution;
        private int _displayVersion;
        private string[] _features = [];
        private WindowsFileRoot? _fileRoot;
        private ClipboardFileSources? _clipboardSources;
        private bool _resumeFiles, _durableUploads, _clipboardDownloads, _transferBrowse, _sendTo;
        private bool _fileRecovery;
        private bool _iceAfterTcpReconnect;
        private bool _directAfterTcpReconnect;
        private bool _iceRecovery;
        private bool _highChromaBlocked;
        private H264444Codec? _highChroma;
        private Hevc444Codec? _hevc444;
        private bool _chromaShortGop;
        private bool _offerQuic;
        private bool _directRecovery;
        private bool _recoverVideo;
        private Stream? _relayProxy;
        private volatile bool _relayRecovery;
        private readonly Lock _pathLock = new();
        private bool _iceRefresh;
        private SessionTicket? _quicTicket;
        private SessionTicket _ticket = null!;
        private SessionTicket? _dataTicket;
        private SessionTicket? _clipboardTicket;
        private SessionTicket? _clipboardPullTicket;
        private SessionTicket? _audioTicket;
        private string? _opusFormat;
        private string? _audioCutFile;
        private bool _audioRecovery;
        private bool _offerDirectTcp;
        private bool _offerDirectControl;
        private bool _offerTcpFallback;
        private bool _offerStandbyKeepAlive;
        private bool _delayedClipboardImages;
        private bool _clipboardRecovery;
        private bool _pointerSync;
        private HostVideoSettings? _video;
        private string _diagnosticSessionId = "";
        private Guid _microphoneControlScope;
        private bool _microphoneDriverAvailable;
        private bool _microphoneAvailable;
        private string? _microphoneUnavailable;
        private bool _repairKeys;
        private int _predictionBudget;
        private bool _striped;
        private bool _reservePredictionBitrate;
        private bool _mediaClock;
        private RelayFrameWindow? _relayWindow;
        private bool _offerAudioDatagrams;
        private bool _canRebind;
        private bool _offerControlFallback;
        private bool _offerControlKeepAlive;
        private bool _recoverQuicControl;
        private bool _supportsVideoPause;
        private bool _supportsWallpaperThumbnail;
        private bool _supportsTextInjectionPolicy;
        private bool _textResults, _clipboardTextWrite;
        private bool _videoScaling;

        // Disposables owned across session lifetime (disposed in reverse order in DisposeAsync)
        private WindowsQuicDatagrams? _datagrams;
        private LibjuiceIceVideoPath? _iceVideo;
        private AttachmentRouter.Slot? _clipboardPullSlot;
        private AttachmentRouter.Slot? _mediaSlot;
        private AttachmentRouter.Slot? _dataSlot;
        private AttachmentRouter.Slot? _clipboardSlot;
        private AttachmentRouter.Slot? _audioSlot;
        private CancellationTokenSource? _attach;
        private IncomingConnection? _mediaConnection;
        private IncomingConnection? _relayVideoConnection;
        private IncomingConnection? _dataConnection;
        private IncomingConnection? _clipboardConnection;
        private IncomingConnection? _clipboardPullConnection;
        private IncomingConnection? _audioConnection;
        private CancellationTokenSource? _session;
        private SslStream? _quicControl;
        private readonly BandwidthCoordinator _bandwidth = new();
        private SemaphoreSlim? _controlWrite;
        private CancellationTokenSource? _audioLifetime;
        private FileTransferClient? _clipboardPullClient;
        private CancellationTokenSource? _fileSession;
        private CancellationTokenSource? _clipboardLifetime;
        private ClipboardContentSession? _richClipboard;
        private ReplacementOwner? _replacementOwner;
        private CancellationTokenSource? _initialUdpLifetime;
        private WindowsInputSession? _inputDesktop;

        // Runtime transport, state and synchronization
        private int _quicBudget;
        private bool _tryQuicFile, _tryQuicAttachments, _tryQuicControl;
        private SslStream? _standbyMedia;
        private bool _directTcpStandby;
        private IVideoFrameChannel _videoChannel = null!;
        private IVideoFrameChannel? _standbyVideo;
        private OpusAudioDatagrams? _audioDatagrams;
        private bool _prepareDirectControl;
        private bool _stopAttachmentListener;

        private readonly TrafficAccountingCounters _controlCounters = new();
        private TrafficAccountingStream _controlTraffic = null!;
        private ControlFallbackChannel? _controlFallback;
        private DirectControlMigration? _quicRecoveryControl;
        private TaskCompletionSource<DirectControlMigration?>? _directControlReady;

        private readonly TrafficAccountingCounters _fileCounters = new();
        private TrafficAccountingStream? _dataTraffic;
        private readonly TrafficAccountingCounters _clipboardCounters = new();
        private TrafficAccountingStream? _clipboardTraffic;
        private readonly TrafficAccountingCounters _audioCounters = new();
        private TrafficAccountingStream? _audioTraffic;

        private long _mediaSentBytes;
        private long _microphoneReceivedBytes;
        private readonly LatestQueue<QueuedFrame> _queue = new(QuicSendStatistics.HostVideoQueueCapacity);
        private long _captureBackpressureTicks, _queueBackpressureTicks;
        private long _lastCaptured, _lastEncoded, _lastSendMs;
        private readonly ProducerWatchdog _producerWatch = new();
        private readonly AccessGate _gate = new();

        private AudioStreamSession? _activeAudio;
        private RecoveredPath? _activeRecovered;
        private readonly FileLinkBudget _clipboardBudget = new();
        private ClipboardFilePull? _remoteFiles;
        private readonly TaskCompletionSource<IFileClipboardPublisher?> _clipboardReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private long _clipboardAttempt;
        private long _lastMicrophoneRequest;
        private MicrophoneAdmission _microphoneAdmission = null!;
        private AttachmentRouter? _fixtureMicrophoneRouter;
        private MicrophoneScope? _fixtureMicrophoneTarget;
        private CancellationTokenSource? _fixtureMicrophoneLifetime;
        private Task _fixtureMicrophoneWorker = Task.CompletedTask;
        private long _fixtureMicrophoneRequest;
        private AttachmentRouter? _displayRouter;

        private long _videoPauseRevision;
        private long _lastVideoPauseRequest;
        private long _lastWallpaperThumbnailRequest;
        private readonly ConcurrentDictionary<string, long> _independentVideoPause = new(StringComparer.Ordinal);
        private int _forceKeyFrame = 1;
        private long _lastVideoWritten;
        private TcpTlsVideoChannel? _replacement;
        private bool _hevcHdr;
        private int _disableHdr;
        private int _disableHevc;
        private int _disableAv1;
        private int _forceIndependentRgb;
        private int _fallbackRequested;
        private string? _hostFallbackReason;
        private RecoveryProbe? _currentProbe;
        private long _lastRecoveryOffer;
        private long _preparedRecoveryControl;
        private long _lastConfirmedRecoveryControl;
        private RecoveredPath? _recoveryVideo;
        private readonly TaskCompletionSource _firstFrameSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstStandbyFrameSent = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private QuicBitrateController? _adaptation;
        private TestDesktopPauseClock? _pauseClock;
        private DesktopElevationPause _desktopPause = null!;
        private bool _simulatedPause;
        private int _transitionPhase;
        private readonly FirstSessionFailure _failures = new();

        private WindowsDisplaySelection? _inputTarget;
        private readonly object _independentInputSync = new();
        private readonly ConcurrentDictionary<string, (long Generation, WindowsDisplaySelection? Selection)> _independentInputTargets = new();
        private bool _elevatedInputForwarded;
        private string? _elevatedDisplay;
        private Func<bool> _canForwardInput = null!;
        private int _ignoredDisplayInputs;
        private bool _ordinaryInputBlocked;
        private int _firstInputApplied;
        private DesktopBinding? _desktopBinding;
        private readonly Dictionary<string, Task> _displayWorkers = new(StringComparer.Ordinal);
        private long _lastDisplayRequest;

        private LatestQueue<PointerObservation>? _pointerQueue;
        private LatestQueue<Packet>? _encoderStatusQueue;
        private ChromaCapturePacer? _chromaPacer;
        private uint? _loopbackSession;

        public async Task ExecuteAsync()
        {
            if (!await NegotiateHandshakeAsync()) return;
            if (!await EstablishAttachmentsAsync()) return;
            try { await RunSessionAsync(); }
            finally
            {
                if (_resolution?.Restore() == false)
                {
                    HostSessionLog.Write("host_resolution_restore_failed");
                    if (shellSessionId != null) ShellBridge.Emit("resolution-restore-failed", sessionId: shellSessionId);
                }
            }
        }

        private async Task<bool> NegotiateHandshakeAsync()
        {
            var capabilityList = (hello.Capabilities ?? []).Intersect(["h264", "deflate"]).ToList();
            if (capabilityList.Count == 0) throw new InvalidDataException("No common media codec");
            _microphoneFixture = backend == "test-microphone" &&
                hello.MicrophoneFormat == MicrophoneProtocol.Format && File.Exists(Path.Combine(AppContext.BaseDirectory, "opus.dll"));
            if (_synthetic && (!IsLoopback(controlSocket.Client.LocalEndPoint) || !IsLoopback(controlSocket.Client.RemoteEndPoint)))
                throw new AuthenticationException("Synthetic video testing is loopback-only");
            if (testDisplay is not null && !_synthetic)
                throw new InvalidOperationException("Fixture display requires synthetic capture");

            try
            {
                _videoPolicy = _synthetic ? backend switch
                {
                    "test-video-policy" => new(15, 2_000_000, 720),
                    "test-video-codec-policy" => new(ForceSoftwareEncoder: true, AllowH264444: false, AllowRgbLossless: false),
                    _ => new()
                } : HostVideoPolicyStore.CurrentUser().Load();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                HostSessionLog.Write($"video_policy_invalid type={error.GetType().Name}");
                await Wire.Write(control, new(VideoSettingsProtocol.PolicyUnavailableKind), stop);
                return false;
            }

            if (!_videoPolicy.AllowRgbLossless)
                capabilityList.RemoveAll(static codec => codec == "deflate");
            if (capabilityList.Count == 0)
            {
                await Wire.Write(control, new(VideoSettingsProtocol.PolicyUnavailableKind), stop);
                return false;
            }

            _originalDesktop = _synthetic ? null : WindowsSessionAccess.Read();
            _lockedConsole = elevated?.LockedConsole == true;
            if (!_lockedConsole && capabilityList is ["deflate"] &&
                hello.Capabilities?.Contains(LosslessRgbTiles.Capability) == true)
            {
                capabilityList.Add(LosslessRgbTiles.Capability);
                if (hello.Network is null && hello.Capabilities.Contains(LosslessRgbDelta.Capability))
                    capabilityList.Add(LosslessRgbDelta.Capability);
            }

            if (_lockedConsole && !_synthetic)
            {
                if (_originalDesktop is null || _originalDesktop.SessionId != _originalDesktop.ConsoleSessionId)
                    throw new WindowsSessionUnavailableException("physical-console-session-changed");
                CheckServiceDesktop(_originalDesktop);
                if (elevated?.Desktop?.ConsoleTopology is null) lockedDisplay?.EnsureCurrent();
            }
            else _originalDesktop?.EnsureAllowed();

            _displaySelection = _synthetic
                ? testDisplay
                : lockedDisplay ?? WindowsDisplaySelection.ForSharing(selectedDisplay, out _independentOnly, expectedDisplayIdentity);
            _fixtureDisplayMode = _synthetic && backend == "test-displays"
                ? Environment.GetEnvironmentVariable("RELAXDESK_TEST_INDEPENDENT_DISPLAYS") : null;
            _fixtureSustainedDisplay = _fixtureDisplayMode == "4k-bitmap-sustained";
            _fixtureOversizedDisplays = _fixtureSustainedDisplay || _fixtureDisplayMode is "4k" or "4k-capped" or "4k-recovery" or "4k-first-frame-stall";
            _fixtureDisplays = _fixtureDisplayMode == "1" || _fixtureOversizedDisplays;
            bool fixtureOversizedQualityFallback = backend == "test-quality-budget" &&
                Environment.GetEnvironmentVariable("RELAXDESK_TEST_CBR_INIT_FAILURE") == "oversized";
            if (_fixtureDisplayMode == "4k-capped") _videoPolicy = _videoPolicy with { MaximumBitrate = 6_000_000 };

            // Oversized UDP fixtures must negotiate the geometry they actually send.
            // The Viewer must continue rejecting frames outside its authorized display.
            DisplayInfo[]? syntheticTopology = BlurLabScene(backend) is not null
                ? [new("test-primary", new(0, 0, 1920, 1080), 0, 96, 96, true, false, new string('A', 64))]
                : _fixtureOversizedDisplays
                ? [new("test-primary", new(0, 0, 3840, 2160), 0, 96, 96, true, false, new string('A', 64)),
                   new("test-left", new(-3840, 0, 3840, 2160), 0, 96, 96, false, false, new string('B', 64))]
                : fixtureOversizedQualityFallback || backend is "test-oversized-udp" or "test-video-policy" or "test-window-resolution" or "test-software-resolution-pressure"
                ? [new("test-primary", new(0, 0, 2560, 1440), 0, 96, 96, true, false, new string('A', 64))] : null;
            _independentOnly |= _fixtureOversizedDisplays;
            int encoderSlots = MaximumIndependentDisplays + 1; // Include the primary preview.
            _sharedVideoBudget = _independentOnly && (attachments is not null || _fixtureDisplays) && elevated is null &&
                _videoPolicy.MaximumBitrate is int cap && cap / encoderSlots >= VideoSettingsProtocol.MinimumBitrate;
            if (_sharedVideoBudget)
                _videoPolicy = _videoPolicy with { MaximumBitrate = _videoPolicy.MaximumBitrate!.Value / encoderSlots };

            _displays = new HostDisplaySession(_displaySelection, _fixtureOversizedDisplays ? "test-primary" : _synthetic ? selectedDisplay : null,
                hello.DisplayVersion, backend == "test-topology", syntheticTopology,
                fixedTopology: testDisplay is not null, independentOnly: _independentOnly);
            _displayVersion = _displays?.Version ?? 0;

            _features = _lockedConsole ? Array.Empty<string>() : SessionCapabilities.RequireAll(grantedFeatures);
            _fileRoot = _features.Contains(SessionCapabilities.FileTransfer) && selectedFileRoot is not null
                ? new WindowsFileRoot(selectedFileRoot) : null;
            // A directly launched Host is already in the interactive user session;
            // clipboard file exposure must not depend on the optional shell bridge.
            _clipboardSources = !_synthetic && _features.Contains(SessionCapabilities.ClipboardFiles) ? new ClipboardFileSources() : null;
            if (!_lockedConsole && _fileRoot is null) throw new InvalidDataException("Current session requires file staging");

            _durableUploads = hello.FileResume && _fileRoot is not null && fileResumes is not null &&
                !string.IsNullOrEmpty(deviceFingerprint) && hello.ClipboardPull is null &&
                hello.Capabilities?.Count(value => value == FileDataProtocol.DurableCapability) == 1;
            _clipboardDownloads = _durableUploads && _clipboardSources != null &&
                hello.Capabilities?.Count(value => value == FileDataProtocol.DownloadCapability) == 1;
            _resumeFiles = _durableUploads || hello.FileResume && _fileRoot is not null && fileResumes is not null && _clipboardSources is null;
            _fileRecovery = _resumeFiles && (attachments is not null || _synthetic) &&
                hello.Capabilities?.Contains(FileRecoveryProtocol.Capability) == true;
            string? fileScope = _resumeFiles ? await fileResumes!.Scope() : null;
            if (_durableUploads) fileScope = fileResumes!.DurableScope;
            _sendTo = _clipboardDownloads && shellSession != null && hello.ClientPlatform == "Android" &&
                hello.Capabilities?.Count(value => value == SendToProtocol.Capability) == 1;
            _transferBrowse = _clipboardDownloads && fileResumes!.AllowsBrowsing(_fileRoot) &&
                hello.Capabilities?.Count(value => value == FileDataProtocol.BrowseCapability) == 1;

            _iceAfterTcpReconnect = hello.Kind == FullControlProtocol.PasswordRequest && hello.ReconnectOnly &&
                hello.Network is null && hello.IceVideo is null &&
                hello.Capabilities?.Contains(QuicRecoveryProtocol.IceAfterTcpReconnectCapability) == true;
            _directAfterTcpReconnect = !_iceAfterTcpReconnect && !_lockedConsole && backend != "test-udp-unavailable" &&
                hello.Kind == FullControlProtocol.PasswordRequest && hello.ReconnectOnly &&
                hello.Network is null && hello.IceVideo is null &&
                hello.Capabilities?.Contains(QuicRecoveryProtocol.DirectAfterTcpReconnectCapability) == true;
            _iceRecovery = !_lockedConsole && backend != "test-udp-unavailable" &&
                Environment.GetEnvironmentVariable("RELAXDESK_DISABLE_BACKGROUND_ICE") != "1" &&
                (_iceAfterTcpReconnect && LibjuiceIceVideoPath.Available || hello.IceVideo == true &&
                    hello.Capabilities?.Contains(QuicRecoveryProtocol.IceCapability) == true);
            if (_iceRecovery || hello.IceVideo == true) LibjuiceIceVideoPath.RequireRuntime();

            _datagrams = _iceRecovery || _directAfterTcpReconnect ? null : OpenDatagrams();
            _iceVideo = hello.IceVideo == true && _datagrams is not null
                ? LibjuiceIceVideoPath.TryOpen(AddressPreference.Parse(hello.AddressFamilyPreference), new IPEndPoint(IPAddress.Loopback, _datagrams.Port), diagnostic: HostSessionLog.Write) : null;

            var chromaBackend = hello.Capabilities?.Contains(MediaProtocol.ChromaFfmpegBackend) == true
                ? ChromaBackendPreference.FfmpegSubprocess : ChromaBackendPreference.InProcess;
            _highChromaBlocked = !_videoPolicy.AllowH264444 &&
                (hello.Capabilities?.Contains("h264-444") == true || hello.Capabilities?.Contains(MediaProtocol.Hevc444) == true);
            _hevc444 = _videoPolicy.AllowH264444 && !_lockedConsole && backend is not ("test-deflate" or "test-oversized-udp" or "test-microphone") &&
                capabilityList.Contains("h264") && hello.Capabilities?.Contains(MediaProtocol.Hevc444) == true
                ? Hevc444Codec.Probe(decodeOnly: false, stop, chromaBackend) : null;
            if (_hevc444 is not null) capabilityList.Add(MediaProtocol.Hevc444);

            _highChroma = _hevc444 is null && _videoPolicy.AllowH264444 && !_lockedConsole && backend is not ("test-deflate" or "test-oversized-udp" or "test-microphone") &&
                capabilityList.Contains("h264") && hello.Capabilities?.Contains("h264-444") == true
                ? H264444Codec.Probe(decode: false, stop, chromaBackend) : null;
            _chromaShortGop = _highChroma is not null && chromaShortGopFixture && hello.Network == NetworkMode.Tcp &&
                hello.Capabilities?.Contains(MediaProtocol.H264444ShortGop) == true;
            if (_highChroma is not null)
            {
                capabilityList.Add("h264-444");
                if (H264444Codec.CanUseSixThreads && hello.Capabilities?.Contains(MediaProtocol.H264444SixThreads) == true)
                    capabilityList.Add(MediaProtocol.H264444SixThreads);
                if (_chromaShortGop) capabilityList.Add(MediaProtocol.H264444ShortGop);
            }
            if (_hevc444 is null && _highChroma is null && !_lockedConsole &&
                capabilityList.Contains("h264") && capabilityList.Contains(LosslessRgbTiles.Capability) &&
                hello.Capabilities?.Contains(MediaProtocol.HybridTextRefinement) == true)
                capabilityList.Add(MediaProtocol.HybridTextRefinement);

            _offerQuic = _datagrams is not null && (hello.IceVideo != true || _iceVideo is not null);
            _directRecovery = hello.QuicRecovery == true || _directAfterTcpReconnect;
            _recoverVideo = _directRecovery || _iceRecovery;
            _iceRefresh = _offerQuic && _iceVideo is not null && !_lockedConsole &&
                hello.Capabilities?.Contains(IceVideoProtocol.RefreshCapability) == true;

            var ticketExpiry = DateTimeOffset.UtcNow.AddSeconds(15);
            _quicTicket = !_offerQuic ? null : new SessionTicket(ticketExpiry);
            _ticket = new SessionTicket(ticketExpiry);
            _dataTicket = _fileRoot is null ? null : new SessionTicket(ticketExpiry);
            _clipboardTicket = SessionCapabilities.RichClipboard(_features) ? new SessionTicket(ticketExpiry) : null;
            _clipboardPullTicket = hello.ClipboardPull == "v1" && _clipboardSources is not null ? new SessionTicket(ticketExpiry) : null;
            _clipboardPullSlot = _clipboardPullTicket is null ? null : attachments?.Register("clipboard-pull-v1", _clipboardPullTicket);
            _audioTicket = _features.Contains(SessionCapabilities.SystemAudio) ? new SessionTicket(ticketExpiry) : null;
            _opusFormat = _audioTicket is not null && SystemAudioOpus.IsPackaged
                ? hello.Capabilities?.Where(static value => SystemAudioFormat.ParseBitrate(value) != 0).Take(2).ToArray() switch
                {
                    [var offered] => offered,
                    _ => null
                }
                : null;
            _audioCutFile = backend == "test-audio" && !_fileRecovery
                ? Environment.GetEnvironmentVariable("RELAXDESK_TEST_AUDIO_CUT_FILE") : null;
            _audioRecovery = _audioTicket is not null && (attachments is not null || _audioCutFile is not null) &&
                hello.Capabilities?.Contains(AudioRecoveryProtocol.Capability) == true;

            _mediaSlot = attachments?.Register("media-v2", _ticket);
            _dataSlot = _dataTicket is null ? null : attachments?.Register("data-v2", _dataTicket);
            _clipboardSlot = _clipboardTicket is null ? null : attachments?.Register("clipboard-v2", _clipboardTicket);
            _audioSlot = _audioTicket is null ? null : attachments?.Register("audio-v2", _audioTicket);

            var listening = (IPEndPoint)listener.LocalEndpoint;
            _offerDirectTcp = hello.DirectTcp == true && !_lockedConsole && (_synthetic || !IPAddress.IsLoopback(listening.Address));
            _offerDirectControl = _offerDirectTcp && hello.Capabilities?.Contains(DirectControlMigration.Capability) == true;
            if (_offerDirectControl && Environment.GetEnvironmentVariable("RELAXDESK_DISABLE_DIRECT_CONTROL_MIGRATION") == "1")
            {
                _offerDirectControl = false;
                HostSessionLog.Write("direct_control_migration result=disabled");
            }
            _offerTcpFallback = _offerDirectTcp && hello.Capabilities?.Contains(TcpVideoFallbackProtocol.Capability) == true;
            _offerStandbyKeepAlive = (_offerTcpFallback || _recoverVideo || hello.Network == NetworkMode.Auto && _offerQuic) &&
                hello.Capabilities?.Contains(TcpVideoFallbackProtocol.KeepAliveCapability) == true;

            _delayedClipboardImages = hello.ClipboardImagePull == true && _clipboardTicket is not null &&
                _features.Contains(SessionCapabilities.ClipboardImage) && !_synthetic && !_lockedConsole;
            _clipboardRecovery = hello.ClipboardRecovery == true && _clipboardTicket is not null && (attachments is not null || _fixtureDisplays);
            _pointerSync = hello.PointerSync == true;
            bool configuredVideo = hello.VideoVersion == VideoSettingsProtocol.Version;
            if (hello.Hevc && !_lockedConsole && !_synthetic && _highChroma is null && capabilityList.Contains("h264") &&
                !_videoPolicy.ForceSoftwareEncoder && hello.VideoProfile?.Encoder != VideoEncoderPreference.SoftwareOnly)
                capabilityList.Add(MediaProtocol.Hevc);
            if (hello.Av1 && !_lockedConsole && !_synthetic && _highChroma is null && capabilityList.Contains("h264") &&
                !_videoPolicy.ForceSoftwareEncoder && hello.VideoProfile?.Encoder != VideoEncoderPreference.SoftwareOnly)
                capabilityList.Add(MediaProtocol.Av1);

            _hevcHdr = hello.HevcHdr && capabilityList.Contains(MediaProtocol.Hevc) &&
                _hevc444 is null && !capabilityList.Contains(MediaProtocol.HybridTextRefinement);
            _capabilities = capabilityList.ToArray();
            _videoScaling = _highChroma is null && capabilityList.Contains("h264") && hello.VideoScaling == true && configuredVideo && _pointerSync && !_lockedConsole;
            if (_videoPolicy.MaximumHeight is not null && !_videoScaling ||
                _videoPolicy.MaximumBitrate is not null && (_highChroma is not null || !capabilityList.Contains("h264")))
            {
                await Wire.Write(control, new(VideoSettingsProtocol.PolicyUnavailableKind), stop);
                return false;
            }

            var initialVideo = hello.VideoSettings;
            if (initialVideo is { MaximumHeight: not null } && !_videoScaling)
                initialVideo = initialVideo with { MaximumHeight = null };
            _video = configuredVideo ? new HostVideoSettings(policy: _videoPolicy, initialRequest: initialVideo) : null;
            _diagnosticSessionId = CursorDiagnostics.SessionId(_ticket.Value);
            if (DiagnosticLogSetting.Host.Enabled)
                HostSessionLog.Write($"cursor_stage=negotiated session_id={_diagnosticSessionId} path={(_pointerSync ? "control_sync" : "legacy_video_metadata")}");

            string? credential = commitAdmission?.Invoke();
            if (shellSession?.OpenRelayProxy is { } openRelay)
            {
                shellSession.OpenRelayProxy = null;
                var proxy = await openRelay(stop);
                if (proxy is not null && await Core.Rendezvous.RelayProxyProtocol.Check(proxy, stop))
                {
                    HostSessionLog.Write("relay_media_association result=verified");
                    if (!_lockedConsole && hello.Network is null or NetworkMode.Auto &&
                        backend != "test-udp-unavailable" && !_iceAfterTcpReconnect && !_directAfterTcpReconnect &&
                        hello.Capabilities?.Count(c => c == QuicRecoveryProtocol.RelayCapability) == 1 &&
                        Environment.GetEnvironmentVariable("RELAXDESK_DISABLE_RELAY_QUIC") != "1")
                    {
                        _relayProxy = proxy;
                        _recoverVideo = _relayRecovery = true;
                        _offerStandbyKeepAlive = hello.Capabilities.Contains(TcpVideoFallbackProtocol.KeepAliveCapability);
                    }
                }
                if (_relayProxy is null) proxy?.Dispose();
            }
            _microphoneControlScope = !_synthetic && hello.MicrophoneFormat == MicrophoneProtocol.Format
                ? Guid.NewGuid() : Guid.Empty;
            _microphoneDriverAvailable = HostMicrophoneDriver.ReaderIsolationVerified &&
                microphoneDriver is not null && attachments is not null && !_lockedConsole &&
                _microphoneControlScope != Guid.Empty && CurrentMicrophoneTarget() is not null &&
                VirtualMicrophoneDevice.ReadState().State == VirtualMicrophoneDeviceState.Started;
            _microphoneAvailable = _microphoneFixture || _microphoneDriverAvailable;
            _microphoneUnavailable = !_microphoneAvailable && hello.MicrophoneFormat == MicrophoneProtocol.Format
                ? GetMicrophoneUnavailable()
                : null;

            var approved = new List<string>(_capabilities.Length + 14);
            approved.AddRange(_capabilities);
            if (_relayRecovery) approved.Add(QuicRecoveryProtocol.RelayCapability);
            if (_iceRecovery) approved.Add(QuicRecoveryProtocol.IceCapability);
            else if (_iceRefresh) approved.Add(IceVideoProtocol.RefreshCapability);

            _repairKeys = (_offerQuic || _recoverVideo) && capabilityList.Contains("h264") &&
                hello.Capabilities?.Count(static x => x == DatagramVideoChannel.RepairCapability) == 1;
            _mediaClock = hello.Capabilities?.Count(c => c == MediaLatency.Capability) == 1;
            if (_mediaClock) approved.Add(MediaLatency.Capability);
            if (hello.Capabilities?.Count(c => c == RelayVideoBudget.Progress) == 1)
            {
                approved.Add(RelayVideoBudget.Progress);
                _relayWindow = new();
            }
            if (_repairKeys) approved.Add(DatagramVideoChannel.RepairCapability);
            // Only the synthetic N90 fixture reserves bitrate for RDX2. Never send it
            // based solely on the existing key-frame capability.
            if (_repairKeys && backend == "test-clipboard-files")
            {
                bool stripe = Environment.GetEnvironmentVariable("RD_VIDEO_STRIPE") == "1";
                string requested = stripe ? DatagramVideoChannel.StripeCapability : DatagramVideoChannel.PredictionCapability;
                if (hello.Capabilities?.Count(DatagramVideoChannel.IsPredictionCapability) == 1 && hello.Capabilities.Contains(requested))
                {
                    _predictionBudget = Environment.GetEnvironmentVariable("RD_VIDEO_FEC") switch { "3" => 3, "6" => 6, _ => 0 };
                    if (_predictionBudget > 0)
                    {
                        _striped = stripe;
                        approved.Add(requested);
                    }
                }
            }
            else if (_repairKeys && !_lockedConsole && _highChroma is null && _hevc444 is null &&
                hello.Capabilities?.Count(DatagramVideoChannel.IsPredictionCapability) == 1)
            {
                string? requested = hello.Capabilities.FirstOrDefault(static x =>
                    DatagramVideoChannel.ParseStripedBudgetCapability(x) != 0);
                int budget = DatagramVideoChannel.ParseStripedBudgetCapability(requested);
                if (budget > 0)
                {
                    _predictionBudget = budget;
                    _striped = true;
                    _reservePredictionBitrate = true;
                    approved.Add(requested!);
                }
            }

            _offerAudioDatagrams = _opusFormat is not null && _audioRecovery && (_offerQuic || _iceRecovery || _directRecovery) &&
                hello.Capabilities?.Contains(OpusAudioDatagrams.Capability) == true;
            if (_offerAudioDatagrams) approved.Add(OpusAudioDatagrams.Capability);
            if (_opusFormat is not null) approved.Add(_opusFormat);

            _canRebind = hello.Kind == FullControlProtocol.PasswordRequest &&
                (attachments is not null || backend == "test-software") && !_lockedConsole && !_offerQuic && !_recoverVideo &&
                !_offerDirectTcp && hello.Capabilities?.Contains(TcpVideoRebindProtocol.Capability) == true;
            if (_canRebind) approved.Add(TcpVideoRebindProtocol.Capability);
            if (_audioRecovery) approved.Add(AudioRecoveryProtocol.Capability);

            _offerControlFallback = hello.QuicControl == true && !_lockedConsole &&
                hello.Capabilities?.Contains(ControlFallbackChannel.Capability) == true;
            _offerControlKeepAlive = _offerControlFallback &&
                hello.Capabilities?.Contains(ControlFallbackChannel.KeepAliveCapability) == true;
            _recoverQuicControl = (_directAfterTcpReconnect ||
                _directRecovery && _offerControlFallback && _offerControlKeepAlive && hello.IceVideo != true &&
                hello.Kind == FullControlProtocol.PasswordRequest) &&
                hello.Capabilities?.Contains(QuicRecoveryProtocol.ControlCapability) == true;
            if (_offerControlFallback) approved.Add(ControlFallbackChannel.Capability);
            if (_offerControlKeepAlive) approved.Add(ControlFallbackChannel.KeepAliveCapability);
            if (_durableUploads) approved.Add(FileDataProtocol.DurableCapability);
            if (_clipboardDownloads) approved.Add(FileDataProtocol.DownloadCapability);
            if (_sendTo) approved.Add(SendToProtocol.Capability);
            if (_transferBrowse) approved.Add(FileDataProtocol.BrowseCapability);
            if (_fileRecovery && _dataTicket is not null) approved.Add(FileRecoveryProtocol.Capability);
            if (_offerTcpFallback) approved.Add(TcpVideoFallbackProtocol.Capability);
            if (_offerDirectControl) approved.Add(DirectControlMigration.Capability);
            if (_recoverQuicControl) approved.Add(QuicRecoveryProtocol.ControlCapability);
            if (_offerStandbyKeepAlive) approved.Add(TcpVideoFallbackProtocol.KeepAliveCapability);

            _supportsVideoPause = hello.Capabilities?.Contains(VideoPauseProtocol.Capability) == true;
            if (_supportsVideoPause) approved.Add(VideoPauseProtocol.Capability);
            _supportsWallpaperThumbnail = hello.Capabilities?.Contains(WallpaperThumbnailProtocol.Capability) == true;
            if (_supportsWallpaperThumbnail) approved.Add(WallpaperThumbnailProtocol.Capability);
            (_supportsTextInjectionPolicy, _textResults) = TextInjectionProtocol.Negotiate(
                hello, _lockedConsole, elevated?.SupportsTextInjectionPolicy ?? true);
            if (_supportsTextInjectionPolicy) approved.Add(TextInjectionProtocol.Capability);
            if (_textResults) approved.Add(TextInjectionProtocol.ResultCapability);
            _clipboardTextWrite = !_lockedConsole && _clipboardTicket != null && _features.Contains(SessionCapabilities.ClipboardText)
                && hello.Capabilities?.Count(c => c == ClipboardContentWire.TextWriteCapability) == 1;
            if (_clipboardTextWrite) approved.Add(ClipboardContentWire.TextWriteCapability);

            if (!_synthetic && !_lockedConsole && expectedDisplayIdentity == null && WindowsResolutionModes.InteractiveConsole())
                _resolution = new HostResolutionLease();
            else if (_fixtureDisplayMode == "host-resolution")
                _resolution = _displays!.CreateResolutionFixture();
            await Wire.Write(control, new Packet(
                FullControlProtocol.Approved,
                Text: _ticket.Value,
                SignInGrant: hello.SignInGrant,
                Capabilities: approved.ToArray(),
                HevcHdr: _hevcHdr,
                Features: _features.Length == 0 ? null : _features,
                DataTicket: _dataTicket?.Value,
                FileResume: _resumeFiles,
                FileScope: fileScope,
                InputVersion: hello.InputVersion,
                ClipboardTicket: _clipboardTicket?.Value,
                DisplayVersion: _displayVersion,
                DisplayState: _resolution?.Advertise(_displays!.Switch.Snapshot) ?? _displays?.Switch.Snapshot,
                AudioTicket: _audioTicket?.Value,
                VideoVersion: _video is null ? 0 : VideoSettingsProtocol.Version,
                VideoSettings: _video?.Current,
                VideoLimits: _video?.InitialLimits ?? VideoPolicyLimits.None,
                VideoScaling: _videoScaling ? true : null,
                QuicPort: _offerQuic ? _datagrams!.Port : 0,
                QuicTicket: _quicTicket?.Value,
                QuicRecovery: _directRecovery ? true : null,
                IceVideo: _iceVideo is null ? null : true,
                DeviceCredential: credential,
                ClipboardRecovery: _clipboardRecovery ? true : null,
                ClipboardImagePull: _delayedClipboardImages ? true : null,
                ClipboardPull: _clipboardPullTicket?.Value,
                PointerSync: _pointerSync ? true : null,
                LockedConsoleSas: _lockedConsole && !_synthetic,
                DirectTcp: _offerDirectTcp ? true : null,
                MicrophoneUnavailable: _microphoneUnavailable,
                MicrophoneFormat: _microphoneAvailable ? MicrophoneProtocol.Format : null), stop);

            return true;
        }

        private async Task<bool> EstablishAttachmentsAsync()
        {
            _attach = CancellationTokenSource.CreateLinkedTokenSource(stop);
            _attach.CancelAfter(TimeSpan.FromSeconds(15));
            var listening = (IPEndPoint)listener.LocalEndpoint;
            if (_offerDirectTcp)
            {
                bool bothFamilies = splitStack || listening.AddressFamily == AddressFamily.InterNetworkV6 && listener.Server.DualMode;
                var existing = await ExistingTcpMappings.Discover(listening, bothFamilies, _attach.Token);
                await DirectTcpCandidates.Send(control, listening, bothFamilies, _attach.Token,
                    Environment.GetEnvironmentVariable("RELAXDESK_PUBLIC_TCP_ENDPOINTS"), existing, HostSessionLog.Write, AddressPreference.Parse(hello.AddressFamilyPreference));
            }

            if (_offerQuic)
            {
                bool direct = _iceVideo is null || await IceVideoProtocol.Exchange(control, _iceVideo, _attach.Token, HostSessionLog.Write, refresh: _iceRefresh);
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(_attach.Token);
                probe.CancelAfter(QuicDatagramAttachment.ProbeLimit);
                var binding = BindInitialDatagramsAsync(direct, probe.Token);
                try
                {
                    var choice = await Wire.Read(control, _attach.Token, 2048);
                    if (choice != new Packet("quic-media-choice-v2", Width: choice.Width) ||
                        (choice.Width == 0 ? hello.Network == NetworkMode.Udp :
                            !QuicDatagramAttachment.ValidBudget(choice.Width) || choice.Width != await binding))
                        throw new AuthenticationException("QUIC media selection rejected");
                    _quicBudget = choice.Width;
                }
                finally
                {
                    probe.Cancel();
                    await binding;
                }
                if (_quicBudget == 0) { _datagrams!.Dispose(); _iceVideo?.Dispose(); }
                // A locked session can use QUIC video only. The Viewer keeps control on TLS.
                if (!_lockedConsole && _quicBudget != 0 &&
                    (hello.QuicFile == true && _dataTicket is not null || hello.QuicAttachments == true || hello.QuicControl == true))
                {
                    try
                    {
                        _datagrams!.EnableReliableStreams();
                        _tryQuicFile = hello.QuicFile == true && _dataTicket is not null;
                        _tryQuicAttachments = hello.QuicAttachments == true;
                        _tryQuicControl = hello.QuicControl == true;
                    }
                    catch (Exception error) when (QuicDatagramAttachment.Recoverable(error))
                    {
                        HostSessionLog.Write($"quic_file_unavailable type={error.GetType().Name}");
                    }
                }
                await Wire.Write(control, new("quic-media-selected-v2", Width: _quicBudget,
                    QuicFile: _tryQuicFile ? true : null,
                    QuicAttachments: _tryQuicAttachments ? true : null,
                    QuicControl: _tryQuicControl ? true : null), _attach.Token);
            }
            else if (hello.Network == NetworkMode.Udp) return false;

            HostSessionLog.Write($"initial_video_transport transport={(_quicBudget == 0 ? "tcp-tls" : "quic")} ice_requested={hello.IceVideo == true}");

            _mediaConnection = _quicBudget == 0 || hello.Network == NetworkMode.Auto
                ? await Attach(_mediaSlot, 8192, _attach.Token) : null;
            var media = _mediaConnection?.Stream;
            if (_mediaConnection is not null)
            {
                if (_mediaConnection.Socket is { } mediaSocket) mediaSocket.SendBufferSize = 64 * 1024;
                var binding = _mediaConnection.First;
                if (!VideoSettingsProtocol.Empty(binding) || !DisplayProtocol.Empty(binding) ||
                    binding.Kind != "media-v2" || binding.Network is not null || binding.QuicPort != 0 ||
                    binding.QuicTicket is not null || binding.QuicSend is not null || !_ticket.Consume(binding.Text, DateTimeOffset.UtcNow))
                    throw new AuthenticationException("Media binding rejected");
                await Wire.Write(media!, new Packet("media-approved-v2"), _attach.Token);
            }

            if (_offerTcpFallback)
                _relayVideoConnection = await NegotiateTcpFallbackStandbyAsync(media);

            _standbyMedia = _relayVideoConnection?.Stream ?? media;
            _directTcpStandby = _relayVideoConnection is not null;
            // The Viewer marks the winning WSS video attachment, independently of Control.
            _relayRecovery &= _directTcpStandby || _mediaConnection?.First.Code == 1;
            if (_quicBudget != 0) _datagrams!.SetVideoSendLimit(QuicBitrateController.InitialSendLimit);
            _videoChannel = _quicBudget != 0
                ? new DatagramVideoChannel(_quicBudget,
                    hello.Network == NetworkMode.Auto ? _datagrams!.SendVideoWithStallLimitAsync : _datagrams!.SendAsync,
                    _datagrams!.ReceiveAsync, _displayVersion != 0, _video is not null)
                    { KeyFrameRepair = _repairKeys, PredictionRepair = _predictionBudget > 0,
                        PredictionBudgetPercent = _predictionBudget, StripedRepair = _striped }
                : new TcpTlsVideoChannel(media!, _displayVersion != 0, _video is not null);
            _standbyVideo = (_directTcpStandby || _quicBudget != 0 || _recoverVideo) && _standbyMedia is not null
                ? new TcpTlsVideoChannel(_standbyMedia, _displayVersion != 0, _video is not null) : null;
            HostSessionLog.Write($"media_transport={_videoChannel.TransportName}");

            _dataConnection = _dataTicket is null ? null :
                await ReadAttachment(_tryQuicFile ? await SelectQuicAttachment() : null, _dataSlot, _attach.Token);
            if (_dataConnection is not null)
            {
                var binding = _dataConnection.First;
                if (!VideoSettingsProtocol.Empty(binding) || !DisplayProtocol.Empty(binding) || binding.Kind != "data-v2" ||
                    !_dataTicket!.Consume(binding.Text, DateTimeOffset.UtcNow))
                    throw new AuthenticationException("File data binding rejected");
                await Wire.Write(_dataConnection.Stream, new("data-approved-v2"), _attach.Token);
            }

            _clipboardConnection = _clipboardTicket is null ? null :
                await ReadAttachment(_tryQuicAttachments ? await SelectQuicAttachment("clipboard") : null, _clipboardSlot, _attach.Token);
            if (_clipboardConnection is not null)
            {
                var binding = _clipboardConnection.First;
                if (binding != new Packet("clipboard-v2", Text: binding.Text) || !_clipboardTicket!.Consume(binding.Text, DateTimeOffset.UtcNow))
                    throw new AuthenticationException("Clipboard binding rejected");
                await Wire.Write(_clipboardConnection.Stream, new("clipboard-approved-v2"), _attach.Token);
            }

            _clipboardPullConnection = _clipboardPullTicket is null ? null :
                await ReadAttachment(_tryQuicAttachments ? await SelectQuicAttachment("clipboard-pull") : null, _clipboardPullSlot, _attach.Token);
            if (_clipboardPullConnection is not null)
            {
                var binding = _clipboardPullConnection.First;
                if (binding != new Packet("clipboard-pull-v1", Text: binding.Text) ||
                    !_clipboardPullTicket!.Consume(binding.Text, DateTimeOffset.UtcNow))
                    throw new AuthenticationException("Clipboard pull binding rejected");
                await Wire.Write(_clipboardPullConnection.Stream, new("clipboard-pull-approved-v1"), _attach.Token);
            }

            if (_audioTicket is not null)
            {
                // Keep PCM on its dedicated TCP carrier. The smaller Opus packets
                // can use the existing authenticated QUIC reliable attachment.
                var quicAudio = _tryQuicAttachments
                    ? await SelectQuicAttachment("audio", allowQuic: _opusFormat is not null) : null;
                using var audioAttach = CancellationTokenSource.CreateLinkedTokenSource(stop);
                audioAttach.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    _audioConnection = await ReadAttachment(quicAudio, _audioSlot, audioAttach.Token);
                    var binding = _audioConnection.First;
                    if (binding != new Packet("audio-v2", Text: binding.Text) || !_audioTicket.Consume(binding.Text, DateTimeOffset.UtcNow))
                        throw new AuthenticationException("Audio binding rejected");
                    await Wire.Write(_audioConnection.Stream, new("audio-approved-v2"), audioAttach.Token);
                }
                catch (Exception e) when (!stop.IsCancellationRequested && e is IOException or AuthenticationException or OperationCanceledException or SocketException)
                {
                    HostSessionLog.Write($"audio_disabled stage=attach error_type={e.GetType().Name}");
                    _audioConnection?.Dispose();
                    _audioConnection = null;
                }
                catch
                {
                    _audioConnection?.Dispose();
                    _audioConnection = null;
                    throw;
                }
            }

            var audioData = _audioConnection?.Stream;
            _audioDatagrams = _offerAudioDatagrams && audioData is not null &&
                OpusAudioDatagrams.CanCarry(_quicBudget, SystemAudioFormat.ParseBitrate(_opusFormat))
                ? new OpusAudioDatagrams(AudioCarrier(_datagrams!), _quicBudget, _audioTicket!.Value) : null;

            _session = CancellationTokenSource.CreateLinkedTokenSource(stop);
            _quicControl = _tryQuicControl ? await SelectQuicAttachment("control") : null;
            _prepareDirectControl = _offerDirectControl && _quicControl is null;
            _stopAttachmentListener = attachments is null && !_canRebind && !_fixtureDisplays && !_microphoneFixture && !_fileRecovery && !_audioRecovery;
            if (_stopAttachmentListener && !_prepareDirectControl) listener.Stop();
            return true;
        }

        private async Task<int> BindInitialDatagramsAsync(bool direct, CancellationToken probeToken)
        {
            if (!direct) return 0;
            try
            {
                int budget = await QuicDatagramAttachment.Accept(_datagrams!, _quicTicket!, probeToken);
                ApplyMediaDscp(_datagrams!);
                HostSessionLog.Write("udp_attach result=bound");
                if (DiagnosticLogSetting.Host.Detailed && _datagrams!.ReadCongestionSettings() is { } congestion)
                    HostSessionLog.WriteSample($"quic_congestion algorithm={congestion.Algorithm} initial_window_packets={congestion.InitialWindowPackets} pacing={congestion.Pacing}");
                return budget;
            }
            catch (Exception error) when (QuicDatagramAttachment.Recoverable(error))
            {
                if (error is not OperationCanceledException || !_attach!.IsCancellationRequested)
                    HostSessionLog.Write($"udp_attach_failed type={error.GetType().Name}");
                return 0;
            }
        }

        private async Task<IncomingConnection?> NegotiateTcpFallbackStandbyAsync(SslStream? media)
        {
            var choice = await Wire.Read(control, _attach!.Token, 2048);
            if (choice.Width is < 0 or > 1 || choice != new Packet(TcpVideoFallbackProtocol.Select, Width: choice.Width) ||
                choice.Width == 1 && (_quicBudget != 0 || media is null))
                throw new AuthenticationException("Invalid TCP video fallback selection");
            if (choice.Width == 0) return null;

            var fallbackTicket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(10));
            using var slot = attachments?.Register(TcpVideoFallbackProtocol.Bind, fallbackTicket);
            await Wire.Write(control, new(TcpVideoFallbackProtocol.Offer, Text: fallbackTicket.Value), _attach.Token);
            using var standbyAttach = CancellationTokenSource.CreateLinkedTokenSource(_attach.Token);
            IncomingConnection? boundStandby = null;
            var bindingTask = BindStandbyAsync();
            try
            {
                var decision = await Wire.Read(control, _attach.Token, 2048);
                if (decision.Width is < 0 or > 1 || decision != new Packet(TcpVideoFallbackProtocol.Decision, Width: decision.Width))
                    throw new AuthenticationException("Invalid TCP video fallback decision");
                if (decision.Width == 1)
                {
                    var bound = await bindingTask;
                    slot?.Detach();
                    boundStandby = bound;
                }
                return boundStandby;
            }
            finally
            {
                if (boundStandby is null)
                {
                    await standbyAttach.CancelAsync();
                    try { (await bindingTask).Dispose(); }
                    catch (OperationCanceledException) when (standbyAttach.IsCancellationRequested) { }
                }
            }

            async Task<IncomingConnection> BindStandbyAsync()
            {
                var incoming = await Attach(slot, 2048, standbyAttach.Token);
                try
                {
                    var binding = incoming.First;
                    if (binding != new Packet(TcpVideoFallbackProtocol.Bind, Text: binding.Text) ||
                        !fallbackTicket.Consume(binding.Text, DateTimeOffset.UtcNow))
                        throw new AuthenticationException("TCP video fallback binding rejected");
                    await Wire.Write(incoming.Stream, new(TcpVideoFallbackProtocol.Ready), standbyAttach.Token);
                    return incoming;
                }
                catch { incoming.Dispose(); throw; }
            }
        }

        private void CheckServiceDesktop(WindowsSessionSnapshot snapshot)
        {
            if (_lockedConsole && snapshot.IsActiveLockedConsole)
            {
                if (snapshot.SessionChangeFrom(_originalDesktop!) is { } change)
                    throw new WindowsSessionUnavailableException(change);
                return;
            }
            snapshot.EnsureBrokerLeaseAllowedFrom(_originalDesktop!);
        }

        private WindowsQuicDatagrams? OpenDatagrams()
        {
            if (backend == "test-udp-unavailable" ||
                !(_iceRecovery && _iceAfterTcpReconnect) && !_directAfterTcpReconnect &&
                    hello.Network is not (NetworkMode.Auto or NetworkMode.Udp)) return null;
            if (hello.IceVideo is not null && (hello.IceVideo != true || hello.Network != NetworkMode.Auto))
                return null;
            try { return identity.Listen(hello.IceVideo == true ? IPAddress.Loopback : HostListenAddress.Normalize(((IPEndPoint)controlSocket.Client.LocalEndPoint!).Address)); }
            catch (Exception error) when (QuicDatagramAttachment.Recoverable(error))
            {
                HostSessionLog.Write($"udp_unavailable type={error.GetType().Name}");
                return null;
            }
        }

        private void ApplyMediaDscp(WindowsQuicDatagrams endpoint)
        {
            if (identity.MediaDscp is not byte requested) return;
            try
            {
                byte effective = endpoint.SetSendDscp(requested);
                HostSessionLog.Write($"quic_dscp requested={requested} effective={effective}");
            }
            catch (Exception error) when (error is IOException or EntryPointNotFoundException)
            {
                HostSessionLog.Write($"quic_dscp_unavailable requested={requested} type={error.GetType().Name}");
            }
        }

        private async Task<IncomingConnection> Attach(AttachmentRouter.Slot? slot, int limit, CancellationToken ct)
        {
            if (slot is not null) return await slot.Read(ct);
            while (true)
            {
                var socket = await listener.AcceptTcpClientAsync(ct);
                var stream = new SslStream(socket.GetStream(), false);
                try
                {
                    socket.NoDelay = true;
                    await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                    }, ct);
                    return new(socket, stream, await Wire.Read(stream, ct, limit));
                }
                catch (Exception error) when (_offerDirectTcp && !ct.IsCancellationRequested &&
                    error is IOException or SocketException or AuthenticationException)
                {
                    // The sequential fixture listener can dequeue a losing probe before the selected attachment.
                    stream.Dispose();
                    socket.Dispose();
                }
                catch { stream.Dispose(); socket.Dispose(); throw; }
            }
        }

        private Task<SslStream?> SelectQuicAttachment(string? kind = null, bool allowQuic = true) => QuicAttachment.Select(control, host: true, async deadline =>
        {
            ushort? priority = kind switch
            {
                "control" => QuicAttachment.ControlPriority,
                "audio" when _opusFormat is not null => QuicAttachment.AudioPriority,
                null or "clipboard-pull" => QuicAttachment.FilePriority,
                _ => null
            };
            return await AcceptQuicTls(_datagrams!, priority, deadline);
        }, _attach!.Token, kind, allowQuic);

        private async Task<SslStream> AcceptQuicTls(WindowsQuicDatagrams path, ushort? priority, CancellationToken deadline)
        {
            var carrier = await path.AcceptReliableStream(deadline, priority);
            var tls = new SslStream(carrier);
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, deadline);
                return tls;
            }
            catch { tls.Dispose(); throw; }
        }

        private async Task<IncomingConnection> ReadAttachment(SslStream? quicStream, AttachmentRouter.Slot? slot, CancellationToken cancellation)
        {
            if (quicStream is null) return await Attach(slot, 8192, cancellation);
            try { return new IncomingConnection(null, quicStream, await Wire.Read(quicStream, cancellation, 8192)); }
            catch { quicStream.Dispose(); throw; }
        }

        private MicrophoneScope? CurrentMicrophoneTarget() => _originalDesktop is null ? null :
            HostMicrophoneTarget.Resolve(_microphoneControlScope, _originalDesktop);

        private string GetMicrophoneUnavailable() =>
            _synthetic ? "unavailable" : !VirtualMicrophoneDevice.PlatformSupported ? "host-platform-unsupported" :
            VirtualMicrophoneDevice.ReadState().State switch
            {
                VirtualMicrophoneDeviceState.NotPresent => "driver-missing",
                VirtualMicrophoneDeviceState.NotStarted => "driver-not-started",
                VirtualMicrophoneDeviceState.MultipleInstances => "driver-conflict",
                VirtualMicrophoneDeviceState.Unknown => "driver-status-unavailable",
                VirtualMicrophoneDeviceState.Started =>
                    _originalDesktop is not null && HostMicrophoneTarget.Resolve(_microphoneControlScope, _originalDesktop) is not null
                        ? "isolation-unavailable" : "host-desktop-unavailable",
                _ => "unavailable"
            };

        private static IQuicDatagrams AudioCarrier(IQuicDatagrams connection)
        {
#if RELAXDESK_AUDIO_ACCEPTANCE
            string marker = Environment.GetEnvironmentVariable("RELAXDESK_ACCEPTANCE_AUDIO_DROP_FILE") ??
                Path.Combine(AppContext.BaseDirectory, "audio-acceptance-drop.marker");
            if (!Path.IsPathFullyQualified(marker)) throw new InvalidOperationException("Audio drop marker must be absolute");
            HostSessionLog.Write($"audio_acceptance_fixture marker={marker}");
            return new AudioDatagramDropFixture(connection, marker, HostSessionLog.Write);
#else
            return connection;
#endif
        }
    }
}
