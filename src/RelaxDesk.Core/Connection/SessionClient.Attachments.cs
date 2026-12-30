using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Connection;

public sealed partial class SessionClient
{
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

    public async Task<DisplayVideoSession.Attachment> AttachDisplayVideo(Packet request, Packet offer,
        DisplayWindowRegion region, DisplayVideoSession scope, CancellationToken cancellation)
    {
        if (!DisplayVideoChannel.MatchesOffer(offer, request, region))
            throw new AuthenticationException("Display video offer does not match the pending request");
        if (DirectControlEndpoint is not { } endpoint || !DeviceDirectoryProtocol.IsHash(VerifiedFingerprint))
            throw new IOException("Display video requires a verified direct Host endpoint");
        using var deadline = LinkLifetime(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var path = await PinnedControlCandidates.Probe([endpoint], VerifiedFingerprint, deadline.Token, preference: AddressPreference)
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
            return (await PinnedControlCandidates.Probe([endpoint], VerifiedFingerprint, cancellation, preference: AddressPreference))?.Stream;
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
            var connection = await OpenTransport(ActiveTransport, _clipboardHost, _clipboardPort, SessionStreamKind.ClipboardRecovery, deadline.Token);
            tls = new SslStream(connection.Stream, false, (_, cert, _, _) =>
                cert?.GetCertHashString(HashAlgorithmName.SHA256) == VerifiedFingerprint);
        }
        try
        {
            if (direct is null)
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "RelaxDesk",
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, deadline.Token);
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

    private async Task<IPEndPoint?> EstablishMediaAndAttachmentsAsync(
        Packet approval,
        NegotiatedApproval flags,
        string expected,
        bool lockedConsole,
        bool richClipboard,
        bool sound,
        bool requestIce,
        IIceVideoPath? initialIce,
        NetworkMode? requestedNetwork,
        bool requestQuicFile,
        bool requestQuicAttachments,
        bool requestQuicControl,
        Func<SessionStreamKind, string, bool, CancellationToken?, Stream?, ISessionTransport?, Task<SslStream>> openStream,
        CancellationToken ct)
    {
        using var directTcpStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var directTcp = approval.DirectTcp == true
            ? ProbeDirectTcpAsync(await DirectTcpCandidates.Receive(Control, ct), expected, directTcpStop.Token)
            : Task.FromResult<DirectTcpCandidates.VerifiedPath?>(null);

        bool tryQuicFile = false, tryQuicAttachments = false, tryQuicControl = false;
        if (approval.QuicPort != 0)
        {
            int budget = 0;
            IQuicDatagrams? candidate = null;
            bool direct = !requestIce || approval.IceVideo == true &&
                await IceVideoProtocol.Exchange(Control, initialIce!, ct, message => ReportIce(message, 0), refresh: flags.IceRefresh);
            try
            {
                if (direct) (candidate, budget) = await ProbeQuicMedia(approval.QuicPort, approval.QuicTicket!, ct);
                else
                {
                    VideoFallback = "ice-direct-unavailable";
                    ReportIce("ice_fallback reason=nomination_unavailable", 0);
                }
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
                if (requestIce) ReportIce("ice_fallback reason=quic_binding_failed", 0);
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
                    if (flags.DatagramAudio && OpusAudioDatagrams.CanCarry(budget, SystemAudioOpusBitrate))
                        _audioDatagrams = _audioDatagramRoot = new(candidate, budget, approval.AudioTicket!);
                    var receiveVideo = AudioDatagrams is { } datagramAudio
                        ? datagramAudio.ReceiveVideo : (Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>>)candidate.ReceiveAsync;
                    if (TestVideoReceive is not null) receiveVideo = TestVideoReceive(budget, receiveVideo);
                    Video = _datagramVideo = new DatagramVideoChannel(budget, candidate.SendAsync, receiveVideo,
                        DisplayVersion != 0, VideoVersion != 0, detectSilence: true,
                        missingTailDetected: () => MissingVideoTailDetected?.Invoke(), udpOnly: Network == NetworkMode.Udp,
                        recoveryDiagnostic: VideoReceiveDiagnostic)
                    {
                        TrackAvcKeyProgress = TrackAvcKeyProgress,
                        LargeFrameLost = OnLargeFrameLost, KeyFrameRepair = KeyFrameRepair, ReorderBudget = ReorderBudget,
                        AdaptiveReorder = AdaptiveReorder,
                        StripedRepair = StripedRepair,
                        PredictionRepair = PredictionRepair, PredictionRepaired = PredictionRepaired
                    };
                    candidate = null;
                }
            }
            finally { candidate?.Dispose(); }
            if (budget == 0 && requestIce) CloseQuic();
        }
        else if (requestedNetwork == NetworkMode.Udp) throw new UdpMediaUnavailableException(UdpMediaFailure.HostUnavailable);
        else if (Network == NetworkMode.Auto)
            VideoFallback = _supportsRelayRecovery || _supportsIceRecovery ? null : requestedNetwork is null ? "udp-local-unavailable" : "udp-not-offered";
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
            Media = (standby ? null : directMedia) ?? await openStream(SessionStreamKind.Video, "media", false, null, null, null);
            _relayVideoStream = !_initialDirectTcpVideo && ActiveTransport is DeviceRelayTransport;
            await Wire.Write(Media, new Packet("media-v2", Text: approval.Text,
                Code: _supportsRelayRecovery && _relayVideoStream ? 1 : 0), ct);
            if ((await Wire.Read(Media, ct)).Kind != "media-approved-v2") throw new AuthenticationException("Media channel rejected");
            if (UsesDirectTcpVideo) approvedDirectEndpoint = _directVideoEndpoint = path!.Endpoint;
            if (approvedDirectEndpoint is { } verified)
                Volatile.Write(ref _verifiedAttachmentEndpoint, new ConnectionEndpoint(verified.Address.ToString(), verified.Port));
            var tcpVideo = new TcpTlsVideoChannel(Media, DisplayVersion != 0, VideoVersion != 0);
            var standbyWriter = flags.TcpKeepAlive && !_initialDirectTcpVideo && (standby || SupportsQuicRecovery)
                ? new TcpVideoStandbyWriter(Media) : null;
            CancellationToken audioDrainToken = _lifetime.Token;
            Video = standby || SupportsQuicRecovery
                ? new AutoFallbackVideoChannel(standby ? Video : null, tcpVideo, Media, () =>
                {
                    CloseRecoveredVideo();
                    if (!ControlUsesQuic && !FileUsesQuic && !ClipboardUsesQuic && !_clipboardPullUsesQuic && !AudioUsesQuic && _audioDatagramRoot is null)
                        CloseQuic();
                }, VideoPathChanged, SupportsQuicRecovery, standbyWriter: standbyWriter,
                    bootstrapStalled: VideoBootstrapStalled, requireStandby: _supportsRelayRecovery, diagnostic: VideoReceiveDiagnostic, udpReadStopped: () =>
                    {
                        if (_audioDatagramRoot is { } audio &&
                            Interlocked.Exchange(ref _audioDatagramDrainStarted, 1) == 0)
                            _ = audio.DrainAfterVideoFallback(audioDrainToken);
                    })
                : tcpVideo;
            if (flags.Rebind)
            {
                if (Video != tcpVideo || flags.TcpFallback) throw new InvalidDataException("Conflicting video recovery paths");
                _openReplacement = token => openStream(SessionStreamKind.Video, "media-rebind", false, token, null, null);
                Video = new ReplaceableTcpVideo(tcpVideo, Media.Dispose);
            }
            if (standbyWriter is not null) StartStandbyKeepAlive(standbyWriter);
            if (flags.TcpFallback)
                await NegotiateDirectTcpFallbackAsync(directMedia, tcpVideo, flags.TcpKeepAlive, openStream, ct);
        }

        async Task<SslStream> OpenBusinessAttachment(SessionStreamKind kind, string name, CancellationToken token)
        {
            var direct = await OpenVerifiedDirectAttachment(token);
            if (direct is null) return await openStream(kind, name, false, token, null, null);
            RetainStream(direct);
            switch (kind)
            {
                case SessionStreamKind.File: FileUsesDirectTcp = true; break;
                case SessionStreamKind.Clipboard: Volatile.Write(ref _clipboardOnDirectTcp, 1); break;
                case SessionStreamKind.Audio: AudioUsesDirectTcp = true; break;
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
                return await openStream(kind, name, false, deadline, carrier, null);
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

        if (richClipboard)
        {
            ClipboardData = tryQuicAttachments ? await SelectQuicAttachment(SessionStreamKind.Clipboard, "clipboard", "clipboard") : null;
            ClipboardUsesQuic = ClipboardData is not null;
            ClipboardData ??= await OpenBusinessAttachment(SessionStreamKind.Clipboard, "clipboard", ct);
            await Wire.Write(ClipboardData, new("clipboard-v2", Text: approval.ClipboardTicket), ct);
            if (await Wire.Read(ClipboardData, ct, 8 * 1024) != new Packet("clipboard-approved-v2"))
                throw new AuthenticationException("Clipboard data channel rejected");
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
        if (sound)
        {
            if (tryQuicAttachments) AudioData = await SelectQuicAttachment(SessionStreamKind.Audio, "audio", "audio");
            AudioUsesQuic = AudioData is not null;
            using var audioAttach = CancellationTokenSource.CreateLinkedTokenSource(ct);
            audioAttach.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                AudioData ??= await OpenBusinessAttachment(SessionStreamKind.Audio, "audio", audioAttach.Token);
                await Wire.Write(AudioData, new("audio-v2", Text: approval.AudioTicket), audioAttach.Token);
                if (await Wire.Read(AudioData, audioAttach.Token, 8 * 1024) != new Packet("audio-approved-v2"))
                    throw new AuthenticationException("Audio binding rejected");
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or AuthenticationException or OperationCanceledException or SocketException)
            {
                AudioData?.Dispose(); AudioData = null;
                AudioUsesQuic = false;
                AudioDatagrams?.Retire();
                _audioDatagrams = _audioDatagramRoot = null;
                AudioFailure = e.GetType().Name;
            }
        }
        if (tryQuicControl && await SelectQuicAttachment(SessionStreamKind.Control, "session-control", "control") is { } quicControl)
        {
            if (flags.ControlFallback)
            {
                _standbyControl = Control;
                _controlFallback = new(new TrafficAccountingStream(quicControl, sharedCounters: ControlTrafficCounters),
                    new TrafficAccountingStream(_standbyControl, sharedCounters: ControlTrafficCounters),
                    host: false, _lifetime.Token, afterCommit: ControlFallbackCommitted, keepStandbyAlive: flags.ControlKeepAlive);
            }
            Control = quicControl;
            _quicControlSelected = true;
        }
        if (flags.RecoveredControl)
        {
            _openRecoveryControl = async (streams, deadline) => await openStream(SessionStreamKind.Control, "recovered-control",
                false, deadline, await streams.OpenReliableStream(deadline, QuicAttachment.ControlPriority), null);
            _quicRecoveryControl = new(new TrafficAccountingStream(_standbyControl ?? Control, leaveOpen: true, sharedCounters: ControlTrafficCounters),
                null, host: false, _lifetime.Token, pathChanged: ControlFallbackCommitted, preserveInputOnPromotion: true,
                promotionCommitted: () =>
                {
                    IceRecoveryDiagnostic?.Invoke("quic_control_recovery result=committed");
                    if (ReadConfirmedPaths() is { } confirmed)
                        RouteStep($"confirmed video_path={confirmed.Video} control_path={confirmed.Control} reason=control_committed");
                },
                initialChannel: _controlFallback);
        }
        if (flags.DirectControl && !ControlUsesQuic)
        {
            await Wire.Write(Control, new(DirectControlMigration.SelectKind, Width: _initialDirectTcpVideo ? 1 : 0), ct);
            if (_initialDirectTcpVideo)
            {
                _trackedRelayControl = new TrafficAccountingStream(Control, leaveOpen: true, sharedCounters: ControlTrafficCounters);
                _prepareDirectControl = PrepareDirectControlAsync(_lifetime.Token);
            }
        }
        if (SupportsMicrophone)
            Volatile.Write(ref _openMicrophone, token => openStream(SessionStreamKind.Microphone, "microphone", false, token, null, null));
        if (SupportsAudioRecovery)
            _openAudioRecovery = token => openStream(SessionStreamKind.AudioRecovery, "audio-recovery", false, token, null, null);
        if (SupportsFileRecovery)
            _openFileRecovery = token => openStream(SessionStreamKind.FileRecovery, "file-recovery", false, token, null, null);
        return approvedDirectEndpoint;
    }

    private async Task<DirectTcpCandidates.VerifiedPath?> ProbeDirectTcpAsync(IPEndPoint[] endpoints, string expected, CancellationToken stop)
    {
        DirectTcpCandidates.VerifiedPath? path;
        try { path = await DirectTcpCandidates.Probe(endpoints, expected, stop, AllowLoopbackDirectCandidatesForTests, AddressPreference); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
        if (path is null) return null;
        lock (_ownedStreams)
        {
            if (_disposed) { path.Stream.Dispose(); return null; }
            _ownedStreams.Add(path.Stream);
        }
        return path;
    }

    private async Task NegotiateDirectTcpFallbackAsync(
        SslStream? directMedia,
        TcpTlsVideoChannel tcpVideo,
        bool keepAlive,
        Func<SessionStreamKind, string, bool, CancellationToken?, Stream?, ISessionTransport?, Task<SslStream>> openStream,
        CancellationToken ct)
    {
        await Wire.Write(Control, new(TcpVideoFallbackProtocol.Select, Width: _initialDirectTcpVideo ? 1 : 0), ct);
        if (!_initialDirectTcpVideo) return;
        var offer = await Wire.Read(Control, ct, 2048);
        if (offer.Text is not { Length: 64 } fallbackTicket || !fallbackTicket.All(char.IsAsciiHexDigit) ||
            offer != new Packet(TcpVideoFallbackProtocol.Offer, Text: fallbackTicket))
            throw new AuthenticationException("Invalid TCP video fallback offer");
        using var fallbackDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        fallbackDeadline.CancelAfter(TcpVideoFallbackProtocol.ConnectLimit);
        SslStream? fallbackStream = null;
        try { fallbackStream = await openStream(SessionStreamKind.Video, "media-fallback", false, fallbackDeadline.Token, null, null); }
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
            _relayVideoStream = true;
            var relayVideo = new TcpTlsVideoChannel(Media, DisplayVersion != 0, VideoVersion != 0);
            var directFallbackWriter = keepAlive ? new TcpVideoStandbyWriter(Media) : null;
            Video = new AutoFallbackVideoChannel(tcpVideo, relayVideo, Media, () =>
            {
                if (UsesDirectTcpVideo) directMedia!.Dispose();
                else CloseRecoveredVideo();
            }, reason => VideoFallback = reason, allowRecovery: SupportsQuicRecovery, directTcpInitial: true,
                standbyWriter: directFallbackWriter, requireStandby: _supportsRelayRecovery, diagnostic: VideoReceiveDiagnostic);
            if (directFallbackWriter is not null) StartStandbyKeepAlive(directFallbackWriter);
        }
        await Wire.Write(Control, new(TcpVideoFallbackProtocol.Decision, Width: fallbackStream is null ? 0 : 1), ct);
    }

    private async Task PrepareDirectControlAsync(CancellationToken sessionToken)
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
            RetainStream(direct);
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
