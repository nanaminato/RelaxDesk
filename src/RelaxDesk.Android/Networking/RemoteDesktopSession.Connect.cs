using System.Diagnostics;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading.Channels;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Mobile.Media;

namespace RelaxDesk.Mobile;

internal sealed partial class RemoteDesktopSession
{
    private static async Task<GuestDirectTransport> ConnectGuest(DeviceRelayTarget target, string? stunHost, CancellationToken ct)
    {
        try
        {
            return await GuestDirectTransport.Connect(target, ct, MobileQuicDatagrams.Connect, stunHost);
        }
        catch (System.Net.WebSockets.WebSocketException error)
        {
            ct.ThrowIfCancellationRequested();
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Warn("RelaxDesk", $"guest_signaling_failed code={error.WebSocketErrorCode}");
            throw new GuestSignalingException(error);
        }
    }

    internal Guid? SignInGrant { get; private set; }
    internal bool EndAfterSignIn { get; private set; }
    internal ConnectionEndpoint? SignInEndpoint { get; private set; }
    internal DeviceRelayTarget? SignInRelay { get; private set; }
    internal Guid? ResumeSignInGrant { get; set; }

    public async Task RunAsync(
        string host,
        int port,
        string savedPin,
        string user,
        string password,
        Func<ECDsa> openKey,
        Func<string, CancellationToken, Task<bool>> confirmServer,
        Action<string>? onFingerprintVerified,
        CancellationToken ct,
        Func<CancellationToken, Task<bool>>? confirmTakeover = null,
        Func<CancellationToken, Task<bool>>? confirmRdpTakeover = null,
        bool reconnectOnly = false,
        DeviceRelayTarget? relayTarget = null,
        bool preferTcp = false,
        string? stunHost = null,
        Func<CancellationToken, Task<TotpAnswer?>>? requestTotp = null,
        IReadOnlyList<ConnectionEndpoint>? additionalDirectEndpoints = null,
        ApprovedDirectPathCache? directPathCache = null, Guid deviceProfileId = default,
        ConnectionPathPreference pathPreference = ConnectionPathPreference.Automatic,
        ConnectionEndpoint? requiredDirectEndpoint = null,
        IReadOnlyList<DeviceRelayTarget>? directoryAliases = null,
        bool allowLocalCandidates = true,
        NetworkMode videoTransport = NetworkMode.Auto, AddressFamilyPreference addressPreference = default)
    {
        host = host.Trim();
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
            throw new AuthenticationException("Invalid host or port.");

        ct.ThrowIfCancellationRequested();
        long attemptStarted = Stopwatch.GetTimestamp();
        string diagnosticId = Guid.NewGuid().ToString("N");
        if (DiagnosticLogPreference.Enabled)
            global::Android.Util.Log.Info("RelaxDesk", $"connect_start correlation_id={diagnosticId} reconnect={reconnectOnly}");
        StatusChanged?.Invoke(AndroidStrings.Get(ResumeSignInGrant.HasValue ? "status_signin" : "status_connecting_tls"));

        bool guestOnly = relayTarget is not null && pathPreference == ConnectionPathPreference.Automatic &&
            await DeviceDirectoryClient.RequiresDirect(relayTarget.Directory, AndroidDeviceKey.OpenViewer, ct);
        if (guestOnly && !MobileQuicDatagrams.ReliableStreamsAvailable)
            throw new RequiredConnectionPathUnavailableException(pathPreference);
        using var guest = guestOnly
            ? await ConnectGuest(relayTarget!, stunHost, ct) : null;
        using var relay = guestOnly || relayTarget is null ? null : new DeviceRelayTransport(relayTarget, directoryAliases) { OpenViewerKey = AndroidDeviceKey.OpenViewer };
        if (guestOnly)
        {
            pathPreference = ConnectionPathPreference.Automatic;
            additionalDirectEndpoints = [];
            directPathCache = null;
            videoTransport = NetworkMode.Tcp;
            allowLocalCandidates = false;
        }
        preferredTransport = videoTransport;
        AndroidVideoPreferences offeredPreferences;
        lock (videoSettingsLock) offeredPreferences = videoPreferences;

        long lastVideoSubmit = 0;
        using var client = CreateSessionClient(
            (ISessionTransport?)guest ?? relay, relayTarget, guestOnly ? AddressFamilyPreference.PreferIPv6 : addressPreference, pathPreference, requiredDirectEndpoint, additionalDirectEndpoints,
            directPathCache, deviceProfileId, preferTcp, reconnectOnly, allowLocalCandidates,
            videoTransport, stunHost, diagnosticId, offeredPreferences, openKey, requestTotp,
            () => Interlocked.Read(ref lastVideoSubmit));

        Latency = client.Latency;
        string connectStep = "control-tcp";
        ConfigureClientDiagnostics(client, diagnosticId, step => connectStep = step);

        await ConnectClientAsync(client, host, port, savedPin, user, password, confirmServer, onFingerprintVerified,
            reconnectOnly, confirmTakeover, confirmRdpTakeover, diagnosticId, () => connectStep, ct).ConfigureAwait(false);

        long connectedAt = Stopwatch.GetTimestamp();
        SignInGrant = client.SignInGrant;
        EndAfterSignIn = client.EndAfterSignIn;
        SignInEndpoint = client.DirectControlEndpoint;
        SignInRelay = client.SignInRelay;
        SupportsSecureAttention = client.SupportsLockedConsoleSas;
        SupportsTextInjectionPolicy = client.SupportsTextInjectionPolicy;
        SupportsVideoScaling = client.SupportsVideoScaling;
        Volatile.Write(ref supportsVideoPause, client.SupportsVideoPause ? 1 : 0);
        if (client.SupportsVideoPause && Volatile.Read(ref videoPaused) != 0)
            controlQueue.TryWrite(VideoPauseProtocol.Change(Interlocked.Increment(ref sequence), true));
        if (client.SupportsWallpaperThumbnail && RequestWallpaperThumbnail)
            controlQueue.TryWrite(WallpaperThumbnailProtocol.Request(Interlocked.Increment(ref sequence), KnownWallpaperSha256));
        if (!string.IsNullOrEmpty(client.VerifiedFingerprint))
            onFingerprintVerified?.Invoke(client.VerifiedFingerprint);

        RequiresTcpRecovery = client.RequiresTcpRecovery;
        var initialDisplay = client.DisplayState ?? throw new InvalidDataException("Missing approved display.");
        if (DiagnosticLogPreference.Enabled)
            global::Android.Util.Log.Info("RelaxDesk", $"Session connected: displayGen={initialDisplay.Generation}, videoGen={client.VideoSettings?.Generation}, transport={client.Video.TransportName}, control_transport={(client.ControlUsesQuic ? "QUIC" : "TCP/TLS")}, ice={client.UsesIceVideo}, direct_tcp_video={client.UsesDirectTcpVideo}, fallback={client.VideoFallback ?? "none"} file_quic={client.FileUsesQuic} clipboard_quic={client.ClipboardUsesQuic} opus_local={client.SupportsSystemOpus} audio_quality={AudioQuality} key_repair={client.KeyFrameRepair}");

        var displaySession = new AndroidDisplaySession(initialDisplay, client.DisplayVersion == DisplayProtocol.TopologyVersion,
            packet => { if (!controlQueue.TryWrite(packet)) throw new IOException("Control queue full"); });
        hostDisplay = displaySession;

        using var activeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var transfers = new SessionTransfers(client, activeCts.Token, AndroidUploadSources.Jobs, bandwidth);
        Transfers = transfers;
        void NotifyIncoming() => SessionKeepAliveService.NotifyIncoming(transfers.Incoming());
        transfers.OffersChanged += NotifyIncoming;
        sessionCts = activeCts;
        Connected = true;
        Established?.Invoke();

        lock (videoSettingsLock)
            videoSettings = client.VideoVersion == VideoSettingsProtocol.Version && client.VideoSettings is { } initialVideo
                ? new AndroidVideoSettings(initialVideo, videoPreferences,
                    packet =>
                    {
                        if (!controlQueue.TryWrite(packet)) activeCts.Cancel();
                        else if (DiagnosticLogPreference.Enabled && packet.VideoSettings is { } change)
                            global::Android.Util.Log.Info("RelaxDesk", $"video_request height={change.MaximumHeight} bitrate={change.Bitrate} fps={change.FramesPerSecond}");
                    },
                    allowScaling: client.SupportsVideoScaling, initialLimits: client.VideoLimits,
                    negotiatedPreferences: offeredPreferences, relayBootstrap: client.RelayBootstrap,
                    probeStartup: !OriginalPicture,
                    recommendationGop: NetworkRecommendations && !OriginalPicture ? VideoProfile.GopSeconds : null)
                : throw new InvalidDataException("Host does not support video settings");

        var audioVideoClock = new AudioPlaybackClock();
        long videoSubmissions = 0, maxVideoGap = 0, lastPong = 0, matchedPongs = 0;
        void Presented(MediaFrame frame)
        {
            presentedHdr = frame.HevcHdr;
            long now = Stopwatch.GetTimestamp();
            client.Latency.Presented(frame);
            client.ReportVideoPresentation(frame);
            long previous = Interlocked.Exchange(ref lastVideoSubmit, now);
            if (DiagnosticLogPreference.Enabled)
            {
                audioVideoClock.Presented(frame.Timestamp100Ns, (long)(now * (10_000_000d / Stopwatch.Frequency)));
                if (previous > 0)
                {
                    long gap = now - previous, prior;
                    do { prior = Interlocked.Read(ref maxVideoGap); }
                    while (gap > prior && Interlocked.CompareExchange(ref maxVideoGap, gap, prior) != prior);
                }
                Interlocked.Increment(ref videoSubmissions);
            }
            videoRecovery.Presented();
            videoSettings.Presented(frame);
            displaySession.Presented(frame.DisplayGeneration);
            Volatile.Write(ref activeDisplayGeneration, displaySession.InputGeneration);
            if (Interlocked.Exchange(ref presented, 1) == 0)
            {
                if (DiagnosticLogPreference.Enabled)
                {
                    uint quicRtt = client.ReadVideoNetworkStatistics()?.Quic?.RttMicroseconds ?? 0;
                    var paths = client.ReadConfirmedPaths();
                    global::Android.Util.Log.Info("RelaxDesk", FormattableString.Invariant(
                        $"first_frame_presented transport={client.Video.TransportName} quic_rtt_us={quicRtt} correlation_id={diagnosticId} after_connect_ms={Stopwatch.GetElapsedTime(connectedAt).TotalMilliseconds:F0} attempt_ms={Stopwatch.GetElapsedTime(attemptStarted).TotalMilliseconds:F0} reconnect={reconnectOnly} video_path={paths?.Video.ToString() ?? "unknown"} control_path={client.ReadSessionPaths().Control}"));
                }
                FirstFramePresented?.Invoke();
            }
        }

        bool hevcNegotiated = client.Capabilities.Contains(MediaProtocol.Hevc);
        bool av1Negotiated = client.Capabilities.Contains(MediaProtocol.Av1);
        if (!OriginalPicture && (PictureMode == AndroidPictureMode.Av1 && !av1Negotiated ||
            PictureMode == AndroidPictureMode.Hevc && !hevcNegotiated))
            throw new VideoCodecUnavailableException();
        using var lossless = OriginalPicture ? new LosslessSurfacePresenter() : null;
        if (!OriginalPicture)
            InitializeHardwareDecoder(hevcNegotiated, av1Negotiated, client.HevcHdrNegotiated, diagnosticId, activeCts, Presented);

        StatusChanged?.Invoke(AndroidStrings.Get("status_connected_receiving"));

        var controlWriteTask = RunControlWriterAsync(client, activeCts.Token);
        long approvedAt = Stopwatch.GetTimestamp();
        var heartbeatTask = ControlHeartbeat.Run(token =>
        {
            long seq = Interlocked.Increment(ref sequence);
            controlQueue.TryWrite(new Packet("ping-v2", Sequence: seq, QueryVideoQueue: Volatile.Read(ref videoPaused) == 0 ? true : null));
            return Task.CompletedTask;
        }, activeCts.Token, () => Volatile.Read(ref videoPaused) != 0,
            () => client.Video.TransportName == "UDP" || !OriginalPicture && offeredPreferences.Automatic &&
                Stopwatch.GetElapsedTime(approvedAt) < TimeSpan.FromSeconds(15));
        var networkProbeTask = RunNetworkProbeAsync(client, activeCts.Token);
        var audioOffers = Channel.CreateBounded<Packet>(new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
        using var audioLifetime = CancellationTokenSource.CreateLinkedTokenSource(activeCts.Token);
        var controlReadTask = RunControlReaderAsync(client, displaySession, client.SupportsPointerSync,
            audioOffers.Writer, audioLifetime.Cancel, () =>
            {
                Interlocked.Increment(ref matchedPongs);
                Interlocked.Exchange(ref lastPong, Stopwatch.GetTimestamp());
            }, activeCts.Token);
        var videoReadTask = RunVideoReaderAsync(client, displaySession, client.SupportsPointerSync, hevcNegotiated, av1Negotiated, lossless, Presented, activeCts.Token);
        var decodeTask = OriginalPicture ? Task.CompletedTask : Task.Run(() => RunDecodeLoopAsync(activeCts.Token), activeCts.Token);
        var audioTask = RunAudioAsync(client, audioOffers.Reader, diagnosticId, audioVideoClock, audioLifetime.Token);
        var telemetryTask = RunTelemetryLoopAsync(
            client, diagnosticId, connectedAt,
            () => Interlocked.Read(ref videoSubmissions),
            () => Interlocked.Read(ref matchedPongs),
            () => Interlocked.Read(ref lastVideoSubmit),
            () => Interlocked.Read(ref lastPong),
            () => Interlocked.Exchange(ref maxVideoGap, 0),
            activeCts.Token);

        try
        {
            List<Task> workers = [controlWriteTask, heartbeatTask, networkProbeTask, videoReadTask, telemetryTask];
            if (!OriginalPicture) workers.Add(decodeTask);
            await SessionTermination.Wait(controlReadTask,
                workers, activeCts.Token,
                endGrace: TimeSpan.FromMilliseconds(1800),
                onFirstCompleted: first => LogWorkerEnd(first, controlReadTask, controlWriteTask, heartbeatTask, networkProbeTask, videoReadTask, decodeTask, client, diagnosticId, Interlocked.Read(ref videoSubmissions), activeCts.IsCancellationRequested)).ConfigureAwait(false);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && HasPresentedFrame && ConnectionRecovery.IsTransient(error))
        {
            InputSuspended = true;
            if (!SupportsSecureAttention && CaptureBeforeRetry is { } capture)
                await Task.WhenAny(capture(), Task.Delay(120, ct)).ConfigureAwait(false);
            throw;
        }
        catch (Exception error) when (!ct.IsCancellationRequested && !HasPresentedFrame)
        {
            ReportFirstFrameFailure(diagnosticId, reconnectOnly, "media", error);
            throw;
        }
        finally
        {
            RequiresTcpRecovery = client.RequiresTcpRecovery;
            hostDisplay = null;
            ReleaseAllInputs();
            transfers.OffersChanged -= NotifyIncoming;
            SessionKeepAliveService.NotifyIncoming([]);
            Transfers = null;
            activeCts.Cancel();
            videoQueue?.Complete();
            client.Dispose();
            await Observe(controlWriteTask).ConfigureAwait(false);
            await Observe(heartbeatTask).ConfigureAwait(false);
            await Observe(networkProbeTask).ConfigureAwait(false);
            await Observe(controlReadTask).ConfigureAwait(false);
            await Observe(videoReadTask).ConfigureAwait(false);
            await Observe(decodeTask).ConfigureAwait(false);
            await Observe(audioTask).ConfigureAwait(false);
            await Observe(telemetryTask).ConfigureAwait(false);
            decoder?.Dispose();
            decoder = null;
            videoQueue = null;
            videoSettings = null;
            sessionCts = null;
        }
    }

    SessionClient CreateSessionClient(
        ISessionTransport? relay,
        DeviceRelayTarget? relayTarget,
        AddressFamilyPreference addressPreference,
        ConnectionPathPreference pathPreference,
        ConnectionEndpoint? requiredDirectEndpoint,
        IReadOnlyList<ConnectionEndpoint>? additionalDirectEndpoints,
        ApprovedDirectPathCache? directPathCache,
        Guid deviceProfileId,
        bool preferTcp,
        bool reconnectOnly,
        bool allowLocalCandidates,
        NetworkMode videoTransport,
        string? stunHost,
        string diagnosticId,
        AndroidVideoPreferences offeredPreferences,
        Func<ECDsa> openKey,
        Func<CancellationToken, Task<TotpAnswer?>>? requestTotp,
        Func<long> readLastVideoSubmit)
    {
        var networkMode = AndroidVideoRecovery.SelectNetwork(videoTransport, preferTcp);
        bool relayUdp = relay is DeviceRelayTransport && networkMode == NetworkMode.Auto && MobileQuicDatagrams.RelayAvailable;
        bool available = allowLocalCandidates && videoTransport != NetworkMode.Tcp &&
            relay is not GuestDirectTransport && MobileQuicDatagrams.Available;
        bool canStartQuic = available && networkMode != NetworkMode.Tcp;
        bool canRecoverQuic = available && videoTransport == NetworkMode.Auto && networkMode == NetworkMode.Tcp &&
            reconnectOnly && ResumeSignInGrant is null;
        bool datagrams = canStartQuic || canRecoverQuic;
        if (DiagnosticLogPreference.Enabled)
            global::Android.Util.Log.Info("RelaxDesk", $"route_policy preferred={videoTransport} network={networkMode} start={canStartQuic} recover={canRecoverQuic} correlation_id={diagnosticId}");

        bool offerHevc = !OriginalPicture && VideoProfile.Encoder != VideoEncoderPreference.SoftwareOnly &&
            PictureMode is AndroidPictureMode.Auto or AndroidPictureMode.Hevc && LiveVideoDecoder.CanDecodeHevc();
        return new SessionClient
        {
            ClientPlatform = "Android",
            AllowSignInDeflate = true,
            RequestAdmissionFeedback = true,
            ResumeSignInGrant = ResumeSignInGrant,
            Transport = relay,
            AddressPreference = addressPreference,
            PathPreference = pathPreference,
            RequiredDirectEndpoint = requiredDirectEndpoint,
            AdditionalDirectEndpoints = additionalDirectEndpoints,
            DirectPathCache = directPathCache,
            DeviceProfileId = deviceProfileId,
            Network = networkMode,
            RequestTcpVideoRebind = true,
            VideoBootstrapStalled = videoTransport == NetworkMode.Auto && !OriginalPicture
                ? () => videoRecovery.CanSendInput && videoQueue?.BootstrapStalled(
                    Stopwatch.GetElapsedTime(readLastVideoSubmit())) == true : null,
            RequestKeyFrameRepair = datagrams && !OriginalPicture,
            MissingVideoTailDetected = () =>
            {
                // Tail loss and queued deltas can report the same missing IDR.
                // Share the bootstrap backoff instead of starting another burst.
                if (videoQueue is { WaitingForBootstrap: true } queue)
                    queue.NotifyMissingTail();
                else
                    RequestKeyFrame();
            },
            LargeVideoFrameLost = OriginalPicture || videoTransport != NetworkMode.Auto ? null : () =>
            {
                if (videoSettings?.OnLargeFrameLoss(qualityClock.Elapsed.TotalSeconds) == true && DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Info("RelaxDesk", "weak_network action=ReduceLargeFrames");
            },
            VideoReceiveDiagnostic = DiagnosticLogPreference.Enabled
                ? message => global::Android.Util.Log.Info("RelaxDeskQuic", message) : null,
            ConnectRelayQuic = relayUdp ? MobileQuicDatagrams.ConnectRelay : null,
            ConnectQuic = datagrams ? MobileQuicDatagrams.Connect : null,
            RequestQuicRecovery = (datagrams || relayUdp) && videoTransport == NetworkMode.Auto,
            RequestQuicFile = canStartQuic && MobileQuicDatagrams.ReliableStreamsAvailable,
            RequestQuicAttachments = canStartQuic && MobileQuicDatagrams.ReliableStreamsAvailable,
            RequestQuicControl = datagrams && MobileQuicDatagrams.ReliableStreamsAvailable,
            RequestControlFallback = true,
            ProtectControlOnVideoFallback = videoTransport == NetworkMode.Auto && relayTarget is null,
            RequestDirectControlMigration = allowLocalCandidates,
            ControlFallbackCommitted = ReleaseAllInputs,
            OpenIceVideo = canStartQuic && relay is not null ? preference => LibjuiceIceVideoPath.TryOpen(preference, stunOverride: stunHost) : null,
            OpenRecoveryIceVideo = datagrams && relay is not null ? (preference, attempt) => LibjuiceIceVideoPath.TryOpen(preference, stunOverride: stunHost, stunAttempt: attempt,
                inboundProbe: DiagnosticLogPreference.Enabled ? message => global::Android.Util.Log.Info("RelaxDesk", $"{message} attempt={attempt + 1} correlation_id={diagnosticId}") : null) : null,
            RecoverIceAfterTcpReconnect = canRecoverQuic && relay is DeviceRelayTransport && LibjuiceIceVideoPath.Available,
            RecoverDirectQuicAfterTcpReconnect = canRecoverQuic,
            H264Only = !OriginalPicture,
            OfferHevcHdr = AndroidVideoPreferences.ShouldOfferHdr(offerHevc, ForceSdr, () => LiveVideoDecoder.CanDecodeHdr(HdrDisplay)),
            OfferHevc = offerHevc,
            OfferAv1 = !OriginalPicture && VideoProfile.Encoder != VideoEncoderPreference.SoftwareOnly &&
                VideoProfile.CodecPriority is not (AutoCodecPriority.HevcH264 or AutoCodecPriority.H264Hevc) &&
                PictureMode is AndroidPictureMode.Auto or AndroidPictureMode.Av1 && LiveVideoDecoder.CanDecodeAv1(),
            RequestedVideoProfile = !OriginalPicture && VideoProfile != new VideoProfile() ? VideoProfile : null,
            DeflateOnly = OriginalPicture,
            OfferLosslessRgbTiles = OriginalPicture,
            RequestPointerSync = true,
            AdaptRelayVideo = !OriginalPicture,
            AllowRelayResolutionReduction = !OriginalPicture && offeredPreferences.Automatic && offeredPreferences.AllowResolutionReduction,
            RequestVideoScaling = !OriginalPicture,
            RequestVideoPause = true,
            RequestWallpaperThumbnail = RequestWallpaperThumbnail,
            RequestClipboardTextWrite = true,
            RequestTextInjectionPolicy = true,
            RequestedInitialVideoSettings = offeredPreferences.StartupSettings(allowScaling: !OriginalPicture, originalPicture: OriginalPicture),
            RequestPointerCompression = true,
            RequestFileResume = true,
            RequestDurableUpload = true,
            RequestClipboardDownload = true,
            RequestTransferBrowse = true,
            RequestSendTo = true,
            RequestFileRecovery = true,
            RequestAudioRecovery = true,
            SupportsSystemOpus = SystemAudioOpus.IsPackaged,
            AudioQuality = AudioQuality,
            RequestAudioDatagrams = true,
            RequestDirectTcp = allowLocalCandidates,
            OpenDeviceKey = openKey,
            RequestTotp = requestTotp
        };
    }

    void ConfigureClientDiagnostics(SessionClient client, string diagnosticId, Action<string> onStep)
    {
        client.IceRecoveryDiagnostic += message =>
        {
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Info("RelaxDesk", $"{message} correlation_id={diagnosticId}");
        };
        client.ConnectionStepChanged += step =>
        {
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Info("RelaxDesk", $"connect_step={step} correlation_id={diagnosticId}");
            if (step.StartsWith("route ", StringComparison.Ordinal)) return;
            onStep(step);
            StatusChanged?.Invoke(AndroidStrings.Get(SessionMessages.Step(step)));
        };
    }

    static async Task ConnectClientAsync(
        SessionClient client,
        string host,
        int port,
        string savedPin,
        string user,
        string password,
        Func<string, CancellationToken, Task<bool>> confirmServer,
        Action<string>? onFingerprintVerified,
        bool reconnectOnly,
        Func<CancellationToken, Task<bool>>? confirmTakeover,
        Func<CancellationToken, Task<bool>>? confirmRdpTakeover,
        string diagnosticId,
        Func<string> getConnectStep,
        CancellationToken ct)
    {
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Host local consent itself allows 60 seconds; do not abandon it
        // after 50 seconds while its approval dialog is still valid.
        connectCts.CancelAfter(TimeSpan.FromSeconds(120));
        try
        {
            await client.ConnectWithPassword(host, port, savedPin ?? "", user, password,
                (pin, token) => ServerTrustConfirmation.Confirm(pin, confirmServer, onFingerprintVerified, token),
                connectCts.Token, reconnectOnly: reconnectOnly, confirmTakeover: confirmTakeover,
                confirmRdpTakeover: confirmRdpTakeover).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            string step = getConnectStep();
            var error = new ConnectStepTimeoutException(step);
            ReportFirstFrameFailure(diagnosticId, reconnectOnly, step, error);
            throw error;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            ReportFirstFrameFailure(diagnosticId, reconnectOnly, getConnectStep(), error);
            throw;
        }
    }

    void InitializeHardwareDecoder(bool hevcNegotiated, bool av1Negotiated, bool hdrNegotiated,
        string diagnosticId, CancellationTokenSource activeCts, Action<MediaFrame> onPresented)
    {
        // Six compressed frames absorb measured arrival bursts. The queue's
        // 50 ms residence cap still discards stalled dependency chains.
        videoQueue = new BoundedAvcQueue(capacity: 6, onKeyFrameNeeded: RequestKeyFrame,
            onFrameDropped: telemetry.RecordDrop, allowHevc: hevcNegotiated, allowAv1: av1Negotiated, allowHdr: hdrNegotiated);
        lock (surfaceLock)
        {
            decoder = new LiveVideoDecoder(telemetry, diagnostics, () =>
            {
                videoQueue?.RequestRecovery();
                RequestKeyFrame();
            }, () =>
            {
                videoQueue?.RejectHevc();
                long seq = Interlocked.Increment(ref sequence);
                if (!controlQueue.TryWrite(new Packet("keyframe-v2", Sequence: seq, Hevc: true)))
                    activeCts.Cancel();
                if (DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Info("RelaxDesk", $"hevc_decode_failed fallback=h264 correlation_id={diagnosticId}");
            }, () =>
            {
                videoQueue?.RejectAv1();
                long seq = Interlocked.Increment(ref sequence);
                if (!controlQueue.TryWrite(new Packet("keyframe-v2", Sequence: seq, Av1: true)))
                    activeCts.Cancel();
                if (DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Info("RelaxDesk", $"av1_decode_failed fallback={(hevcNegotiated ? "hevc" : "h264")} correlation_id={diagnosticId}");
            }, RequestSdrMapping, HdrDisplay, onPresented);
            decoder.SetSurface(currentSurface);
        }
    }

    Task RunTelemetryLoopAsync(
        SessionClient client,
        string diagnosticId,
        long connectedAt,
        Func<long> readVideoSubmissions,
        Func<long> readMatchedPongs,
        Func<long> readLastVideoSubmit,
        Func<long> readLastPong,
        Func<long> takeMaxVideoGap,
        CancellationToken cancellationToken) => Task.Run(async () =>
    {
        int ticks = 0;
        SessionPaths? loggedPaths = null, confirmedPaths = null;
        while (true)
        {
            var paths = UpdateSessionPaths(client);
            var confirmed = client.ReadConfirmedPaths();
            if (DiagnosticLogPreference.Enabled && (paths != loggedPaths || confirmed != confirmedPaths))
            {
                confirmedPaths = confirmed;
                loggedPaths = paths;
                global::Android.Util.Log.Info("RelaxDesk", FormattableString.Invariant(
                    $"adaptive_path correlation_id={diagnosticId} after_connect_ms={Stopwatch.GetElapsedTime(connectedAt).TotalMilliseconds:F0} video_path={confirmed?.Video.ToString() ?? "unknown"} control_path={paths.Control} current_video={paths.Video}"));
            }
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            if (!OriginalPicture) videoSettings!.Pump(qualityClock.Elapsed.TotalSeconds);
            if (++ticks % 5 == 0)
            {
                var sample = telemetry.Sample();
                if (DiagnosticLogPreference.Enabled)
                {
                    long now = Stopwatch.GetTimestamp();
                    static double? Age(long timestamp, long now) => timestamp > 0 ? Stopwatch.GetElapsedTime(timestamp, now).TotalMilliseconds : null;
                    var network = client.ReadVideoNetworkStatistics();
                    global::Android.Util.Log.Info("RelaxDeskContinuity", System.Text.Json.JsonSerializer.Serialize(new
                    {
                        qos = bandwidth.Snapshot, file_path = client.FilePath.ToString(),
                        video_sequence = videoRecovery.LastSequence,
                        accepted_frames = videoRecovery.ReceivedFrames,
                        host_depth = client.HostVideoQueue?.Depth,
                        host_wait_ms = client.HostVideoQueue?.BackpressureMilliseconds,
                        rx_packets = network?.Quic?.ReceivedPackets,
                        rx_reordered = network?.Quic?.ReorderedPackets,
                        host_tx_packets = network?.HostSend?.SentPackets,
                        host_queue_drops = network?.HostSend?.VideoQueueDrops,
                        queue_drops = network?.Quic?.ReceiverQueueDrops,
                        repaired = client.RepairedFragments,
                        incomplete = network?.Frames.DiscardedAssemblies,
                        lost_packets = network?.HostSend?.EstimatedLostPackets,
                        correlation_id = diagnosticId, video_path = paths.Video.ToString(), control_path = paths.Control.ToString(),
                        video_revision = client.VideoTransportRevision, video_submissions = readVideoSubmissions(),
                        matched_pongs = readMatchedPongs(),
                        video_age_ms = Age(readLastVideoSubmit(), now),
                        pong_age_ms = Age(readLastPong(), now),
                        max_video_gap_ms = Stopwatch.GetElapsedTime(0, takeMaxVideoGap()).TotalMilliseconds
                    }));
                    global::Android.Util.Log.Info("RelaxDeskPerf", System.Text.Json.JsonSerializer.Serialize(sample));
                    global::Android.Util.Log.Info("RelaxDeskPipeline", System.Text.Json.JsonSerializer.Serialize(diagnostics.Snapshot()));
                }
            }
        }
    }, cancellationToken);

    void LogWorkerEnd(
        Task first,
        Task controlReadTask,
        Task controlWriteTask,
        Task heartbeatTask,
        Task networkProbeTask,
        Task videoReadTask,
        Task decodeTask,
        SessionClient client,
        string diagnosticId,
        long videoSubmissions,
        bool cancelled)
    {
        if (!DiagnosticLogPreference.Enabled || cancelled) return;
        string worker = first == controlReadTask ? "control-read" : first == controlWriteTask ? "control-write" :
            first == heartbeatTask ? "heartbeat" : first == networkProbeTask ? "probe" :
            first == videoReadTask ? "video-read" : first == decodeTask ? "decode" : "telemetry";
        var failure = first.Exception?.GetBaseException();
        string detail = failure switch
        {
            IOException { Message: "TCP fallback did not receive a frame before the deadline" } => "standby-timeout",
            IOException { Message: "Invalid Host media statistics" } => "media-stats",
            System.Net.Sockets.SocketException socket => socket.SocketErrorCode.ToString(),
            _ => "other"
        };
        global::Android.Util.Log.Info("RelaxDesk",
            $"session_worker_end detail={detail} last_sequence={videoRecovery.LastSequence} presented={videoSubmissions} correlation_id={diagnosticId} worker={worker} state={first.Status} error={first.Exception?.GetBaseException().GetType().Name ?? "none"} video_revision={client.VideoTransportRevision}");
    }

    static void ReportFirstFrameFailure(string diagnosticId, bool reconnectOnly, string stage, Exception error)
    {
        if (DiagnosticLogPreference.Enabled)
            global::Android.Util.Log.Info("RelaxDesk", $"first_frame_failure correlation_id={diagnosticId} reconnect={reconnectOnly} stage={stage} error_type={error.GetType().Name}");
    }
}
