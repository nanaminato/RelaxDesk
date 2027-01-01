using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Connection;

// Transport only: no Windows, capture, codec or UI dependencies.
public sealed partial class SessionClient : IDisposable
{
    // Fixed diagnostic stage names only; never credentials, endpoints or tickets.
    public event Action<string>? ConnectionStepChanged;
    // Local ICE stage and aggregate counts only.
    public event Action<string>? IceRecoveryDiagnostic;
    public event Action<ConnectionPhase>? PhaseChanged;

    private readonly List<SslStream> _ownedStreams = [];
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _standbyLifetime;
    private bool _disposed;
    private int _connectionStarted;
    private int _microphoneActive;
    private Func<CancellationToken, Task<SslStream>>? _openMicrophone;
    private IPAddress? _directPeerAddress;
    private RelayMediaGrant? _mediaGrant;
    internal Uri? RelayMediaOrigin => _mediaGrant?.Origin;
    private IIceVideoPath? _iceVideo;
    private bool _usingDirectCandidate;
    private Func<CancellationToken, Task<SslStream>>? _openReplacement;
    private IQuicDatagrams? _quic;
    private RecoveredVideoPath? _recoveredVideoPath;
    private DatagramVideoChannel? _datagramVideo;
    private QuicSendStatistics? _hostSend;
    private VideoQueueStatistics? _hostVideoQueue;
    private AudioSendQueueStatistics? _hostAudioQueue;
    private bool _initialDirectTcpVideo;
    private string? _videoFallback;
    private int _videoClosed;
    private OpusAudioDatagrams? _audioDatagramRoot, _audioDatagrams;
    private int _audioDatagramDrainStarted;
    private bool _negotiatedAudioDatagrams;
    private int _fileRecoveryStarted;
    private Func<CancellationToken, Task<SslStream>>? _openFileRecovery;
    private long _lastAudioOffer;
    private int _audioRecovered;
    private Func<CancellationToken, Task<SslStream>>? _openAudioRecovery;
    private string? _clipboardHost;
    private int _clipboardPort;
    private long _lastClipboardOffer;
    private long _lastClipboardBind;
    private int _clipboardOnDirectTcp;
    private int _clipboardRecovered;
    private ConnectionEndpoint? _verifiedAttachmentEndpoint;
    private bool _quicControlSelected;
    private SslStream? _standbyControl;
    private ControlFallbackChannel? _controlFallback;
    private DirectControlMigration? _directControlMigration;
    private DirectControlMigration? _quicRecoveryControl;
    private Func<IQuicReliableStreams, CancellationToken, Task<SslStream>>? _openRecoveryControl;
    private Task? _prepareDirectControl;
    private Stream? _trackedRelayControl;
    private long _lastLargeLoss;
    private bool _clipboardPullUsesQuic;
    private bool _supportsIceRecovery;
    private bool _supportsRelayRecovery;
    private bool _relayVideoStream;
    private long _lastQuicRecoveryAttempt;
    private long _preparedRecoveryControl;

    public bool RequestKeyFrameRepair { get; init; }
    public int RequestPredictionParityBudgetPercent { get; init; }
    public int PredictionParityBudgetPercent { get; private set; }
    internal bool RequestPredictionRepair { get; init; }
    internal bool RequestStripedRepair { get; init; }
    public bool StripedRepair { get; private set; }
    internal Action<long, bool>? PredictionRepaired { get; init; }
    public bool PredictionRepair { get; private set; }
    public Func<bool>? VideoBootstrapStalled { get; init; }
    public bool KeyFrameRepair { get; private set; }
    public long RepairedFragments => _datagramVideo?.RepairedFragments ?? 0;
    public Action? LargeVideoFrameLost { get; init; }
    public Action<string>? VideoReceiveDiagnostic { get; init; }
    public Func<MediaFrame, int>? ReorderBudget { get; init; }
    public bool AdaptiveReorder { get; init; }
    internal Func<int, Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>>,
        Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>>>? TestVideoReceive { get; init; }
    internal bool TrackAvcKeyProgress { get; init; }
    internal DatagramVideoChannel? MeasurementChannel => Volatile.Read(ref _datagramVideo);
    public string? DiagnosticSessionId { get; private set; }

    public ISessionTransport? Transport { get; init; }
    public AddressFamilyPreference AddressPreference { get; init; }
    public ConnectionPathPreference PathPreference { get; init; }
    public ConnectionEndpoint? RequiredDirectEndpoint { get; init; }
    public IReadOnlyList<ConnectionEndpoint>? AdditionalDirectEndpoints { get; init; }
    public ApprovedDirectPathCache? DirectPathCache { get; init; }
    public Guid DeviceProfileId { get; init; }
    private ISessionTransport ActiveTransport => _usingDirectCandidate || Transport is null or DirectTcpSessionTransport
        ? new DirectTcpSessionTransport(AddressPreference) : Transport;

    private async ValueTask<SessionStream> OpenTransport(ISessionTransport transport, string host, int port,
        SessionStreamKind kind, CancellationToken cancellation)
    {
        var connection = await transport.OpenAsync(host, port, kind, cancellation);
        if (transport is DeviceRelayTransport || AddressPreference.Allows(connection.DirectPeerAddress))
            return connection;
        connection.Stream.Dispose();
        throw new DirectAddressFamilyUnavailableException();
    }

    public SslStream? AudioData { get; private set; }
    public string? AudioFailure { get; private set; }
    public SslStream Control { get; private set; } = null!;
    public ConnectionEndpoint? DirectControlEndpoint { get; private set; }
    public IVideoFrameChannel Video { get; private set; } = null!;
    public int VideoTransportRevision => Video is AutoFallbackVideoChannel automatic ? automatic.TransportRevision :
        Video is ReplaceableTcpVideo tcp ? tcp.Revision : 0;
    public bool RequestTcpVideoRebind { get; init; }
    public SslStream Media { get; private set; } = null!;
    internal SslStream? DirectVideoStream { get; private set; }
    public AudioSendQueueStatistics? HostAudioQueue => Volatile.Read(ref _hostAudioQueue);
    private readonly Diagnostics.PacketLossWindow _lossWindow = new(TimeProvider.System);
    public double? PacketLossPercent => Video.TransportName == "UDP" ? _lossWindow.Read(VideoTransportRevision) : null;
    public VideoQueueStatistics? HostVideoQueue => Volatile.Read(ref _hostVideoQueue);

    public NetworkMode Network { get; init; } = NetworkMode.Auto;
    public Func<int, X509Certificate2, IQuicDatagrams>? ConnectRelayQuic { get; init; }
    public Func<IPEndPoint, X509Certificate2, IQuicDatagrams>? ConnectQuic { get; init; }
    public Func<AddressFamilyPreference, IIceVideoPath?>? OpenIceVideo { get; init; }
    public Func<AddressFamilyPreference, long, IIceVideoPath?>? OpenRecoveryIceVideo { get; init; }
    public bool RecoverIceAfterTcpReconnect { get; init; }
    public bool RecoverDirectQuicAfterTcpReconnect { get; init; }
    public bool UsesIceVideo => Video?.TransportName == "UDP" &&
        (Volatile.Read(ref _recoveredVideoPath) is { } recovered ? recovered.Ice : Volatile.Read(ref _iceVideo)) is not null;
    public bool UsesDirectTcpVideo => _initialDirectTcpVideo &&
        (DirectVideoStream is not null ? VideoTransportRevision == 0 : Video?.TransportName != "UDP");
    public bool RequestDirectTcp { get; init; } = true;
    internal bool AllowLoopbackDirectCandidatesForTests { get; init; }
    public string? VideoFallback
    {
        get => Volatile.Read(ref _videoFallback);
        private set => Volatile.Write(ref _videoFallback, value);
    }

    public bool RequestClipboardPull { get; init; }
    public bool RequestClipboardImagePull { get; init; }
    public bool SupportsClipboardImagePull { get; private set; }
    public SslStream? ClipboardPullData { get; private set; }
    public bool RequestClipboardRecovery { get; init; }
    public SystemAudioQuality AudioQuality { get; init; } = SystemAudioQuality.Automatic;
    public bool RequestAudioDatagrams { get; init; }
    public OpusAudioDatagrams? AudioDatagrams => Volatile.Read(ref _audioDatagrams);
    public bool AudioUsesDatagrams => AudioDatagrams is not null;
    public bool SupportsSystemOpus { get; init; }
    public int SystemAudioOpusBitrate { get; private set; }
    public bool RequestAudioRecovery { get; init; }
    public bool RequestFileRecovery { get; init; }
    public bool SupportsFileRecovery { get; private set; }
    public int AudioRecoveryCount => Volatile.Read(ref _audioRecovered);
    public bool SupportsAudioRecovery { get; private set; }
    public bool OfferMicrophone { get; init; }
    public bool SupportsMicrophone { get; private set; }
    public string? MicrophoneUnavailable { get; private set; }
    public bool SupportsClipboardRecovery { get; private set; }
    public SslStream? ClipboardData { get; private set; }
    public SslStream? Data { get; private set; }
    public string[] Capabilities { get; private set; } = [];
    public Func<ECDsa>? OpenDeviceKey { get; init; }
    public Func<CancellationToken, Task<TotpAnswer?>>? RequestTotp { get; init; }
    public bool RequestPointerCompression { get; init; }
    public bool RequestPointerSync { get; init; }
    public bool SupportsPointerSync { get; private set; }
    public bool RequestClipboardTextWrite { get; init; }
    public bool SupportsClipboardTextWrite { get; private set; }
    public bool SupportsTextInjectionResults { get; private set; }
    public bool RequestTextInjectionPolicy { get; init; }
    public bool SupportsTextInjectionPolicy { get; private set; }
    public bool RequestQuicRecovery { get; init; }
    public bool RequestQuicFile { get; init; }
    public bool RequestQuicAttachments { get; init; }
    public bool RequestQuicControl { get; init; }
    public bool RequestControlFallback { get; init; }
    public bool ProtectControlOnVideoFallback { get; init; }
    public bool RequestDirectControlMigration { get; init; }
    public bool SupportsControlFallback => _controlFallback is not null || _prepareDirectControl is not null || _quicRecoveryControl is not null;
    public bool UsesMigratedDirectControl => _directControlMigration?.UsesDirect == true;
    internal SslStream? MigratedControlStream { get; private set; }
    public TrafficAccountingCounters? ControlTrafficCounters { get; init; }
    public Action? ControlFallbackCommitted { get; init; }
    public bool ControlUsesQuic => _quicRecoveryControl?.UsesDirect == true ||
        _quicControlSelected && (_controlFallback?.UsesPrimary ?? true);
    public bool ClipboardUsesQuic { get; private set; }
    public bool AudioUsesQuic { get; private set; }
    public bool AudioUsesDirectTcp { get; private set; }
    public bool FileUsesQuic { get; private set; }
    public bool FileUsesDirectTcp { get; private set; }
    public Action? MissingVideoTailDetected { get; set; }
    public bool SupportsQuicRecovery { get; private set; }

    // Leave the existing Windows mixed-codec offer unchanged by default.
    public bool H264Only { get; init; }
    public bool DeflateOnly { get; init; }
    public bool OfferLosslessRgbTiles { get; init; }
    public bool SupportsLosslessRgbDelta { get; private set; }
    public bool SupportsLosslessRgbTiles { get; private set; }
    public bool OfferHevcHdr { get; init; }
    public bool HevcHdrNegotiated { get; private set; }
    public bool OfferHevc { get; init; }
    public bool OfferAv1 { get; init; }
    public bool OfferH264444 { get; init; }
    public bool OfferHevc444 { get; init; }
    public bool OfferChromaFfmpegBackend { get; init; }
    public bool OfferHybridTextRefinement { get; init; }
    public bool OfferH264444SixThreads { get; init; }
    public bool SupportsH264444SixThreads { get; private set; }
    public bool OfferH264444ShortGop { get; init; }
    public bool SupportsH264444ShortGop { get; private set; }
    public bool RequestVideoPause { get; init; }
    public bool SupportsVideoPause { get; private set; }
    public bool RequestWallpaperThumbnail { get; init; }
    public bool SupportsWallpaperThumbnail { get; private set; }
    public string[] RequestedFeatures { get; init; } = SessionCapabilities.All;
    public string[] Features { get; private set; } = [];
    // Public enrollment ID, never a credential. The normal Host must authenticate
    // the Viewer again and confirm that the same enrollment is still valid.
    public Guid? ResumeSignInGrant { get; init; }
    public Guid? SignInGrant { get; private set; }
    public bool EndAfterSignIn { get; private set; }
    public DeviceRelayTarget? SignInRelay { get; private set; }
    public bool AllowSignInDeflate { get; init; }
    public bool RequestAdmissionFeedback { get; init; }
    public bool SupportsLockedConsoleSas { get; private set; }
    public int RequestedInputVersion { get; init; } = InputProtocol.Version;
    public int InputVersion { get; private set; }
    public int RequestedDisplayVersion { get; init; } = DisplayProtocol.TopologyVersion;
    public int DisplayVersion { get; private set; }
    public int RequestedVideoVersion { get; init; } = VideoSettingsProtocol.Version;
    public string? ClientPlatform { get; init; }
    public bool RequestVideoScaling { get; init; }
    public bool SupportsVideoScaling { get; private set; }
    public int VideoVersion { get; private set; }
    public VideoSettings? VideoSettings { get; private set; }
    public VideoPolicyLimits VideoLimits { get; private set; }
    public VideoProfile? RequestedVideoProfile { get; init; }
    public bool AdaptRelayVideo { get; init; }
    public bool AllowRelayResolutionReduction { get; init; }
    public MediaLatency Latency { get; } = new();
    public bool SupportsMediaClock { get; private set; }
    public bool SupportsRelayProgress { get; private set; }
    private long lastRelayProgress;
    public bool ShouldReportRelayProgress()
    {
        if (!SupportsRelayProgress || ReadSessionPaths().Video != SessionPath.Relay) return false;
        long now = Environment.TickCount64;
        if (lastRelayProgress != 0 && now - lastRelayProgress < 65) return false;
        lastRelayProgress = now;
        return true;
    }
    public bool RelayBootstrap { get; private set; }
    private VideoSettings? initialOffer;
    public VideoSettings? RequestedInitialVideoSettings { get; init; }
    public bool RequestEncoderStatus { get; init; }
    public DisplaySessionInfo? DisplayState { get; private set; }
    public bool RequestSendTo { get; init; }
    public bool SupportsSendTo { get; private set; }
    public bool RequestTransferBrowse { get; init; }
    public bool SupportsTransferBrowse { get; private set; }
    public bool RequestClipboardDownload { get; init; }
    public bool SupportsClipboardDownload { get; private set; }
    public bool RequestDurableUpload { get; init; }
    public bool SupportsDurableUpload { get; private set; }
    public bool RequestFileResume { get; init; } = true;
    public bool SupportsFileResume { get; private set; }
    public string? FileScope { get; private set; }
    public string VerifiedFingerprint { get; private set; } = "";
    public string? IssuedDeviceCredential { get; private set; }

    private ControlFallbackChannel? ActiveControl => _quicRecoveryControl?.ActiveChannel ?? _controlFallback;

    public void PollVideoBootstrap()
    {
        if (Video is AutoFallbackVideoChannel automatic) automatic.PollBootstrap();
    }

    public void ObserveControlPong(Packet pong)
    {
        if (pong.QuicSend is null && pong.VideoQueue is null && pong.VideoFallbackReason is null && pong.AudioSendQueue is null) return;
        if (pong.Sequence <= 0 || pong.QuicSend is { } sample && (_datagramVideo is null || !sample.IsValid) ||
            pong.VideoQueue is { IsValid: false } ||
            pong.AudioSendQueue is { } audioQueue && (SystemAudioOpusBitrate == 0 || !audioQueue.IsValid) ||
            pong.VideoFallbackReason is not (null or "udp-persistent-loss" or "udp-recovered-persistent-loss" or "udp-frame-too-large" or "udp-host-send-interrupted" or "udp-return-silent" or TcpVideoFallbackProtocol.Reason) ||
            pong != new Packet("pong-v2", pong.Sequence, QuicSend: pong.QuicSend, VideoQueue: pong.VideoQueue, VideoFallbackReason: pong.VideoFallbackReason, AudioSendQueue: pong.AudioSendQueue))
            throw new InvalidDataException("Invalid Host media statistics");
        if (pong.QuicSend is not null && Video.TransportName == "UDP")
        {
            _lossWindow.Observe(VideoTransportRevision, pong.QuicSend);
            Volatile.Write(ref _hostSend, pong.QuicSend);
        }
        if (pong.VideoQueue is not null) Volatile.Write(ref _hostVideoQueue, pong.VideoQueue);
        Volatile.Write(ref _hostAudioQueue, pong.AudioSendQueue);
        if (pong.VideoFallbackReason is { } fallback && Video.TransportName == "TCP/TLS")
        {
            if (Interlocked.CompareExchange(ref _videoFallback, fallback, "udp-host-fallback") != "udp-host-fallback" &&
                Interlocked.CompareExchange(ref _videoFallback, fallback, "udp-datagrams-silent") != "udp-datagrams-silent")
                Interlocked.CompareExchange(ref _videoFallback, fallback, "udp-interrupted");
        }
    }

    public VideoNetworkStatistics? ReadVideoNetworkStatistics()
    {
        var frames = _datagramVideo;
        if (frames is null || Video.TransportName != "UDP") return null;
        var active = Volatile.Read(ref _recoveredVideoPath)?.Datagrams ?? Volatile.Read(ref _quic);
        return new((active as IQuicPathStatistics)?.ReadPathStatistics(), frames.ReadStatistics(), Volatile.Read(ref _hostSend));
    }

    private readonly long _openedAt = Stopwatch.GetTimestamp();
    private IPEndPoint? _directVideoEndpoint;
    private sealed record ConfirmedPath(int Revision, SessionPath Video, AddressFamily? Family);
    private ConfirmedPath? _confirmed;
    private sealed record Presentation(int Revision, long FirstFrame, long At);
    private Presentation? _pendingPresentation;

    public void ReportVideoPresentation(MediaFrame frame)
    {
        if (Volatile.Read(ref _pendingPresentation) is not { } pending || frame.Sequence < pending.FirstFrame ||
            pending.Revision != VideoTransportRevision || Volatile.Read(ref _videoClosed) != 0 ||
            !ReferenceEquals(Interlocked.CompareExchange(ref _pendingPresentation, null, pending), pending)) return;
        VideoReceiveDiagnostic?.Invoke($"media_switch phase=presented revision={pending.Revision} frame={frame.Sequence} after_decodable_ms={(long)Stopwatch.GetElapsedTime(pending.At).TotalMilliseconds}");
    }

    private long _networkGeneration;
    private readonly Lock _probeSync = new();
    private CancellationTokenSource? _networkProbe;

    // A hint invalidates pending ICE gathering. For a Relay socket first check
    // whether its actual source is still usable, including after attachment.
    public void NetworkChanged()
    {
        _mediaGrant?.RecheckRoute();
        lock (_probeSync)
        {
            Interlocked.Increment(ref _networkGeneration);
            _networkProbe?.Cancel();
        }
    }

    private void ReportIce(string message, long attempt)
    {
        if (Volatile.Read(ref _videoClosed) == 0)
            IceRecoveryDiagnostic?.Invoke($"{message} attempt={attempt} gen={Interlocked.Read(ref _networkGeneration)}");
    }

    // Called on the single media reader after frame and codec validation.
    public void ConfirmVideoPath(MediaFrame frame)
    {
        int revision = VideoTransportRevision;
        if (Volatile.Read(ref _confirmed)?.Revision == revision ||
            Volatile.Read(ref _videoClosed) != 0 || !MediaProtocol.CanStartPath(frame)) return;
        var video = ReadSessionPaths().Video;
        var recovery = Video.TransportName == "UDP" ? Volatile.Read(ref _recoveredVideoPath) : null;
        var family = video switch
        {
            SessionPath.RelayQuic => recovery?.Relay?.RelayFamily,
            SessionPath.PeerQuic => (recovery is null ? _iceVideo : recovery.Ice)?.SelectedRemote?.Family,
            SessionPath.PeerTcp => _directVideoEndpoint?.AddressFamily,
            SessionPath.DirectTcp => _tcpVideoFamily,
            SessionPath.DirectQuic => _directPeerAddress?.AddressFamily,
            _ => null
        };
        if (revision != VideoTransportRevision) return;
        Volatile.Write(ref _confirmed, new ConfirmedPath(revision, video, family));
        if (VideoReceiveDiagnostic is not null && revision > 0)
            Volatile.Write(ref _pendingPresentation, new Presentation(revision, frame.Sequence, Stopwatch.GetTimestamp()));
        var transport = video switch
        {
            SessionPath.PeerQuic => "ice_quic", SessionPath.Relay => "relay_wss", SessionPath.RelayQuic => "relay_quic",
            SessionPath.DirectQuic => "direct_quic", _ => "direct_tcp"
        };
        string label = family switch { AddressFamily.InterNetwork => "v4", AddressFamily.InterNetworkV6 => "v6", _ => "unknown" };
        var fallback = Video is AutoFallbackVideoChannel { TransportName: "TCP/TLS" } channel ? channel.LastFallback : null;
        long elapsed = (long)Stopwatch.GetElapsedTime(recovery?.Started ?? fallback?.Started ?? _openedAt).TotalMilliseconds;
        if (ReadConfirmedPaths() is { } confirmed)
            RouteStep($"confirmed video_path={confirmed.Video} control_path={confirmed.Control} revision={revision}");
        ReportIce($"video_path state=confirmed transport={transport} family={label} first_frame_ms={elapsed}",
            recovery?.Attempt ?? fallback?.Attempt ?? 0);
    }

    private AddressFamily? _tcpVideoFamily;

    public SessionPaths? ReadConfirmedPaths()
    {
        if (Volatile.Read(ref _confirmed) is not { } confirmed || Volatile.Read(ref _videoClosed) != 0) return null;
        var paths = ReadSessionPaths();
        var control = paths.Control switch
        {
            SessionPath.DirectTcp or SessionPath.DirectQuic => _directPeerAddress?.AddressFamily,
            SessionPath.PeerTcp => _directVideoEndpoint?.AddressFamily,
            SessionPath.PeerQuic when confirmed.Video == SessionPath.PeerQuic => confirmed.Family,
            _ => null
        };
        return paths with { Video = confirmed.Video, VideoFamily = confirmed.Family,
            ControlFamily = control, Preference = AddressPreference };
    }

    public SessionPaths ReadSessionPaths()
    {
        var paths = SessionPaths.FromTransport(ActiveTransport is DeviceRelayTransport,
            Video.TransportName, UsesIceVideo, UsesDirectTcpVideo, ControlUsesQuic);
        if (Video.TransportName == "UDP" && Volatile.Read(ref _recoveredVideoPath)?.Relay is not null)
            paths = paths with { Video = SessionPath.RelayQuic };
        return UsesMigratedDirectControl ? paths with { Control = SessionPath.PeerTcp } : paths;
    }

    public SessionPath FilePath => DescribeAttachment(FileUsesQuic, FileUsesDirectTcp);
    public SessionPath ClipboardPath => DescribeAttachment(Volatile.Read(ref _clipboardRecovered) == 0 && ClipboardUsesQuic,
        Volatile.Read(ref _clipboardOnDirectTcp) != 0);
    public SessionPath AudioPath => DescribeAttachment(AudioUsesDatagrams || Volatile.Read(ref _audioRecovered) == 0 && AudioUsesQuic,
        Volatile.Read(ref _audioRecovered) == 0 && AudioUsesDirectTcp);

    private SessionPath DescribeAttachment(bool quic, bool directTcp) => ActiveTransport is DeviceRelayTransport
        ? quic ? SessionPath.PeerQuic : directTcp ? SessionPath.PeerTcp : SessionPath.Relay
        : quic ? SessionPath.DirectQuic : SessionPath.DirectTcp;

    public bool RequiresTcpRecovery => ControlUsesQuic || UsesMigratedDirectControl || UsesDirectTcpVideo || FileUsesDirectTcp && SupportsFileResume;

    public void CloseVideo()
    {
        Volatile.Write(ref _videoClosed, 1);
        Volatile.Write(ref _confirmed, null);
        CancellationTokenSource? keepAlive;
        lock (_ownedStreams)
        {
            keepAlive = _standbyLifetime;
            _standbyLifetime = null;
        }
        using (keepAlive) keepAlive?.Cancel();
        try { CloseRecoveredVideo(); }
        finally { CloseQuic(); DirectVideoStream?.Dispose(); Media?.Dispose(); }
    }

    private void OnLargeFrameLost()
    {
        // Repeated assembly loss can starve the reliable control stream well
        // before the video silence limit. Request TLS before sending a new
        // video settings generation so its ACK has a working return path.
        if (ProtectControlOnVideoFallback && ActiveControl is { UsesPrimary: true } control)
        {
            long now = Stopwatch.GetTimestamp();
            long last = Interlocked.Exchange(ref _lastLargeLoss, now);
            if (last != 0 && Stopwatch.GetElapsedTime(last, now) <= TimeSpan.FromSeconds(2) &&
                control.RequestStandby())
                VideoReceiveDiagnostic?.Invoke("control_handoff reason=udp-large-loss");
        }
        LargeVideoFrameLost?.Invoke();
    }

    private void VideoPathChanged(string? reason)
    {
        Interlocked.Exchange(ref _lastLargeLoss, 0);
        VideoFallback = reason;
        if (ProtectControlOnVideoFallback && reason is not null && reason.StartsWith("udp-", StringComparison.Ordinal) &&
            ActiveControl?.RequestStandby() == true)
            VideoReceiveDiagnostic?.Invoke("control_handoff reason=udp-video-fallback");
    }

    public async Task<Packet> ReadControl(CancellationToken cancellation)
    {
        if (_prepareDirectControl is { } preparation) await preparation.WaitAsync(cancellation).ConfigureAwait(false);
        return await (_quicRecoveryControl?.Read(cancellation) ?? _directControlMigration?.Read(cancellation) ?? _controlFallback?.Read(cancellation) ??
            SessionControl.Read(_trackedRelayControl ?? Control, cancellation)).ConfigureAwait(false);
    }

    public async Task WriteControl(Packet packet, CancellationToken cancellation)
    {
        if (_prepareDirectControl is { } preparation) await preparation.WaitAsync(cancellation).ConfigureAwait(false);
        // Move an entire adaptation transaction together. A generation that
        // overtakes a lost acknowledgement cannot be decoded safely.
        if (ProtectControlOnVideoFallback && packet.Kind == VideoSettingsProtocol.RequestKind &&
            Interlocked.Read(ref _lastLargeLoss) is var loss && loss != 0 &&
            Stopwatch.GetElapsedTime(loss) <= TimeSpan.FromSeconds(5) && ActiveControl?.RequestStandby() == true)
            VideoReceiveDiagnostic?.Invoke("control_handoff reason=before-video-settings");
        await (_quicRecoveryControl?.Write(packet, cancellation) ?? _directControlMigration?.Write(packet, cancellation) ?? _controlFallback?.Write(packet, cancellation) ??
            Wire.Write(_trackedRelayControl ?? Control, packet, cancellation)).ConfigureAwait(false);
    }

    private CancellationTokenSource LinkLifetime(CancellationToken cancellation)
    {
        lock (_ownedStreams)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return CancellationTokenSource.CreateLinkedTokenSource(cancellation, _lifetime.Token);
        }
    }

    public void Dispose()
    {
        SslStream[] streams;
        lock (_ownedStreams)
        {
            if (_disposed) return;
            _disposed = true;
            _mediaGrant = null;
            streams = _ownedStreams.ToArray();
            _ownedStreams.Clear();
        }
        try { _lifetime.Cancel(); }
        finally
        {
            _lifetime.Dispose();
            CloseVideo();
            foreach (var stream in streams) stream.Dispose();
        }
    }
}
