using RelaxDesk.Windows.Viewer;
using System.Diagnostics;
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
            window._weakProbe?.Frame(_connection, frame, gpu && hardwareDecoded, transport, window._videoSettingsSession?.Current);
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

    }
}
