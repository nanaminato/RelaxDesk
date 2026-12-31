using System.Diagnostics;
using System.Security.Authentication;
using System.Threading.Channels;
using Android.Views;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Mobile.Media;

namespace RelaxDesk.Mobile;

internal sealed partial class RemoteDesktopSession
{
    async Task RunControlWriterAsync(SessionClient client, CancellationToken ct)
    {
        long writtenSequence = 0;
        await foreach (var packet in controlQueue.ReadAllAsync(ct, (_, ms) => bandwidth.ObserveControl(ms, controlQueue.Depth)).ConfigureAwait(false))
        {
            // Negative values are local references to a still outstanding ping.
            // The single writer always assigns a new positive wire sequence.
            bool tailProbe = packet.Kind == "ping-v2" && packet.Sequence < 0;
            if (tailProbe && (!pendingPings.ContainsKey(-packet.Sequence) || client.ControlUsesQuic ||
                Volatile.Read(ref videoPaused) != 0 || controlQueue.Depth != 0)) continue;
            var ordered = packet.Kind is QuicRecoveryProtocol.IceDescriptionKind or QuicRecoveryProtocol.ResultKind or QuicRecoveryProtocol.ControlReadyKind
                ? packet : packet with { Sequence = ++writtenSequence };
            if (ordered.Input is { Kind: "text", TextMode: not null })
                Volatile.Write(ref _lastTextSequence, ordered.Sequence);
            // The Host binds the replacement ticket to the actual wire sequence.
            if (ordered.Kind == "keyframe-v2" && ordered.Text == TcpVideoRebindProtocol.Capability &&
                !client.BeginVideoRebind(ordered.Sequence))
                continue;
            if (ordered.Kind == VideoSettingsProtocol.RequestKind)
                (videoSettings ?? throw new InvalidDataException("Missing video settings session")).BindRequestSequence(ordered.Sequence);
            if (!tailProbe && ordered.Kind == "ping-v2")
            {
                if (packet.Sequence == 0 && ordered.QueryVideoQueue is null) networkProbe.Sent(ordered.Sequence);
                pendingPings[ordered.Sequence] = (Stopwatch.GetTimestamp(), packet.Sequence);
            }
            await bandwidth.Send(SendPriority.Control, 0, () => client.WriteControl(ordered, ct), ct).ConfigureAwait(false);
            if (ordered is { Kind: "ping-v2", QueryVideoQueue: true, Text: null } &&
                !client.ControlUsesQuic && bandwidth.TcpProbeDelay is { } delay)
                _ = ControlHeartbeat.ProbeOnce(ordered.Sequence, delay,
                    id => pendingPings.ContainsKey(id) && controlQueue.Depth == 0 && Volatile.Read(ref videoPaused) == 0,
                    probe => controlQueue.TryWrite(probe), ct);
        }
    }

    async Task RunNetworkProbeAsync(SessionClient client, CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
        {
            var action = networkProbe.Poll();
            if (action == NetworkProbeAction.Ping) client.NetworkChanged();
            if (action == NetworkProbeAction.Reconnect)
                throw new IOException("Host did not respond after the local network changed");
            if (action == NetworkProbeAction.Ping && !controlQueue.TryWrite(new Packet("ping-v2")))
                throw new IOException("Could not queue the network recovery probe");

            if (Volatile.Read(ref videoPaused) != 0) continue;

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
                    player.Muted = audioMuted || videoPaused != 0;
                    audioPlayer = player;
                    audioPathStatus = AndroidStrings.Format("Viewer.AudioPath",
                        SessionPaths.Label(path, AndroidStrings.Get("Viewer.PathDirect"), includeTransport: true)) +
                        $" · {codec}" + (carrier.Length == 0 ? "" : " " + carrier) +
                        (reason is null ? "" : " · " + AndroidStrings.Get(reason));
                }
                var playback = Task.Run(async () =>
                {
                    try { await player.RunAsync(current, cancellation, onFirstWrite, client.SystemAudioOpusBitrate,
                        datagramPath, report, client.Latency.Audio).ConfigureAwait(false); }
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
                if (packet.Kind is QuicRecoveryProtocol.OfferKind or QuicRecoveryProtocol.IceOfferKind or QuicRecoveryProtocol.RelayOfferKind)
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

                if (packet.Kind == SendToProtocol.OfferKind)
                {
                    Transfers?.ReceiveOffer(packet);
                    continue;
                }
                if (packet.Kind == FileRecoveryProtocol.OfferKind)
                {
                    Transfers?.Recover(packet);
                    continue;
                }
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
                    HandlePongPacket(client, packet, onPong);
                    continue;
                }

                if (packet.Kind == VideoPauseProtocol.Acknowledgement && client.SupportsVideoPause)
                {
                    if (!VideoPauseProtocol.ValidResponse(packet) || packet.Sequence <= acknowledgedVideoPause)
                        throw new InvalidDataException("Invalid video pause acknowledgement");
                    acknowledgedVideoPause = packet.Sequence;
                    if (DiagnosticLogPreference.Enabled)
                        global::Android.Util.Log.Info("RelaxDesk", $"video_pause acknowledged={packet.Up} revision={packet.Sequence}");
                    continue;
                }

                if (packet.Kind == WallpaperThumbnailProtocol.ResponseKind && client.SupportsWallpaperThumbnail)
                {
                    if (!WallpaperThumbnailProtocol.ValidResponse(packet))
                        throw new InvalidDataException("Invalid wallpaper thumbnail response");
                    if (packet.Data is { Length: > 0 } wallpaperBytes && packet.Text is { } wallpaperSha256)
                        WallpaperThumbnailReceived?.Invoke(wallpaperBytes, wallpaperSha256);
                    continue;
                }

                if (packet.Kind == TextInjectionProtocol.StatusKind && client.SupportsTextInjectionPolicy)
                {
                    if (!TextInjectionProtocol.ValidStatusPacket(packet, client.SupportsTextInjectionResults))
                        throw new InvalidDataException("Invalid text injection status");
                    TextInjectionStatusReceived?.Invoke(packet.Sequence, packet.Text!, ct);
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

                if (packet.Kind == HostResolutionMenu.Failed)
                {
                    if (packet.DisplayGeneration <= 0 || packet != new Packet(packet.Kind, DisplayGeneration: packet.DisplayGeneration))
                        throw new InvalidDataException("Malformed host resolution result");
                    ResolutionFailed?.Invoke();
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

    void HandlePongPacket(SessionClient client, Packet packet, Action onPong)
    {
        if (!pendingPings.TryRemove(packet.Sequence, out var sent)) return;
        long written = 0;
        bool sampled = client.CanRebindVideo && long.TryParse(packet.Text,
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out written);
        if (packet == new Packet("pong-v2", packet.Sequence, Text: sampled ? packet.Text : null, QuicSend: packet.QuicSend,
                VideoQueue: packet.VideoQueue, VideoFallbackReason: packet.VideoFallbackReason, AudioSendQueue: packet.AudioSendQueue) &&
            videoRecovery.Reply(sent.QueuedSequence, Environment.TickCount64, packet.VideoQueue is { Depth: > 0 }, written))
            return;
        client.ObserveControlPong(packet);
        if (packet == new Packet("pong-v2", packet.Sequence, QuicSend: packet.QuicSend))
            networkProbe.Acknowledge(packet.Sequence);
        double rtt = Stopwatch.GetElapsedTime(sent.Timestamp).TotalMilliseconds;
        onPong();
        client.Latency.Pong(rtt, client.SupportsMediaClock ? packet.VideoQueue?.Clock100Ns : null);
        bandwidth.ObserveControl(bandwidth.Snapshot.ControlQueueMs, controlQueue.Depth, rtt);
        telemetry.RecordRtt(rtt);
        var sample = telemetry.Sample();
        if (!OriginalPicture && Volatile.Read(ref videoPaused) == 0 && videoSettings is { } settings)
        {
            var network = client.ReadVideoNetworkStatistics();
            settings.Observe(new ConnectionQualitySample(qualityClock.Elapsed.TotalSeconds, rtt,
                sample.TotalReceived, Interlocked.Read(ref mediaBytes), sample.TotalDropped,
                client.VideoTransportRevision, client.HostVideoQueue, network?.HostSend, UsesDatagramVideo: network is not null,
                Relay: client.ReadSessionPaths().Video is SessionPath.Relay or SessionPath.RelayQuic));
        }
    }

    async Task RunVideoReaderAsync(SessionClient client, AndroidDisplaySession displaySession, bool pointerSync,
        bool hevcNegotiated, bool av1Negotiated, LosslessSurfacePresenter? lossless, Action<MediaFrame> presented, CancellationToken ct)
    {
        int lastW = 0, lastH = 0;
        UpdateSessionPaths(client);
        int revision = client.VideoTransportRevision;
        int lastConfirmedRevision = -1;
        long rxCount = 0;
        Channel<(MediaFrame Frame, long StartedTimestamp)>? losslessQueue = null;
        Task losslessPresenter = Task.CompletedTask;
        if (lossless is not null)
        {
            losslessQueue = Channel.CreateBounded<(MediaFrame Frame, long StartedTimestamp)>(
                new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
            var reader = losslessQueue.Reader;
            losslessPresenter = Task.Run(async () =>
            {
                await foreach (var item in reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    Surface? surface;
                    lock (surfaceLock) surface = currentSurface;
                    if (surface is not null && lossless.PresentLatest(surface))
                    {
                        double elapsed = Stopwatch.GetElapsedTime(item.StartedTimestamp).TotalMilliseconds;
                        diagnostics.Submitted();
                        diagnostics.Output(elapsed);
                        telemetry.RecordDecodedAndPresented(elapsed, "RGB Lossless");
                        presented(item.Frame);
                    }
                }
            }, ct);
        }
        try
        {
        while (!ct.IsCancellationRequested)
        {
            long readStarted = Stopwatch.GetTimestamp();
            var frame = await client.Video.Read(ct).ConfigureAwait(false);
            client.Latency.Received(frame.Sequence);
            if (client.ShouldReportRelayProgress())
                controlQueue.TryWrite(new Packet(RelayVideoBudget.Progress, Revision: frame.Sequence));
            videoRecovery.ObserveFrame(frame.Sequence);
            diagnostics.Add("video_read_wait", Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds);
            bool changed = revision != client.VideoTransportRevision;
            bool incomingKey = changed && frame.Codec == MediaCodec.H264 && frame.KeyFrame;
            if (changed)
            {
                revision = client.VideoTransportRevision;
                UpdateSessionPaths(client);
                if (!incomingKey) videoQueue?.RequestRecovery();
                if (DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Info("RelaxDesk", $"video_transport={client.Video.TransportName} fallback={client.VideoFallback}");
            }
            rxCount++;
            if (rxCount <= 3 && DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Info("RelaxDesk", $"Rx frame #{rxCount}: seq={frame.Sequence} codec={frame.Codec} {frame.Width}x{frame.Height} key={frame.KeyFrame} bytes={frame.Data.Length} dGen={frame.DisplayGeneration} vGen={frame.VideoGeneration}");
            if (frame.HevcHdr && !client.HevcHdrNegotiated)
                throw new InvalidDataException("Unnegotiated HEVC HDR frame");
            if (frame.Codec == MediaCodec.Hevc && !hevcNegotiated)
                throw new InvalidDataException("Unnegotiated HEVC frame");
            if (frame.Codec == MediaCodec.Av1 && !av1Negotiated)
                throw new InvalidDataException("Unnegotiated AV1 frame");
            if (!OriginalPicture && (PictureMode == AndroidPictureMode.Av1 && frame.Codec != MediaCodec.Av1 ||
                PictureMode == AndroidPictureMode.Hevc && frame.Codec != MediaCodec.Hevc ||
                PictureMode == AndroidPictureMode.H264 && frame.Codec != MediaCodec.H264))
                throw new VideoCodecUnavailableException();
            client.ConfirmVideoPath(frame);
            if (rxCount == 1 || revision != lastConfirmedRevision)
            {
                UpdateSessionPaths(client);
                lastConfirmedRevision = revision;
            }
            Interlocked.Add(ref mediaBytes, frame.Data.Length);
            bandwidth.Delivered(0, frame.Data.Length);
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
                if (incomingKey) videoQueue?.RequestRecovery();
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
                VideoSize = (lastW, lastH);
                VideoSizeChanged?.Invoke(lastW, lastH);
            }

            if (!pointerSync && frame.Metadata.Length > 0 && pointerParser.TryParse(frame.Metadata, out var pointer) && pointer is not null)
                PointerUpdated?.Invoke(pointer);

            if (lossless is not null)
            {
                telemetry.RecordReceived(frame.Width, frame.Height, 0);
                diagnostics.Received(frame, 0);
                lossless.StageFrame(frame);
                losslessQueue!.Writer.TryWrite((frame, losslessStarted));
                continue;
            }
            bool ok = incomingKey
                ? videoQueue!.TryEnqueuePathStart(frame, out var dropReason)
                : videoQueue!.TryEnqueue(frame, out dropReason);
            if (!ok && rxCount <= 5 && DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Warn("RelaxDesk", $"Queue dropped frame #{rxCount}: reason={dropReason}");
            telemetry.RecordReceived(frame.Width, frame.Height, videoQueue.Depth);
            diagnostics.Received(frame, videoQueue.Depth);
        }
        }
        finally
        {
            losslessQueue?.Writer.TryComplete();
            await Observe(losslessPresenter).ConfigureAwait(false);
        }
    }

    async Task RunDecodeLoopAsync(CancellationToken ct)
    {
        // Keep one pending dequeue and one reusable periodic poll timer. Output can become
        // ready without another incoming frame, particularly on an unchanged desktop.
        using var pollTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        var pending = videoQueue!.DequeueAsync(ct).AsTask();
        var tick = pollTimer.WaitForNextTickAsync(ct).AsTask();
        while (!ct.IsCancellationRequested)
        {
            if (!pending.IsCompleted)
                await Task.WhenAny(pending, tick).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (tick.IsCompleted)
            {
                if (!await tick.ConfigureAwait(false)) break;
                tick = pollTimer.WaitForNextTickAsync(ct).AsTask();
            }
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
}
