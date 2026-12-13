using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Connection;

// Transport only: no Windows, capture, codec or UI dependencies.
public sealed class SessionClient : IDisposable
{
    // Fixed diagnostic stage names only; never credentials, endpoints or tickets.
    public event Action<string>? ConnectionStepChanged;
    // Local ICE stage and aggregate counts only.
    public event Action<string>? IceRecoveryDiagnostic;
    public bool RequestKeyFrameRepair { get; init; }
    public Func<bool>? VideoBootstrapStalled { get; init; }
    public void PollVideoBootstrap()
    {
        if (Video is AutoFallbackVideoChannel automatic) automatic.PollBootstrap();
    }
    public bool KeyFrameRepair { get; private set; }
    public long RepairedFragments => _datagramVideo?.RepairedFragments ?? 0;
    public Action? LargeVideoFrameLost { get; init; }
    public Action<string>? VideoReceiveDiagnostic { get; init; }
    public string? DiagnosticSessionId { get; private set; }
    private readonly List<SslStream> _ownedStreams = [];
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _standbyLifetime;
    private bool _disposed;
    private int _connectionStarted;
    private int _microphoneActive;
    private Func<CancellationToken, Task<SslStream>>? _openMicrophone;
    private IPAddress? _directPeerAddress;
    private IIceVideoPath? _iceVideo;
    public ISessionTransport? Transport { get; init; }
    public ConnectionPathPreference PathPreference { get; init; }
    public ConnectionEndpoint? RequiredDirectEndpoint { get; init; }
    public IReadOnlyList<ConnectionEndpoint>? AdditionalDirectEndpoints { get; init; }
    public ApprovedDirectPathCache? DirectPathCache { get; init; }
    public Guid DeviceProfileId { get; init; }
    private bool _usingDirectCandidate;

    private ISessionTransport ActiveTransport => _usingDirectCandidate ? DirectTcpSessionTransport.Instance :
        Transport ?? DirectTcpSessionTransport.Instance;
    public SslStream? AudioData{get;private set;}
    public string? AudioFailure{get;private set;}
    public SslStream Control { get; private set; } = null!;
    public ConnectionEndpoint? DirectControlEndpoint { get; private set; }
    public IVideoFrameChannel Video { get; private set; } = null!;
    public int VideoTransportRevision => Video is AutoFallbackVideoChannel automatic ? automatic.TransportRevision :
        Video is ReplaceableTcpVideo tcp ? tcp.Revision : 0;
    public bool RequestTcpVideoRebind { get; init; }
    private Func<CancellationToken, Task<SslStream>>? _openReplacement;
    internal bool CanRebindVideo => Video is ReplaceableTcpVideo { Revision: 0 };
    internal bool BeginVideoRebind(long sequence) => Video is ReplaceableTcpVideo tcp && tcp.Request(sequence);

    internal async Task RebindVideo(Packet packet, CancellationToken cancellation)
    {
        if (Video is not ReplaceableTcpVideo tcp || _openReplacement is null || !tcp.Accept(packet))
            throw new InvalidDataException("Unsolicited video replacement");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var stream = await _openReplacement(timeout.Token);
            try
            {
                await Wire.Write(stream, new Packet("media-v2", Text: packet.Text), timeout.Token);
                if (await Wire.Read(stream, timeout.Token) != new Packet("media-approved-v2"))
                    throw new AuthenticationException("Video replacement rejected");
                Media = stream;
                tcp.Publish(new TcpTlsVideoChannel(stream, DisplayVersion != 0, VideoVersion != 0));
            }
            catch { stream.Dispose(); throw; }
        }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        { throw new IOException("Video replacement attachment timed out", error); }
    }
    public SslStream Media { get; private set; } = null!;
    internal SslStream? DirectVideoStream { get; private set; }
    private IQuicDatagrams? _quic;

    private sealed record RecoveredVideoPath(IQuicDatagrams Datagrams, IIceVideoPath? Ice, OpusAudioDatagrams? AudioRoot) : IDisposable
    {
        public void Dispose()
        {
            AudioRoot?.Retire();
            try { Datagrams.Dispose(); }
            finally { Ice?.Dispose(); }
        }
    }

    private RecoveredVideoPath? _recoveredVideoPath;
    private DatagramVideoChannel? _datagramVideo;
    private QuicSendStatistics? _hostSend;
    private VideoQueueStatistics? _hostVideoQueue;
    private AudioSendQueueStatistics? _hostAudioQueue;
    public AudioSendQueueStatistics? HostAudioQueue => Volatile.Read(ref _hostAudioQueue);
    public VideoQueueStatistics? HostVideoQueue => Volatile.Read(ref _hostVideoQueue);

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
            Volatile.Write(ref _hostSend, pong.QuicSend);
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
    public NetworkMode Network { get; init; } = NetworkMode.Auto;
    public Func<IPEndPoint, X509Certificate2, IQuicDatagrams>? ConnectQuic { get; init; }
    public Func<IIceVideoPath?>? OpenIceVideo { get; init; }
    public Func<long, IIceVideoPath?>? OpenRecoveryIceVideo { get; init; }
    public bool RecoverIceAfterTcpReconnect { get; init; }
    public bool RecoverDirectQuicAfterTcpReconnect { get; init; }
    public bool UsesIceVideo => Video?.TransportName == "UDP" &&
        (Volatile.Read(ref _recoveredVideoPath) is { } recovered ? recovered.Ice : Volatile.Read(ref _iceVideo)) is not null;

    private bool _initialDirectTcpVideo;
    public bool UsesDirectTcpVideo => _initialDirectTcpVideo &&
        (DirectVideoStream is not null ? VideoTransportRevision == 0 : Video?.TransportName != "UDP");
    public SessionPaths ReadSessionPaths()
    {
        var paths = SessionPaths.FromTransport(ActiveTransport is DeviceRelayTransport,
            Video.TransportName, UsesIceVideo, UsesDirectTcpVideo, ControlUsesQuic);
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
    public bool RequestDirectTcp { get; init; } = true;
    internal bool AllowLoopbackDirectCandidatesForTests { get; init; }
    private string? _videoFallback;
    public string? VideoFallback
    {
        get => Volatile.Read(ref _videoFallback);
        private set => Volatile.Write(ref _videoFallback, value);
    }

    private void CloseQuic()
    {
        Interlocked.Exchange(ref _quic, null)?.Dispose();
        Interlocked.Exchange(ref _iceVideo, null)?.Dispose();
    }

    private int _videoClosed;
    private void CloseRecoveredVideo()
    {
        Interlocked.Exchange(ref _preparedRecoveryControl, 0);
        Interlocked.Exchange(ref _recoveredVideoPath, null)?.Dispose();
    }

    public void CloseVideo()
    {
        Volatile.Write(ref _videoClosed, 1);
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

    private void StartStandbyKeepAlive(TcpVideoStandbyWriter writer)
    {
        CancellationToken token;
        lock (_ownedStreams)
        {
            if (_disposed || Volatile.Read(ref _videoClosed) != 0) return;
            _standbyLifetime = new();
            token = _standbyLifetime.Token;
        }
        _ = writer.KeepAlive(token);
    }

    private async Task<(IQuicDatagrams Channel, int Budget)> ProbeQuicMedia(int port, string ticket, CancellationToken cancellation,
        IPEndPoint? recoveryEndpoint = null)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        probe.CancelAfter(QuicDatagramAttachment.ProbeLimit);
        using var pinned = new X509Certificate2((_standbyControl ?? Control).RemoteCertificate!);
        var endpoint = recoveryEndpoint ?? _iceVideo?.LocalProxy ?? new IPEndPoint(_directPeerAddress!, port);
        var candidate = ConnectQuic!(endpoint, pinned);
        try
        {
            int budget = await QuicDatagramAttachment.Connect(candidate, ticket, probe.Token);
            return (candidate, budget);
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
    }
    public bool RequestClipboardPull { get; init; }
    public bool RequestClipboardImagePull { get; init; }
    public bool SupportsClipboardImagePull { get; private set; }
    public SslStream? ClipboardPullData { get; private set; }
    public bool RequestClipboardRecovery { get; init; }
    public SystemAudioQuality AudioQuality { get; init; } = SystemAudioQuality.Automatic;
    public bool RequestAudioDatagrams { get; init; }
    private OpusAudioDatagrams? _audioDatagramRoot, _audioDatagrams;
    public OpusAudioDatagrams? AudioDatagrams => Volatile.Read(ref _audioDatagrams);
    private int _audioDatagramDrainStarted;
    private bool _negotiatedAudioDatagrams;
    public bool AudioUsesDatagrams => AudioDatagrams is not null;

    public bool SupportsSystemOpus { get; init; }
    public int SystemAudioOpusBitrate { get; private set; }

    public bool RequestAudioRecovery { get; init; }
    public bool RequestFileRecovery { get; init; }
    public bool SupportsFileRecovery { get; private set; }
    private int _fileRecoveryStarted;
    private Func<CancellationToken, Task<SslStream>>? _openFileRecovery;

    public async Task<SslStream> ReattachFile(Packet offer, CancellationToken cancellation)
    {
        using var deadline = LinkLifetime(cancellation);
        deadline.CancelAfter(FileRecoveryProtocol.AttachTimeout);
        if (!SupportsFileRecovery || _openFileRecovery is not { } open || !FileRecoveryProtocol.IsOffer(offer) ||
            Interlocked.Exchange(ref _fileRecoveryStarted, 1) != 0)
            throw new AuthenticationException("Invalid file recovery offer");
        var stream = await open(deadline.Token);
        try
        {
            await Wire.Write(stream, new(FileRecoveryProtocol.BindKind, 1, Text: offer.Text), deadline.Token);
            if (await Wire.Read(stream, deadline.Token, 8192) != new Packet(FileRecoveryProtocol.ApprovedKind, 1))
                throw new AuthenticationException("File recovery binding rejected");
            Data = stream;
            FileUsesDirectTcp = false;
            FileUsesQuic = false;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    public int AudioRecoveryCount => Volatile.Read(ref _audioRecovered);

    public bool SupportsAudioRecovery { get; private set; }
    private long _lastAudioOffer;
    private int _audioRecovered;
    private Func<CancellationToken, Task<SslStream>>? _openAudioRecovery;

    public async Task<SslStream?> ReattachAudio(Packet offer, CancellationToken cancellation)
    {
        using var deadline = LinkLifetime(cancellation);
        deadline.CancelAfter(AudioRecoveryProtocol.AttachTimeout);
        long previous = Interlocked.Read(ref _lastAudioOffer);
        if (!SupportsAudioRecovery || _openAudioRecovery is not { } open || !AudioRecoveryProtocol.IsOffer(offer, previous) ||
            Interlocked.CompareExchange(ref _lastAudioOffer, offer.Sequence, previous) != previous)
            throw new AuthenticationException("Invalid audio recovery offer");
        bool upgrade = AudioRecoveryProtocol.IsDatagramOffer(offer);
        if (upgrade && (!_negotiatedAudioDatagrams || AudioUsesDatagrams))
            throw new AuthenticationException("Unexpected audio datagram upgrade");
        var root = offer.Width == 2 ? Volatile.Read(ref _recoveredVideoPath)?.AudioRoot : _audioDatagramRoot;
        if (upgrade && root is null) return null;
        SslStream? stream = null;
        OpusAudioDatagrams? next = null;
        try
        {
            stream = await open(deadline.Token);
            if (upgrade)
            {
                next = root!.CreateGeneration(offer.Text!);
                root.RouteTo(next);
            }
            await Wire.Write(stream, new(AudioRecoveryProtocol.BindKind, offer.Sequence, Text: offer.Text), deadline.Token);
            if (next is not null)
            {
                for (int i = 1; i <= AudioRecoveryProtocol.ProbeCount; i++)
                {
                    await next.WaitForProbe(i, deadline.Token);
                    await Wire.Write(stream, new(AudioRecoveryProtocol.ProbeAckKind, i), deadline.Token);
                }
            }
            if (await Wire.Read(stream, deadline.Token, 8192) != new Packet(AudioRecoveryProtocol.ApprovedKind, offer.Sequence))
                throw new AuthenticationException("Audio recovery binding rejected");
            Interlocked.Exchange(ref _audioDatagrams, next)?.Retire();
            Interlocked.Increment(ref _audioRecovered);
            var bound = stream;
            stream = null;
            return bound;
        }
        catch (Exception error) when (upgrade && !cancellation.IsCancellationRequested &&
            (QuicDatagramAttachment.Recoverable(error) || error is ObjectDisposedException))
        {
            return null;
        }
        finally
        {
            if (stream is not null)
            {
                next?.Retire();
                stream.Dispose();
            }
        }
    }

    public bool OfferMicrophone { get; init; }
    public bool SupportsMicrophone { get; private set; }
    public string? MicrophoneUnavailable { get; private set; }
    public bool SupportsClipboardRecovery { get; private set; }
    private string? _clipboardHost;
    private int _clipboardPort;
    private long _lastClipboardOffer;
    private long _lastClipboardBind;
    private int _clipboardOnDirectTcp;
    private int _clipboardRecovered;
    private ConnectionEndpoint? _verifiedAttachmentEndpoint;

    public async Task<DisplayVideoSession.Attachment> AttachDisplayVideo(Packet request, Packet offer,
        DisplayWindowRegion region, DisplayVideoSession scope, CancellationToken cancellation)
    {
        if (!DisplayVideoChannel.MatchesOffer(offer, request, region))
            throw new AuthenticationException("Display video offer does not match the pending request");
        if (DirectControlEndpoint is not { } endpoint || !DeviceDirectoryProtocol.IsHash(VerifiedFingerprint))
            throw new IOException("Display video requires a verified direct Host endpoint");
        using var deadline = LinkLifetime(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var path = await PinnedControlCandidates.Probe([endpoint], VerifiedFingerprint, deadline.Token)
            ?? throw new IOException("Direct display video attachment did not connect");
        try
        {
            await Wire.Write(path.Stream, DisplayVideoChannel.AttachmentBinding(offer.Text!, region.DisplayId, region.Generation),
                deadline.Token).ConfigureAwait(false);
            var attachment = await scope.Accept(path.Stream, deadline.Token).ConfigureAwait(false);
            if (attachment.Channel.DisplayId != region.DisplayId)
            {
                attachment.Dispose();
                throw new AuthenticationException("Display video stream bound to a different display");
            }
            return attachment;
        }
        catch
        {
            path.Dispose();
            throw;
        }
    }

    private async Task<SslStream?> OpenVerifiedDirectAttachment(CancellationToken cancellation)
    {
        if (Volatile.Read(ref _verifiedAttachmentEndpoint) is not { } endpoint) return null;
        try
        {
            return (await PinnedControlCandidates.Probe([endpoint], VerifiedFingerprint, cancellation))?.Stream;
        }
        catch (AuthenticationException) when (!cancellation.IsCancellationRequested)
        {
            // The candidate is a route hint. No attachment ticket was sent.
            Interlocked.CompareExchange(ref _verifiedAttachmentEndpoint, null, endpoint);
            return null;
        }
    }

    public bool AcceptClipboardRecoveryOffer(Packet packet)
    {
        long previous = Interlocked.Read(ref _lastClipboardOffer);
        return SupportsClipboardRecovery && ClipboardRecoveryProtocol.IsOffer(packet, previous) &&
            Interlocked.CompareExchange(ref _lastClipboardOffer, packet.Sequence, previous) == previous;
    }

    public async Task<SslStream> ReattachClipboard(Packet offer, CancellationToken ct)
    {
        if (!SupportsClipboardRecovery || _clipboardHost is null || offer.Sequence != Interlocked.Read(ref _lastClipboardOffer) ||
            !ClipboardRecoveryProtocol.IsOffer(offer, Interlocked.Read(ref _lastClipboardBind)))
            throw new AuthenticationException("Invalid clipboard recovery offer");
        using var deadline = LinkLifetime(ct);
        deadline.CancelAfter(ClipboardRecoveryProtocol.AttachTimeout);
        var direct = Volatile.Read(ref _clipboardOnDirectTcp) == 0
            ? await OpenVerifiedDirectAttachment(deadline.Token) : null;
        SslStream tls;
        if (direct is not null) tls = direct;
        else
        {
            var connection = await ActiveTransport.OpenAsync(_clipboardHost, _clipboardPort, SessionStreamKind.ClipboardRecovery, deadline.Token);
            tls = new SslStream(connection.Stream, false, (_, cert, _, _) =>
                cert?.GetCertHashString(HashAlgorithmName.SHA256) == VerifiedFingerprint);
        }
        try
        {
            if (direct is null)
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    { TargetHost = "RelaxDesk", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, deadline.Token);
            long previousBind = Interlocked.Read(ref _lastClipboardBind);
            if (offer.Sequence != Interlocked.Read(ref _lastClipboardOffer) || offer.Sequence <= previousBind ||
                Interlocked.CompareExchange(ref _lastClipboardBind, offer.Sequence, previousBind) != previousBind)
                throw new AuthenticationException("Stale clipboard recovery offer");
            await Wire.Write(tls, new(ClipboardRecoveryProtocol.BindKind, offer.Sequence, Text: offer.Text), deadline.Token);
            if (await Wire.Read(tls, deadline.Token, 8192) != new Packet(ClipboardRecoveryProtocol.ApprovedKind, offer.Sequence))
                throw new AuthenticationException("Clipboard recovery binding rejected");
            Volatile.Write(ref _clipboardOnDirectTcp, direct is null ? 0 : 1);
            Volatile.Write(ref _clipboardRecovered, 1);
            return tls;
        }
        catch { tls.Dispose(); throw; }
    }

    public SslStream? ClipboardData{get;private set;}
    public SslStream? Data { get; private set; }
    public string[] Capabilities { get; private set; } = [];
    public Func<ECDsa>? OpenDeviceKey { get; init; }
    public Func<CancellationToken, Task<TotpAnswer?>>? RequestTotp { get; init; }
    public bool RequestPointerCompression { get; init; }
    public bool RequestPointerSync { get; init; }
    public bool SupportsPointerSync { get; private set; }
    public bool RequestQuicRecovery { get; init; }
    public bool RequestQuicFile { get; init; }
    public bool RequestQuicAttachments { get; init; }
    public bool RequestQuicControl { get; init; }
    private bool _quicControlSelected;
    private SslStream? _standbyControl;
    private ControlFallbackChannel? _controlFallback;
    private DirectControlMigration? _directControlMigration;
    private DirectControlMigration? _quicRecoveryControl;
    private Func<IQuicReliableStreams, CancellationToken, Task<SslStream>>? _openRecoveryControl;
    private Task? _prepareDirectControl;
    private Stream? _trackedRelayControl;
    public bool RequestControlFallback { get; init; }
    public bool ProtectControlOnVideoFallback { get; init; }

    private long _lastLargeLoss;
    private ControlFallbackChannel? ActiveControl => _quicRecoveryControl?.ActiveChannel ?? _controlFallback;

    private void OnLargeFrameLost()
    {
        // Repeated assembly loss can starve the reliable control stream well
        // before the video silence limit. Request TLS before sending a new
        // video settings generation so its ACK has a working return path.
        if (ProtectControlOnVideoFallback && ActiveControl is { UsesPrimary: true } control)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long last = Interlocked.Exchange(ref _lastLargeLoss, now);
            if (last != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(last, now) <= TimeSpan.FromSeconds(2) &&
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
    public bool RequestDirectControlMigration { get; init; }
    public bool SupportsControlFallback => _controlFallback is not null || _prepareDirectControl is not null || _quicRecoveryControl is not null;
    public bool UsesMigratedDirectControl => _directControlMigration?.UsesDirect == true;
    internal SslStream? MigratedControlStream { get; private set; }
    public TrafficAccountingCounters? ControlTrafficCounters { get; init; }
    public Action? ControlFallbackCommitted { get; init; }
    public bool ControlUsesQuic => _quicRecoveryControl?.UsesDirect == true ||
        _quicControlSelected && (_controlFallback?.UsesPrimary ?? true);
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
            System.Diagnostics.Stopwatch.GetElapsedTime(loss) <= TimeSpan.FromSeconds(5) && ActiveControl?.RequestStandby() == true)
            VideoReceiveDiagnostic?.Invoke("control_handoff reason=before-video-settings");
        await (_quicRecoveryControl?.Write(packet, cancellation) ?? _directControlMigration?.Write(packet, cancellation) ?? _controlFallback?.Write(packet, cancellation) ??
            Wire.Write(_trackedRelayControl ?? Control, packet, cancellation)).ConfigureAwait(false);
    }
    public bool ClipboardUsesQuic { get; private set; }
    private bool _clipboardPullUsesQuic;
    public bool AudioUsesQuic { get; private set; }
    public bool AudioUsesDirectTcp { get; private set; }
    public bool FileUsesQuic { get; private set; }
    public bool FileUsesDirectTcp { get; private set; }
    public Action? MissingVideoTailDetected { get; set; }
    public bool SupportsQuicRecovery { get; private set; }
    private bool _supportsIceRecovery;
    private long _lastQuicRecoveryAttempt;
    private long _preparedRecoveryControl;

    public Packet? TakeRecoveredControlReady()
    {
        long attempt = Volatile.Read(ref _preparedRecoveryControl);
        return attempt > 0 && Video.TransportName == "UDP" &&
            Interlocked.CompareExchange(ref _preparedRecoveryControl, 0, attempt) == attempt
            ? QuicRecoveryProtocol.ControlReady(attempt) : null;
    }

    public async Task<Packet> ProbeQuicRecovery(Packet offer, CancellationToken cancellation, Action<Packet>? sendDescription = null)
    {
        using var recoveryLifetime = LinkLifetime(cancellation);
        cancellation = recoveryLifetime.Token;
        long previous = Interlocked.Read(ref _lastQuicRecoveryAttempt);
        bool valid = _supportsIceRecovery ? sendDescription is not null && QuicRecoveryProtocol.IsIceOffer(offer, previous) :
            QuicRecoveryProtocol.IsOffer(offer, previous);
        if (!SupportsQuicRecovery || Video.TransportName != "TCP/TLS" || !valid ||
            Interlocked.CompareExchange(ref _lastQuicRecoveryAttempt, offer.Sequence, previous) != previous)
            throw new AuthenticationException("Unexpected QUIC recovery offer");
        IIceVideoPath? recoveryIce = null;
        var diagnostic = _supportsIceRecovery ? IceRecoveryDiagnostic : null;
        string stage = "agent";
        void Report(string message) => diagnostic?.Invoke($"{message} attempt={offer.Sequence}");
        try
        {
            if (_supportsIceRecovery)
            {
                recoveryIce = OpenRecoveryIceVideo is { } openRecovery ? openRecovery(offer.Sequence - 1) : OpenIceVideo?.Invoke();
                stage = "gather";
                string? description = recoveryIce is null ? null :
                    await IceVideoProtocol.GatherRecoveryDescription(recoveryIce, cancellation, diagnostic is null ? null : Report);
                if (recoveryIce is null) Report("ice_recovery_agent result=unavailable");
                stage = "description";
                sendDescription!(QuicRecoveryProtocol.IceDescription(offer.Sequence, description));
                using var nomination = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                nomination.CancelAfter(QuicRecoveryProtocol.IceNominationLimit);
                if (description is null)
                    return QuicRecoveryProtocol.Result(offer.Sequence, 0);
                stage = "nomination";
                bool nominated = await recoveryIce!.Nominate(IceVideoProtocol.FilterDescription(offer.Text)!, nomination.Token);
                Report(nominated ? "ice_recovery_nomination result=nominated" : "ice_recovery_nomination result=failed");
                if (!nominated) return QuicRecoveryProtocol.Result(offer.Sequence, 0);
            }
            stage = "quic";
            var (candidate, budget) = await ProbeQuicMedia(offer.QuicPort, offer.QuicTicket!, cancellation, recoveryIce?.LocalProxy);
            var audioRoot = _negotiatedAudioDatagrams && OpusAudioDatagrams.CanCarry(budget, SystemAudioOpusBitrate)
                ? new OpusAudioDatagrams(candidate, budget, offer.QuicTicket!) : null;
            var receiveVideo = audioRoot is not null ? audioRoot.ReceiveVideo :
                (Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>>)candidate.ReceiveAsync;
            var channel = new DatagramVideoChannel(budget, candidate.SendAsync, receiveVideo,
                DisplayVersion != 0, VideoVersion != 0, detectSilence: true, missingTailDetected: () => MissingVideoTailDetected?.Invoke(),
                recoveryDiagnostic: diagnostic is null ? VideoReceiveDiagnostic : Report) { LargeFrameLost = OnLargeFrameLost, KeyFrameRepair = KeyFrameRepair };
            var recovered = new RecoveredVideoPath(candidate, recoveryIce, audioRoot);
            if (Video is not AutoFallbackVideoChannel automatic ||
                Interlocked.CompareExchange(ref _recoveredVideoPath, recovered, null) is not null)
            {
                candidate.Dispose();
                throw new InvalidOperationException("No TCP media channel available for QUIC recovery");
            }
            recoveryIce = null;
            _datagramVideo = channel;
            Volatile.Write(ref _hostSend, null);
            if (Volatile.Read(ref _videoClosed) != 0)
            {
                CloseRecoveredVideo();
                cancellation.ThrowIfCancellationRequested();
                throw new IOException("Video closed during QUIC recovery");
            }
            if (!automatic.StageRecovery(channel))
            {
                CloseRecoveredVideo();
                throw new InvalidOperationException("UDP recovery candidate already staged");
            }
            Report("ice_recovery_quic result=staged");
            bool controlReady = false;
            if (_quicRecoveryControl is { CanStage: true } migration && candidate is IQuicReliableStreams streams)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                SslStream? control = null;
                try
                {
                    control = await _openRecoveryControl!(streams, deadline.Token).ConfigureAwait(false);
                    await Wire.Write(control, QuicRecoveryProtocol.ControlBind(offer), deadline.Token).ConfigureAwait(false);
                    if (await Wire.Read(control, deadline.Token, 2048).ConfigureAwait(false) != QuicRecoveryProtocol.ControlBound(offer.Sequence))
                        throw new AuthenticationException("Recovered QUIC control binding rejected");
                    migration.Stage(new TrafficAccountingStream(control, sharedCounters: ControlTrafficCounters));
                    Volatile.Write(ref _preparedRecoveryControl, offer.Sequence);
                    controlReady = true;
                    control = null;
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
                { Report($"quic_control_recovery result=unavailable type={error.GetType().Name}"); }
                finally { control?.Dispose(); }
            }
            return QuicRecoveryProtocol.Result(offer.Sequence, budget, controlReady);
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
        {
            Report($"ice_recovery_{stage} result={(error is OperationCanceledException ? "timeout" : "failed")}");
            return QuicRecoveryProtocol.Result(offer.Sequence, 0);
        }
        finally { recoveryIce?.Dispose(); }
    }
    // Leave the existing Windows mixed-codec offer unchanged by default.
    public bool H264Only { get; init; }
    public bool DeflateOnly { get; init; }
    public bool OfferLosslessRgbTiles { get; init; }
    public bool SupportsLosslessRgbDelta { get; private set; }
    public bool SupportsLosslessRgbTiles { get; private set; }
    public bool OfferHevc { get; init; }
    public bool OfferH264444 { get; init; }
    public bool OfferH264444SixThreads { get; init; }
    public bool SupportsH264444SixThreads { get; private set; }
    public bool OfferH264444ShortGop { get; init; }
    public bool SupportsH264444ShortGop { get; private set; }
    public bool RequestVideoPause { get; init; }
    public bool SupportsVideoPause { get; private set; }
    public string[] RequestedFeatures { get; init; } = SessionCapabilities.All;
    public string[] Features { get; private set; } = [];
    public bool SupportsLockedConsoleSas { get; private set; }
    public int RequestedInputVersion {get;init;}=InputProtocol.Version;
    public int InputVersion {get;private set;}
    public int RequestedDisplayVersion {get;init;}=DisplayProtocol.TopologyVersion;
    public int DisplayVersion {get;private set;}
    public int RequestedVideoVersion{get;init;}=VideoSettingsProtocol.Version;
    public string? ClientPlatform { get; init; }
    public bool RequestVideoScaling { get; init; }
    public bool SupportsVideoScaling { get; private set; }
    public int VideoVersion{get;private set;}
    public VideoSettings? VideoSettings{get;private set;}
    public VideoPolicyLimits VideoLimits { get; private set; }
    public VideoProfile? RequestedVideoProfile { get; init; }
    public VideoSettings? RequestedInitialVideoSettings { get; init; }
    public bool RequestEncoderStatus { get; init; }
    public DisplaySessionInfo? DisplayState {get;private set;}
    public bool RequestFileResume {get;init;}=true;
    public bool SupportsFileResume {get;private set;}
    public string? FileScope {get;private set;}
    public string VerifiedFingerprint { get; private set; } = "";
    public event Action<ConnectionPhase>? PhaseChanged;
    public Task Connect(string host, int port, string fingerprint, string token, CancellationToken ct) => ConnectInternal(host, port, fingerprint, token, false, ct);
    // First-contact LAN approval: trust only this TLS session's presented cert,
    // then pin the media channel to that exact certificate. Host consent remains
    // mandatory. This provides no out-of-band identity proof on first contact.
    public Task ConnectByApproval(string host, int port, CancellationToken ct) => ConnectInternal(host, port, "", "", true, ct);
    public Task ConnectByPinnedApproval(string host, int port, string fingerprint, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fingerprint)) throw new AuthenticationException("Previously verified SHA256 fingerprint required");
        return ConnectInternal(host, port, fingerprint, "", true, ct);
    }
    public Task ConnectWithPassword(string host, int port, string fingerprint, string userName, string password,
        Func<string, CancellationToken, Task<bool>> confirmServer, CancellationToken ct, bool reconnectOnly = false,
        string? deviceCredential = null, Func<CancellationToken, Task<bool>>? confirmTakeover = null,
        Func<CancellationToken, Task<bool>>? confirmRdpTakeover = null)
    {
        if (!PasswordVerifier.ValidUserName(userName) || OpenDeviceKey is null)
            throw new AuthenticationException("Password login requires a user name and a device key");
        return ConnectInternal(host, port, fingerprint, "", true, ct, userName, password, confirmServer, reconnectOnly, deviceCredential, confirmTakeover, confirmRdpTakeover);
    }

    public string? IssuedDeviceCredential { get; private set; }

    private async Task ConnectInternal(string host, int port, string fingerprint, string token, bool approvalOnly, CancellationToken ct,
        string? userName = null, string? password = null, Func<string, CancellationToken, Task<bool>>? confirmServer = null,
        bool reconnectOnly = false, string? deviceCredential = null, Func<CancellationToken, Task<bool>>? confirmTakeover = null,
        Func<CancellationToken, Task<bool>>? confirmRdpTakeover = null)
    {
        using var connectionLifetime = LinkLifetime(ct);
        ct = connectionLifetime.Token;
        var requestedFeatures = SessionCapabilities.RequireAll(RequestedFeatures);
        if(RequestedInputVersion!=InputProtocol.Version||RequestedDisplayVersion!=DisplayProtocol.TopologyVersion||RequestedVideoVersion!=VideoSettingsProtocol.Version)throw new InvalidDataException("Unsupported session profile; update both endpoints");
        if (!Enum.IsDefined(Network)) throw new ArgumentOutOfRangeException(nameof(Network));
        if (!Enum.IsDefined(PathPreference)) throw new ArgumentOutOfRangeException(nameof(PathPreference));
        if (!DirectEndpointList.IsValidSelection(PathPreference, RequiredDirectEndpoint))
            throw new RequiredConnectionPathUnavailableException(PathPreference);
        if (PathPreference == ConnectionPathPreference.RelayOnly && Transport is not DeviceRelayTransport)
            throw new RequiredConnectionPathUnavailableException(PathPreference);
        if (Network is not (NetworkMode.Auto or NetworkMode.Tcp or NetworkMode.Udp))
            throw new ArgumentOutOfRangeException(nameof(Network));
        if (Network == NetworkMode.Udp && ConnectQuic is null)
            throw new UdpMediaUnavailableException(UdpMediaFailure.LocalUnavailable);
        string expected = fingerprint.Replace(" ", "").Replace(":", "").ToUpperInvariant();
        bool confirmFirstContact = userName is not null && expected.Length == 0;
        if ((!approvalOnly || expected.Length != 0) && (expected.Length != 64 || !expected.All(Uri.IsHexDigit))) throw new AuthenticationException("Trusted SHA256 fingerprint required");
        async Task<SslStream> Open(SessionStreamKind kind, string channel, bool firstContact = false,
            CancellationToken? deadline = null, Stream? reliableStream = null, ISessionTransport? provisionalTransport = null)
        {
            var token=deadline??ct;
            bool provisional = provisionalTransport is not null;
            if (!provisional) ConnectionStepChanged?.Invoke(channel + (reliableStream is null ? "-tcp" : "-quic"));
            var connection = reliableStream is null
                ? await (provisionalTransport ?? ActiveTransport).OpenAsync(host, port, kind, token) : new SessionStream(reliableStream);
            var stream = new SslStream(connection.Stream, false, (_, cert, _, _) =>
            {
                if (cert is null) return false;
                string presented = cert.GetCertHashString(HashAlgorithmName.SHA256);
                if (firstContact && expected.Length == 0) expected = presented;
                return presented == expected;
            });
            try
            {
                if (!provisional)
                {
                    Retain(stream);
                    ConnectionStepChanged?.Invoke(channel + "-tls");
                    if (kind == SessionStreamKind.Control && reliableStream is null)
                    {
                        _directPeerAddress = connection.DirectPeerAddress;
                        PhaseChanged?.Invoke(ConnectionPhase.Authenticating);
                    }
                }
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    { TargetHost = "RelaxDesk", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, token);
                return stream;
            }
            catch
            {
                if (!provisional) lock (_ownedStreams) _ownedStreams.Remove(stream);
                stream.Dispose();
                throw;
            }
        }
        void Retain(SslStream stream)
        {
            lock (_ownedStreams)
            {
                if (_disposed) stream.Dispose();
                ObjectDisposedException.ThrowIf(_disposed, this);
                _ownedStreams.Add(stream);
            }
        }
        if (Interlocked.Exchange(ref _connectionStarted, 1) != 0)
            throw new InvalidOperationException("A session client can open only one control connection");
        PhaseChanged?.Invoke(ConnectionPhase.Connecting);
        if (RequiredDirectEndpoint is { } required)
        {
            if (expected.Length == 0 && (Transport is not null ||
                !ConnectionHistory.TryEndpoint(host, port, out var primary) || required != primary))
                throw new RequiredConnectionPathUnavailableException(PathPreference);
            host = required.Address;
            port = required.Port;
            _usingDirectCandidate = true;
            try { Control = await Open(SessionStreamKind.Control, "control", approvalOnly); }
            catch (Exception error) when (error is SocketException or IOException)
            {
                throw new RequiredConnectionPathUnavailableException(PathPreference, error);
            }
            if (_directPeerAddress is not null) host = _directPeerAddress.ToString();
        }
        var cache = DeviceProfileId == Guid.Empty ? null : DirectPathCache;
        var (observedGeneration, cached) = cache?.Read(DeviceProfileId, expected) ?? (0L, null);
        var additional = AdditionalDirectEndpoints ?? [];
        bool relayOnly = PathPreference == ConnectionPathPreference.RelayOnly;
        bool directOnly = PathPreference == ConnectionPathPreference.DirectOnly;
        bool relayOnlyRecovery = !directOnly && reconnectOnly && Transport is DeviceRelayTransport && Network == NetworkMode.Tcp;
        var queryTarget = RequestDirectTcp && PathPreference == ConnectionPathPreference.Automatic && !reconnectOnly && userName is not null &&
            DeviceProfileId != Guid.Empty && OpenDeviceKey is not null && Transport is DeviceRelayTransport directory &&
            directory.Target.MatchesFingerprint(expected) ? directory.Target : null;
        if (RequiredDirectEndpoint is null && !relayOnly && !relayOnlyRecovery && expected.Length != 0 &&
            (additional.Count > 0 || cached is not null || queryTarget is not null))
        {
            var configured = (Transport is null ? additional.Prepend(new(host, port)) : additional).ToArray();
            IEnumerable<ConnectionEndpoint> endpoints = configured;
            if (cached is not null) endpoints = endpoints.Prepend(cached);
            bool Eligible(ConnectionEndpoint source) => source != cached || configured.Contains(source) || cache!.IsCurrent(observedGeneration);
            var generationEnd = cache?.GenerationEnd(observedGeneration) ?? default;
            CancellationToken Expires(ConnectionEndpoint source) =>
                source == cached && !configured.Contains(source) ? generationEnd : default;
            ConnectionStepChanged?.Invoke("control-direct-candidates");
            async Task<PinnedControlCandidates.Path?> OpenDirect(CancellationToken token)
            {
                PinnedControlCandidates.Path? path;
                try
                {
                    path = await PinnedControlCandidates.Probe(endpoints, expected, token, Eligible, Expires);
                    if (path is not null && !Eligible(path.Source))
                    {
                        path.Dispose();
                        path = await PinnedControlCandidates.Probe(configured, expected, token);
                    }
                    if (path is null && queryTarget is not null && cache?.IsCurrent(observedGeneration) != false)
                    {
                        IPEndPoint[] discovered;
                        try
                        {
                            using var queryDeadline = CancellationTokenSource.CreateLinkedTokenSource(token, generationEnd);
                            using var queryKey = OpenDeviceKey!();
                            discovered = await ApprovedCandidateQuery.Fetch(queryTarget, queryKey, queryDeadline.Token);
                        }
                        catch (Exception error) when (!token.IsCancellationRequested &&
                            error is IOException or InvalidDataException or SocketException or AuthenticationException or
                                OperationCanceledException or CryptographicException)
                        { discovered = []; }
                        path = await PinnedControlCandidates.Probe(discovered.Where(endpoint => DirectTcpCandidates.IsAdvertisable(endpoint.Address))
                            .Select(endpoint => new ConnectionEndpoint(endpoint.Address.ToString(), endpoint.Port)), expected, token,
                            _ => cache?.IsCurrent(observedGeneration) != false, _ => generationEnd);
                        if (path is not null && cache?.IsCurrent(observedGeneration) == false)
                        {
                            path.Dispose();
                            path = null;
                        }
                    }
                }
                catch (AuthenticationException)
                {
                    if (cached is not null) cache!.ForgetRejected(DeviceProfileId, expected, cached, observedGeneration);
                    throw;
                }
                return path;
            }
            var selection = PathPreference == ConnectionPathPreference.Automatic && Transport is DeviceRelayTransport relay
                ? await ControlPathRace.Open(OpenDirect, token => Open(SessionStreamKind.Control, "control",
                    deadline: token, provisionalTransport: relay), ct)
                : new ControlPathRace.Selection(await OpenDirect(ct), null);
            var chosen = selection.Direct;
            // The network may have changed while the race was closing its losing connection.
            if (chosen is not null && !configured.Contains(chosen.Source) && cache?.IsCurrent(observedGeneration) == false)
            {
                chosen.Dispose();
                chosen = await PinnedControlCandidates.Probe(configured, expected, ct);
            }
            if (chosen is not null)
            {
                Retain(chosen.Stream);
                Control = chosen.Stream;
                _directPeerAddress = chosen.Address;
                host = chosen.Address.ToString();
                port = chosen.Port;
                _usingDirectCandidate = true;
                PhaseChanged?.Invoke(ConnectionPhase.Authenticating);
                ConnectionStepChanged?.Invoke("control-direct-selected");
            }
            else if (selection.Relay is { } selectedRelay)
            {
                Retain(selectedRelay);
                Control = selectedRelay;
                PhaseChanged?.Invoke(ConnectionPhase.Authenticating);
                ConnectionStepChanged?.Invoke("control-relay-selected");
            }
        }
        if (directOnly && Transport is not null && !_usingDirectCandidate)
            throw new RequiredConnectionPathUnavailableException(PathPreference);
        Control ??= await Open(SessionStreamKind.Control, "control", approvalOnly);
        if (_directPeerAddress is not null) DirectControlEndpoint = new(_directPeerAddress.ToString(), port);
        IIceVideoPath? initialIce = !relayOnly && ConnectQuic is not null && _directPeerAddress is null && Network == NetworkMode.Auto
            ? OpenIceVideo?.Invoke() : null;
        if (initialIce is not null)
        {
            lock (_ownedStreams)
            {
                if (_disposed) initialIce.Dispose();
                ObjectDisposedException.ThrowIf(_disposed, this);
                _iceVideo = initialIce;
            }
        }
        bool requestIce = initialIce is not null;
        bool requestIceRefresh = userName is not null && initialIce is IIceCandidateRefresh;
        bool requestIceRecovery = userName is not null && requestIce && RequestQuicRecovery;
        bool requestIceAfterTcpReconnect = userName is not null && reconnectOnly && Network == NetworkMode.Tcp &&
            RecoverIceAfterTcpReconnect && RequestQuicRecovery && ConnectQuic is not null &&
            OpenRecoveryIceVideo is not null && PathPreference == ConnectionPathPreference.Automatic &&
            ActiveTransport is DeviceRelayTransport;
        bool requestDirectAfterTcpReconnect = userName is not null && reconnectOnly && Network == NetworkMode.Tcp &&
            RecoverDirectQuicAfterTcpReconnect && RequestQuicRecovery && ConnectQuic is not null &&
            _directPeerAddress is not null && ActiveTransport is DirectTcpSessionTransport;
        bool requestDirectTcp = !relayOnly && RequestDirectTcp && ActiveTransport is DeviceRelayTransport && Network == NetworkMode.Auto && !reconnectOnly;
        bool requestDirectControl = RequestDirectControlMigration && requestDirectTcp && userName is not null;
        var requestedNetwork = ConnectQuic is not null && (_directPeerAddress is not null || requestIce) && Network != NetworkMode.Tcp
            ? Network : (NetworkMode?)null;
        if (Network == NetworkMode.Udp && requestedNetwork is null)
            throw new UdpMediaUnavailableException(UdpMediaFailure.LocalUnavailable);
        bool requestQuicRecovery = RequestQuicRecovery && !requestIce && requestedNetwork == NetworkMode.Auto;
        bool requestQuicFile = RequestQuicFile && requestedNetwork is not null &&
            requestedFeatures.Contains(SessionCapabilities.FileTransfer);
        bool requestQuicControl = RequestQuicControl && requestedNetwork == NetworkMode.Auto;
        bool requestRecoveredQuicControl = RequestQuicControl && RequestControlFallback &&
            (requestDirectAfterTcpReconnect || requestQuicRecovery && requestQuicControl && userName is not null &&
                ActiveTransport is DirectTcpSessionTransport);
        bool requestQuicAttachments = RequestQuicAttachments && requestedNetwork is not null;
        ConnectionStepChanged?.Invoke("certificate-confirmation");
        if (confirmFirstContact && !await confirmServer!(expected, ct))
        {
            // Close the completed handshake before the socket is released.
            // No login request or device proof has been sent at this point.
            try { await Control.ShutdownAsync().WaitAsync(ct); }
            catch (IOException) { }
            throw new AuthenticationException("Server certificate was not confirmed");
        }
        VerifiedFingerprint = expected;
        ConnectionStepChanged?.Invoke("device-key");
        using var deviceKey = OpenDeviceKey?.Invoke();
        bool requestResume=RequestFileResume&&requestedFeatures.Contains(SessionCapabilities.FileTransfer);
        bool requestFileRecovery = RequestFileRecovery && requestResume && userName is not null;
        if (H264Only && DeflateOnly) throw new InvalidOperationException("Conflicting video codec preferences");
        byte[]? secret = userName is null ? null : PasswordVerifier.EncodePassword(password!);
        string[] offeredCodecs = DeflateOnly ? ["deflate"] : H264Only ? ["h264"] :
            OfferH264444 ? ["h264", "deflate", "h264-444"] : ["h264", "deflate"];
        bool requestHevc = OfferHevc && !DeflateOnly && !OfferH264444;
        bool requestChromaSixThreads = userName is not null && OfferH264444SixThreads && offeredCodecs.Contains("h264-444");
        if (requestChromaSixThreads) offeredCodecs = [.. offeredCodecs, MediaProtocol.H264444SixThreads];
        bool requestChromaShortGop = userName is not null && OfferH264444ShortGop && Network == NetworkMode.Tcp &&
            offeredCodecs.Contains("h264-444");
        if (requestChromaShortGop) offeredCodecs = [.. offeredCodecs, MediaProtocol.H264444ShortGop];
        bool requestRgbTiles = userName is not null && OfferLosslessRgbTiles && DeflateOnly;
        bool requestRepair = RequestKeyFrameRepair && userName is not null && !DeflateOnly &&
            (requestedNetwork is not null || requestDirectAfterTcpReconnect || requestIceAfterTcpReconnect);
        if (requestRepair) offeredCodecs = [.. offeredCodecs, DatagramVideoChannel.RepairCapability];
        if (RequestVideoPause) offeredCodecs = [.. offeredCodecs, VideoPauseProtocol.Capability];
        if (RequestEncoderStatus) offeredCodecs = [.. offeredCodecs, VideoEncoderStatusProtocol.CaptureSizeCapability];
        bool requestRebind = RequestTcpVideoRebind && userName is not null && ActiveTransport is DirectTcpSessionTransport &&
            !requestDirectAfterTcpReconnect && Network != NetworkMode.Udp;
        if (requestRebind) offeredCodecs = [.. offeredCodecs, TcpVideoRebindProtocol.Capability];
        if (requestRgbTiles) offeredCodecs = [.. offeredCodecs, LosslessRgbTiles.Capability];
        bool requestRgbDelta = requestRgbTiles && requestedNetwork is null && !requestDirectTcp &&
            !requestIceAfterTcpReconnect && !requestDirectAfterTcpReconnect;
        if (requestRgbDelta) offeredCodecs = [.. offeredCodecs, LosslessRgbDelta.Capability];
        if (requestIceRefresh) offeredCodecs = [.. offeredCodecs, IceVideoProtocol.RefreshCapability];
        // The consent-only handshake is compatible with Hosts that accept only video codecs in this list.
        bool requestVideoStandbyKeepAlive = userName is not null && (requestDirectTcp || requestedNetwork == NetworkMode.Auto ||
            requestIceRecovery || requestIceAfterTcpReconnect || requestDirectAfterTcpReconnect);
        if (requestDirectTcp) offeredCodecs = [.. offeredCodecs, TcpVideoFallbackProtocol.Capability];
        if (requestDirectControl) offeredCodecs = [.. offeredCodecs, DirectControlMigration.Capability];
        if (requestVideoStandbyKeepAlive) offeredCodecs = [.. offeredCodecs, TcpVideoFallbackProtocol.KeepAliveCapability];
        if (RequestControlFallback && requestQuicControl)
            offeredCodecs = [.. offeredCodecs, ControlFallbackChannel.Capability, ControlFallbackChannel.KeepAliveCapability];
        if (requestIceRecovery) offeredCodecs = [.. offeredCodecs, QuicRecoveryProtocol.IceCapability];
        if (requestIceAfterTcpReconnect) offeredCodecs = [.. offeredCodecs, QuicRecoveryProtocol.IceAfterTcpReconnectCapability];
        if (requestDirectAfterTcpReconnect) offeredCodecs = [.. offeredCodecs, QuicRecoveryProtocol.DirectAfterTcpReconnectCapability];
        if (requestRecoveredQuicControl) offeredCodecs = [.. offeredCodecs, QuicRecoveryProtocol.ControlCapability];
        bool requestAudioRecovery = userName is not null && RequestAudioRecovery &&
            requestedFeatures.Contains(SessionCapabilities.SystemAudio);
        string? opusOffer = userName is not null && SupportsSystemOpus &&
            requestedFeatures.Contains(SessionCapabilities.SystemAudio) ? SystemAudioFormat.Offer(AudioQuality) : null;
        if (opusOffer is not null) offeredCodecs = [.. offeredCodecs, opusOffer];
        bool requestAudioDatagrams = RequestAudioDatagrams && requestAudioRecovery && opusOffer is not null;
        if (requestAudioDatagrams) offeredCodecs = [.. offeredCodecs, OpusAudioDatagrams.Capability];
        if (requestAudioRecovery) offeredCodecs = [.. offeredCodecs, AudioRecoveryProtocol.Capability];
        if (requestFileRecovery) offeredCodecs = [.. offeredCodecs, FileRecoveryProtocol.Capability];
        try
        {
            if (RequestedVideoProfile is { IsValid: false } || DeflateOnly && RequestedVideoProfile is not null)
                throw new InvalidDataException("Invalid video profile request");
            if (!VideoSettingsProtocol.ValidInitialRequest(RequestedInitialVideoSettings, RequestVideoScaling))
                throw new InvalidDataException("Invalid initial video settings request");
            ConnectionStepChanged?.Invoke("password-request");
            await Wire.Write(Control, new Packet(userName is not null ? FullControlProtocol.PasswordRequest : approvalOnly ? FullControlProtocol.Request : FullControlProtocol.PinnedRequest,
                Data: secret, Text: userName ?? (approvalOnly ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) : token), ReconnectOnly: reconnectOnly,
                Capabilities: offeredCodecs,
                PointerBrotli: RequestPointerCompression ? true : null, PointerSync: RequestPointerSync ? true : null,
                Features: requestedFeatures.Length == 0 ? null : requestedFeatures, FileResume:requestResume,InputVersion:RequestedInputVersion,
                DisplayVersion:RequestedDisplayVersion,VideoVersion:RequestedVideoVersion, VideoSettings:RequestedInitialVideoSettings,
                VideoScaling:RequestVideoScaling ? true : null, VideoProfile: RequestedVideoProfile,
                RequestEncoderStatus: RequestEncoderStatus,
                Network: requestChromaShortGop ? NetworkMode.Tcp : requestedNetwork,
                IceVideo:requestIce ? true : null, DirectTcp: requestDirectTcp ? true : null,
                ClipboardPull: RequestClipboardPull && requestedFeatures.Contains(SessionCapabilities.ClipboardFiles) ? "v1" : null,
                ClipboardRecovery: RequestClipboardRecovery ? true : null,
                MicrophoneFormat: OfferMicrophone ? MicrophoneProtocol.Format : null,
                ClipboardImagePull: RequestClipboardImagePull && requestedFeatures.Contains(SessionCapabilities.ClipboardImage) ? true : null,
                DeviceKey: deviceKey is null ? null : DeviceIdentity.Export(deviceKey), QuicRecovery: requestQuicRecovery ? true : null,
                QuicFile: requestQuicFile ? true : null, QuicAttachments: requestQuicAttachments ? true : null, QuicControl: requestQuicControl ? true : null,
                DeviceCredential: userName is null || (deviceCredential is null && confirmTakeover is null) ? null : deviceCredential ?? "",
                RdpTakeover: confirmRdpTakeover is not null && !reconnectOnly, ClientPlatform: ClientPlatform, Hevc: requestHevc), ct);
        }
        finally { if (secret is not null) CryptographicOperations.ZeroMemory(secret); }
        PhaseChanged?.Invoke(ConnectionPhase.AwaitingApproval);
        ConnectionStepChanged?.Invoke("device-challenge");
        var approval = await Wire.Read(Control, ct);
        if (approval == new Packet(FullControlProtocol.PasswordRejected)) throw new PasswordLoginRejectedException();
        bool deviceChallenged = approval.Kind == FullControlProtocol.DeviceChallenge;
        if (deviceChallenged)
        {
            ConnectionStepChanged?.Invoke("device-challenge-received");
            if (deviceKey is null ||
                approval.Data is not { Length: 32 } challenge ||
                approval != new Packet(FullControlProtocol.DeviceChallenge, Data: challenge))
                throw new AuthenticationException("Invalid device challenge");
            using var proofDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            proofDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            var signature = DeviceIdentity.Sign(deviceKey, challenge, VerifiedFingerprint);
            ConnectionStepChanged?.Invoke("device-proof");
            await Wire.Write(Control, new(FullControlProtocol.DeviceProof, Data: signature), proofDeadline.Token);
            ConnectionStepChanged?.Invoke("host-approval");
            approval = await Wire.Read(Control, ct);
        }
        if (approval.Kind == TotpExchange.Challenge)
        {
            ConnectionStepChanged?.Invoke("totp-challenge-received");
            var requestTotp = RequestTotp;
            if (userName is null || !deviceChallenged || reconnectOnly || requestTotp is null)
                throw new HostAdmissionException(TotpExchange.Rejected);
            byte[] nonce = TotpExchange.ReadChallenge(approval);
            using var answerDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            answerDeadline.CancelAfter(TotpExchange.Timeout - TimeSpan.FromSeconds(2));
            var answer = await requestTotp(answerDeadline.Token);
            await Wire.Write(Control, answer is null ? new(TotpExchange.Cancelled) :
                TotpExchange.CreateResponse(nonce, answer), answerDeadline.Token);
            if (answer is null)
                throw new HostAdmissionException(TotpExchange.Cancelled);
            var result = await Wire.Read(Control, answerDeadline.Token, TotpExchange.MaximumPacketBytes);
            if (result != new Packet(TotpExchange.Accepted))
                throw new HostAdmissionException(TotpExchange.Rejected);
            ConnectionStepChanged?.Invoke("totp-accepted");
            approval = await Wire.Read(Control, ct);
        }
        bool lockedConsole = approval.Kind == FullControlProtocol.LockedConsoleChallenge;
        if (lockedConsole)
        {
            if (userName is null || !deviceChallenged || deviceKey is null ||
                approval.Data is not { Length: 32 } challenge ||
                approval != new Packet(FullControlProtocol.LockedConsoleChallenge, Data: challenge))
                throw new AuthenticationException("Invalid locked console device challenge");
            using var proofDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            proofDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            var proof = DeviceIdentity.SignLockedConsole(deviceKey, challenge, VerifiedFingerprint);
            await Wire.Write(Control, new(FullControlProtocol.LockedConsoleProof, Data: proof), proofDeadline.Token);
            approval = await Wire.Read(Control, ct);
        }
        bool rdpTakeover = approval.Kind == "rdp-takeover-offer-v1";
        if (rdpTakeover || approval.Kind == "takeover-offer-v5")
        {
            var confirm = rdpTakeover ? confirmRdpTakeover : confirmTakeover;
            if (userName is null || !deviceChallenged || reconnectOnly || confirm is null ||
                approval.Text is not { Length: 64 } offer || !offer.All(char.IsAsciiHexDigit) ||
                approval != new Packet(approval.Kind, Text: offer))
                throw new InvalidDataException("Invalid take-over offer");

            using var decision = CancellationTokenSource.CreateLinkedTokenSource(ct);
            decision.CancelAfter(TimeSpan.FromSeconds(28));
            bool confirmed;
            try { confirmed = await confirm(decision.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new HostAdmissionException("takeover-cancel-v5"); }
            decision.Token.ThrowIfCancellationRequested();
            if (!confirmed)
            {
                await Wire.Write(Control, new("takeover-cancel-v5"), decision.Token);
                throw new HostAdmissionException("takeover-cancel-v5");
            }
            await Wire.Write(Control, new("takeover-confirm-v5", Text: offer), decision.Token);
            approval = await Wire.Read(Control, ct);
        }
        if (rdpTakeover && approval.Kind == FullControlProtocol.LockedConsoleChallenge)
        {
            if (deviceKey is null || approval.Data is not { Length: 32 } challenge ||
                approval != new Packet(FullControlProtocol.LockedConsoleChallenge, Data: challenge))
                throw new AuthenticationException("Invalid RDP takeover device challenge");
            using var proofDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            proofDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            var proof = DeviceIdentity.SignLockedConsole(deviceKey, challenge, VerifiedFingerprint);
            await Wire.Write(Control, new(FullControlProtocol.LockedConsoleProof, Data: proof), proofDeadline.Token);
            approval = await Wire.Read(Control, ct);
        }
        if (approval == new Packet(FullControlProtocol.PasswordRejected)) throw new PasswordLoginRejectedException();
        switch (lockedConsole)
        {
            case true when approval == new Packet(FullControlProtocol.LockedConsoleUnsupported):
                throw new HostAdmissionException(FullControlProtocol.LockedConsoleUnsupported);
            case true when approval == new Packet(FullControlProtocol.LockedConsoleOccupied):
                throw new HostAdmissionException(FullControlProtocol.LockedConsoleOccupied);
        }

        if (approval.Kind is FullControlProtocol.UpdateRequired or VideoSettingsProtocol.PolicyUnavailableKind or TotpExchange.Rejected or "admission-busy-v5" or "admission-pending-v5" or "admission-rate-limited-v5" or "admission-stale-v5" or "admission-desktop-unavailable-v5" or "admission-rdp-taken-over-v1" or "admission-rdp-takeover-failed-v1")
        {
            if (approval != new Packet(approval.Kind)) throw new InvalidDataException("Invalid admission status");
            throw new HostAdmissionException(approval.Kind);
        }
        if (approval == new Packet("denied-v2")) throw new HostConsentRejectedException();
        if (approval == new Packet(FullControlProtocol.InputUnavailable))
            throw new FullControlInputUnavailableException();
        if (approval.Kind != FullControlProtocol.Approved || approval.Text is null || approval.Capabilities is not { Length: > 0 }) throw new AuthenticationException("Host approval/capabilities missing");
        if (approval.VideoVersion != VideoSettingsProtocol.Version)
            throw new HostAdmissionException(FullControlProtocol.UpdateRequired);
        FullControlProtocol.RequireCurrent(approval, lockedConsole);
        if (approval.LockedConsoleSas && !lockedConsole)
            throw new AuthenticationException("Unsolicited locked console secure attention");
        SupportsLockedConsoleSas = approval.LockedConsoleSas;
        int repairs = approval.Capabilities.Count(value => value == DatagramVideoChannel.RepairCapability);
        if (repairs > 1 || repairs == 1 && (!requestRepair || approval.QuicPort == 0 && approval.QuicRecovery != true))
            throw new AuthenticationException("Invalid key frame repair negotiation");
        KeyFrameRepair = repairs == 1;
        int pauseMarkers = approval.Capabilities.Count(value => value == VideoPauseProtocol.Capability);
        if (pauseMarkers > 1 || pauseMarkers == 1 && !RequestVideoPause)
            throw new AuthenticationException("Invalid video pause negotiation");
        SupportsVideoPause = pauseMarkers == 1;
        int refreshMarkers = approval.Capabilities.Count(value => value == IceVideoProtocol.RefreshCapability);
        bool iceRefresh = refreshMarkers == 1;
        if (refreshMarkers > 1 || iceRefresh && (!requestIceRefresh || approval.IceVideo != true))
            throw new AuthenticationException("Invalid ICE refresh negotiation");
        int recoveryMarkers = approval.Capabilities.Count(value => value == QuicRecoveryProtocol.IceCapability);
        _supportsIceRecovery = recoveryMarkers == 1;
        if (recoveryMarkers > 1 || _supportsIceRecovery && (!(requestIceRecovery || requestIceAfterTcpReconnect) || approval.QuicPort != 0 ||
            approval.IceVideo is not null || approval.QuicRecovery is not null))
            throw new AuthenticationException("Invalid ICE recovery negotiation");
        string[] audioFormatMarkers = approval.Capabilities.Where(SystemAudioFormat.IsOpusOffer).ToArray();
        if (audioFormatMarkers.Length > 1 || audioFormatMarkers.Length == 1 &&
            (audioFormatMarkers[0] != opusOffer || approval.AudioTicket is null ||
             approval.Features?.Contains(SessionCapabilities.SystemAudio) != true))
            throw new AuthenticationException("Invalid system audio format negotiation");
        SystemAudioOpusBitrate = SystemAudioFormat.ParseBitrate(audioFormatMarkers.SingleOrDefault());
        int audioRecoveryMarkers = approval.Capabilities.Count(value => value == AudioRecoveryProtocol.Capability);
        if (audioRecoveryMarkers > 1 || audioRecoveryMarkers != 0 && (!requestAudioRecovery || approval.AudioTicket is null))
            throw new AuthenticationException("Invalid audio recovery negotiation");
        SupportsAudioRecovery = audioRecoveryMarkers == 1;
        int datagramAudioMarkers = approval.Capabilities.Count(value => value == OpusAudioDatagrams.Capability);
        if (datagramAudioMarkers > 1 || datagramAudioMarkers == 1 &&
            (!requestAudioDatagrams || !SupportsAudioRecovery || SystemAudioOpusBitrate == 0 ||
             approval.QuicPort == 0 && approval.QuicRecovery != true && !_supportsIceRecovery))
            throw new AuthenticationException("Invalid audio datagram negotiation");
        _negotiatedAudioDatagrams = datagramAudioMarkers == 1;
        int fileRecoveryMarkers = approval.Capabilities.Count(value => value == FileRecoveryProtocol.Capability);
        if (fileRecoveryMarkers > 1 || fileRecoveryMarkers == 1 && (!requestFileRecovery || !approval.FileResume || approval.DataTicket is null))
            throw new AuthenticationException("Invalid file recovery negotiation");
        SupportsFileRecovery = fileRecoveryMarkers == 1;
        int controlFallbackMarkers = approval.Capabilities.Count(value => value == ControlFallbackChannel.Capability);
        if (controlFallbackMarkers > 1 || controlFallbackMarkers == 1 && (!RequestControlFallback || !requestQuicControl))
            throw new AuthenticationException("Invalid control fallback negotiation");
        int controlKeepAliveMarkers = approval.Capabilities.Count(value => value == ControlFallbackChannel.KeepAliveCapability);
        if (controlKeepAliveMarkers > 1 || controlKeepAliveMarkers == 1 && controlFallbackMarkers != 1)
            throw new AuthenticationException("Invalid standby control keepalive negotiation");
        int tcpFallbackMarkers = approval.Capabilities.Count(value => value == TcpVideoFallbackProtocol.Capability);
        if (tcpFallbackMarkers > 1 || tcpFallbackMarkers == 1 && (!requestDirectTcp || approval.DirectTcp != true))
            throw new AuthenticationException("Invalid TCP video fallback negotiation");
        int directControlMarkers = approval.Capabilities.Count(value => value == DirectControlMigration.Capability);
        if (directControlMarkers > 1 || directControlMarkers == 1 && (!requestDirectControl || approval.DirectTcp != true))
            throw new AuthenticationException("Invalid direct control migration negotiation");
        int tcpKeepAliveMarkers = approval.Capabilities.Count(value => value == TcpVideoFallbackProtocol.KeepAliveCapability);
        if (tcpKeepAliveMarkers > 1 || tcpKeepAliveMarkers == 1 && (!requestVideoStandbyKeepAlive ||
            tcpFallbackMarkers != 1 && !_supportsIceRecovery && approval.QuicRecovery != true &&
            (requestedNetwork != NetworkMode.Auto || approval.QuicPort == 0)))
            throw new AuthenticationException("Invalid TCP video standby keepalive negotiation");
        int rebindMarkers = approval.Capabilities.Count(value => value == TcpVideoRebindProtocol.Capability);
        if (rebindMarkers > 1 || rebindMarkers == 1 && (!requestRebind || approval.QuicPort != 0))
            throw new AuthenticationException("Invalid video replacement negotiation");
        int rgbTileMarkers = approval.Capabilities.Count(value => value == LosslessRgbTiles.Capability);
        if (rgbTileMarkers > 1 || rgbTileMarkers == 1 && !requestRgbTiles)
            throw new AuthenticationException("Invalid RGB tile negotiation");
        SupportsLosslessRgbTiles = rgbTileMarkers == 1;
        int rgbDeltaMarkers = approval.Capabilities.Count(value => value == LosslessRgbDelta.Capability);
        if (rgbDeltaMarkers > 1 || rgbDeltaMarkers == 1 && (!requestRgbDelta || !SupportsLosslessRgbTiles))
            throw new AuthenticationException("Invalid RGB delta negotiation");
        SupportsLosslessRgbDelta = rgbDeltaMarkers == 1;
        int chromaSixThreadMarkers = approval.Capabilities.Count(value => value == MediaProtocol.H264444SixThreads);
        if (chromaSixThreadMarkers > 1 || chromaSixThreadMarkers == 1 &&
            (!requestChromaSixThreads || !approval.Capabilities.Contains("h264-444")))
            throw new AuthenticationException("Invalid H.264 4:4:4 thread negotiation");
        SupportsH264444SixThreads = chromaSixThreadMarkers == 1;
        int chromaGopMarkers = approval.Capabilities.Count(value => value == MediaProtocol.H264444ShortGop);
        if (chromaGopMarkers > 1 || chromaGopMarkers == 1 &&
            (!requestChromaShortGop || approval.QuicPort != 0 || !approval.Capabilities.Contains("h264-444")))
            throw new AuthenticationException("Invalid H.264 4:4:4 short GOP negotiation");
        SupportsH264444ShortGop = chromaGopMarkers == 1;
        int recoveredControlMarkers = approval.Capabilities.Count(value => value == QuicRecoveryProtocol.ControlCapability);
        if (recoveredControlMarkers > 1 || recoveredControlMarkers == 1 && (!requestRecoveredQuicControl || approval.QuicRecovery != true))
            throw new AuthenticationException("Invalid QUIC control recovery negotiation");
        string[] acceptedCodecs = approval.Capabilities.Where(value =>
            value != IceVideoProtocol.RefreshCapability && value != QuicRecoveryProtocol.IceCapability &&
            value != OpusAudioDatagrams.Capability && !SystemAudioFormat.IsOpusOffer(value) && value != AudioRecoveryProtocol.Capability && value != TcpVideoFallbackProtocol.Capability &&
            value != TcpVideoFallbackProtocol.KeepAliveCapability && value != FileRecoveryProtocol.Capability &&
            value != ControlFallbackChannel.Capability && value != ControlFallbackChannel.KeepAliveCapability &&
            value != DirectControlMigration.Capability && value != QuicRecoveryProtocol.ControlCapability &&
            value != TcpVideoRebindProtocol.Capability && value != LosslessRgbTiles.Capability && value != LosslessRgbDelta.Capability &&
            value != MediaProtocol.H264444SixThreads && value != MediaProtocol.H264444ShortGop &&
            value != DatagramVideoChannel.RepairCapability && value != VideoPauseProtocol.Capability).ToArray();
        if (acceptedCodecs.Contains(MediaProtocol.Hevc) && (!requestHevc || !acceptedCodecs.Contains("h264")))
            throw new InvalidDataException("Invalid HEVC negotiation");
        if (acceptedCodecs.Length == 0) throw new InvalidDataException("Host video codecs are missing");
        if (DeflateOnly && (acceptedCodecs is not ["deflate"] || approval.VideoScaling is not null ||
            approval.VideoSettings?.MaximumHeight is not null))
            throw new InvalidDataException("Host did not accept original-size RGB lossless video");
        if (H264Only && acceptedCodecs.Where(codec => codec != MediaProtocol.Hevc).ToArray() is not ["h264"])
            throw new InvalidDataException("Host did not accept the H.264-only codec offer");
        if (approval.DeviceCredential is { } issued)
        {
            if (userName is null || !deviceChallenged || issued.Length is < 16 or > 800)
                throw new InvalidDataException("Invalid device credential");
            if (deviceKey is not null && Control.RemoteCertificate is { } remote)
            {
                using var issuer = X509CertificateLoader.LoadCertificate(remote.GetRawCertData());
                if (DeviceAdmissionCredential.Verify(issuer, DeviceIdentity.Fingerprint(deviceKey), issued, DateTimeOffset.UtcNow))
                    IssuedDeviceCredential = issued;
            }
        }
        if(approval.Input is not null||approval.InputVersion is not (0 or InputProtocol.Version)||approval.InputVersion!=0&&approval.InputVersion!=RequestedInputVersion)throw new AuthenticationException("Unrequested/invalid input version");
        if (deviceKey is not null && (!deviceChallenged || approval.InputVersion != InputProtocol.Version))
            throw new AuthenticationException("Incomplete full-control handshake");
        InputVersion=approval.InputVersion;
        if(!DisplayProtocol.Supported(approval.DisplayVersion)||approval.DisplayVersion!=0&&(approval.DisplayVersion>RequestedDisplayVersion||InputVersion!=InputProtocol.Version)||approval.DisplayId is not null||approval.DisplayGeneration!=0||approval.DisplayVersion==0&&approval.DisplayState is not null||approval.DisplayVersion!=0&&approval.DisplayState is null)throw new AuthenticationException("Unrequested or invalid display negotiation");
        DisplayVersion=approval.DisplayVersion;DisplayState=approval.DisplayState is null?null:DisplayProtocol.Validate(approval.DisplayState);
        if(DisplayVersion==DisplayProtocol.TopologyVersion&&!DisplayTopologyAuthorization.CanTrack(DisplayState!))throw new AuthenticationException("Display topology identity unavailable");
        if(DisplayState is not null&&DisplayState.Generation!=1)throw new AuthenticationException("Invalid initial display generation");
        Capabilities = acceptedCodecs;
        Features = SessionCapabilities.ValidateGrant(requestedFeatures, approval.Features);
        if(!VideoSettingsProtocol.Supported(approval.VideoVersion)||approval.VideoVersion!=0&&approval.VideoVersion!=RequestedVideoVersion||approval.VideoVersion==0&&approval.VideoSettings is not null||approval.VideoVersion!=0&&approval.VideoSettings is null)throw new AuthenticationException("Unrequested or invalid video configuration negotiation");
        if (approval.VideoScaling is not null && (approval.VideoScaling != true || !RequestVideoScaling ||
            lockedConsole || approval.VideoVersion != VideoSettingsProtocol.Version || approval.DisplayVersion != DisplayProtocol.TopologyVersion) ||
            approval.VideoSettings?.MaximumHeight is not null && approval.VideoScaling != true)
            throw new AuthenticationException("Unrequested or invalid video scaling capability");
        SupportsVideoScaling = approval.VideoScaling == true;
        VideoVersion=approval.VideoVersion;VideoSettings=approval.VideoSettings is{} settings?VideoSettingsProtocol.Validate(settings):null;
        if (VideoSettings is not null && VideoSettings.Generation != 1 ||
            !VideoPolicy.ValidLimits(approval.VideoLimits, VideoSettings) || approval.VideoProfile is not null ||
            approval.RequestEncoderStatus || approval.EncoderStatus is not null)
            throw new AuthenticationException("Invalid initial video settings");
        if (RequestedInitialVideoSettings is { } requestedInitial && VideoSettings is { } initial &&
            !VideoPolicy.ValidGrant(requestedInitial, initial, approval.VideoLimits, SupportsVideoScaling))
            throw new AuthenticationException("Initial video settings exceed the request or contain inconsistent policy limits");
        VideoLimits = approval.VideoLimits;
        if(approval.FileResume&&(!requestResume||!Features.Contains(SessionCapabilities.FileTransfer)||approval.FileScope is not {Length:32}||!Guid.TryParseExact(approval.FileScope,"N",out _))||!approval.FileResume&&approval.FileScope is not null)throw new AuthenticationException("Unrequested/invalid file resume scope");
        SupportsFileResume=approval.FileResume;FileScope=approval.FileScope;
        if (Capabilities.Any(c => c is not ("h264" or "deflate") && !(OfferH264444 && c == "h264-444") && !(requestHevc && c == MediaProtocol.Hevc))) throw new InvalidDataException("Unknown negotiated capability");
        if(approval.Text is not {Length:64} || !approval.Text.All(char.IsAsciiHexDigit) ||
            (lockedConsole ? approval.DataTicket is not null :
                approval.DataTicket is not {Length:64} || !approval.DataTicket.All(char.IsAsciiHexDigit) || approval.DataTicket==approval.Text))
            throw new AuthenticationException("Missing or invalid session binding tickets");
        DiagnosticSessionId = CursorDiagnostics.SessionId(approval.Text);
        bool richClipboard=SessionCapabilities.RichClipboard(Features);
        bool sound=Features.Contains(SessionCapabilities.SystemAudio);
        if(sound?(approval.AudioTicket is not {Length:64}||!approval.AudioTicket.All(char.IsAsciiHexDigit)||new[]{approval.Text,approval.DataTicket,approval.ClipboardTicket}.Contains(approval.AudioTicket)):approval.AudioTicket is not null)throw new AuthenticationException("Missing/unsolicited audio binding ticket");
        if(richClipboard?(approval.ClipboardTicket is not {Length:64}||!approval.ClipboardTicket.All(char.IsAsciiHexDigit)||approval.ClipboardTicket==approval.Text||approval.ClipboardTicket==approval.DataTicket):approval.ClipboardTicket is not null)throw new AuthenticationException("Missing/unsolicited clipboard binding ticket");
        PhaseChanged?.Invoke(ConnectionPhase.Negotiating);
        if (approval.Network is not null || approval.DeviceKey is not null || approval.QuicSend is not null || (approval.QuicPort == 0) != (approval.QuicTicket is null) ||
            approval.QuicPort is < 0 or > 65535 || approval.QuicPort != 0 &&
            (requestedNetwork is null || approval.QuicTicket is not { Length: 64 } ||
             !approval.QuicTicket.All(char.IsAsciiHexDigit) ||
             new[] { approval.Text, approval.DataTicket, approval.ClipboardTicket, approval.AudioTicket }.Contains(approval.QuicTicket)))
            throw new AuthenticationException("Invalid QUIC media offer");
        if (approval.QuicRecovery is not null && (approval.QuicRecovery != true || !(requestQuicRecovery || requestDirectAfterTcpReconnect)))
            throw new AuthenticationException("Unsolicited or invalid QUIC recovery capability");
        if (approval.QuicFile is not null || approval.QuicAttachments is not null || approval.QuicControl is not null ||
            approval.IceVideo is not null && (approval.IceVideo != true || !requestIce || approval.QuicPort == 0))
            throw new AuthenticationException("Invalid ICE video offer");
        SupportsQuicRecovery = approval.QuicRecovery == true || _supportsIceRecovery;
        if (approval.ClipboardRecovery is not null && (approval.ClipboardRecovery != true || !RequestClipboardRecovery || !richClipboard))
            throw new AuthenticationException("Unexpected clipboard recovery capability");
        SupportsClipboardRecovery = approval.ClipboardRecovery == true;
        SupportsMicrophone = MicrophoneProtocol.AcceptFormat(OfferMicrophone ? MicrophoneProtocol.Format : null, approval.MicrophoneFormat);
        if (approval.MicrophoneUnavailable is not null &&
            (!OfferMicrophone || SupportsMicrophone || !MicrophoneControl.IsUnavailableReason(approval.MicrophoneUnavailable)))
            throw new InvalidDataException("Invalid Host microphone availability response");
        MicrophoneUnavailable = approval.MicrophoneUnavailable;
        if (approval.ClipboardImagePull is not null && (approval.ClipboardImagePull != true || !RequestClipboardImagePull ||
            !richClipboard || !Features.Contains(SessionCapabilities.ClipboardImage)))
            throw new InvalidDataException("Invalid clipboard image pull approval");
        SupportsClipboardImagePull = approval.ClipboardImagePull == true;
        if (approval.Pointer is not null || approval.PointerSync is not null && (approval.PointerSync != true || !RequestPointerSync))
            throw new AuthenticationException("Unexpected pointer sync capability");
        SupportsPointerSync = approval.PointerSync == true;
        if (approval.ClipboardPull is { } pullTicket &&
            (!RequestClipboardPull || !Features.Contains(SessionCapabilities.ClipboardFiles) ||
             pullTicket.Length != 64 || !pullTicket.All(char.IsAsciiHexDigit) ||
             new[] { approval.Text, approval.DataTicket, approval.ClipboardTicket, approval.AudioTicket, approval.QuicTicket }.Contains(pullTicket)))
            throw new AuthenticationException("Invalid clipboard pull binding ticket");
        _clipboardHost = host;
        _clipboardPort = port;

        if (approval.DirectTcp is not null && (approval.DirectTcp != true || !requestDirectTcp))
            throw new AuthenticationException("Unexpected direct TCP capability");
        using var directTcpStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var directTcp = approval.DirectTcp == true
            ? ProbeDirectTcp(await DirectTcpCandidates.Receive(Control, ct)) : Task.FromResult<DirectTcpCandidates.VerifiedPath?>(null);

        async Task<DirectTcpCandidates.VerifiedPath?> ProbeDirectTcp(IPEndPoint[] endpoints)
        {
            DirectTcpCandidates.VerifiedPath? path;
            try { path = await DirectTcpCandidates.Probe(endpoints, expected, directTcpStop.Token, AllowLoopbackDirectCandidatesForTests); }
            catch (OperationCanceledException) when (directTcpStop.IsCancellationRequested) { return null; }
            if (path is null) return null;
            lock (_ownedStreams)
            {
                if (_disposed) { path.Stream.Dispose(); return null; }
                _ownedStreams.Add(path.Stream);
            }
            return path;
        }

        bool tryQuicFile = false, tryQuicAttachments = false, tryQuicControl = false;
        if (approval.QuicPort != 0)
        {
            int budget = 0;
            IQuicDatagrams? candidate = null;
            try
            {
                bool direct = !requestIce || approval.IceVideo == true &&
                    await IceVideoProtocol.Exchange(Control, initialIce!, ct, refresh: iceRefresh);
                if (direct) (candidate, budget) = await ProbeQuicMedia(approval.QuicPort, approval.QuicTicket!, ct);
                else VideoFallback = "ice-direct-unavailable";
            }
            catch (Exception error) when (!ct.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
            {
                var step = error switch
                {
                    MobileQuicOpenException mobile => mobile.Stage,
                    MobileQuicHandshakeException { Status: uint status } => $"handshake-status-{status:X8}",
                    MobileQuicHandshakeException => "handshake",
                    OperationCanceledException => "timeout",
                    _ => "handshake-or-binding"
                };
                ConnectionStepChanged?.Invoke($"media-quic-{step}");
                if (Network == NetworkMode.Udp) throw new UdpMediaUnavailableException(UdpMediaFailure.AttachmentFailed, error);
                VideoFallback = "udp-attach-failed";
            }

            try
            {
                await Wire.Write(Control, new("quic-media-choice-v2", Width: budget), ct);
                var selection = await Wire.Read(Control, ct, 2048);
                if (selection.QuicFile is not null &&
                    (selection.QuicFile != true || !requestQuicFile || budget == 0 || lockedConsole) ||
                    selection.QuicAttachments is not null &&
                    (selection.QuicAttachments != true || !requestQuicAttachments || budget == 0 || lockedConsole) ||
                    selection.QuicControl is not null && (selection.QuicControl != true || !requestQuicControl || budget == 0 || lockedConsole) ||
                    selection != new Packet("quic-media-selected-v2", Width: budget, QuicFile: selection.QuicFile,
                        QuicAttachments: selection.QuicAttachments, QuicControl: selection.QuicControl))
                    throw new AuthenticationException("Host media selection disagrees with Viewer");
                tryQuicFile = selection.QuicFile == true;
                tryQuicAttachments = selection.QuicAttachments == true;
                tryQuicControl = selection.QuicControl == true;
                if (candidate is not null)
                {
                    _quic = candidate;
                    if (datagramAudioMarkers == 1 && OpusAudioDatagrams.CanCarry(budget, SystemAudioOpusBitrate))
                        _audioDatagrams = _audioDatagramRoot = new(candidate, budget, approval.AudioTicket!);
                    var receiveVideo = AudioDatagrams is { } datagramAudio
                        ? datagramAudio.ReceiveVideo : (Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>>)candidate.ReceiveAsync;
                    Video = _datagramVideo = new DatagramVideoChannel(budget, candidate.SendAsync, receiveVideo,
                        DisplayVersion != 0, VideoVersion != 0, detectSilence: true,
                        missingTailDetected: () => MissingVideoTailDetected?.Invoke(), udpOnly: Network == NetworkMode.Udp,
                        recoveryDiagnostic: VideoReceiveDiagnostic) { LargeFrameLost = OnLargeFrameLost, KeyFrameRepair = KeyFrameRepair };
                    candidate = null;
                }
            }
            finally { candidate?.Dispose(); }
            if (budget == 0 && requestIce) CloseQuic();
        }
        else if (requestedNetwork == NetworkMode.Udp) throw new UdpMediaUnavailableException(UdpMediaFailure.HostUnavailable);
        else if (Network == NetworkMode.Auto)
            VideoFallback = requestedNetwork is null ? "udp-local-unavailable" : _supportsIceRecovery ? null : "udp-not-offered";
        if (approval.QuicPort == 0 && requestIce) CloseQuic();
        if (_quic is not null) await directTcpStop.CancelAsync();

        IPEndPoint? approvedDirectEndpoint = null;
        if (_quic is null || Network == NetworkMode.Auto)
        {
            bool standby = _quic is not null;
            var path = await directTcp;
            var directMedia = path?.Stream;
            if (standby) directMedia?.Dispose();
            _initialDirectTcpVideo = !standby && directMedia is not null;
            Media = (standby ? null : directMedia) ?? await Open(SessionStreamKind.Video, "media");
            await Wire.Write(Media, new Packet("media-v2", Text: approval.Text), ct);
            if ((await Wire.Read(Media, ct)).Kind != "media-approved-v2") throw new AuthenticationException("Media channel rejected");
            if (UsesDirectTcpVideo) approvedDirectEndpoint = path!.Endpoint;
            if (approvedDirectEndpoint is { } verified)
                Volatile.Write(ref _verifiedAttachmentEndpoint, new ConnectionEndpoint(verified.Address.ToString(), verified.Port));
            var tcpVideo = new TcpTlsVideoChannel(Media, DisplayVersion != 0, VideoVersion != 0);
            var standbyWriter = tcpKeepAliveMarkers == 1 && !_initialDirectTcpVideo && (standby || SupportsQuicRecovery)
                ? new TcpVideoStandbyWriter(Media) : null;
            CancellationToken audioDrainToken = _lifetime.Token;
            Video = standby || SupportsQuicRecovery
                ? new AutoFallbackVideoChannel(standby ? Video : null, tcpVideo, Media, () =>
                {
                    CloseRecoveredVideo();
                    if (!ControlUsesQuic && !FileUsesQuic && !ClipboardUsesQuic && !_clipboardPullUsesQuic && !AudioUsesQuic && _audioDatagramRoot is null)
                        CloseQuic();
                }, VideoPathChanged, SupportsQuicRecovery, standbyWriter: standbyWriter,
                    bootstrapStalled: VideoBootstrapStalled, udpReadStopped: () =>
                    {
                        if (_audioDatagramRoot is { } audio &&
                            Interlocked.Exchange(ref _audioDatagramDrainStarted, 1) == 0)
                            _ = audio.DrainAfterVideoFallback(audioDrainToken);
                    })
                : tcpVideo;
            if (rebindMarkers == 1)
            {
                if (Video != tcpVideo || tcpFallbackMarkers != 0) throw new InvalidDataException("Conflicting video recovery paths");
                _openReplacement = token => Open(SessionStreamKind.Video, "media-rebind", deadline: token);
                Video = new ReplaceableTcpVideo(tcpVideo, Media.Dispose);
            }
            if (standbyWriter is not null) StartStandbyKeepAlive(standbyWriter);
            if (tcpFallbackMarkers == 1)
            {
                await Wire.Write(Control, new(TcpVideoFallbackProtocol.Select, Width: _initialDirectTcpVideo ? 1 : 0), ct);
                if (_initialDirectTcpVideo)
                {
                    var offer = await Wire.Read(Control, ct, 2048);
                    if (offer.Text is not { Length: 64 } fallbackTicket || !fallbackTicket.All(char.IsAsciiHexDigit) ||
                        offer != new Packet(TcpVideoFallbackProtocol.Offer, Text: fallbackTicket))
                        throw new AuthenticationException("Invalid TCP video fallback offer");
                    using var fallbackDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    fallbackDeadline.CancelAfter(TcpVideoFallbackProtocol.ConnectLimit);
                    SslStream? fallbackStream = null;
                    try { fallbackStream = await Open(SessionStreamKind.Video, "media-fallback", deadline: fallbackDeadline.Token); }
                    catch (Exception error) when (!ct.IsCancellationRequested &&
                        (ConnectionRecovery.IsTransient(error) || error is OperationCanceledException && fallbackDeadline.IsCancellationRequested))
                    {
                        ConnectionStepChanged?.Invoke("media-fallback-unavailable");
                    }
                    if (fallbackStream is not null)
                    {
                        await Wire.Write(fallbackStream, new(TcpVideoFallbackProtocol.Bind, Text: fallbackTicket), fallbackDeadline.Token);
                        if (await Wire.Read(fallbackStream, fallbackDeadline.Token, 2048) != new Packet(TcpVideoFallbackProtocol.Ready))
                            throw new AuthenticationException("TCP video fallback was not approved");
                        DirectVideoStream = directMedia;
                        Media = fallbackStream;
                        var relayVideo = new TcpTlsVideoChannel(Media, DisplayVersion != 0, VideoVersion != 0);
                        var directFallbackWriter = tcpKeepAliveMarkers == 1 ? new TcpVideoStandbyWriter(Media) : null;
                        Video = new AutoFallbackVideoChannel(tcpVideo, relayVideo, Media, () =>
                        {
                            if (UsesDirectTcpVideo) directMedia!.Dispose();
                            else CloseRecoveredVideo();
                        }, reason => VideoFallback = reason, allowRecovery: SupportsQuicRecovery, directTcpInitial: true,
                            standbyWriter: directFallbackWriter);
                        if (directFallbackWriter is not null) StartStandbyKeepAlive(directFallbackWriter);
                    }
                    await Wire.Write(Control, new(TcpVideoFallbackProtocol.Decision, Width: fallbackStream is null ? 0 : 1), ct);
                }
            }
        }
        async Task<SslStream> OpenBusinessAttachment(SessionStreamKind kind, string name, CancellationToken token)
        {
            var direct = await OpenVerifiedDirectAttachment(token);
            if (direct is null) return await Open(kind, name, deadline: token);
            Retain(direct);
            switch (kind)
            {
                case SessionStreamKind.File:
                    FileUsesDirectTcp = true;
                    break;
                case SessionStreamKind.Clipboard:
                    Volatile.Write(ref _clipboardOnDirectTcp, 1);
                    break;
                case SessionStreamKind.Audio:
                    AudioUsesDirectTcp = true;
                    break;
            }

            ConnectionStepChanged?.Invoke(name + "-direct-selected");
            return direct;
        }
        Task<SslStream?> SelectQuicAttachment(SessionStreamKind kind, string name, string? attachmentKind = null) =>
            QuicAttachment.Select(Control, host: false, async deadline =>
            {
                if (_quic is not IQuicReliableStreams streams) throw new IOException("QUIC reliable streams unavailable");
                ushort? priority = kind switch
                {
                    SessionStreamKind.Control => QuicAttachment.ControlPriority,
                    SessionStreamKind.Audio when SystemAudioOpusBitrate != 0 => QuicAttachment.AudioPriority,
                    SessionStreamKind.File or SessionStreamKind.ClipboardPull => QuicAttachment.FilePriority,
                    _ => null
                };
                var carrier = await streams.OpenReliableStream(deadline, priority);
                return await Open(kind, name, deadline: deadline, reliableStream: carrier);
            }, ct, attachmentKind);
        if (Features.Contains(SessionCapabilities.FileTransfer))
        {
            if (approval.DataTicket is null) throw new AuthenticationException("File data binding ticket missing");
            if (tryQuicFile)
            {
                Data = await SelectQuicAttachment(SessionStreamKind.File, "file");
                FileUsesQuic = Data is not null;
            }
            Data ??= await OpenBusinessAttachment(SessionStreamKind.File, "file", ct);
            await Wire.Write(Data, new("data-v2", Text: approval.DataTicket), ct);
            if ((await Wire.Read(Data, ct, 8 * 1024)).Kind != "data-approved-v2") throw new AuthenticationException("File data channel rejected");
        }
        else if (approval.DataTicket is not null) throw new AuthenticationException("Unrequested file data ticket");
        if(richClipboard)
        {
            ClipboardData = tryQuicAttachments ? await SelectQuicAttachment(SessionStreamKind.Clipboard, "clipboard", "clipboard") : null;
            ClipboardUsesQuic = ClipboardData is not null;
            ClipboardData ??= await OpenBusinessAttachment(SessionStreamKind.Clipboard, "clipboard", ct);
            await Wire.Write(ClipboardData,new("clipboard-v2",Text:approval.ClipboardTicket),ct);
            if((await Wire.Read(ClipboardData,ct,8*1024))!=new Packet("clipboard-approved-v2"))throw new AuthenticationException("Clipboard data channel rejected");
        }
        if (approval.ClipboardPull is { } reverseTicket)
        {
            ClipboardPullData = tryQuicAttachments ? await SelectQuicAttachment(SessionStreamKind.ClipboardPull, "clipboard-pull", "clipboard-pull") : null;
            _clipboardPullUsesQuic = ClipboardPullData is not null;
            ClipboardPullData ??= await OpenBusinessAttachment(SessionStreamKind.ClipboardPull, "clipboard-pull", ct);
            await Wire.Write(ClipboardPullData, new("clipboard-pull-v1", Text: reverseTicket), ct);
            if (await Wire.Read(ClipboardPullData, ct, 8192) != new Packet("clipboard-pull-approved-v1"))
                throw new AuthenticationException("Clipboard pull binding rejected");
        }
        if(sound)
        {
            if (tryQuicAttachments) AudioData = await SelectQuicAttachment(SessionStreamKind.Audio, "audio", "audio");
            AudioUsesQuic = AudioData is not null;
            using var audioAttach=CancellationTokenSource.CreateLinkedTokenSource(ct);audioAttach.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                AudioData ??= await OpenBusinessAttachment(SessionStreamKind.Audio, "audio", audioAttach.Token);
                await Wire.Write(AudioData,new("audio-v2",Text:approval.AudioTicket),audioAttach.Token);
                if(await Wire.Read(AudioData,audioAttach.Token,8*1024)!=new Packet("audio-approved-v2"))throw new AuthenticationException("Audio binding rejected");
            }
            catch(Exception e)when(!ct.IsCancellationRequested&&e is IOException or AuthenticationException or OperationCanceledException or SocketException)
            {AudioData?.Dispose();AudioData=null;AudioUsesQuic=false;AudioDatagrams?.Retire();_audioDatagrams=_audioDatagramRoot=null;AudioFailure=e.GetType().Name;}
        }
        if (tryQuicControl && await SelectQuicAttachment(SessionStreamKind.Control, "session-control", "control") is { } quicControl)
        {
            if (controlFallbackMarkers == 1)
            {
                _standbyControl = Control;
                _controlFallback = new(new TrafficAccountingStream(quicControl, sharedCounters: ControlTrafficCounters),
                    new TrafficAccountingStream(_standbyControl, sharedCounters: ControlTrafficCounters),
                    host: false, _lifetime.Token, afterCommit: ControlFallbackCommitted, keepStandbyAlive: controlKeepAliveMarkers == 1);
            }
            Control = quicControl;
            _quicControlSelected = true;
        }
        if (recoveredControlMarkers == 1)
        {
            _openRecoveryControl = async (streams, deadline) => await Open(SessionStreamKind.Control, "recovered-control",
                deadline: deadline, reliableStream: await streams.OpenReliableStream(deadline, QuicAttachment.ControlPriority));
            _quicRecoveryControl = new(new TrafficAccountingStream(_standbyControl ?? Control, leaveOpen: true, sharedCounters: ControlTrafficCounters),
                null, host: false, _lifetime.Token, pathChanged: ControlFallbackCommitted, preserveInputOnPromotion: true,
                promotionCommitted: () => IceRecoveryDiagnostic?.Invoke("quic_control_recovery result=committed"),
                initialChannel: _controlFallback);
        }
        if (directControlMarkers == 1 && !ControlUsesQuic)
        {
            await Wire.Write(Control, new(DirectControlMigration.SelectKind, Width: _initialDirectTcpVideo ? 1 : 0), ct);
            if (_initialDirectTcpVideo)
            {
                _trackedRelayControl = new TrafficAccountingStream(Control, leaveOpen: true, sharedCounters: ControlTrafficCounters);
                _prepareDirectControl = PrepareDirectControl(_lifetime.Token);
            }

            async Task PrepareDirectControl(CancellationToken sessionToken)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
                deadline.CancelAfter(DirectControlMigration.PrepareLimit + TimeSpan.FromSeconds(1));
                var offer = await Wire.Read(Control, deadline.Token, 2048).ConfigureAwait(false);
                if (!DirectControlMigration.IsTicket(offer, DirectControlMigration.TicketKind))
                    throw new AuthenticationException("Invalid direct control attachment ticket");
                deadline.CancelAfter(DirectControlMigration.PrepareLimit);
                SslStream? direct = null;
                try
                {
                    direct = await OpenVerifiedDirectAttachment(deadline.Token);
                    if (direct is not null)
                    {
                        await Wire.Write(direct, new(DirectControlMigration.BindKind, 1, Text: offer.Text), deadline.Token);
                        if (await Wire.Read(direct, deadline.Token, 2048) != new Packet(DirectControlMigration.BoundKind, 1))
                            throw new AuthenticationException("Direct control attachment binding rejected");
                    }
                }
                catch (Exception error) when (!sessionToken.IsCancellationRequested && (ConnectionRecovery.IsTransient(error) ||
                    error is OperationCanceledException && deadline.IsCancellationRequested))
                {
                    direct?.Dispose();
                    direct = null;
                    ConnectionStepChanged?.Invoke("direct-control-unavailable");
                }
                catch
                {
                    direct?.Dispose();
                    throw;
                }
                if (direct is not null)
                {
                    Retain(direct);
                    MigratedControlStream = direct;
                    _directControlMigration = new(_trackedRelayControl!,
                        new TrafficAccountingStream(direct, sharedCounters: ControlTrafficCounters), host: false, sessionToken,
                        pathChanged: ControlFallbackCommitted);
                }
                using var report = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
                report.CancelAfter(TimeSpan.FromSeconds(1));
                await Wire.Write(Control, new(DirectControlMigration.PreparedKind, Width: direct is null ? 0 : 1), report.Token);
            }
        }
        if (SupportsMicrophone)
            Volatile.Write(ref _openMicrophone, token => Open(SessionStreamKind.Microphone, "microphone", deadline: token));
        if (SupportsAudioRecovery)
            _openAudioRecovery = token => Open(SessionStreamKind.AudioRecovery, "audio-recovery", deadline: token);
        if (SupportsFileRecovery)
            _openFileRecovery = token => Open(SessionStreamKind.FileRecovery, "file-recovery", deadline: token);
        if (approvedDirectEndpoint is null && RequiredDirectEndpoint is null && _usingDirectCandidate &&
            Transport is DeviceRelayTransport && _directPeerAddress is not null)
            approvedDirectEndpoint = new(_directPeerAddress, port);
        if (approvedDirectEndpoint is not null)
            cache?.Remember(DeviceProfileId, expected, approvedDirectEndpoint, observedGeneration);
        PhaseChanged?.Invoke(ConnectionPhase.Connected);
    }

    /// <summary>Runs one explicitly authorized microphone attachment for this connected session.</summary>
    public async Task RunMicrophoneAttachment(string ticket, Func<Stream, CancellationToken, Task> send,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(send);
        using var linked = LinkLifetime(cancellation);
        var open = Volatile.Read(ref _openMicrophone) ?? throw new InvalidOperationException("Session has no negotiated microphone support");
        if (Interlocked.CompareExchange(ref _microphoneActive, 1, 0) != 0)
            throw new InvalidOperationException("Session already has a microphone attachment");
        SslStream? stream = null;
        try
        {
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            opening.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                stream = await open(opening.Token);
                await MicrophoneAttachment.Connect(stream, ticket, opening.Token, nonce =>
                {
                    using var key = OpenDeviceKey?.Invoke() ?? throw new AuthenticationException("Microphone device key unavailable");
                    return DeviceIdentity.SignMicrophone(key, nonce, VerifiedFingerprint);
                });
            }
            catch (OperationCanceledException error) when (!linked.IsCancellationRequested && opening.IsCancellationRequested)
            {
                throw new TimeoutException("The microphone attachment did not open before its deadline", error);
            }
            await send(stream, linked.Token);
        }
        finally
        {
            try
            {
                if (stream is not null)
                {
                    lock (_ownedStreams) _ownedStreams.Remove(stream);
                    stream.Dispose();
                }
            }
            finally { Volatile.Write(ref _microphoneActive, 0); }
        }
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
