using System.Diagnostics;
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

public sealed partial class SessionClient
{
    private readonly record struct NegotiatedApproval(
        bool IceRefresh,
        bool DatagramAudio,
        bool ControlFallback,
        bool ControlKeepAlive,
        bool TcpFallback,
        bool DirectControl,
        bool TcpKeepAlive,
        bool Rebind,
        bool RecoveredControl);

    private static readonly HashSet<string> NonVideoCodecCapabilities =
    [
        IceVideoProtocol.RefreshCapability,
        QuicRecoveryProtocol.IceCapability,
        QuicRecoveryProtocol.RelayCapability,
        OpusAudioDatagrams.Capability,
        AudioRecoveryProtocol.Capability,
        TcpVideoFallbackProtocol.Capability,
        TcpVideoFallbackProtocol.KeepAliveCapability,
        FileRecoveryProtocol.Capability,
        FileDataProtocol.DurableCapability, FileDataProtocol.DownloadCapability, FileDataProtocol.BrowseCapability, SendToProtocol.Capability,
        ControlFallbackChannel.Capability,
        ControlFallbackChannel.KeepAliveCapability,
        DirectControlMigration.Capability,
        QuicRecoveryProtocol.ControlCapability,
        TcpVideoRebindProtocol.Capability,
        LosslessRgbTiles.Capability,
        LosslessRgbDelta.Capability,
        MediaProtocol.H264444SixThreads,
        MediaProtocol.H264444ShortGop,
        RelayVideoBudget.Progress, MediaLatency.Capability,
        DatagramVideoChannel.RepairCapability,
        DatagramVideoChannel.PredictionCapability,
        DatagramVideoChannel.StripeCapability,
        DatagramVideoChannel.StripeBudget3Capability,
        DatagramVideoChannel.StripeBudget6Capability,
        VideoPauseProtocol.Capability,
        WallpaperThumbnailProtocol.Capability,
        TextInjectionProtocol.Capability, TextInjectionProtocol.ResultCapability, ClipboardContentWire.TextWriteCapability
    ];

    public Task Connect(string host, int port, string fingerprint, string token, CancellationToken ct) =>
        ConnectInternal(host, port, fingerprint, token, false, ct);

    // First-contact LAN approval: trust only this TLS session's presented cert,
    // then pin the media channel to that exact certificate. Host consent remains
    // mandatory. This provides no out-of-band identity proof on first contact.
    public Task ConnectByApproval(string host, int port, CancellationToken ct) =>
        ConnectInternal(host, port, "", "", true, ct);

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

    private void RetainStream(SslStream stream)
    {
        lock (_ownedStreams)
        {
            if (_disposed) stream.Dispose();
            ObjectDisposedException.ThrowIf(_disposed, this);
            _ownedStreams.Add(stream);
        }
    }

    private async Task ConnectInternal(string host, int port, string fingerprint, string token, bool approvalOnly, CancellationToken ct,
        string? userName = null, string? password = null, Func<string, CancellationToken, Task<bool>>? confirmServer = null,
        bool reconnectOnly = false, string? deviceCredential = null, Func<CancellationToken, Task<bool>>? confirmTakeover = null,
        Func<CancellationToken, Task<bool>>? confirmRdpTakeover = null)
    {
        using var connectionLifetime = LinkLifetime(ct);
        ct = connectionLifetime.Token;
        var requestedFeatures = SessionCapabilities.RequireAll(RequestedFeatures);
        ValidateConnectConfiguration();
        string expected = fingerprint.Replace(" ", "").Replace(":", "").ToUpperInvariant();
        if (ResumeSignInGrant is { } resume && (resume == Guid.Empty || !reconnectOnly ||
            userName is null || expected.Length == 0 || RequiredDirectEndpoint is null &&
            !(PathPreference == ConnectionPathPreference.RelayOnly && Transport is DeviceRelayTransport route &&
              route.Target.MatchesFingerprint(expected))))
            throw new AuthenticationException("Sign-in handoff requires a pinned password reconnect");
        bool confirmFirstContact = userName is not null && expected.Length == 0;
        if ((!approvalOnly || expected.Length != 0) && (expected.Length != 64 || !expected.All(Uri.IsHexDigit)))
            throw new AuthenticationException("Trusted SHA256 fingerprint required");

        SslStream? relayControl = null;
        RelayMediaGrant? relayGrant = null;
        async Task<SslStream> Open(SessionStreamKind kind, string channel, bool firstContact = false,
            CancellationToken? deadline = null, Stream? reliableStream = null, ISessionTransport? provisionalTransport = null)
        {
            var openToken = deadline ?? ct;
            bool provisional = provisionalTransport is not null;
            if (!provisional) ConnectionStepChanged?.Invoke(channel + (reliableStream is null ? "-tcp" : "-quic"));
            var connection = reliableStream is null
                ? await OpenTransport(provisionalTransport ?? ActiveTransport, host, port, kind, openToken)
                : new SessionStream(reliableStream);
            var stream = new SslStream(connection.Stream, false, (_, cert, _, _) =>
            {
                if (cert is null) return false;
                string presented = cert.GetCertHashString(HashAlgorithmName.SHA256);
                if (Transport is GuestDirectTransport guest && presented != guest.HostFingerprint) return false;
                if (firstContact && expected.Length == 0) expected = presented;
                return presented == expected;
            });
            try
            {
                if (!provisional)
                {
                    RetainStream(stream);
                    ConnectionStepChanged?.Invoke(channel + "-tls");
                    if (kind == SessionStreamKind.Control && reliableStream is null)
                    {
                        _directPeerAddress = connection.DirectPeerAddress;
                        PhaseChanged?.Invoke(ConnectionPhase.Authenticating);
                    }
                }
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "RelaxDesk",
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, openToken);
                if (kind == SessionStreamKind.Control && connection.MediaGrant is { } grant)
                {
                    relayControl = stream;
                    relayGrant = grant;
                }
                if (kind == SessionStreamKind.Video && connection.DirectPeerAddress is { } peer)
                    _tcpVideoFamily = HostListenAddress.Normalize(peer).AddressFamily;
                return stream;
            }
            catch
            {
                if (!provisional) lock (_ownedStreams) _ownedStreams.Remove(stream);
                stream.Dispose();
                throw;
            }
        }

        if (Interlocked.Exchange(ref _connectionStarted, 1) != 0)
            throw new InvalidOperationException("A session client can open only one control connection");
        _routeStarted = Stopwatch.GetTimestamp();
        RouteStep($"start reconnect={reconnectOnly} preference={PathPreference} network={Network} family={AddressPreference}");
        PhaseChanged?.Invoke(ConnectionPhase.Connecting);

        if (RequiredDirectEndpoint is { } required)
        {
            if (expected.Length == 0 && (Transport is not null ||
                !ConnectionHistory.TryEndpoint(host, port, out var primary) || required != primary))
                throw new RequiredConnectionPathUnavailableException(PathPreference);
            if (IPAddress.TryParse(required.Address, out var literal) && !AddressPreference.Allows(literal))
                throw new DirectAddressFamilyUnavailableException();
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
        var directory = (Transport as DeviceRelayTransport)?.Target;
        bool directoryReconnect = reconnectOnly && Network == NetworkMode.Tcp && directory is not null;
        bool automaticDirectory = PathPreference == ConnectionPathPreference.Automatic &&
            RequiredDirectEndpoint is null && ResumeSignInGrant is null && RequestDirectTcp && userName is not null &&
            OpenDeviceKey is not null && directory?.MatchesFingerprint(expected) == true;
        bool relayOnlyRecovery = directoryReconnect && !directOnly && !automaticDirectory;
        var queryTarget = automaticDirectory && (!reconnectOnly || directoryReconnect) && DeviceProfileId != Guid.Empty
            ? directory : null;

        if (queryTarget is null)
        {
            string reason = RequiredDirectEndpoint is not null || relayOnly || directOnly ? "forced_path" :
                Transport is not DeviceRelayTransport ? "no_directory" : !RequestDirectTcp ? "local_disabled" :
                reconnectOnly && !directoryReconnect ? "reconnect" : userName is null || DeviceProfileId == Guid.Empty || OpenDeviceKey is null
                    ? "no_device" : "pin_unavailable";
            RouteStep($"query state=skipped reason={reason}");
        }
        if (RequiredDirectEndpoint is null && !relayOnly && !relayOnlyRecovery && expected.Length != 0 &&
            (additional.Count > 0 || cached is not null || queryTarget is not null))
        {
            (host, port, observedGeneration) = await RaceDirectControlCandidatesAsync(host, port, expected, cache, observedGeneration, cached,
                additional, queryTarget, Open, ct);
        }

        if (directOnly && Transport is not null && !_usingDirectCandidate)
            throw new RequiredConnectionPathUnavailableException(PathPreference);
        Control ??= await Open(SessionStreamKind.Control, "control", approvalOnly);
        if (_directPeerAddress is not null) DirectControlEndpoint = new(_directPeerAddress.ToString(), port);

        string controlPath = ActiveTransport switch
        {
            DeviceRelayTransport => "Relay",
            GuestDirectTransport => "guest",
            DirectTcpSessionTransport => "DirectTcp",
            _ => "unknown"
        };
        string selectionReason = RequiredDirectEndpoint is not null || relayOnly || directOnly ? "forced" :
            _usingDirectCandidate ? "verified" : Transport is DeviceRelayTransport ? "relay_ready" : "primary";
        RouteStep($"selected control_path={controlPath} reason={selectionReason} video_path=unknown");

        IIceVideoPath? initialIce = !relayOnly && !directOnly && ConnectQuic is not null && _directPeerAddress is null && Network == NetworkMode.Auto
            ? OpenIceVideo?.Invoke(AddressPreference) : null;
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
        bool requestRelayRecovery = userName is not null && Network == NetworkMode.Auto && !directOnly &&
            RequestQuicRecovery && ConnectRelayQuic is not null && ReferenceEquals(Control, relayControl) &&
            ActiveTransport is DeviceRelayTransport relayRoute && relayGrant?.Origin == relayRoute.Target.Directory.Origin;
        bool requestIceRecovery = userName is not null && requestIce && RequestQuicRecovery;
        bool recoverAfterTcp = userName is not null && reconnectOnly && Network == NetworkMode.Tcp &&
            ResumeSignInGrant is null && RequestQuicRecovery && ConnectQuic is not null;
        bool requestIceAfterTcpReconnect = recoverAfterTcp && RecoverIceAfterTcpReconnect &&
            OpenRecoveryIceVideo is not null && PathPreference == ConnectionPathPreference.Automatic &&
            ActiveTransport is DeviceRelayTransport && DirectControlEndpoint is null;
        bool requestDirectAfterTcpReconnect = recoverAfterTcp && RecoverDirectQuicAfterTcpReconnect &&
            ActiveTransport is DirectTcpSessionTransport && DirectControlEndpoint is not null && _directPeerAddress is not null;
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

        string recoveryReason = userName is null ? "no_login" : ResumeSignInGrant is not null ? "handoff" :
            !RequestQuicRecovery ? "disabled" :
            ConnectQuic is null && !requestRelayRecovery ? "unavailable" :
            requestDirectAfterTcpReconnect || requestIceAfterTcpReconnect || requestQuicRecovery || requestIceRecovery || requestRelayRecovery
                ? "eligible" : Network == NetworkMode.Tcp ? "tcp_policy" : "path_policy";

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

        bool requestResume = RequestFileResume && requestedFeatures.Contains(SessionCapabilities.FileTransfer);
        bool requestFileRecovery = RequestFileRecovery && requestResume && userName is not null;
        if (H264Only && DeflateOnly) throw new InvalidOperationException("Conflicting video codec preferences");

        bool requestHevc = OfferHevc && !DeflateOnly && !OfferH264444 && !OfferHevc444;
        bool requestAv1 = OfferAv1 && !DeflateOnly && !OfferH264444 && !OfferHevc444;
        var offered = new List<string>(28);
        if (DeflateOnly) offered.Add("deflate");
        else if (H264Only) offered.Add("h264");
        else
        {
            offered.Add("h264");
            offered.Add("deflate");
            if (OfferHevc444) offered.Add(MediaProtocol.Hevc444);
            if (OfferH264444) offered.Add("h264-444");
            if ((OfferHevc444 || OfferH264444) && OfferChromaFfmpegBackend)
                offered.Add(MediaProtocol.ChromaFfmpegBackend);
            if (OfferHybridTextRefinement && !OfferHevc444 && !OfferH264444)
                offered.Add(MediaProtocol.HybridTextRefinement);
        }
        if (H264Only && AllowSignInDeflate) offered.Add(FullControlProtocol.SignInDeflate);
        if (userName is not null && RequestAdmissionFeedback) offered.Add(AdmissionFeedback.Capability);
        bool has444 = !DeflateOnly && !H264Only && OfferH264444;
        bool requestChromaSixThreads = userName is not null && OfferH264444SixThreads && has444;
        if (requestChromaSixThreads) offered.Add(MediaProtocol.H264444SixThreads);
        bool requestChromaShortGop = userName is not null && OfferH264444ShortGop && Network == NetworkMode.Tcp && has444;
        if (requestChromaShortGop) offered.Add(MediaProtocol.H264444ShortGop);
        bool requestRgbTiles = userName is not null && OfferLosslessRgbTiles && (DeflateOnly || OfferHybridTextRefinement);
        bool requestRepair = RequestKeyFrameRepair && userName is not null && !DeflateOnly &&
            (requestedNetwork is not null || requestDirectAfterTcpReconnect || requestIceAfterTcpReconnect || requestRelayRecovery);
        if (requestRepair) offered.Add(DatagramVideoChannel.RepairCapability);
        if (requestRepair && PredictionRepairOffer is { } parity) offered.Add(parity);
        if (RequestVideoPause) offered.Add(VideoPauseProtocol.Capability);
        if (RequestWallpaperThumbnail) offered.Add(WallpaperThumbnailProtocol.Capability);
        if (RequestTextInjectionPolicy)
        {
            offered.Add(TextInjectionProtocol.Capability);
            offered.Add(TextInjectionProtocol.ResultCapability);
        }
        if (RequestClipboardTextWrite && requestedFeatures.Contains(SessionCapabilities.ClipboardText))
            offered.Add(ClipboardContentWire.TextWriteCapability);
        // The approval-only fixture accepts only codec names in Capabilities.
        // Encoder status itself is requested by its separate packet field.
        bool codecOnlyApproval = approvalOnly && userName is null;
        if (RequestEncoderStatus && !codecOnlyApproval) offered.Add(VideoEncoderStatusProtocol.CaptureSizeCapability);
        bool requestRebind = RequestTcpVideoRebind && userName is not null && ActiveTransport is DirectTcpSessionTransport &&
            !requestDirectAfterTcpReconnect && Network != NetworkMode.Udp;
        if (requestRebind) offered.Add(TcpVideoRebindProtocol.Capability);
        if (requestRgbTiles) offered.Add(LosslessRgbTiles.Capability);
        bool requestRgbDelta = requestRgbTiles && requestedNetwork is null && !requestDirectTcp &&
            !requestIceAfterTcpReconnect && !requestDirectAfterTcpReconnect && !requestRelayRecovery;
        if (requestRgbDelta) offered.Add(LosslessRgbDelta.Capability);
        if (requestIceRefresh) offered.Add(IceVideoProtocol.RefreshCapability);
        // The consent-only handshake is compatible with Hosts that accept only video codecs in this list.
        bool requestVideoStandbyKeepAlive = userName is not null && (requestDirectTcp || requestedNetwork == NetworkMode.Auto ||
            requestIceRecovery || requestIceAfterTcpReconnect || requestDirectAfterTcpReconnect || requestRelayRecovery);
        if (requestDirectTcp) offered.Add(TcpVideoFallbackProtocol.Capability);
        if (requestDirectControl) offered.Add(DirectControlMigration.Capability);
        if (requestVideoStandbyKeepAlive) offered.Add(TcpVideoFallbackProtocol.KeepAliveCapability);
        if (RequestControlFallback && requestQuicControl)
        {
            offered.Add(ControlFallbackChannel.Capability);
            offered.Add(ControlFallbackChannel.KeepAliveCapability);
        }
        if (requestRelayRecovery) offered.Add(QuicRecoveryProtocol.RelayCapability);
        if (requestIceRecovery) offered.Add(QuicRecoveryProtocol.IceCapability);
        if (requestIceAfterTcpReconnect) offered.Add(QuicRecoveryProtocol.IceAfterTcpReconnectCapability);
        if (requestDirectAfterTcpReconnect) offered.Add(QuicRecoveryProtocol.DirectAfterTcpReconnectCapability);
        if (requestRecoveredQuicControl) offered.Add(QuicRecoveryProtocol.ControlCapability);
        bool requestAudioRecovery = userName is not null && RequestAudioRecovery &&
            requestedFeatures.Contains(SessionCapabilities.SystemAudio);
        string? opusOffer = userName is not null && SupportsSystemOpus &&
            requestedFeatures.Contains(SessionCapabilities.SystemAudio) ? SystemAudioFormat.Offer(AudioQuality) : null;
        if (opusOffer is not null) offered.Add(opusOffer);
        bool requestAudioDatagrams = RequestAudioDatagrams && requestAudioRecovery && opusOffer is not null;
        if (requestAudioDatagrams) offered.Add(OpusAudioDatagrams.Capability);
        if (requestAudioRecovery) offered.Add(AudioRecoveryProtocol.Capability);
        if (RequestDurableUpload && requestResume) offered.Add(FileDataProtocol.DurableCapability);
        if (RequestClipboardDownload && RequestDurableUpload && requestResume && !RequestClipboardPull &&
            requestedFeatures.Contains(SessionCapabilities.ClipboardFiles))
        {
            offered.Add(FileDataProtocol.DownloadCapability);
            if (RequestSendTo) offered.Add(SendToProtocol.Capability);
            if (RequestTransferBrowse) offered.Add(FileDataProtocol.BrowseCapability);
        }
        if (requestFileRecovery) offered.Add(FileRecoveryProtocol.Capability);

        byte[]? secret = userName is null ? null : PasswordVerifier.EncodePassword(password!);
        try
        {
            if (RequestedVideoProfile is { IsValid: false } || DeflateOnly && RequestedVideoProfile is not null)
                throw new InvalidDataException("Invalid video profile request");
            if (!VideoSettingsProtocol.ValidInitialRequest(RequestedInitialVideoSettings, RequestVideoScaling))
                throw new InvalidDataException("Invalid initial video settings request");
            bool scalable = AdaptRelayVideo && RequestVideoScaling && RequestedInitialVideoSettings is not null &&
                !DeflateOnly && !OfferH264444;
            RelayBootstrap = scalable && (ActiveTransport is DeviceRelayTransport ||
                _directPeerAddress is not null && RelayVideoBudget.PublicPeer(_directPeerAddress));
            if (!codecOnlyApproval) offered.Add(MediaLatency.Capability);
            if (RelayBootstrap && ActiveTransport is DeviceRelayTransport) offered.Add(RelayVideoBudget.Progress);
            initialOffer = RelayBootstrap
                ? RelayVideoBudget.Initial(RequestedInitialVideoSettings!, AllowRelayResolutionReduction)
                : RequestedInitialVideoSettings;
            RouteStep($"recovery_offer reason={recoveryReason} direct={requestDirectAfterTcpReconnect || requestQuicRecovery} " +
                $"ice={requestIceAfterTcpReconnect || requestIceRecovery} relay={requestRelayRecovery} control={requestRecoveredQuicControl} " +
                $"initial_network={requestedNetwork?.ToString() ?? "none"} initial_ice={requestIce}");
            ConnectionStepChanged?.Invoke("password-request");
            await Wire.Write(Control, new Packet(
                userName is not null ? FullControlProtocol.PasswordRequest : approvalOnly ? FullControlProtocol.Request : FullControlProtocol.PinnedRequest,
                AddressFamilyPreference: AddressPreference.WireName(),
                Data: secret,
                Text: userName ?? (approvalOnly ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) : token),
                ReconnectOnly: reconnectOnly,
                SignInGrant: ResumeSignInGrant,
                Capabilities: offered.ToArray(),
                PointerBrotli: RequestPointerCompression ? true : null,
                PointerSync: RequestPointerSync ? true : null,
                Features: requestedFeatures.Length == 0 ? null : requestedFeatures,
                FileResume: requestResume,
                InputVersion: RequestedInputVersion,
                DisplayVersion: RequestedDisplayVersion,
                VideoVersion: RequestedVideoVersion,
                VideoSettings: initialOffer,
                VideoScaling: RequestVideoScaling ? true : null,
                VideoProfile: RequestedVideoProfile,
                RequestEncoderStatus: RequestEncoderStatus,
                Network: requestChromaShortGop ? NetworkMode.Tcp : requestedNetwork,
                IceVideo: requestIce ? true : null,
                DirectTcp: requestDirectTcp ? true : null,
                ClipboardPull: RequestClipboardPull && requestedFeatures.Contains(SessionCapabilities.ClipboardFiles) ? "v1" : null,
                ClipboardRecovery: RequestClipboardRecovery ? true : null,
                MicrophoneFormat: OfferMicrophone ? MicrophoneProtocol.Format : null,
                ClipboardImagePull: RequestClipboardImagePull && requestedFeatures.Contains(SessionCapabilities.ClipboardImage) ? true : null,
                DeviceKey: deviceKey is null ? null : DeviceIdentity.Export(deviceKey),
                QuicRecovery: requestQuicRecovery ? true : null,
                QuicFile: requestQuicFile ? true : null,
                QuicAttachments: requestQuicAttachments ? true : null,
                QuicControl: requestQuicControl ? true : null,
                DeviceCredential: userName is null || (deviceCredential is null && confirmTakeover is null) ? null : deviceCredential ?? "",
                RdpTakeover: confirmRdpTakeover is not null && !reconnectOnly,
                ClientPlatform: ClientPlatform,
                Hevc: requestHevc,
                HevcHdr: requestHevc && OfferHevcHdr && !OfferHybridTextRefinement,
                Av1: requestAv1), ct);
        }
        finally { if (secret is not null) CryptographicOperations.ZeroMemory(secret); }

        var (approval, deviceChallenged, lockedConsole) = await CompleteAuthenticationChallengesAsync(
            userName, deviceKey, reconnectOnly, confirmTakeover, confirmRdpTakeover, ct);

        var flags = ValidateApproval(approval, userName, deviceKey, deviceChallenged, lockedConsole, requestedFeatures,
            requestRepair, requestIceRefresh, requestRelayRecovery, requestIceRecovery, requestIceAfterTcpReconnect, opusOffer,
            requestAudioRecovery, requestAudioDatagrams, requestFileRecovery, requestQuicControl, requestDirectTcp,
            requestDirectControl, requestVideoStandbyKeepAlive, requestRebind, requestRgbTiles, requestRgbDelta,
            requestChromaSixThreads, requestChromaShortGop, requestRecoveredQuicControl, requestHevc, requestAv1, requestResume,
            requestedNetwork, requestQuicRecovery, requestDirectAfterTcpReconnect, requestIce,
            out bool richClipboard, out bool sound);

        string approvalReason = SupportsQuicRecovery ? "approved" : lockedConsole ? "locked" :
            recoveryReason == "eligible" ? "host_declined" : recoveryReason;
        RouteStep($"recovery_approval direct={approval.QuicRecovery == true} ice={_supportsIceRecovery} " +
            $"relay={_supportsRelayRecovery} control={flags.RecoveredControl} reason={approvalReason}");
        if (!lockedConsole && ReferenceEquals(Control, relayControl) && ActiveTransport is DeviceRelayTransport relay &&
            relayGrant?.Origin == relay.Target.Directory.Origin)
            _mediaGrant = relayGrant;
        relayControl = null;
        relayGrant = null;
        _clipboardHost = host;
        _clipboardPort = port;

        var approvedDirectEndpoint = await EstablishMediaAndAttachmentsAsync(
            approval, flags, expected, lockedConsole, richClipboard, sound, requestIce, initialIce,
            requestedNetwork, requestQuicFile, requestQuicAttachments, requestQuicControl, Open, ct);

        if (approvedDirectEndpoint is null && RequiredDirectEndpoint is null && _usingDirectCandidate &&
            Transport is DeviceRelayTransport && _directPeerAddress is not null)
            approvedDirectEndpoint = new(_directPeerAddress, port);
        if (approvedDirectEndpoint is not null)
            cache?.Remember(DeviceProfileId, expected, approvedDirectEndpoint, observedGeneration);
        PhaseChanged?.Invoke(ConnectionPhase.Connected);
    }

    private long _routeStarted;

    // Only emit bounded labels and counters. Connection steps also feed Android status text.
    private void RouteStep(string detail) =>
        ConnectionStepChanged?.Invoke($"route {detail} elapsed_ms={(long)Stopwatch.GetElapsedTime(_routeStarted).TotalMilliseconds}");

    private void ValidateConnectConfiguration()
    {
        if (RequestedInputVersion != InputProtocol.Version || RequestedDisplayVersion != DisplayProtocol.TopologyVersion ||
            RequestedVideoVersion != VideoSettingsProtocol.Version)
            throw new InvalidDataException("Unsupported session profile; update both endpoints");
        if (!Enum.IsDefined(Network)) throw new ArgumentOutOfRangeException(nameof(Network));
        if (!Enum.IsDefined(AddressPreference)) throw new ArgumentOutOfRangeException(nameof(AddressPreference));
        if (!Enum.IsDefined(PathPreference)) throw new ArgumentOutOfRangeException(nameof(PathPreference));
        if (!DirectEndpointList.IsValidSelection(PathPreference, RequiredDirectEndpoint))
            throw new RequiredConnectionPathUnavailableException(PathPreference);
        if (PathPreference == ConnectionPathPreference.RelayOnly && Transport is not DeviceRelayTransport)
            throw new RequiredConnectionPathUnavailableException(PathPreference);
        if (Network is not (NetworkMode.Auto or NetworkMode.Tcp or NetworkMode.Udp))
            throw new ArgumentOutOfRangeException(nameof(Network));
        if (RequestPredictionParityBudgetPercent is not (0 or 3 or 6))
            throw new ArgumentOutOfRangeException(nameof(RequestPredictionParityBudgetPercent));
        if (Network == NetworkMode.Udp && ConnectQuic is null)
            throw new UdpMediaUnavailableException(UdpMediaFailure.LocalUnavailable);
    }

    private async Task<(string Host, int Port, long Generation)> RaceDirectControlCandidatesAsync(
        string host, int port, string expected, ApprovedDirectPathCache? cache, long observedGeneration,
        ConnectionEndpoint? cached, IReadOnlyList<ConnectionEndpoint> additional, DeviceRelayTarget? queryTarget,
        Func<SessionStreamKind, string, bool, CancellationToken?, Stream?, ISessionTransport?, Task<SslStream>> openStream,
        CancellationToken ct)
    {
        var configured = (Transport is null ? additional.Prepend(new(host, port)) : additional).ToArray();
        IEnumerable<ConnectionEndpoint> endpoints = configured;
        if (cached is not null) endpoints = endpoints.Prepend(cached);
        bool directOnly = PathPreference == ConnectionPathPreference.DirectOnly;
        bool Eligible(ConnectionEndpoint source) => source != cached || configured.Contains(source) || cache!.IsCurrent(observedGeneration);
        var generationEnd = cache?.GenerationEnd(observedGeneration) ?? default;
        CancellationToken Expires(ConnectionEndpoint source) =>
            source == cached && !configured.Contains(source) ? generationEnd : default;
        ConnectionStepChanged?.Invoke("control-direct-candidates");

        async Task<SslStream> OpenRelay(CancellationToken token)
        {
            RouteStep("relay state=started");
            var stream = await openStream(SessionStreamKind.Control, "control", false, token, null, Transport);
            RouteStep("relay state=ready");
            return stream;
        }

        bool Current() => cache?.IsCurrent(observedGeneration) != false;
        bool Valid(PinnedControlCandidates.Path path) => !path.GenerationBound || Current();
        string CancelReason() => ct.IsCancellationRequested ? "cancelled" : "race_cancelled";

        bool rejectedKnown = false;
        async Task<PinnedControlCandidates.Path?> Probe(IEnumerable<ConnectionEndpoint> sources, bool live, CancellationToken token)
        {
            string source = live ? "live" : "known";
            RouteStep($"probe source={source} state=started");
            try
            {
                return await PinnedControlCandidates.Probe(sources, expected, token,
                    live ? _ => Current() : Eligible, live ? _ => generationEnd : Expires, AddressPreference, directOnly,
                    result => RouteStep($"probe source={source} state={result}"));
            }
            catch (AuthenticationException)
            {
                RouteStep($"probe source={source} state=fingerprint_rejected");
                if (!live) rejectedKnown = true;
                throw;
            }
            catch (OperationCanceledException)
            {
                RouteStep($"probe source={source} state={CancelReason()}");
                throw;
            }
        }

        bool queried = false;
        async Task<PinnedControlCandidates.Path?> Discover(CancellationToken token)
        {
            if (!Current()) return null;
            token.ThrowIfCancellationRequested();
            queried = true;
            RouteStep("query state=started");
            IPEndPoint[] discovered;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, generationEnd);
                using var key = OpenDeviceKey!();
                discovered = await ApprovedCandidateQuery.Fetch(queryTarget!, key, AddressPreference, deadline.Token,
                    (Transport as DeviceRelayTransport)?.OpenViewerKey, () => RouteStep("query state=rate_limited_or_denied"),
                    stage => RouteStep($"query stage={stage}"));
                RouteStep($"query state=finished count={discovered.Length}");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or SocketException or
                AuthenticationException or OperationCanceledException or CryptographicException)
            {
                string reason = token.IsCancellationRequested ? CancelReason() : !Current() ? "generation_expired" :
                    error is OperationCanceledException or RelayTransportException { Failure: RelayFailure.Timeout } ? "timeout" :
                    error is AuthenticationException ? "rejected" : "failed";
                string failure = error is RelayTransportException relay ? relay.Failure.ToString() : error.GetType().Name;
                RouteStep($"query state={reason} error={failure}");
                return null;
            }
            token.ThrowIfCancellationRequested();
            if (!Current() || discovered.Length == 0) return null;
            return await Probe(discovered.Where(endpoint => DirectTcpCandidates.IsAdvertisable(endpoint.Address) ||
                    AllowLoopbackDirectCandidatesForTests && IPAddress.IsLoopback(endpoint.Address))
                .Select(endpoint => new ConnectionEndpoint(endpoint.Address.ToString(), endpoint.Port)), true, token);
        }

        async Task<PinnedControlCandidates.Path?> OpenDirect(CancellationToken token)
        {
            bool known = cached is not null || configured.Length != 0;
            RouteStep($"candidates cached={cached is not null} configured={configured.Length}");
            long cancelledAt = 0;
            using var cancellationTime = token.Register(() => Interlocked.Exchange(ref cancelledAt, Stopwatch.GetTimestamp()));
            try
            {
                return await DirectCandidateRace.Open(known ? t => Probe(endpoints, false, t) : null,
                    queryTarget is null ? null : Discover, Valid, token, ct);
            }
            finally
            {
                // Eviction advances the cache generation. Do it after both probes
                // finish so a rejected hint cannot invalidate its trusted replacement.
                if (rejectedKnown && cached is not null)
                    observedGeneration = cache!.ForgetRejected(DeviceProfileId, expected, cached, observedGeneration);
                long start = Interlocked.Read(ref cancelledAt);
                if (start != 0)
                    RouteStep($"direct state={CancelReason()} cleanup_ms={(long)Stopwatch.GetElapsedTime(start).TotalMilliseconds}");
                if (!Current()) RouteStep("candidates state=generation_expired");
                if (queryTarget is not null && !queried)
                    RouteStep($"query state=skipped reason={(token.IsCancellationRequested ? CancelReason() : !Current() ? "generation_expired" : "known_success")}");
            }
        }

        var selection = PathPreference == ConnectionPathPreference.Automatic && Transport is DeviceRelayTransport
            ? await ControlPathRace.Open(OpenDirect, OpenRelay, ct)
            : new ControlPathRace.Selection(await OpenDirect(ct), null);
        var chosen = selection.Direct;
        // The network may have changed while the race was closing its losing connection.
        if (chosen is not null && !Valid(chosen))
        {
            RouteStep("direct state=generation_expired");
            chosen.Dispose();
            chosen = await PinnedControlCandidates.Probe(configured, expected, ct, preference: AddressPreference, directOnly: directOnly);
        }
        if (ct.IsCancellationRequested)
        {
            chosen?.Dispose();
            selection.Relay?.Dispose();
            ct.ThrowIfCancellationRequested();
        }
        if (chosen is not null)
        {
            RetainStream(chosen.Stream);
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
            RetainStream(selectedRelay);
            Control = selectedRelay;
            PhaseChanged?.Invoke(ConnectionPhase.Authenticating);
            ConnectionStepChanged?.Invoke("control-relay-selected");
        }
        return (host, port, observedGeneration);
    }

    private async Task<(Packet Approval, bool DeviceChallenged, bool LockedConsole)> CompleteAuthenticationChallengesAsync(
        string? userName, ECDsa? deviceKey, bool reconnectOnly,
        Func<CancellationToken, Task<bool>>? confirmTakeover, Func<CancellationToken, Task<bool>>? confirmRdpTakeover,
        CancellationToken ct)
    {
        PhaseChanged?.Invoke(ConnectionPhase.AwaitingApproval);
        ConnectionStepChanged?.Invoke("device-challenge");
        var feedback = new AdmissionFeedback(Control, userName is not null && RequestAdmissionFeedback);
        var approval = await feedback.Read(ct);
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
            approval = await feedback.Read(ct);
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
            if (answer is null) throw new HostAdmissionException(TotpExchange.Cancelled);
            var result = await feedback.Read(answerDeadline.Token, TotpExchange.MaximumPacketBytes);
            if (result != new Packet(TotpExchange.Accepted)) throw new HostAdmissionException(TotpExchange.Rejected);
            ConnectionStepChanged?.Invoke("totp-accepted");
            approval = await feedback.Read(ct);
        }

        bool lockedConsole = approval.Kind == FullControlProtocol.LockedConsoleChallenge;
        if (lockedConsole)
        {
            if (userName is null || !deviceChallenged)
                throw new AuthenticationException("Invalid locked console device challenge");
            approval = await CompleteLockedConsoleChallengeAsync(approval, deviceKey, "Invalid locked console device challenge", ct);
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
            approval = await feedback.Read(ct);
        }

        if (rdpTakeover && approval.Kind == FullControlProtocol.LockedConsoleChallenge)
            approval = await CompleteLockedConsoleChallengeAsync(approval, deviceKey, "Invalid RDP takeover device challenge", ct);

        return (approval, deviceChallenged, lockedConsole);
    }

    private async Task<Packet> CompleteLockedConsoleChallengeAsync(Packet approval, ECDsa? deviceKey, string errorMessage, CancellationToken ct)
    {
        if (deviceKey is null || approval.Data is not { Length: 32 } challenge ||
            approval != new Packet(FullControlProtocol.LockedConsoleChallenge, Data: challenge))
            throw new AuthenticationException(errorMessage);
        using var proofDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        proofDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        var proof = DeviceIdentity.SignLockedConsole(deviceKey, challenge, VerifiedFingerprint);
        await Wire.Write(Control, new(FullControlProtocol.LockedConsoleProof, Data: proof), proofDeadline.Token);
        return await new AdmissionFeedback(Control, RequestAdmissionFeedback).Read(ct);
    }

    internal static (bool Ice, bool Repair) ValidateVideoRecovery(Packet approval,
        bool requestIce, bool requestRepair, int recoveryMarkers, int repairs, bool relay = false)
    {
        bool ice = recoveryMarkers == 1;
        if (recoveryMarkers > 1 || ice && (!requestIce || approval.QuicPort != 0 ||
            approval.IceVideo is not null || approval.QuicRecovery is not null))
            throw new AuthenticationException("Invalid ICE recovery negotiation");

        // Relay starts on TCP. Its validated ICE recovery marker reserves
        // repair for the subsequent datagram path without an initial port.
        if (repairs > 1 || repairs == 1 && (!requestRepair || approval.QuicPort == 0 && approval.QuicRecovery != true && !ice && !relay))
            throw new AuthenticationException("Invalid key frame repair negotiation");
        return (ice, repairs == 1);
    }

    internal string? PredictionRepairOffer => RequestPredictionRepair
        ? RequestStripedRepair ? DatagramVideoChannel.StripeCapability : DatagramVideoChannel.PredictionCapability
        : OfferH264444 || OfferHevc444 ? null : DatagramVideoChannel.StripedBudgetCapability(RequestPredictionParityBudgetPercent);

    internal (bool Enabled, bool Striped, int Budget) ValidatePredictionRepair(bool keyRepair, string[] capabilities)
    {
        string? granted = null;
        foreach (string capability in capabilities)
        {
            if (!DatagramVideoChannel.IsPredictionCapability(capability)) continue;
            if (!keyRepair || granted is not null || capability != PredictionRepairOffer)
                throw new AuthenticationException("Invalid prediction parity negotiation");
            granted = capability;
        }
        if (granted is null) return default;
        return (true, granted != DatagramVideoChannel.PredictionCapability,
            DatagramVideoChannel.ParseStripedBudgetCapability(granted));
    }

    private NegotiatedApproval ValidateApproval(
        Packet approval, string? userName, ECDsa? deviceKey, bool deviceChallenged, bool lockedConsole,
        string[] requestedFeatures, bool requestRepair, bool requestIceRefresh, bool requestRelayRecovery, bool requestIceRecovery,
        bool requestIceAfterTcpReconnect, string? opusOffer, bool requestAudioRecovery, bool requestAudioDatagrams,
        bool requestFileRecovery, bool requestQuicControl, bool requestDirectTcp, bool requestDirectControl,
        bool requestVideoStandbyKeepAlive, bool requestRebind, bool requestRgbTiles, bool requestRgbDelta,
        bool requestChromaSixThreads, bool requestChromaShortGop, bool requestRecoveredQuicControl, bool requestHevc, bool requestAv1,
        bool requestResume, NetworkMode? requestedNetwork, bool requestQuicRecovery, bool requestDirectAfterTcpReconnect,
        bool requestIce, out bool richClipboard, out bool sound)
    {
        if (approval == new Packet(FullControlProtocol.PasswordRejected)) throw new PasswordLoginRejectedException();
        switch (lockedConsole)
        {
            case true when approval == new Packet(FullControlProtocol.LockedConsoleUnsupported):
                throw new HostAdmissionException(FullControlProtocol.LockedConsoleUnsupported);
            case true when approval == new Packet(FullControlProtocol.LockedConsoleOccupied):
                throw new HostAdmissionException(FullControlProtocol.LockedConsoleOccupied);
        }

        if (approval.Kind is FullControlProtocol.UpdateRequired or FullControlProtocol.InvalidAddressPolicy or VideoSettingsProtocol.PolicyUnavailableKind or TotpExchange.Rejected
            or "admission-busy-v5" or "admission-pending-v5" or "admission-rate-limited-v5" or "admission-stale-v5"
            or "admission-desktop-unavailable-v5" or "admission-rdp-taken-over-v1" or "admission-rdp-takeover-failed-v1")
        {
            if (approval != new Packet(approval.Kind)) throw new InvalidDataException("Invalid admission status");
            throw new HostAdmissionException(approval.Kind);
        }
        if (approval == new Packet("denied-v2")) throw new HostConsentRejectedException();
        if (approval == new Packet(FullControlProtocol.InputUnavailable)) throw new FullControlInputUnavailableException();
        if (approval.Kind != FullControlProtocol.Approved || approval.Text is null || approval.Capabilities is not { Length: > 0 })
            throw new AuthenticationException("Host approval/capabilities missing");
        if (approval.VideoVersion != VideoSettingsProtocol.Version)
            throw new HostAdmissionException(FullControlProtocol.UpdateRequired);

        FullControlProtocol.RequireCurrent(approval, lockedConsole);
        if (approval.LockedConsoleSas && !lockedConsole)
            throw new AuthenticationException("Unsolicited locked console secure attention");
        if (ResumeSignInGrant is { } requestedGrant)
        {
            if (lockedConsole || !deviceChallenged || approval.SignInGrant != requestedGrant)
                throw new AuthenticationException("Host did not confirm the sign-in handoff");
        }
        else if (approval.SignInGrant is { } grant)
        {
            if (DirectControlEndpoint is null && ActiveTransport is DeviceRelayTransport relay &&
                relay.Target.MatchesFingerprint(VerifiedFingerprint))
                SignInRelay = relay.Target;
            if (!lockedConsole || approval.LockedConsoleSas || DirectControlEndpoint is null && SignInRelay is null)
                throw new AuthenticationException("Unexpected sign-in approval");
            SignInGrant = grant;
            EndAfterSignIn = approval.EndAfterSignIn;
        }
        SupportsLockedConsoleSas = approval.LockedConsoleSas;

        var counts = new Dictionary<string, int>(approval.Capabilities.Length, StringComparer.Ordinal);
        var audioFormatMarkers = new List<string>(2);
        var acceptedCodecList = new List<string>(4);
        foreach (string cap in approval.Capabilities)
        {
            counts.TryGetValue(cap, out int current);
            counts[cap] = current + 1;
            if (SystemAudioFormat.IsOpusOffer(cap)) audioFormatMarkers.Add(cap);
            else if (!NonVideoCodecCapabilities.Contains(cap)) acceptedCodecList.Add(cap);
        }
        int Count(string key) => counts.GetValueOrDefault(key);

        if (Count(MediaLatency.Capability) > 1) throw new AuthenticationException("Duplicate media clock");
        SupportsMediaClock = Count(MediaLatency.Capability) == 1;
        int progress = Count(RelayVideoBudget.Progress);
        if (progress > 1 || progress == 1 && (!RelayBootstrap || ActiveTransport is not DeviceRelayTransport))
            throw new AuthenticationException("Invalid Relay progress negotiation");
        SupportsRelayProgress = progress == 1;

        int pauseMarkers = Count(VideoPauseProtocol.Capability);
        if (pauseMarkers > 1 || pauseMarkers == 1 && !RequestVideoPause)
            throw new AuthenticationException("Invalid video pause negotiation");
        SupportsVideoPause = pauseMarkers == 1;

        int wallpaperMarkers = Count(WallpaperThumbnailProtocol.Capability);
        if (wallpaperMarkers > 1 || wallpaperMarkers == 1 && !RequestWallpaperThumbnail)
            throw new AuthenticationException("Invalid wallpaper thumbnail negotiation");
        SupportsWallpaperThumbnail = wallpaperMarkers == 1;

        int textInjectionMarkers = Count(TextInjectionProtocol.Capability);
        if (textInjectionMarkers > 1 || textInjectionMarkers == 1 && (!RequestTextInjectionPolicy || lockedConsole))
            throw new AuthenticationException("Invalid text injection policy negotiation");
        SupportsTextInjectionPolicy = textInjectionMarkers == 1;
        int results = Count(TextInjectionProtocol.ResultCapability);
        if (results > 1 || results == 1 && !SupportsTextInjectionPolicy)
            throw new AuthenticationException("Unexpected text injection results");
        SupportsTextInjectionResults = results == 1;
        int writes = Count(ClipboardContentWire.TextWriteCapability);
        if (writes > 1 || writes == 1 && (!RequestClipboardTextWrite || lockedConsole ||
            approval.Features?.Contains(SessionCapabilities.ClipboardText) != true))
            throw new AuthenticationException("Unexpected clipboard write permission");
        SupportsClipboardTextWrite = writes == 1;

        int refreshMarkers = Count(IceVideoProtocol.RefreshCapability);
        bool iceRefresh = refreshMarkers == 1;
        if (refreshMarkers > 1 || iceRefresh && (!requestIceRefresh || approval.IceVideo != true))
            throw new AuthenticationException("Invalid ICE refresh negotiation");

        int relayMarkers = Count(QuicRecoveryProtocol.RelayCapability);
        if (relayMarkers > 1 || relayMarkers == 1 && (!requestRelayRecovery || lockedConsole))
            throw new AuthenticationException("Invalid Relay video negotiation");
        _supportsRelayRecovery = relayMarkers == 1;
        (_supportsIceRecovery, KeyFrameRepair) = ValidateVideoRecovery(approval,
            requestIceRecovery || requestIceAfterTcpReconnect, requestRepair,
            Count(QuicRecoveryProtocol.IceCapability), Count(DatagramVideoChannel.RepairCapability), _supportsRelayRecovery);
        (PredictionRepair, StripedRepair, PredictionParityBudgetPercent) =
            ValidatePredictionRepair(KeyFrameRepair, approval.Capabilities);

        if (audioFormatMarkers.Count > 1 || audioFormatMarkers.Count == 1 &&
            (audioFormatMarkers[0] != opusOffer || approval.AudioTicket is null ||
             approval.Features?.Contains(SessionCapabilities.SystemAudio) != true))
            throw new AuthenticationException("Invalid system audio format negotiation");
        SystemAudioOpusBitrate = SystemAudioFormat.ParseBitrate(audioFormatMarkers.Count == 1 ? audioFormatMarkers[0] : null);

        int audioRecoveryMarkers = Count(AudioRecoveryProtocol.Capability);
        if (audioRecoveryMarkers > 1 || audioRecoveryMarkers != 0 && (!requestAudioRecovery || approval.AudioTicket is null))
            throw new AuthenticationException("Invalid audio recovery negotiation");
        SupportsAudioRecovery = audioRecoveryMarkers == 1;

        int datagramAudioMarkers = Count(OpusAudioDatagrams.Capability);
        if (datagramAudioMarkers > 1 || datagramAudioMarkers == 1 &&
            (!requestAudioDatagrams || !SupportsAudioRecovery || SystemAudioOpusBitrate == 0 ||
             approval.QuicPort == 0 && approval.QuicRecovery != true && !_supportsIceRecovery))
            throw new AuthenticationException("Invalid audio datagram negotiation");
        _negotiatedAudioDatagrams = datagramAudioMarkers == 1;

        int fileRecoveryMarkers = Count(FileRecoveryProtocol.Capability);
        if (fileRecoveryMarkers > 1 || fileRecoveryMarkers == 1 && (!requestFileRecovery || !approval.FileResume || approval.DataTicket is null))
            throw new AuthenticationException("Invalid file recovery negotiation");
        SupportsFileRecovery = fileRecoveryMarkers == 1;
        int durableMarkers = Count(FileDataProtocol.DurableCapability);
        if (durableMarkers > 1 || durableMarkers == 1 && (!RequestDurableUpload || !approval.FileResume || approval.DataTicket is null))
            throw new AuthenticationException("Invalid durable upload negotiation");
        SupportsDurableUpload = durableMarkers == 1;
        int downloadMarkers = Count(FileDataProtocol.DownloadCapability);
        if (downloadMarkers > 1 || downloadMarkers == 1 && (!RequestClipboardDownload || !SupportsDurableUpload ||
            RequestClipboardPull || approval.Features?.Contains(SessionCapabilities.ClipboardFiles) != true))
            throw new AuthenticationException("Invalid clipboard download negotiation");
        SupportsClipboardDownload = downloadMarkers == 1;
        int browseMarkers = Count(FileDataProtocol.BrowseCapability);
        if (browseMarkers > 1 || browseMarkers == 1 && (!RequestTransferBrowse || !SupportsClipboardDownload))
            throw new AuthenticationException("Invalid transfer folder negotiation");
        SupportsTransferBrowse = browseMarkers == 1;
        int sendMarkers = Count(SendToProtocol.Capability);
        if (sendMarkers > 1 || sendMarkers == 1 && (!RequestSendTo || !SupportsClipboardDownload))
            throw new AuthenticationException("Invalid Send To negotiation");
        SupportsSendTo = sendMarkers == 1;

        int controlFallbackMarkers = Count(ControlFallbackChannel.Capability);
        if (controlFallbackMarkers > 1 || controlFallbackMarkers == 1 && (!RequestControlFallback || !requestQuicControl))
            throw new AuthenticationException("Invalid control fallback negotiation");

        int controlKeepAliveMarkers = Count(ControlFallbackChannel.KeepAliveCapability);
        if (controlKeepAliveMarkers > 1 || controlKeepAliveMarkers == 1 && controlFallbackMarkers != 1)
            throw new AuthenticationException("Invalid standby control keepalive negotiation");

        int tcpFallbackMarkers = Count(TcpVideoFallbackProtocol.Capability);
        if (tcpFallbackMarkers > 1 || tcpFallbackMarkers == 1 && (!requestDirectTcp || approval.DirectTcp != true))
            throw new AuthenticationException("Invalid TCP video fallback negotiation");

        int directControlMarkers = Count(DirectControlMigration.Capability);
        if (directControlMarkers > 1 || directControlMarkers == 1 && (!requestDirectControl || approval.DirectTcp != true))
            throw new AuthenticationException("Invalid direct control migration negotiation");

        int tcpKeepAliveMarkers = Count(TcpVideoFallbackProtocol.KeepAliveCapability);
        if (tcpKeepAliveMarkers > 1 || tcpKeepAliveMarkers == 1 && (!requestVideoStandbyKeepAlive ||
            tcpFallbackMarkers != 1 && !_supportsIceRecovery && !_supportsRelayRecovery && approval.QuicRecovery != true &&
            (requestedNetwork != NetworkMode.Auto || approval.QuicPort == 0)))
            throw new AuthenticationException("Invalid TCP video standby keepalive negotiation");

        int rebindMarkers = Count(TcpVideoRebindProtocol.Capability);
        if (rebindMarkers > 1 || rebindMarkers == 1 && (!requestRebind || approval.QuicPort != 0))
            throw new AuthenticationException("Invalid video replacement negotiation");

        int rgbTileMarkers = Count(LosslessRgbTiles.Capability);
        if (rgbTileMarkers > 1 || rgbTileMarkers == 1 && !requestRgbTiles)
            throw new AuthenticationException("Invalid RGB tile negotiation");
        SupportsLosslessRgbTiles = rgbTileMarkers == 1;

        int rgbDeltaMarkers = Count(LosslessRgbDelta.Capability);
        if (rgbDeltaMarkers > 1 || rgbDeltaMarkers == 1 && (!requestRgbDelta || !SupportsLosslessRgbTiles))
            throw new AuthenticationException("Invalid RGB delta negotiation");
        SupportsLosslessRgbDelta = rgbDeltaMarkers == 1;

        int chromaSixThreadMarkers = Count(MediaProtocol.H264444SixThreads);
        if (chromaSixThreadMarkers > 1 || chromaSixThreadMarkers == 1 &&
            (!requestChromaSixThreads || Count("h264-444") == 0))
            throw new AuthenticationException("Invalid H.264 4:4:4 thread negotiation");
        SupportsH264444SixThreads = chromaSixThreadMarkers == 1;

        int chromaGopMarkers = Count(MediaProtocol.H264444ShortGop);
        if (chromaGopMarkers > 1 || chromaGopMarkers == 1 &&
            (!requestChromaShortGop || approval.QuicPort != 0 || Count("h264-444") == 0))
            throw new AuthenticationException("Invalid H.264 4:4:4 short GOP negotiation");
        SupportsH264444ShortGop = chromaGopMarkers == 1;

        int recoveredControlMarkers = Count(QuicRecoveryProtocol.ControlCapability);
        if (recoveredControlMarkers > 1 || recoveredControlMarkers == 1 && (!requestRecoveredQuicControl || approval.QuicRecovery != true))
            throw new AuthenticationException("Invalid QUIC control recovery negotiation");

        string[] acceptedCodecs = acceptedCodecList.ToArray();
        if (approval.HevcHdr && (!OfferHevcHdr || OfferHybridTextRefinement || !requestHevc || !acceptedCodecs.Contains(MediaProtocol.Hevc)))
            throw new AuthenticationException("Unrequested HEVC HDR format");
        HevcHdrNegotiated = approval.HevcHdr;
        if (acceptedCodecs.Contains(MediaProtocol.Hevc) && (!requestHevc || !acceptedCodecs.Contains("h264")))
            throw new InvalidDataException("Invalid HEVC negotiation");
        if (acceptedCodecs.Contains(MediaProtocol.Av1) && (!requestAv1 || !acceptedCodecs.Contains("h264")))
            throw new InvalidDataException("Invalid AV1 negotiation");
        if (acceptedCodecs.Length == 0) throw new InvalidDataException("Host video codecs are missing");
        if (DeflateOnly && (acceptedCodecs is not ["deflate"] || approval.VideoScaling is not null ||
            approval.VideoSettings?.MaximumHeight is not null))
            throw new InvalidDataException("Host did not accept original-size RGB lossless video");
        if (H264Only && !(AllowSignInDeflate && SignInGrant.HasValue && acceptedCodecs is ["deflate"]) &&
            acceptedCodecs.Where(static codec => codec is not (MediaProtocol.Hevc or MediaProtocol.Av1)).ToArray() is not ["h264"])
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

        if (approval.Input is not null || approval.InputVersion is not (0 or InputProtocol.Version) ||
            approval.InputVersion != 0 && approval.InputVersion != RequestedInputVersion)
            throw new AuthenticationException("Unrequested/invalid input version");
        if (deviceKey is not null && (!deviceChallenged || approval.InputVersion != InputProtocol.Version))
            throw new AuthenticationException("Incomplete full-control handshake");
        InputVersion = approval.InputVersion;

        if (!DisplayProtocol.Supported(approval.DisplayVersion) ||
            approval.DisplayVersion != 0 && (approval.DisplayVersion > RequestedDisplayVersion || InputVersion != InputProtocol.Version) ||
            approval.DisplayId is not null || approval.DisplayGeneration != 0 ||
            approval.DisplayVersion == 0 && approval.DisplayState is not null ||
            approval.DisplayVersion != 0 && approval.DisplayState is null)
            throw new AuthenticationException("Unrequested or invalid display negotiation");
        DisplayVersion = approval.DisplayVersion;
        DisplayState = approval.DisplayState is null ? null : DisplayProtocol.Validate(approval.DisplayState);
        if (DisplayVersion == DisplayProtocol.TopologyVersion && !DisplayTopologyAuthorization.CanTrack(DisplayState!))
            throw new AuthenticationException("Display topology identity unavailable");
        if (DisplayState is not null && DisplayState.Generation != 1)
            throw new AuthenticationException("Invalid initial display generation");

        Capabilities = acceptedCodecs;
        Features = SessionCapabilities.ValidateGrant(requestedFeatures, approval.Features);
        if (!VideoSettingsProtocol.Supported(approval.VideoVersion) ||
            approval.VideoVersion != 0 && approval.VideoVersion != RequestedVideoVersion ||
            approval.VideoVersion == 0 && approval.VideoSettings is not null ||
            approval.VideoVersion != 0 && approval.VideoSettings is null)
            throw new AuthenticationException("Unrequested or invalid video configuration negotiation");
        if (approval.VideoScaling is not null && (approval.VideoScaling != true || !RequestVideoScaling ||
            lockedConsole || approval.VideoVersion != VideoSettingsProtocol.Version || approval.DisplayVersion != DisplayProtocol.TopologyVersion) ||
            approval.VideoSettings?.MaximumHeight is not null && approval.VideoScaling != true)
            throw new AuthenticationException("Unrequested or invalid video scaling capability");
        SupportsVideoScaling = approval.VideoScaling == true;
        VideoVersion = approval.VideoVersion;
        VideoSettings = approval.VideoSettings is { } settings ? VideoSettingsProtocol.Validate(settings) : null;
        if (VideoSettings is not null && VideoSettings.Generation != 1 ||
            !VideoPolicy.ValidLimits(approval.VideoLimits, VideoSettings) || approval.VideoProfile is not null ||
            approval.RequestEncoderStatus || approval.EncoderStatus is not null)
            throw new AuthenticationException("Invalid initial video settings");
        if (initialOffer is { } requestedInitial && VideoSettings is { } initial &&
            !VideoPolicy.ValidGrant(requestedInitial, initial, approval.VideoLimits, SupportsVideoScaling))
            throw new AuthenticationException("Initial video settings exceed the request or contain inconsistent policy limits");
        VideoLimits = approval.VideoLimits;

        if (approval.FileResume && (!requestResume || !Features.Contains(SessionCapabilities.FileTransfer) ||
            approval.FileScope is not { Length: 32 } || !Guid.TryParseExact(approval.FileScope, "N", out _)) ||
            !approval.FileResume && approval.FileScope is not null)
            throw new AuthenticationException("Unrequested/invalid file resume scope");
        SupportsFileResume = approval.FileResume;
        FileScope = approval.FileScope;

        if (Capabilities.Any(c => c is not ("h264" or "deflate") && !(OfferH264444 && c == "h264-444") &&
            !(OfferHevc444 && c == MediaProtocol.Hevc444) && !(OfferHybridTextRefinement && c == MediaProtocol.HybridTextRefinement) &&
            !(requestHevc && c == MediaProtocol.Hevc) && !(requestAv1 && c == MediaProtocol.Av1)))
            throw new InvalidDataException("Unknown negotiated capability");
        if (approval.Text is not { Length: 64 } || !approval.Text.All(char.IsAsciiHexDigit) ||
            (lockedConsole ? approval.DataTicket is not null :
                approval.DataTicket is not { Length: 64 } || !approval.DataTicket.All(char.IsAsciiHexDigit) || approval.DataTicket == approval.Text))
            throw new AuthenticationException("Missing or invalid session binding tickets");
        DiagnosticSessionId = CursorDiagnostics.SessionId(approval.Text);

        richClipboard = SessionCapabilities.RichClipboard(Features);
        sound = Features.Contains(SessionCapabilities.SystemAudio);
        if (sound ? (approval.AudioTicket is not { Length: 64 } || !approval.AudioTicket.All(char.IsAsciiHexDigit) ||
            approval.AudioTicket == approval.Text || approval.AudioTicket == approval.DataTicket || approval.AudioTicket == approval.ClipboardTicket)
            : approval.AudioTicket is not null)
            throw new AuthenticationException("Missing/unsolicited audio binding ticket");
        if (richClipboard ? (approval.ClipboardTicket is not { Length: 64 } || !approval.ClipboardTicket.All(char.IsAsciiHexDigit) ||
            approval.ClipboardTicket == approval.Text || approval.ClipboardTicket == approval.DataTicket)
            : approval.ClipboardTicket is not null)
            throw new AuthenticationException("Missing/unsolicited clipboard binding ticket");

        PhaseChanged?.Invoke(ConnectionPhase.Negotiating);
        if (approval.Network is not null || approval.DeviceKey is not null || approval.QuicSend is not null ||
            (approval.QuicPort == 0) != (approval.QuicTicket is null) || approval.QuicPort is < 0 or > 65535 ||
            approval.QuicPort != 0 && (requestedNetwork is null || approval.QuicTicket is not { Length: 64 } ||
             !approval.QuicTicket.All(char.IsAsciiHexDigit) ||
             approval.QuicTicket == approval.Text || approval.QuicTicket == approval.DataTicket ||
             approval.QuicTicket == approval.ClipboardTicket || approval.QuicTicket == approval.AudioTicket))
            throw new AuthenticationException("Invalid QUIC media offer");
        if (approval.QuicRecovery is not null && (approval.QuicRecovery != true || !(requestQuicRecovery || requestDirectAfterTcpReconnect)))
            throw new AuthenticationException("Unsolicited or invalid QUIC recovery capability");
        if (approval.QuicFile is not null || approval.QuicAttachments is not null || approval.QuicControl is not null ||
            approval.IceVideo is not null && (approval.IceVideo != true || !requestIce || approval.QuicPort == 0))
            throw new AuthenticationException("Invalid ICE video offer");
        SupportsQuicRecovery = approval.QuicRecovery == true || _supportsIceRecovery || _supportsRelayRecovery;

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
             pullTicket == approval.Text || pullTicket == approval.DataTicket || pullTicket == approval.ClipboardTicket ||
             pullTicket == approval.AudioTicket || pullTicket == approval.QuicTicket))
            throw new AuthenticationException("Invalid clipboard pull binding ticket");

        if (approval.DirectTcp is not null && (approval.DirectTcp != true || !requestDirectTcp))
            throw new AuthenticationException("Unexpected direct TCP capability");

        return new NegotiatedApproval(
            IceRefresh: iceRefresh,
            DatagramAudio: datagramAudioMarkers == 1,
            ControlFallback: controlFallbackMarkers == 1,
            ControlKeepAlive: controlKeepAliveMarkers == 1,
            TcpFallback: tcpFallbackMarkers == 1,
            DirectControl: directControlMarkers == 1,
            TcpKeepAlive: tcpKeepAliveMarkers == 1,
            Rebind: rebindMarkers == 1,
            RecoveredControl: recoveredControlMarkers == 1);
    }
}
