using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;
using RelaxDesk.SharedUI;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Windows.Diagnostics;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private sealed partial class ConnectionAttemptRunner
    {
        private Task _recoveryProbe = Task.CompletedTask;
        private Task _audioRecovery = Task.CompletedTask;

        private void RequestKeyFrame()
        {
            if (!ReferenceEquals(window._session, _cancellation) || _cancellation.IsCancellationRequested) return;
            Interlocked.Increment(ref _keyframeRequests);
            if (!window._outgoing.Writer.TryWrite(new Packet("keyframe-v2", ++window._sequence))) _cancellation.Cancel();
        }

        private void RequestManualRefresh()
        {
            long now = Stopwatch.GetTimestamp();
            if (_lastManualRefresh is long last && Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromSeconds(1)) return;
            _lastManualRefresh = now;
            RequestKeyFrame();
        }

        private async Task HideMediaNoticeAsync(string warning)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(8), _cancellation.Token); }
            catch (OperationCanceledException) { return; }
            if (ReferenceEquals(window._session, _cancellation) && _displayedMediaWarning == warning)
            {
                window.mediaNotice.Visibility = Visibility.Collapsed;
                _gpuMediaNotice?.Close();
                _gpuMediaNotice = null;
            }
        }

        private async Task ProbeVideoSettingsAsync(MediaFrame initial)
        {
            int beforeIdle = Volatile.Read(ref _receivedFrames);
            try
            {
                await Task.Delay(1_500, _cancellation.Token);
                if (window._videoSettingsSession is not { Ready: true } model || !MediaProtocol.IsStandardVideo(window._settingsCodec))
                    throw new IOException("Video settings probe requires a ready H.264 session");
                var current = model.Current;
                int minimum = VideoSettingsProtocol.MinimumBitrate;
                int bitrate = current.Bitrate > minimum ? Math.Max(minimum, current.Bitrate / 2) : minimum * 2;
                _probeRequest = (current with { Generation = current.Generation + 1, Bitrate = bitrate },
                    initial.Width, initial.Height, Stopwatch.GetTimestamp(), Volatile.Read(ref _receivedFrames) - beforeIdle);
                window.RequestVideoSettings(current.FramesPerSecond, bitrate, current.MaximumHeight);
                if (!model.Pending) throw new IOException("Video settings probe did not submit a request");
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
            catch (Exception error) { Failed("video-settings", "video-settings-probe", error); _cancellation.Cancel(); }
        }

        private int _lastStatusWidth, _lastStatusHeight;
        private bool? _lastStatusGpu;
        private volatile bool _hasPresentedUiState;
        private int _lastPresentedWidth, _lastPresentedHeight, _lastPresentedVideoGeneration;
        private long _lastPresentedDisplayGeneration;
        private bool _lastPresentedGpu, _lastPresentedHardwareEncoded, _lastPresentedHardwareDecoded, _lastPresentedHevcHdr;
        private MediaCodec _lastPresentedCodec;
        private ViewportOptions? _lastPresentedViewport;
        private EncoderFallbackReason _lastPresentedRuntimeFallback;
        private long _pendingEncoderStatusSequence;

        private bool NeedsUiDispatch(bool gpu, MediaFrame frame, ViewportOptions? drawnViewport, bool hardwareDecoded)
        {
            if (!_hasPresentedUiState || !gpu ||
                window._smoke is not null || _videoSettingsTest || _autoRecoveryTest || App.VerificationMode ||
                window._videoPresentedForPauseVerification is not null ||
                Volatile.Read(ref _videoResumeRequestedAt) != 0)
                return true;

            if (frame.Width != _lastPresentedWidth ||
                frame.Height != _lastPresentedHeight ||
                gpu != _lastPresentedGpu ||
                frame.VideoGeneration != _lastPresentedVideoGeneration ||
                frame.DisplayGeneration != _lastPresentedDisplayGeneration ||
                frame.Codec != _lastPresentedCodec ||
                frame.HardwareEncoded != _lastPresentedHardwareEncoded ||
                hardwareDecoded != _lastPresentedHardwareDecoded ||
                frame.HevcHdr != _lastPresentedHevcHdr ||
                !ReferenceEquals(drawnViewport, _lastPresentedViewport))
                return true;

            long pendingEncoderSeq = Interlocked.Read(ref _pendingEncoderStatusSequence);
            if (pendingEncoderSeq > 0 && frame.Sequence >= pendingEncoderSeq)
                return true;

            if (!window._viewportInputReady ||
                window._reconnectCover is not null ||
                window._windowResolutionPending ||
                window._restoreVideoPreferences)
                return true;

            if (window._displaySession is { Ready: false })
                return true;

            if (window._videoSettingsSession is { } videoSettings &&
                (!videoSettings.Ready || videoSettings.Pending ||
                 videoSettings.PresentedRuntimeFallback != _lastPresentedRuntimeFallback))
                return true;

            return false;
        }

        private void Presented(bool gpu, MediaFrame frame, double decodeMs, ViewportOptions? drawnViewport = null,
            string? transport = null, long receivedAt = 0, bool hardwareDecoded = false)
        {
            long presentedAt = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref _lastPresentation, presentedAt);
            _connection.ReportVideoPresentation(frame);
            _blurTrace?.Presented(frame, presentedAt, _connection.VideoTransportRevision);
            if (gpu) Interlocked.Increment(ref _gpuFrames); else Interlocked.Increment(ref _cpuFrames);
            switch (gpu)
            {
                case false when frame.Codec == MediaCodec.H264 && frame.VideoGeneration > _lastTimedCpuVideoGeneration:
                    _lastTimedCpuVideoGeneration = frame.VideoGeneration;
                    _metrics.Add("decode_h264_generation_start", decodeMs);
                    break;
                case true when frame.Codec == MediaCodec.H264 && frame.VideoGeneration > _lastTimedGpuVideoGeneration:
                    _lastTimedGpuVideoGeneration = frame.VideoGeneration;
                    _metrics.Add("decode_h264_gpu_generation_start", decodeMs);
                    if (receivedAt != 0) _metrics.Add("gpu_generation_first_submit", Stopwatch.GetElapsedTime(receivedAt).TotalMilliseconds);
                    break;
            }

            if (_connectedAt != 0 && Interlocked.Exchange(ref _firstFrameLogged, 1) == 0)
            {
                var paths = _connection.ReadConfirmedPaths();
                ViewerSessionLog.Record(FormattableString.Invariant(
                    $"first-frame after_connect_ms={Stopwatch.GetElapsedTime(_connectedAt).TotalMilliseconds:F0} attempt_ms={Stopwatch.GetElapsedTime(_attemptStarted).TotalMilliseconds:F0} reconnect={previousPin is not null} width={frame.Width} height={frame.Height} transport={transport ?? _connection.Video.TransportName} video_path={paths?.Video.ToString() ?? "unknown"} control_path={_connection.ReadSessionPaths().Control}"),
                    correlationId: _diagnosticId);
            }
            _metrics.Frame(0);
            double now = _pacing.Elapsed.TotalMilliseconds;
            if (_lastFrameTime > 0) _metrics.Add("frame_interval", now - _lastFrameTime);
            _lastFrameTime = now;
            int count = window._smoke?.RequiredDisplayGeneration is > 0 &&
                frame.DisplayGeneration < window._smoke.RequiredDisplayGeneration ? 0 : Interlocked.Increment(ref window._smokeFrames);

            void Update()
            {
                if (!ReferenceEquals(window._session, _cancellation) || _cancellation.IsCancellationRequested) return;
                try
                {
                    window.InjectPipelineFault("viewer-update");
                    if (!window.AcceptVideoFrame(frame)) return;
                    if (count == 1 && window._smoke?.RequiredDisplayGeneration is > 0)
                        Console.WriteLine($"WPF presented display generation {frame.DisplayGeneration}: {frame.Width}x{frame.Height}");
                    window.SetViewportVideoSize(frame.Width, frame.Height);
                    if (gpu && drawnViewport is not null) window.ViewportDrawn(drawnViewport);
                    if (_lastStatusWidth != frame.Width || _lastStatusHeight != frame.Height || _lastStatusGpu != gpu)
                    {
                        _lastStatusWidth = frame.Width;
                        _lastStatusHeight = frame.Height;
                        _lastStatusGpu = gpu;
                        LocalizedText.Bind(window.status, "Text", "Viewer.StatusConnectedFormat", frame.Width, frame.Height,
                            Strings.Get(gpu ? "Viewer.DisplayModeGpu" : "Viewer.DisplayModeCompat"));
                    }
                    string? fallback = target.H264444 && frame.Codec != MediaCodec.H264444
                        ? _highChroma is null ? "Viewer.Picture444LocalFallback" : _negotiated444
                            ? "Viewer.Picture444RuntimeFallback" : "Viewer.Picture444HostFallback"
                        : null;
                    window.DisplayPresented(frame);
                    window.ExerciseWindow(count);
                    if (window._smoke?.GatewayProbe == true)
                        Console.WriteLine($"gateway_present utc_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
                    window._videoPresentedForPauseVerification?.Invoke(frame);
                    if (_videoResumeRequestedAt != 0 && receivedAt >= _videoResumeRequestedAt && frame.KeyFrame)
                    {
                        double resumeMs = Stopwatch.GetElapsedTime(_videoResumeRequestedAt).TotalMilliseconds;
                        _videoResumeRequestedAt = 0;
                        if (DiagnosticLogSetting.Viewer.Detailed)
                            ViewerSessionLog.Record(FormattableString.Invariant($"video_resume submit_ms={resumeMs:F2} sequence={frame.Sequence}"),
                                correlationId: _diagnosticId);
                    }
                    _connection.Latency.Presented(frame, receivedAt);
                    window._audioSession?.VideoPresented(frame.Timestamp100Ns);
                    window.VideoSettingsPresented(frame);
                    var runtimeFallback = window._videoSettingsSession?.PresentedRuntimeFallback ?? EncoderFallbackReason.None;
                    string? warning = runtimeFallback switch
                    {
                        EncoderFallbackReason.HardwareFailed => "Viewer.HardwareEncoderFailed",
                        EncoderFallbackReason.QualityBudgetExceeded => frame.Codec == MediaCodec.H264
                            ? "Viewer.QualityBudgetExceeded" : "Viewer.SoftwareEncoderUnavailable",
                        _ => fallback
                    };
                    if (warning is not null && warning != _displayedMediaWarning)
                    {
                        _displayedMediaWarning = warning;
                        _gpuMediaNotice?.Close();
                        _gpuMediaNotice = null;
                        if (gpu)
                        {
                            window.mediaNotice.Visibility = Visibility.Collapsed;
                            if (window.IsActive || App.VerificationMode)
                            {
                                _gpuMediaNotice = new GpuMediaNotice(window, window.videoPanel, warning);
                                _gpuMediaNotice.Closed += (_, _) => _gpuMediaNotice = null;
                                _gpuMediaNotice.Show();
                            }
                        }
                        else
                        {
                            LocalizedText.Bind(window.mediaNoticeText, "Text", warning);
                            window.mediaNotice.Visibility = Visibility.Visible;
                            FluentMotion.PlaySlideIn(window.mediaNotice, offsetY: -10, durationMs: 180);
                        }
                        _ = HideMediaNoticeAsync(warning);
                    }
                    else if (warning is null) window.mediaNotice.Visibility = Visibility.Collapsed;

                    window._sessionToolbar?.SetMediaPath(frame, gpu, fallback, hardwareDecoded, runtimeFallback);
                    if (window._smoke?.BitmapProbeStatistics == true && _statisticsProbe is null)
                    {
                        window.OpenStatistics(expandPerformance: true);
                        _statisticsProbe = window._statisticsWindow;
                    }
                    window.UpdateDisplayWindows(frame, gpu);
                    if (window._displaySession is not { Ready: false })
                    {
                        window.FinishReconnectView(resumed: true);
                        window.RestoreReconnectDisplays();
                    }
                    _lastPresentedWidth = frame.Width;
                    _lastPresentedHeight = frame.Height;
                    _lastPresentedGpu = gpu;
                    _lastPresentedVideoGeneration = frame.VideoGeneration;
                    _lastPresentedDisplayGeneration = frame.DisplayGeneration;
                    _lastPresentedCodec = frame.Codec;
                    _lastPresentedHardwareEncoded = frame.HardwareEncoded;
                    _lastPresentedHardwareDecoded = hardwareDecoded;
                    _lastPresentedHevcHdr = frame.HevcHdr;
                    _lastPresentedViewport = drawnViewport;
                    _lastPresentedRuntimeFallback = runtimeFallback;
                    long pendingEncoderSeq = Interlocked.Read(ref _pendingEncoderStatusSequence);
                    if (pendingEncoderSeq > 0 && frame.Sequence >= pendingEncoderSeq)
                        Interlocked.CompareExchange(ref _pendingEncoderStatusSequence, 0, pendingEncoderSeq);
                    _hasPresentedUiState = true;
                    if (_videoSettingsTest)
                    {
                        _videoSettingsProbe ??= ProbeVideoSettingsAsync(frame);
                        if (_probeRequest is { } sample && frame.VideoGeneration >= sample.Settings.Generation)
                        {
                            if (!gpu || receivedAt < sample.Started || frame.Codec != MediaCodec.H264 ||
                                frame.Width != sample.Width || frame.Height != sample.Height ||
                                window._videoSettingsSession is not { Pending: false } model || model.Current != sample.Settings)
                                throw new IOException("Video settings probe did not present the requested generation at the original size");
                            Console.WriteLine(FormattableString.Invariant(
                                $"video_settings_probe generation={frame.VideoGeneration} size={frame.Width}x{frame.Height} bitrate={sample.Settings.Bitrate} idle_window_frames={sample.IdleFrames} request_to_present_ms={Stopwatch.GetElapsedTime(sample.Started, presentedAt).TotalMilliseconds:F2}"));
                            _videoSettingsProbePassed = true;
                            _cancellation.Cancel();
                        }
                    }
                    else if (_autoRecoveryTest)
                    {
                        switch (transport)
                        {
                            case "TCP/TLS":
                                if (_recoveryTcpFrames++ == 0) _firstRecoveryTcpFrame = Stopwatch.GetTimestamp();
                                break;
                            case "UDP":
                                if (_recoveryUdpFrames++ == 0 && _recoveryTcpFrames > 0)
                                    _recoveryFrameIntervalMs = Stopwatch.GetElapsedTime(_firstRecoveryTcpFrame).TotalMilliseconds;
                                break;
                        }
                        if (_recoveryTcpFrames >= 5 && _recoveryUdpFrames >= 5 && Interlocked.Read(ref _heartbeatReplies) >= 2)
                            _cancellation.Cancel();
                    }
                    else if (window._smoke is not null && !window._smoke.ReconnectTest && !window._smoke.IdleSessionTest &&
                        !window._smoke.IdleRepaintTest && !window._smoke.FixedMediaBudget &&
                        (_bitmapProbe?.Complete ?? count >= window._smoke.Frames) && !window._smoke.CloseWhileStreaming)
                        _cancellation.Cancel();
                }
                catch (Exception error) { Failed("ui-state", "viewer-update", error); _cancellation.Cancel(); }
            }

            if (window.Dispatcher.CheckAccess())
            {
                Update();
            }
            else if (NeedsUiDispatch(gpu, frame, drawnViewport, hardwareDecoded))
            {
                window.Dispatcher.BeginInvoke(Update);
            }
            else
            {
                _connection.Latency.Presented(frame, receivedAt);
                window._audioSession?.VideoPresented(frame.Timestamp100Ns);
            }
        }

        private void QueueBitmapSubmit()
        {
            // Keep at most one queued notification. The dispatcher takes the newest decoded frame.
            if (Interlocked.Exchange(ref _bitmapSubmitPending, 1) == 0)
                _ = window.Dispatcher.InvokeAsync(_submitBitmap, DispatcherPriority.Render, _cancellation.Token);
        }

        private void RestorePendingBitmap()
        {
            if (window.image.IsVisible && window.WindowState != WindowState.Minimized && _decoded.Depth != 0) QueueBitmapSubmit();
        }

        private void UpdateVideoPause()
        {
            if (window._updateVideoPause is null || !_connection.SupportsVideoPause || _cancellation.IsCancellationRequested) return;
            _independentPaused.RemoveWhere(static view => view.IndependentStop is null || !view.IndependentFrame || view.Closing);
            foreach (var view in window._displayWindows)
            {
                if (!view.IndependentFrame || view.IndependentStop is null || view.Closing) continue;
                bool hidden = view.Window.WindowState == WindowState.Minimized;
                if (hidden ? _independentPaused.Add(view) : _independentPaused.Remove(view))
                    SendVideoPause(hidden, view.Region.DisplayId, view.Region.Generation);
            }
            bool paused = window.WindowState == WindowState.Minimized &&
                !window._displayWindows.Any(static view => !view.Closing && !view.IndependentOnly && !view.IndependentFrame &&
                    view.Window.IsVisible && view.Window.WindowState != WindowState.Minimized);
            if (_videoPaused == paused) return;
            Volatile.Write(ref _videoPaused, paused);
            if (paused)
            {
                _keyRecovery.Reset();
                Interlocked.Exchange(ref _lastPresentation, 0);
            }
            _videoResumeRequestedAt = paused ? 0 : Stopwatch.GetTimestamp();
            if (paused)
                while (_decoded.TryRead(out var obsolete)) obsolete.Frame.Dispose();
            window._audioPlaybackClock?.SetVideoPaused(paused);
            SendVideoPause(paused);
        }

        private void SendVideoPause(bool paused, string? displayId = null, long displayGeneration = 0)
        {
            long revision = Interlocked.Increment(ref _videoPauseSequence);
            if (displayId is null && DiagnosticLogSetting.Viewer.Detailed)
                ViewerSessionLog.Record($"video_pause requested={paused} revision={revision} video_rx_bytes={Interlocked.Read(ref _videoReceivedBytes)}",
                    correlationId: _diagnosticId);
            if (!window._outgoing.TryWrite(VideoPauseProtocol.Change(revision, paused, displayId, displayGeneration)))
                _cancellation.Cancel();
        }

        private void BitmapWindowStateChanged(object? sender, EventArgs args)
        {
            UpdateVideoPause();
            RestorePendingBitmap();
        }

        private void BitmapVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => RestorePendingBitmap();
        private void RenderPendingBitmap(object? sender, EventArgs args) => SubmitDecodedFrame();

        private void SubmitDecodedFrame()
        {
            if (_cancellation.IsCancellationRequested || !window.image.IsVisible || window.WindowState == WindowState.Minimized) return;
            try
            {
                if (!_decoded.TryRead(out var submission)) return;
                var frame = submission.Frame;
                try
                {
                    if (!window.AcceptVideoFrame(frame.Frame)) { Interlocked.Increment(ref _skipped); return; }
                    window.InjectPipelineFault("cpu-submit");
                    double submitMilliseconds = _cpu.Submit(frame);
                    _bitmapProbe?.Record(frame, _connection.Video.TransportName, submission.ReceivedAt, submitMilliseconds, window.image.Source as BitmapSource);
                    _metrics.Add("render_submit", submitMilliseconds);
                }
                finally
                {
                    if (!_cpu.IsRetaining(frame)) frame.Dispose();
                }
                if (!window._viewportInputReady) window.ApplyViewport();
                _metrics.Add("decode", frame.DecodeMilliseconds);
                if (frame.Timing.ConversionMs > 0) _metrics.Add("decode_color_conversion", frame.Timing.ConversionMs);
                _metrics.Add("readback", frame.Timing.ReadbackMs);
                _metrics.Add("decode_to_render_submit", Stopwatch.GetElapsedTime(frame.DecodedAt).TotalMilliseconds);
                _metrics.Add("video_submit_latency", Stopwatch.GetElapsedTime(submission.ReceivedAt).TotalMilliseconds);
                Presented(false, frame.Frame, frame.DecodeMilliseconds, transport: submission.Transport,
                    receivedAt: submission.ReceivedAt, hardwareDecoded: frame.HardwareDecoded);
                if (!window._lockedConsoleInput && !_connection.SignInGrant.HasValue && window.ThumbnailFrame is { } thumbnail)
                {
                    window.ThumbnailFrame = null;
                    thumbnail(frame);
                }
                if (Interlocked.Exchange(ref window._captureManualThumbnailPending, 0) != 0 &&
                    !window._lockedConsoleInput && !_connection.SignInGrant.HasValue && window.ManualThumbnailFrame is { } manualThumbnail)
                {
                    manualThumbnail(frame);
                }
                if (_budgetComplete && _decoded.Depth == 0) _cancellation.Cancel();
            }
            catch (Exception error) { Failed("cpu-render", "cpu-submit", error); _cancellation.Cancel(); }
        }

        private async Task RunControlWriterAsync()
        {
            void ObserveQueue(Packet packet, double elapsed)
            {
                bool input = packet.Kind is "input" or "input-v2";
                if (input) Interlocked.Increment(ref _inputPackets);
                _metrics.Add(input ? "input_queue" : "control_queue", elapsed);
            }
            await foreach (var packet in window._outgoing.Reader.ReadAllAsync(_cancellation.Token, ObserveQueue))
                if (_connection.SupportsControlFallback) await _connection.WriteControl(packet, _cancellation.Token);
                else await Wire.Write(_controlTraffic!, packet, _cancellation.Token);
        }

        private async Task RunControlReaderAsync()
        {
            var permissionGate = _permissionGate!;
            while (true)
            {
                var packet = await (_connection.SupportsControlFallback
                    ? _connection.ReadControl(_cancellation.Token)
                    : SessionControl.Read(_controlTraffic!, _cancellation.Token));
                if (ConnectionRecovery.IsExplicitEnd(packet)) throw new RemoteSessionEndedException(packet.EndReason);

                switch (packet.Kind)
                {
                    case DisplayVideoChannel.OfferKind or DisplayVideoChannel.UnavailableKind:
                        _ = window.Dispatcher.InvokeAsync(() => window.ReceiveIndependentDisplay(_connection, packet, _cancellation.Token));
                        continue;

                    case MicrophoneControl.Offer or MicrophoneControl.Status:
                    {
                        long request = Interlocked.Read(ref window._microphoneReplySequence);
                        if (!MicrophoneControl.IsReply(packet, request, _connection.SupportsMicrophone,
                                _connection.MicrophoneUnavailable is not null))
                            continue;
                        _ = window.Dispatcher.BeginInvoke(() =>
                        {
                            if (ReferenceEquals(window._microphoneConnection, _connection)) window.HandleMicrophoneReply(packet);
                        });
                        continue;
                    }

                    case TcpVideoRebindProtocol.Offer:
                        await _connection.RebindVideo(packet, _cancellation.Token);
                        ViewerSessionLog.Record("video_rebind attached", correlationId: _diagnosticId);
                        break;

                    case "pong-v2":
                        HandlePong(packet);
                        continue;

                    case ClipboardRecoveryProtocol.OfferKind:
                        if (!_connection.AcceptClipboardRecoveryOffer(packet))
                            throw new InvalidDataException("Unexpected clipboard recovery offer");
                        if (ClipboardFormats.Granted(permissionGate).Any) _clipboardOffers?.TryWrite(packet);
                        continue;

                    case AudioRecoveryProtocol.OfferKind:
                        if (_connection.SupportsAudioRecovery && _audioRecovery.IsCompleted &&
                            AudioRecoveryProtocol.IsOffer(packet, 0) && permissionGate.Allows(SessionCapabilities.SystemAudio))
                            _audioRecovery = window.RecoverAudio(_connection, packet, permissionGate, _audioCounters, _metrics, _cancellation.Token);
                        continue;

                    case FileRecoveryProtocol.OfferKind:
                        HandleFileRecoveryOffer(packet, permissionGate);
                        continue;

                    case QuicRecoveryProtocol.OfferKind or QuicRecoveryProtocol.IceOfferKind or QuicRecoveryProtocol.RelayOfferKind:
                        if (!_connection.SupportsQuicRecovery || !_recoveryProbe.IsCompletedSuccessfully)
                            throw new InvalidDataException("Unexpected QUIC recovery offer");
                        _recoveryProbe = Task.Run(() => Observe(async () =>
                        {
                            var result = await _connection.ProbeQuicRecovery(packet, _cancellation.Token, description =>
                            {
                                if (!window._outgoing.TryWrite(description)) throw new IOException("ICE recovery description could not be queued");
                            });
                            if (!window._outgoing.TryWrite(result)) throw new IOException("QUIC recovery result could not be queued");
                        }, "media", "quic-recovery"));
                        continue;
                }

                if (VideoSettingsProtocol.IsState(packet.Kind))
                {
                    if (window.ReceiveVideoSettings(packet, _cancellation.Token))
                        _ = window.Dispatcher.BeginInvoke((Action)RequestKeyFrame);
                    continue;
                }

                if (HandleSecondaryControlPacket(packet, permissionGate)) continue;
            }
        }

        private void HandlePong(Packet packet)
        {
            Interlocked.Increment(ref _heartbeatReplies);
            long written = 0;
            bool sampled = _connection.CanRebindVideo && long.TryParse(packet.Text,
                NumberStyles.None, CultureInfo.InvariantCulture, out written);
            bool validPong = packet == new Packet("pong-v2", packet.Sequence, Text: sampled ? packet.Text : null, QuicSend: packet.QuicSend,
                VideoQueue: packet.VideoQueue, VideoFallbackReason: packet.VideoFallbackReason, AudioSendQueue: packet.AudioSendQueue);
            if (validPong && _stall.Acknowledge(packet.Sequence, Environment.TickCount64, packet.VideoQueue is { Depth: > 0 },
                sampled && written > Interlocked.Read(ref _lastVideoReceived)))
                return;
            if (_roundTrip.Reply(packet.Sequence) is { } rtt)
            {
                _connection.ObserveControlPong(packet);
                if (validPong) _networkProbe.Acknowledge(packet.Sequence);
                _connection.Latency.Pong(rtt, _connection.SupportsMediaClock ? packet.VideoQueue?.Clock100Ns : null);
                _metrics.Add("control_rtt", rtt);
                Volatile.Write(ref _latestControlRtt, rtt);
                var counters = _metrics.ReadCounters();
                var network = _connection.ReadVideoNetworkStatistics();
                if (window._smoke?.GatewayProbe == true && network is { Quic: { } pathStats })
                    Console.WriteLine($"gateway_native utc_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} revision={_connection.VideoTransportRevision} rx={pathStats.ReceivedPackets} reordered={pathStats.ReorderedPackets} drops={pathStats.ReceiverQueueDrops} host_tx={network?.HostSend?.SentPackets} host_drops={network?.HostSend?.VideoQueueDrops}");
                var quality = new ConnectionQualitySample(counters.ElapsedSeconds, rtt, Volatile.Read(ref _receivedFrames), counters.ApplicationBytes,
                    _decoded.Dropped + Interlocked.Read(ref _skipped), _connection.VideoTransportRevision, _connection.HostVideoQueue, network?.HostSend,
                    UsesDatagramVideo: network is not null, Relay: _connection.ReadSessionPaths().Video is SessionPath.Relay or SessionPath.RelayQuic);
                _ = window.Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(window._session, _cancellation) || _cancellation.IsCancellationRequested) return;
                    if (!_videoSettingsTest && !_videoPaused) window.ObserveAutomaticVideoQuality(quality);
                    window.ObserveMicrophoneQuality(rtt);
                });
            }
        }

        private void HandleFileRecoveryOffer(Packet packet, AccessGate permissionGate)
        {
            if (!_connection.SupportsFileRecovery || !FileRecoveryProtocol.IsOffer(packet) ||
                Interlocked.Exchange(ref _fileOfferReceived, 1) != 0)
                throw new InvalidDataException("Unexpected file recovery offer");
            if (!permissionGate.Allows(SessionCapabilities.FileTransfer)) return;
            _fileRecovery = Observe(() => window.Dispatcher.InvokeAsync(async () =>
            {
                var replacement = await _connection.ReattachFile(packet, _cancellation.Token);
                _cancellation.Token.ThrowIfCancellationRequested();
                window._fileClient?.RetireTransportForRecovery();
                window._pendingClipboardCopy = null;
                window._activeClipboardCopy?.Cancel();
                if (window._automaticClipboardCopy is { } copy) await copy;
                window._fileClipboardTransfer = null;
                await window.EndFileSession(_connection);
                _cancellation.Token.ThrowIfCancellationRequested();
                _fileTraffic = new(replacement, sharedCounters: _fileCounters);
                await window.StartFileSession(_connection, _fileTraffic, _cancellation.Token, error => Failed("file", "file-read", error));
                _fileRecovered.TrySetResult();
            }).Task.Unwrap(), "file", "file-read");
        }

        private bool HandleSecondaryControlPacket(Packet packet, AccessGate permissionGate)
        {
            switch (packet.Kind)
            {
                case VideoEncoderStatusProtocol.Kind:
                {
                    if (!VideoEncoderStatusProtocol.Valid(packet))
                        throw new InvalidDataException("Invalid video encoder status");
                    var encoder = packet.EncoderStatus!.Value;
                    if (window._smoke?.BitmapProbeFrameRate is not null)
                        Console.WriteLine($"bitmap_probe_encoder sequence={packet.Sequence} rate_limit_fps={encoder.FrameRateLimit} software_pacing_limited={encoder.SoftwarePacingLimited} bitrate_pacing_limited={encoder.BitratePacingLimited}");
                    Interlocked.Exchange(ref _pendingEncoderStatusSequence, packet.Sequence);
                    _ = window.Dispatcher.BeginInvoke(() =>
                    {
                        if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested)
                            window._sessionToolbar?.SetEncoderStatus(packet.Sequence, encoder);
                    });
                    return true;
                }

                case PointerProtocol.UpdateKind:
                {
                    if (!_connection.SupportsPointerSync || !PointerProtocol.ValidPacket(packet, _connection.DisplayVersion != 0))
                    {
                        ViewerSessionLog.Cursor(_connection.DiagnosticSessionId, "reject", detail: "reason=invalid_pointer_packet");
                        throw new InvalidDataException("Unnegotiated or malformed pointer update");
                    }
                    var pointerUpdate = packet.Pointer!;
                    ViewerSessionLog.Cursor(_connection.DiagnosticSessionId, "receive", pointerUpdate);
                    byte[] rawShape = [];
                    if (pointerUpdate.Mode == RemoteCursorMode.Shape)
                    {
                        try { rawShape = PointerProtocol.ExpandShape(pointerUpdate, _connection.DisplayVersion != 0); }
                        catch (InvalidDataException error)
                        {
                            ViewerSessionLog.Cursor(_connection.DiagnosticSessionId, "fallback", pointerUpdate,
                                "reason=shape_decode effective_mode=Default", error);
                            pointerUpdate = new RemotePointerUpdate(RemoteCursorMode.Default, DisplayGeneration: pointerUpdate.DisplayGeneration);
                        }
                    }
                    window._pointerUpdateForVerification?.Invoke(pointerUpdate);
                    _ = window.Dispatcher.BeginInvoke(() =>
                    {
                        if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested)
                            window.ApplySyncedPointerOnUi(pointerUpdate, rawShape);
                    }, DispatcherPriority.Send);
                    return true;
                }
            }

            if (packet == new Packet("desktop-paused-v2"))
            {
                _ = window.Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(window._session, _cancellation) || _cancellation.IsCancellationRequested) return;
                    window.ReleaseHeldInputs();
                    window.ResetSyncedPointerToDefault();
                });
                return true;
            }
            if (packet == new Packet("desktop-resumed-v2")) return true;

            switch (packet.Kind)
            {
                case HostResolutionMenu.Failed:
                    if (packet.DisplayGeneration <= 0 || packet != new Packet(packet.Kind, DisplayGeneration: packet.DisplayGeneration))
                        throw new InvalidDataException("Malformed host resolution result");
                    _ = window.Dispatcher.BeginInvoke(() =>
                    {
                        if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested)
                            FluentDialog.ShowMessage(window, Strings.Get("Viewer.ResolutionFailed"),
                                Strings.Get("Viewer.HostResolution"), FluentDialogTone.Warning);
                    });
                    return true;
                case "display-state-v2" or "display-topology-v2":
                    if (window._displaySession is null || packet.DisplayState is null || packet != new Packet(packet.Kind, DisplayState: packet.DisplayState))
                        throw new InvalidDataException("Unnegotiated or malformed display update");
                    if (packet.Kind == "display-topology-v2")
                    {
                        if (_connection.DisplayVersion != DisplayProtocol.TopologyVersion)
                            throw new InvalidDataException("Unnegotiated topology update");
                        window._displaySession.ReceiveTopology(packet.DisplayState);
                        _ = window.Dispatcher.BeginInvoke(() =>
                        {
                            if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested)
                                window.ApplyDisplayTopology(packet.DisplayState, _cpu);
                        });
                    }
                    else
                    {
                        window._displaySession.Receive(packet.DisplayState);
                        _ = window.Dispatcher.BeginInvoke(() =>
                        {
                            if (!ReferenceEquals(window._session, _cancellation) || _cancellation.IsCancellationRequested ||
                                window._displaySession?.Generation != packet.DisplayState.Generation) return;
                            window.RefreshRemoteCursorDpi();
                            if (_connection.DisplayVersion == DisplayProtocol.TopologyVersion)
                                window.ApplyDisplayTopology(packet.DisplayState, _cpu);
                            else
                            {
                                window.RefreshDisplayMenu();
                                if (!window._outgoing.TryWrite(new("keyframe-v2", ++window._sequence))) _cancellation.Cancel();
                            }
                        });
                    }
                    return true;

                case VideoPauseProtocol.Acknowledgement when _connection.SupportsVideoPause:
                    if (!VideoPauseProtocol.ValidResponse(packet) ||
                        packet.Sequence <= _acknowledgedVideoPause || packet.Sequence > Volatile.Read(ref _videoPauseSequence))
                        throw new InvalidDataException("Invalid video pause acknowledgement");
                    _acknowledgedVideoPause = packet.Sequence;
                    if (packet.DisplayId is null && DiagnosticLogSetting.Viewer.Detailed)
                        ViewerSessionLog.Record($"video_pause acknowledged={packet.Up} revision={packet.Sequence} video_rx_bytes={Interlocked.Read(ref _videoReceivedBytes)}",
                            correlationId: _diagnosticId);
                    window._videoPauseAcknowledgedForVerification?.Invoke(packet.Up);
                    return true;

                case WallpaperThumbnailProtocol.ResponseKind when _connection.SupportsWallpaperThumbnail:
                    if (!WallpaperThumbnailProtocol.ValidResponse(packet))
                        throw new InvalidDataException("Invalid wallpaper thumbnail response");
                    if (packet.Data is { Length: > 0 } wallpaperBytes && packet.Text is { } wallpaperSha256)
                        window.WallpaperThumbnailReceived?.Invoke(wallpaperBytes, wallpaperSha256);
                    return true;

                case TextInjectionProtocol.StatusKind when _connection.SupportsTextInjectionPolicy:
                    if (!TextInjectionProtocol.ValidStatusPacket(packet, _connection.SupportsTextInjectionResults))
                        throw new InvalidDataException("Invalid text injection status");
                    string textStatus = packet.Text!;
                    _ = window.Dispatcher.BeginInvoke(() => window.ShowTextStatus(_cancellation, packet.Sequence, textStatus));
                    return true;

                case "component-unavailable-v5" when packet.Features is [var feature] && _connection.Features.Contains(feature):
                    permissionGate.RevokeFeature(feature);
                    _ = window.Dispatcher.BeginInvoke(() =>
                    {
                        if (!ReferenceEquals(window._sessionPermissions, permissionGate)) return;
                        if (SessionCapabilities.IsClipboard(feature))
                        {
                            window.StopFileClipboard();
                            SessionCapabilities.RevokeClipboard(permissionGate);
                            window._richClipboardSession?.Stop();
                        }
                        else switch (feature)
                        {
                            case SessionCapabilities.FileTransfer:
                                window.StopFileClipboard();
                                window._fileQueue?.Interrupt();
                                break;
                            case SessionCapabilities.SystemAudio:
                                window._audioSession?.Stop();
                                window.RefreshAudioToolbar();
                                break;
                        }
                        LocalizedText.Bind(window.status, "Text", "Session.ComponentUnavailable");
                    });
                    return true;

                default:
                    throw new InvalidDataException("Unexpected control response");
            }
        }
    }
}
