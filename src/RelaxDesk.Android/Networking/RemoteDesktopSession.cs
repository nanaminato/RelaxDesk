using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading.Channels;
using Android.Views;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Mobile.Media;
using CoreRemoteInput = RelaxDesk.Core.Input.RemoteInput;

namespace RelaxDesk.Mobile;

/// <summary>
/// Manages a continuous authenticated RelaxDesk v5 remote desktop session on Android:
/// decoupled network receive -> bounded video queue -> hardware MediaCodec -> Surface,
/// plus serialized low-latency input, heartbeat RTT measurement, and independent cursor updates.
/// </summary>
internal sealed class RemoteDesktopSession : IDisposable
{
    readonly AndroidPipelineTelemetry telemetry = new();
    readonly AndroidPipelineDiagnostics diagnostics = new();
    readonly OutgoingControlQueue controlQueue = new(256);
    readonly PressedRemoteInputs pressedInputs = new();
    readonly PointerMetadataParser pointerParser = new();
    readonly ConcurrentDictionary<long, (long Timestamp, long QueuedSequence)> pendingPings = new();
    readonly AndroidVideoRecovery videoRecovery = new();
    public bool CanSendInput => videoRecovery.CanSendInput && sessionCts is { IsCancellationRequested: false };
    readonly NetworkChangeProbe networkProbe = new();
    readonly object inputLock = new();
    readonly object surfaceLock = new();
    Surface? currentSurface;

    BoundedAvcQueue? videoQueue;
    LiveVideoDecoder? decoder;
    AndroidAudioPlayer? audioPlayer;
    readonly object audioLock = new();
    string? audioPathStatus;
    CancellationTokenSource? sessionCts;
    bool audioMuted;
    long sequence;
    long activeDisplayGeneration;
    long lastKeyFrameRequestTimestamp;
    int disposed;

    internal volatile SessionTransfers? Transfers;
    NetworkMode preferredTransport;
    string sessionPathStatus = "";
    public string SessionPathStatus => Volatile.Read(ref sessionPathStatus);

    SessionPaths UpdateSessionPaths(SessionClient client)
    {
        var paths = client.ReadSessionPaths();
        string status = paths.Describe(
            (video, control) => AndroidStrings.Format("Viewer.SessionPaths", video, control),
            AndroidStrings.Get("Viewer.PathDirect"), includeTransport: true);
        if (TransportStatus.VideoReason(paths.Video, preferredTransport, client.Network, client.VideoFallback) is { } reason)
            status += "\n" + AndroidStrings.Get(reason);
        Volatile.Write(ref sessionPathStatus, status);
        return paths;
    }

    public AndroidPipelineTelemetry Telemetry => telemetry;
    public bool AudioMuted { get { lock (audioLock) return audioMuted; } }
    public string? AudioPathStatus { get { lock (audioLock) return audioPathStatus; } }
    public void SetAudioMuted(bool muted)
    {
        lock (audioLock)
        {
            audioMuted = muted;
            if (audioPlayer is not null) audioPlayer.Muted = muted;
        }
    }
    public event Action<int, int>? VideoSizeChanged;
    public event Action<RemotePointerState>? PointerUpdated;
    public event Action<RemotePointerUpdate>? PointerStyleChanged;
    public event Action<string>? StatusChanged;
    public event Action? FirstFramePresented;
    public Func<Task>? CaptureBeforeRetry { get; set; }
    public volatile bool InputSuspended;
    int presented;
    public bool RequiresTcpRecovery { get; private set; }
    public bool HasPresentedFrame => Volatile.Read(ref presented) != 0;
    public bool NetworkChangePending => networkProbe.ChangePending;
    public void NotifyNetworkChanged() => networkProbe.Notify();
    public bool SupportsSecureAttention { get; private set; }
    readonly object videoSettingsLock = new();
    AndroidVideoSettings? videoSettings;
    AndroidVideoPreferences videoPreferences = new();
    public bool SupportsVideoScaling { get; private set; }
    public SystemAudioQuality AudioQuality { get; init; }
    public bool OriginalPicture { get; init; }
    long mediaBytes;
    readonly Stopwatch qualityClock = Stopwatch.StartNew();
    public string VideoSettingsStatus
    {
        get
        {
            var settings = videoSettings;
            string text = OriginalPicture ? AndroidStrings.Get("video_original_picture") : settings is null ? "…" :
                $"{settings.Current.FramesPerSecond} FPS · {settings.Current.Bitrate / 1_000_000d:0.##} Mbps" +
                (settings.Pending ? " …" : "");
            if (settings?.LargeFrameProtection == true && settings.Current.MaximumHeight is int height)
                text += $" · ≤{height}p";
            if (settings?.LimitDescription is { } limits) text += $" · {limits}";
            if (settings?.RuntimeFallbackDescription is { } fallback) text += $" · {fallback}";
            return text;
        }
    }
    public void ConfigureVideo(AndroidVideoPreferences preferences)
    {
        lock (videoSettingsLock)
        {
            videoPreferences = preferences.Validate();
            videoSettings?.Configure(preferences);
        }
    }

    public void AttachSurface(Surface? surface)
    {
        lock (surfaceLock)
        {
            if (ReferenceEquals(currentSurface, surface)) return;
            videoRecovery.SetSurface(surface is { IsValid: true });
            currentSurface = surface;
            decoder?.SetSurface(surface);
        }
        if (OriginalPicture && surface is not null && sessionCts is not null)
            RequestKeyFrame();
    }

    public bool SendInput(CoreRemoteInput input)
    {
        long gen = Volatile.Read(ref activeDisplayGeneration);
        if (gen <= 0 || InputSuspended || !CanSendInput)
            return false;

        lock (inputLock)
        {
            pressedInputs.Update(input);
        }

        long seq = Interlocked.Increment(ref sequence);
        var packet = InputProtocol.Encode(input, seq, gen);
        if (!controlQueue.TryWrite(packet)) return false;
        videoRecovery.Input();
        return true;
    }

    public void ReleaseAllInputs()
    {
        CoreRemoteInput[] toRelease;
        lock (inputLock)
        {
            if (pressedInputs.Count == 0) return;
            toRelease = pressedInputs.ReleaseAll();
        }
        long gen = Volatile.Read(ref activeDisplayGeneration);
        if (gen <= 0) return;
        foreach (var item in toRelease)
        {
            long seq = Interlocked.Increment(ref sequence);
            controlQueue.TryWrite(InputProtocol.Encode(item, seq, gen));
        }
    }

    public void RequestKeyFrame()
    {
        long now = Stopwatch.GetTimestamp();
        long prev = Interlocked.Read(ref lastKeyFrameRequestTimestamp);
        if (prev != 0 && Stopwatch.GetElapsedTime(prev, now) < TimeSpan.FromMilliseconds(250))
            return;
        if (Interlocked.CompareExchange(ref lastKeyFrameRequestTimestamp, now, prev) != prev)
            return;

        long seq = Interlocked.Increment(ref sequence);
        if (controlQueue.TryWrite(new Packet("keyframe-v2", Sequence: seq)) && DiagnosticLogPreference.Enabled)
            global::Android.Util.Log.Info("RelaxDesk", $"keyframe_request waiting={videoQueue?.WaitingForBootstrap}");
    }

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
        NetworkMode videoTransport = NetworkMode.Auto)
    {
        host = host.Trim();
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
            throw new AuthenticationException("Invalid host or port.");

        ct.ThrowIfCancellationRequested();
        long attemptStarted = Stopwatch.GetTimestamp();
        string diagnosticId = Guid.NewGuid().ToString("N");
        if (DiagnosticLogPreference.Enabled)
            global::Android.Util.Log.Info("RelaxDesk", $"connect_start correlation_id={diagnosticId} reconnect={reconnectOnly}");
        void ReportFirstFrameFailure(string stage, Exception error)
        {
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Info("RelaxDesk", $"first_frame_failure correlation_id={diagnosticId} reconnect={reconnectOnly} stage={stage} error_type={error.GetType().Name}");
        }
        StatusChanged?.Invoke(AndroidStrings.Get("status_connecting_tls"));

        using var relay = relayTarget is null ? null : new DeviceRelayTransport(relayTarget, directoryAliases);
        preferredTransport = videoTransport;
        var networkMode = AndroidVideoRecovery.SelectNetwork(videoTransport, preferTcp);
        bool recoverDirectQuic = videoTransport == NetworkMode.Auto && reconnectOnly && preferTcp && relay is null;
        bool datagrams = videoTransport != NetworkMode.Tcp && allowLocalCandidates && MobileQuicDatagrams.Available && (networkMode != NetworkMode.Tcp || recoverDirectQuic ||
            reconnectOnly && relay is not null && pathPreference == ConnectionPathPreference.Automatic && LibjuiceIceVideoPath.Available);
        AndroidVideoPreferences offeredPreferences;
        lock (videoSettingsLock) offeredPreferences = videoPreferences;
        long lastVideoSubmit = 0;
        using var client = new SessionClient
        {
            ClientPlatform = "Android",
            Transport = relay,
            PathPreference = pathPreference,
            RequiredDirectEndpoint = requiredDirectEndpoint,
            AdditionalDirectEndpoints = additionalDirectEndpoints,
            DirectPathCache = directPathCache,
            DeviceProfileId = deviceProfileId,
            Network = networkMode,
            RequestTcpVideoRebind = true,
            VideoBootstrapStalled = videoTransport == NetworkMode.Auto && !OriginalPicture
                ? () => videoRecovery.CanSendInput && videoQueue?.BootstrapStalled(
                    Stopwatch.GetElapsedTime(Interlocked.Read(ref lastVideoSubmit))) == true : null,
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
            ConnectQuic = datagrams ? MobileQuicDatagrams.Connect : null,
            RequestQuicRecovery = datagrams && videoTransport == NetworkMode.Auto,
            RequestQuicFile = datagrams && MobileQuicDatagrams.ReliableStreamsAvailable,
            RequestQuicAttachments = datagrams && MobileQuicDatagrams.ReliableStreamsAvailable,
            RequestQuicControl = datagrams && MobileQuicDatagrams.ReliableStreamsAvailable,
            RequestControlFallback = true,
            ProtectControlOnVideoFallback = videoTransport == NetworkMode.Auto && relayTarget is null,
            RequestDirectControlMigration = allowLocalCandidates,
            ControlFallbackCommitted = ReleaseAllInputs,
            OpenIceVideo = datagrams && relay is not null ? () => LibjuiceIceVideoPath.TryOpen(stunOverride: stunHost) : null,
            OpenRecoveryIceVideo = datagrams && relay is not null ? attempt => LibjuiceIceVideoPath.TryOpen(stunOverride: stunHost, stunAttempt: attempt,
                inboundProbe: DiagnosticLogPreference.Enabled ? message => global::Android.Util.Log.Info("RelaxDesk", $"{message} attempt={attempt + 1} correlation_id={diagnosticId}") : null) : null,
            RecoverIceAfterTcpReconnect = preferTcp && datagrams,
            RecoverDirectQuicAfterTcpReconnect = recoverDirectQuic && datagrams,
            H264Only = !OriginalPicture,
            OfferHevc = !OriginalPicture && LiveVideoDecoder.CanDecodeHevc(),
            DeflateOnly = OriginalPicture,
            OfferLosslessRgbTiles = OriginalPicture,
            RequestPointerSync = true,
            RequestVideoScaling = !OriginalPicture,
            RequestedInitialVideoSettings = offeredPreferences.RequestedSettings(allowScaling: !OriginalPicture),
            RequestPointerCompression = true,
            RequestFileResume = false,
            RequestAudioRecovery = true,
            SupportsSystemOpus = SystemAudioOpus.IsPackaged,
            AudioQuality = AudioQuality,
            RequestAudioDatagrams = true,
            RequestDirectTcp = allowLocalCandidates,
            OpenDeviceKey = openKey,
            RequestTotp = requestTotp
        };
        string connectStep = "control-tcp";
        client.IceRecoveryDiagnostic += message =>
        {
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Info("RelaxDesk", $"{message} correlation_id={diagnosticId}");
        };
        client.ConnectionStepChanged += step =>
        {
            connectStep = step;
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Info("RelaxDesk", "connect_step=" + step);
            StatusChanged?.Invoke(step switch
            {
                "control-tcp" => AndroidStrings.Get("status_step_tcp"),
                "control-tls" => AndroidStrings.Get("status_step_tls"),
                "certificate-confirmation" => AndroidStrings.Get("status_step_cert"),
                "device-key" or "device-challenge" or "device-proof" => AndroidStrings.Get("status_step_device"),
                "password-request" => AndroidStrings.Get("status_step_password"),
                "host-approval" => AndroidStrings.Get("status_step_approval"),
                _ => AndroidStrings.Get("status_step_channels")
            });
        };

        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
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
                var error = new TimeoutException(connectStep == "host-approval"
                    ? AndroidStrings.Get("err_timeout_approval")
                    : AndroidStrings.Format("err_timeout_step", connectStep));
                ReportFirstFrameFailure(connectStep, error);
                throw error;
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                ReportFirstFrameFailure(connectStep, error);
                throw;
            }
        }

        long connectedAt = Stopwatch.GetTimestamp();
        SupportsSecureAttention = client.SupportsLockedConsoleSas;
        SupportsVideoScaling = client.SupportsVideoScaling;
        if (!string.IsNullOrEmpty(client.VerifiedFingerprint))
            onFingerprintVerified?.Invoke(client.VerifiedFingerprint);

        RequiresTcpRecovery = client.RequiresTcpRecovery;
        var initialDisplay = client.DisplayState ?? throw new InvalidDataException("Missing approved display.");
        if (DiagnosticLogPreference.Enabled)
            global::Android.Util.Log.Info("RelaxDesk", $"Session connected: displayGen={initialDisplay.Generation}, videoGen={client.VideoSettings?.Generation}, transport={client.Video.TransportName}, control_transport={(client.ControlUsesQuic ? "QUIC" : "TCP/TLS")}, ice={client.UsesIceVideo}, direct_tcp_video={client.UsesDirectTcpVideo}, fallback={client.VideoFallback ?? "none"} file_quic={client.FileUsesQuic} clipboard_quic={client.ClipboardUsesQuic} opus_local={client.SupportsSystemOpus} audio_quality={AudioQuality} key_repair={client.KeyFrameRepair}");
        var displaySession = new AndroidDisplaySession(initialDisplay, client.DisplayVersion == DisplayProtocol.TopologyVersion,
            packet => { if (!controlQueue.TryWrite(packet)) throw new IOException("Control queue full"); });

        using var activeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var transfers = new SessionTransfers(client, activeCts.Token);
        Transfers = transfers;
        sessionCts = activeCts;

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
                negotiatedPreferences: offeredPreferences)
            : throw new InvalidDataException("Host does not support video settings");
        var audioVideoClock = new AudioPlaybackClock();
        long videoSubmissions = 0, maxVideoGap = 0, lastPong = 0, matchedPongs = 0;
        void Presented(MediaFrame frame)
        {
            long now = Stopwatch.GetTimestamp();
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
                    var paths = client.ReadSessionPaths();
                    global::Android.Util.Log.Info("RelaxDesk", FormattableString.Invariant(
                        $"first_frame_presented transport={client.Video.TransportName} quic_rtt_us={quicRtt} correlation_id={diagnosticId} after_connect_ms={Stopwatch.GetElapsedTime(connectedAt).TotalMilliseconds:F0} attempt_ms={Stopwatch.GetElapsedTime(attemptStarted).TotalMilliseconds:F0} reconnect={reconnectOnly} video_path={paths.Video} control_path={paths.Control}"));
                }
                FirstFramePresented?.Invoke();
            }
        }
        using var lossless = OriginalPicture ? new LosslessSurfacePresenter() : null;
        if (!OriginalPicture)
        {
            // Six compressed frames absorb measured arrival bursts. The queue's
            // 50 ms residence cap still discards stalled dependency chains.
            bool hevcNegotiated = client.Capabilities.Contains(MediaProtocol.Hevc);
            videoQueue = new BoundedAvcQueue(capacity: 6, onKeyFrameNeeded: RequestKeyFrame,
                onFrameDropped: telemetry.RecordDrop, allowHevc: hevcNegotiated);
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
                }, Presented);
                decoder.SetSurface(currentSurface);
            }
        }

        StatusChanged?.Invoke(AndroidStrings.Get("status_connected_receiving"));

        var controlWriteTask = RunControlWriterAsync(client, activeCts.Token);
        var heartbeatTask = ControlHeartbeat.Run(token =>
        {
            long seq = Interlocked.Increment(ref sequence);
            controlQueue.TryWrite(new Packet("ping-v2", Sequence: seq, QueryVideoQueue: true));
            return Task.CompletedTask;
        }, activeCts.Token);
        var networkProbeTask = RunNetworkProbeAsync(client, activeCts.Token);
        var audioOffers = Channel.CreateBounded<Packet>(new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
        using var audioLifetime = CancellationTokenSource.CreateLinkedTokenSource(activeCts.Token);
        var controlReadTask = RunControlReaderAsync(client, displaySession, client.SupportsPointerSync,
            audioOffers.Writer, audioLifetime.Cancel, () =>
            {
                Interlocked.Increment(ref matchedPongs);
                Interlocked.Exchange(ref lastPong, Stopwatch.GetTimestamp());
            }, activeCts.Token);
        var videoReadTask = RunVideoReaderAsync(client, displaySession, client.SupportsPointerSync, lossless, Presented, activeCts.Token);
        var decodeTask = OriginalPicture ? Task.CompletedTask : Task.Run(() => RunDecodeLoopAsync(activeCts.Token), activeCts.Token);
        var audioTask = RunAudioAsync(client, audioOffers.Reader, diagnosticId, audioVideoClock, audioLifetime.Token);
        var telemetryTask = Task.Run(async () =>
        {
            int ticks = 0;
            SessionPaths? loggedPaths = null;
            while (true)
            {
                var paths = UpdateSessionPaths(client);
                if (DiagnosticLogPreference.Enabled && paths != loggedPaths)
                {
                    loggedPaths = paths;
                    global::Android.Util.Log.Info("RelaxDesk", FormattableString.Invariant(
                        $"adaptive_path correlation_id={diagnosticId} after_connect_ms={Stopwatch.GetElapsedTime(connectedAt).TotalMilliseconds:F0} video_path={paths.Video} control_path={paths.Control}"));
                }
                await Task.Delay(TimeSpan.FromSeconds(1), activeCts.Token).ConfigureAwait(false);
                if (!OriginalPicture) videoSettings.Pump(qualityClock.Elapsed.TotalSeconds);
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
                            video_revision = client.VideoTransportRevision, video_submissions = Interlocked.Read(ref videoSubmissions),
                            matched_pongs = Interlocked.Read(ref matchedPongs),
                            video_age_ms = Age(Interlocked.Read(ref lastVideoSubmit), now),
                            pong_age_ms = Age(Interlocked.Read(ref lastPong), now),
                            max_video_gap_ms = Stopwatch.GetElapsedTime(0, Interlocked.Exchange(ref maxVideoGap, 0)).TotalMilliseconds
                        }));
                        global::Android.Util.Log.Info("RelaxDeskPerf", System.Text.Json.JsonSerializer.Serialize(sample));
                        global::Android.Util.Log.Info("RelaxDeskPipeline", System.Text.Json.JsonSerializer.Serialize(diagnostics.Snapshot()));
                    }
                }
            }
        }, activeCts.Token);

        try
        {
            List<Task> workers = [controlWriteTask, heartbeatTask, networkProbeTask, videoReadTask, telemetryTask];
            if (!OriginalPicture) workers.Add(decodeTask);
            await SessionTermination.Wait(controlReadTask,
                workers, activeCts.Token,
                endGrace: TimeSpan.FromMilliseconds(1800),
                onFirstCompleted: first =>
                {
                    if (!DiagnosticLogPreference.Enabled || activeCts.IsCancellationRequested) return;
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
                        $"session_worker_end detail={detail} last_sequence={videoRecovery.LastSequence} presented={Interlocked.Read(ref videoSubmissions)} correlation_id={diagnosticId} worker={worker} state={first.Status} error={first.Exception?.GetBaseException().GetType().Name ?? "none"} video_revision={client.VideoTransportRevision}");
                }).ConfigureAwait(false);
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
            ReportFirstFrameFailure("media", error);
            throw;
        }
        finally
        {
            RequiresTcpRecovery = client.RequiresTcpRecovery;
            ReleaseAllInputs();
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

    async Task RunControlWriterAsync(SessionClient client, CancellationToken ct)
    {
        long writtenSequence = 0;
        await foreach (var packet in controlQueue.ReadAllAsync(ct).ConfigureAwait(false))
        {
            var ordered = packet.Kind is QuicRecoveryProtocol.IceDescriptionKind or QuicRecoveryProtocol.ResultKind or QuicRecoveryProtocol.ControlReadyKind
                ? packet : packet with { Sequence = ++writtenSequence };
            // The Host binds the replacement ticket to the actual wire sequence.
            if (ordered.Kind == "keyframe-v2" && ordered.Text == TcpVideoRebindProtocol.Capability &&
                !client.BeginVideoRebind(ordered.Sequence))
                continue;
            if (ordered.Kind == VideoSettingsProtocol.RequestKind)
                (videoSettings ?? throw new InvalidDataException("Missing video settings session")).BindRequestSequence(ordered.Sequence);
            if (ordered.Kind == "ping-v2")
            {
                if (ordered.QueryVideoQueue is null) networkProbe.Sent(ordered.Sequence);
                pendingPings[ordered.Sequence] = (Stopwatch.GetTimestamp(), packet.Sequence);
            }
            await client.WriteControl(ordered, ct).ConfigureAwait(false);
        }
    }

    async Task RunNetworkProbeAsync(SessionClient client, CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
        {
            var action = networkProbe.Poll();
            if (action == NetworkProbeAction.Reconnect)
                throw new IOException("Host did not respond after the local network changed");
            if (action == NetworkProbeAction.Ping && !controlQueue.TryWrite(new Packet("ping-v2")))
                throw new IOException("Could not queue the network recovery probe");

            if (client.Video.TransportName == "UDP" && videoRecovery.CanSendInput && !networkProbe.ChangePending)
            {
                videoQueue?.PollBootstrap();
                client.PollVideoBootstrap();
            }
            long probe = Interlocked.Increment(ref sequence);
            var decision = videoRecovery.Poll(Environment.TickCount64, probe, networkProbe.ChangePending, OriginalPicture);
            if (decision is VideoStallAction.None or VideoStallAction.Healthy) continue;
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Info("RelaxDesk", $"weak_network action={decision} {videoRecovery.Report} transport={client.Video.TransportName}");
            switch (decision)
            {
                case VideoStallAction.Probe:
                    if (!controlQueue.TryWrite(new Packet("ping-v2", Sequence: probe, QueryVideoQueue: true,
                        Text: client.CanRebindVideo ? TcpVideoRebindProtocol.Capability : null)))
                        videoRecovery.CancelProbe();
                    break;
                case VideoStallAction.Refresh:
                    if (videoQueue is { WaitingForBootstrap: true } queue) queue.NotifyMissingTail();
                    else RequestKeyFrame();
                    break;
                case VideoStallAction.SlowReply when !OriginalPicture:
                    videoSettings?.ReduceAfterStall(qualityClock.Elapsed.TotalSeconds);
                    break;
                case VideoStallAction.Rebind:
                    if (client.CanRebindVideo && !controlQueue.TryWrite(new Packet("keyframe-v2",
                        Sequence: probe, Text: TcpVideoRebindProtocol.Capability)))
                        throw new VideoStallException();
                    break;
                case VideoStallAction.Reconnect:
                    throw new VideoStallException();
            }
        }
    }

    async Task RunAudioAsync(SessionClient client, ChannelReader<Packet> offers, string diagnosticId, AudioPlaybackClock audioVideoClock, CancellationToken cancellation)
    {
        Stream? stream = client.AudioData;
        long recoveryAttempt = 0;
        try
        {
            while (stream is not null)
            {
                var current = stream;
                using var player = new AndroidAudioPlayer();
                var path = client.AudioPath;
                long attempt = recoveryAttempt;
                string codec = client.SystemAudioOpusBitrate != 0 ? "Opus" : "PCM";
                var datagramPath = client.AudioDatagrams;
                string audioTransport = datagramPath is not null ? "QUIC-Datagram" : attempt == 0 && client.AudioUsesQuic ? "QUIC-Stream" : "TCP-TLS";
                bool quic = path is SessionPath.DirectQuic or SessionPath.PeerQuic;
                string carrier = datagramPath is not null ? "Datagram" : quic ? "Stream" : "";
                string? reason = TransportStatus.AudioReason(AudioQuality, client.SupportsSystemOpus,
                    client.SystemAudioOpusBitrate != 0, quic, attempt);
                Action? onFirstWrite = DiagnosticLogPreference.Enabled ? () =>
                    global::Android.Util.Log.Info("RelaxDesk", $"audio_first_write correlation_id={diagnosticId} recovery_attempt={attempt} path={path} codec={codec} transport={audioTransport}") : null;
                Action<AndroidAudioPlayer.PlaybackSample>? report = DiagnosticLogPreference.Enabled ? sample =>
                    global::Android.Util.Log.Info("RelaxDeskAudioSample", System.Text.Json.JsonSerializer.Serialize(new
                    {
                        correlation_id = diagnosticId, recovery_attempt = attempt, transport = audioTransport,
                        source_frames = sample.SourceFrames, written_frames = sample.WrittenFrames,
                        correction_ppm = sample.CorrectionPpm, device_timestamp_samples = sample.DeviceTimestampSamples,
                        device_recoveries = sample.DeviceRecoveries,
                        estimated_submit_skew_ms = audioVideoClock.EstimateSubmissionSkewMs(sample.Timestamp100ns, sample.LocalTimestamp100ns)
                    })) : null;
                lock (audioLock)
                {
                    player.Muted = audioMuted;
                    audioPlayer = player;
                    audioPathStatus = AndroidStrings.Format("Viewer.AudioPath",
                        SessionPaths.Label(path, AndroidStrings.Get("Viewer.PathDirect"), includeTransport: true)) +
                        $" · {codec}" + (carrier.Length == 0 ? "" : " " + carrier) +
                        (reason is null ? "" : " · " + AndroidStrings.Get(reason));
                }
                var playback = Task.Run(async () =>
                {
                    try { await player.RunAsync(current, cancellation, onFirstWrite, client.SystemAudioOpusBitrate,
                        datagramPath, report).ConfigureAwait(false); }
                    finally
                    {
                        current.Dispose();
                        lock (audioLock)
                        {
                            audioPlayer = null;
                            audioPathStatus = null;
                        }
                    }
                });
                Packet offer;
                try
                {
                    if (!client.SupportsAudioRecovery)
                    {
                        await playback.ConfigureAwait(false);
                        return;
                    }
                    do
                    {
                        offer = await offers.ReadAsync(cancellation).ConfigureAwait(false);
                        stream = await client.ReattachAudio(offer, cancellation).ConfigureAwait(false);
                    } while (stream is null);
                }
                finally
                {
                    current.Dispose();
                    await Observe(playback).ConfigureAwait(false);
                }
                recoveryAttempt = offer.Sequence;
            }
        }
        catch (ChannelClosedException) { }
        catch (Exception error) when (error is IOException or AuthenticationException or System.Net.Sockets.SocketException or OperationCanceledException or ObjectDisposedException)
        {
            if (!cancellation.IsCancellationRequested && DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Warn("RelaxDeskAudio", $"Audio recovery stopped: {error.GetType().Name}");
        }
        finally { stream?.Dispose(); }
    }

    async Task RunControlReaderAsync(SessionClient client, AndroidDisplaySession displaySession, bool pointerSync,
        ChannelWriter<Packet> audioOffers, Action stopAudio, Action onPong, CancellationToken ct)
    {
        using var recoveryLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task recovery = Task.CompletedTask;
        try { await ReadControlPackets().ConfigureAwait(false); }
        finally
        {
            audioOffers.TryComplete();
            await recoveryLifetime.CancelAsync().ConfigureAwait(false);
            await Observe(recovery).ConfigureAwait(false);
        }

        void QueueRecoveryPacket(Packet packet)
        {
            if (!controlQueue.TryWrite(packet)) throw new IOException("QUIC recovery message could not be queued");
        }

        async Task ReadControlPackets()
        {
            while (!ct.IsCancellationRequested)
            {
                var packet = await client.ReadControl(ct).ConfigureAwait(false);
                if (packet.Kind == TcpVideoRebindProtocol.Offer)
                {
                    await client.RebindVideo(packet, ct).ConfigureAwait(false);
                    if (DiagnosticLogPreference.Enabled)
                        global::Android.Util.Log.Info("RelaxDesk", "video_rebind attached");
                    continue;
                }
                if (recovery.IsCompleted) await recovery.ConfigureAwait(false);
                if (packet.Kind is QuicRecoveryProtocol.OfferKind or QuicRecoveryProtocol.IceOfferKind)
                {
                    if (!client.SupportsQuicRecovery || !recovery.IsCompleted)
                        throw new InvalidDataException("Unexpected QUIC recovery offer");
                    recovery = Task.Run(async () =>
                    {
                        var result = await client.ProbeQuicRecovery(packet, recoveryLifetime.Token, QueueRecoveryPacket)
                            .ConfigureAwait(false);
                        QueueRecoveryPacket(result);
                    }, recoveryLifetime.Token);
                    continue;
                }
                if (ConnectionRecovery.IsExplicitEnd(packet))
                    throw new RemoteSessionEndedException(packet.EndReason);

                if (packet.Kind == AudioRecoveryProtocol.OfferKind)
                {
                    if (client.SupportsAudioRecovery && AudioRecoveryProtocol.IsOffer(packet, 0))
                        audioOffers.TryWrite(packet);
                    continue;
                }
                if (packet.Kind == PointerProtocol.UpdateKind)
                {
                    if (!pointerSync || !PointerProtocol.ValidPacket(packet, displayVersion: true))
                        throw new InvalidDataException("Invalid negotiated cursor update");
                    var pointer = packet.Pointer!;
                    if (pointer.DisplayGeneration == displaySession.DisplayGeneration)
                    {
                        if (pointer.Mode == RemoteCursorMode.Shape && pointer.PointerType == 2)
                            pointer = pointer with { Data = PointerProtocol.ExpandShape(pointer, displayVersion: true), Compressed = false };
                        PointerStyleChanged?.Invoke(pointer);
                    }
                    continue;
                }
                if (packet.Kind == "pong-v2" && packet.Sequence > 0)
                {
                    if (pendingPings.TryRemove(packet.Sequence, out var sent))
                    {
                        long written = 0;
                        bool sampled = client.CanRebindVideo && long.TryParse(packet.Text,
                            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out written);
                        if (packet == new Packet("pong-v2", packet.Sequence, Text: sampled ? packet.Text : null, QuicSend: packet.QuicSend,
                                VideoQueue: packet.VideoQueue, VideoFallbackReason: packet.VideoFallbackReason, AudioSendQueue: packet.AudioSendQueue) &&
                            videoRecovery.Reply(sent.QueuedSequence, Environment.TickCount64, packet.VideoQueue is { Depth: > 0 }, written))
                            continue;
                        client.ObserveControlPong(packet);
                        if (packet == new Packet("pong-v2", packet.Sequence, QuicSend: packet.QuicSend))
                            networkProbe.Acknowledge(packet.Sequence);
                        double rtt = Stopwatch.GetElapsedTime(sent.Timestamp).TotalMilliseconds;
                        onPong();
                        telemetry.RecordRtt(rtt);
                        var sample = telemetry.Sample();
                        if (!OriginalPicture && videoSettings is { } settings)
                        {
                            var network = client.ReadVideoNetworkStatistics();
                            settings.Observe(new ConnectionQualitySample(qualityClock.Elapsed.TotalSeconds, rtt,
                                sample.TotalReceived, Interlocked.Read(ref mediaBytes), sample.TotalDropped,
                                client.VideoTransportRevision, client.HostVideoQueue, network?.HostSend, UsesDatagramVideo: network is not null));
                        }
                    }
                    continue;
                }

                if (VideoSettingsProtocol.IsState(packet.Kind))
                {
                    if (videoSettings!.Receive(packet)) RequestKeyFrame();
                    continue;
                }

                if (ScreenOnlyAttachments.IsUnavailableNotice(packet))
                {
                    if (packet.Features is [var removed]) Transfers?.Revoke(removed);
                    if (packet.Features is [SessionCapabilities.SystemAudio])
                    {
                        stopAudio();
                        audioOffers.TryComplete();
                    }
                    continue;
                }

                if (packet.Kind is "display-state-v2" or "display-topology-v2" && packet.DisplayState is { } nextState)
                {
                    ReleaseAllInputs();
                    displaySession.Receive(packet);
                    if (pointerSync)
                        PointerStyleChanged?.Invoke(new(RemoteCursorMode.Default, DisplayGeneration: displaySession.DisplayGeneration));
                    Volatile.Write(ref activeDisplayGeneration, 0);
                    videoQueue?.RequestRecovery();
                    RequestKeyFrame();
                    continue;
                }
            }
        }
    }

    async Task RunVideoReaderAsync(SessionClient client, AndroidDisplaySession displaySession, bool pointerSync,
        LosslessSurfacePresenter? lossless, Action<MediaFrame> presented, CancellationToken ct)
    {
        int lastW = 0, lastH = 0;
        UpdateSessionPaths(client);
        int revision = client.VideoTransportRevision;
        long rxCount = 0;
        while (!ct.IsCancellationRequested)
        {
            long readStarted = Stopwatch.GetTimestamp();
            var frame = await client.Video.Read(ct).ConfigureAwait(false);
            videoRecovery.ObserveFrame(frame.Sequence);
            diagnostics.Add("video_read_wait", Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds);
            if (revision != client.VideoTransportRevision)
            {
                revision = client.VideoTransportRevision;
                UpdateSessionPaths(client);
                videoQueue?.RequestRecovery();
                if (DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Info("RelaxDesk", $"video_transport={client.Video.TransportName} fallback={client.VideoFallback}");
            }
            rxCount++;
            if (rxCount <= 3 && DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Info("RelaxDesk", $"Rx frame #{rxCount}: seq={frame.Sequence} codec={frame.Codec} {frame.Width}x{frame.Height} key={frame.KeyFrame} bytes={frame.Data.Length} dGen={frame.DisplayGeneration} vGen={frame.VideoGeneration}");
            if (frame.Codec == MediaCodec.Hevc && !client.Capabilities.Contains(MediaProtocol.Hevc))
                throw new InvalidDataException("Unnegotiated HEVC frame");
            Interlocked.Add(ref mediaBytes, frame.Data.Length);
            long losslessStarted = 0;
            if (lossless is not null)
            {
                losslessStarted = Stopwatch.GetTimestamp();
                if ((frame.Codec == MediaCodec.DeflateBgraTiles && !client.SupportsLosslessRgbTiles) ||
                    (frame.Codec == MediaCodec.DeflateBgraDelta && !client.SupportsLosslessRgbDelta))
                    throw new InvalidDataException("Unnegotiated RGB frame");
                if (!lossless.Decode(frame)) continue;
            }
            if (!videoSettings!.Accept(frame, out int? maximumHeight) || !displaySession.AcceptFrame(frame, maximumHeight))
            {
                if (rxCount <= 5 && DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Warn("RelaxDesk", $"DisplaySession rejected frame #{rxCount} dGen={frame.DisplayGeneration}");
                continue;
            }
            videoRecovery.Received();
            if (client.TakeRecoveredControlReady() is { } ready && !controlQueue.TryWrite(ready))
                throw new IOException("QUIC control readiness could not be queued");

            if (frame.Width != lastW || frame.Height != lastH)
            {
                lastW = frame.Width;
                lastH = frame.Height;
                VideoSizeChanged?.Invoke(lastW, lastH);
            }

            if (!pointerSync && frame.Metadata.Length > 0 && pointerParser.TryParse(frame.Metadata, out var pointer) && pointer is not null)
                PointerUpdated?.Invoke(pointer);

            if (lossless is not null)
            {
                Surface? surface;
                lock (surfaceLock) surface = currentSurface;
                telemetry.RecordReceived(frame.Width, frame.Height, 0);
                diagnostics.Received(frame, 0);
                if (surface is not null)
                {
                    if (lossless.Present(surface, frame))
                    {
                        double elapsed = Stopwatch.GetElapsedTime(losslessStarted).TotalMilliseconds;
                        diagnostics.Submitted();
                        diagnostics.Output(elapsed);
                        telemetry.RecordDecodedAndPresented(elapsed, "RGB lossless");
                        presented(frame);
                    }
                }
                continue;
            }
            bool ok = videoQueue!.TryEnqueue(frame, out var dropReason);
            if (!ok && rxCount <= 5 && DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Warn("RelaxDesk", $"Queue dropped frame #{rxCount}: reason={dropReason}");
            telemetry.RecordReceived(frame.Width, frame.Height, videoQueue.Depth);
            diagnostics.Received(frame, videoQueue.Depth);
        }
    }

    async Task RunDecodeLoopAsync(CancellationToken ct)
    {
        // Keep one pending dequeue. Output can become ready without another
        // incoming frame, particularly on an unchanged desktop.
        var pending = videoQueue!.DequeueAsync(ct).AsTask();
        while (!ct.IsCancellationRequested)
        {
            await Task.WhenAny(pending, Task.Delay(10, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            decoder?.DrainOutput();
            if (videoRecovery.TakeDecoderReset() && !videoQueue.WaitingForBootstrap && !pending.IsCompleted)
                decoder?.ResetStalledOutput();
            if (!pending.IsCompleted) continue;
            var item = await pending.ConfigureAwait(false);
            if (item is null) break;
            telemetry.RecordQueueDepth(videoQueue!.Depth);
            if (videoQueue.IsCurrent(item.Value))
            {
                long processStarted = Stopwatch.GetTimestamp();
                decoder?.ProcessFrame(item.Value, ct);
                diagnostics.Add("decode_call", Stopwatch.GetElapsedTime(processStarted).TotalMilliseconds);
            }
            pending = videoQueue!.DequeueAsync(ct).AsTask();
        }
    }

    static async Task Observe(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        sessionCts?.Cancel();
        videoQueue?.Complete();
        decoder?.Dispose();
    }
}
