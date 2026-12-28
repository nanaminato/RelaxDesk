using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.SharedUI;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private sealed partial class ConnectionAttemptRunner
    {
        private void RunMediaReceiver()
        {
            void KeyFrame() => window.Dispatcher.BeginInvoke((Action)RequestKeyFrame);
            bool hevcRejected = false, av1Rejected = false;
            long hevcPendingSince = 0, av1PendingSince = 0;

            bool hdrActive = false, hdrRejected = false;
            long hdrChecked = 0;
            void RejectHevc(string reason)
            {
                if (_codecPreference == VideoCodecPreference.Hevc)
                    throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
                if (hevcRejected) return;
                hevcRejected = true;
                Diagnostic($"HEVC decode fallback to H.264: {reason}");
                _ = window.Dispatcher.BeginInvoke(() =>
                {
                    if (!window._outgoing.Writer.TryWrite(new Packet("keyframe-v2", ++window._sequence, Hevc: true)))
                        _cancellation.Cancel();
                });
            }

            void RejectAv1(string reason)
            {
                if (_codecPreference == VideoCodecPreference.Av1)
                    throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
                if (av1Rejected) return;
                av1Rejected = true;
                Diagnostic($"AV1 decode fallback: {reason}");
                _ = window.Dispatcher.BeginInvoke(() =>
                {
                    if (!window._outgoing.Writer.TryWrite(new Packet("keyframe-v2", ++window._sequence, Av1: true)))
                        _cancellation.Cancel();
                });
            }

            void TrackHevcOutput(MediaFrame frame, bool hasOutput)
            {
                if (frame.Codec != MediaCodec.Hevc || hasOutput) hevcPendingSince = 0;
                else if (hevcPendingSince == 0) hevcPendingSince = Stopwatch.GetTimestamp();
                if (frame.Codec != MediaCodec.Av1 || hasOutput) av1PendingSince = 0;
                else if (av1PendingSince == 0) av1PendingSince = Stopwatch.GetTimestamp();
            }

            _connection.MissingVideoTailDetected = () =>
            {
                if (!_keyRecovery.Pending || _keyRecovery.TryRequest()) KeyFrame();
            };

            void Diagnostic(string message) => window.Dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested)
                    window.status.Text = message;
            });

            bool detailedMetrics = DiagnosticLogSetting.Viewer.Detailed;
            MediaDecoder CreateDecoder(bool preferHardware)
            {
                var result = new MediaDecoder(KeyFrame, Diagnostic, preferHardware, _highChroma,
                    _cancellation.Token, losslessRgbDelta: _connection.SupportsLosslessRgbDelta,
                    allowChromaSixThreads: _connection.SupportsH264444SixThreads,
                    chromaShortGop: _connection.SupportsH264444ShortGop,
                    hevc444: _hevc444) { Recovery = _keyRecovery };
                if (window._chromaStageTimingForVerification || detailedMetrics)
                    result.EnableChromaStageTiming();
                return result;
            }

            MediaDecoder decoder = CreateDecoder(window._smoke?.HardwareDecode ?? !_softwareDecode);
            D3D11Renderer? renderer = null;
            var sharedGpuMetrics = detailedMetrics || window._sharedGpuMetricsForVerification is not null
                ? new SharedGpuDisplayMetrics(report =>
                {
                    window._sharedGpuMetricsForVerification?.Invoke(report);
                    if (detailedMetrics) ViewerSessionLog.Record(report, correlationId: _diagnosticId);
                }) : null;
            using var gpuOutputs = new DisplayGpuOutput(action => window.Dispatcher.BeginInvoke(action), window._displayGpuOutputForVerification);
            DecodedSurface? retained = null;
            Task<MediaFrame>? pendingRead = null;
            Task? ioNotification = null;
            bool retainedSubmitted = false;
            long retainedReceivedAt = 0;
            string? retainedTransport = null;
            using var ioReady = new AutoResetEvent(false);
            WaitHandle[] wake = [ioReady, _repaintSignal, _cancellation.Token.WaitHandle];

            void BudgetReached()
            {
                if (window._smoke?.FixedMediaBudget != true || _receivedFrames < window._smoke.Frames) return;
                window.Dispatcher.BeginInvoke(() => { _budgetComplete = true; if (_decoded.Depth == 0) _cancellation.Cancel(); });
                _cancellation.Token.WaitHandle.WaitOne();
            }

            int generation = -1, retries = 0, lastRendererResizes = 0;
            bool gpu = _preferGpu;
            bool simulatedGap = false;
            bool reportedOcclusion = false;
            string stage = "media-read";

            void SubmitRetainedFrame(DecodedSurface surface, ViewportOptions viewport, D3D11Renderer output)
            {
                retainedSubmitted = true;
                var frame = surface.Frame;
                if (frame.VideoGeneration > _lastTimedGpuVideoGeneration)
                {
                    _metrics.Add("gpu_generation_first_draw", output.Timing.DrawMs);
                    _metrics.Add("gpu_generation_first_present", output.Timing.PresentMs);
                }
                if (!_connection.SupportsPointerSync)
                    window._nativeView!.SetHostPointer(CaptureMetadataCodec.UsesHostPointer(frame.Metadata), surface.Metadata);
                _metrics.Add("video_submit_latency", Stopwatch.GetElapsedTime(retainedReceivedAt).TotalMilliseconds);
                Presented(true, frame, surface.DecodeMilliseconds, viewport, retainedTransport, retainedReceivedAt, hardwareDecoded: true);
            }

            void CollectRenderState()
            {
                if (renderer is null) return;
                var timing = renderer.Timing;
                _hiddenPresents += timing.Hidden - _lastHidden;
                _occludedPresents += timing.Occluded - _lastOccluded;
                _busyPresents += timing.Busy - _lastBusy;
                _lastHidden = timing.Hidden;
                _lastOccluded = timing.Occluded;
                _lastBusy = timing.Busy;
                int sizes = checked((int)timing.Resizes);
                _resizeCount += sizes - lastRendererResizes;
                lastRendererResizes = sizes;
                if (!reportedOcclusion && timing.Occluded > 0)
                {
                    reportedOcclusion = true;
                    if (window._smoke is null) ViewerSessionLog.Record("gpu-occluded");
                    Diagnostic("GPU output occluded; waiting for visibility without rebuilding the device");
                    string details = "render_environment=" + renderer.Diagnostics();
                    if (window._smoke is not null) Console.WriteLine(details); else Debug.WriteLine(details);
                }
            }

            void ResetGpuOutput()
            {
                gpuOutputs.Reset();
                sharedGpuMetrics?.Flush();
                retained?.Dispose(); retained = null;
                renderer?.Dispose(); renderer = null;
            }

            void RejectHdr(string reason)
            {
                if (hdrRejected) return;
                hdrRejected = true;
                hdrActive = false;
                hevcPendingSince = 0;
                // Do not repaint an incompatible swapchain while waiting for the SDR IDR.
                ResetGpuOutput();
                Diagnostic($"HEVC HDR fallback to SDR: {reason}");
                _ = window.Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(window._session, _cancellation) || _cancellation.IsCancellationRequested) return;
                    if (!window._outgoing.Writer.TryWrite(new Packet("keyframe-v2", ++window._sequence, HevcHdr: true)))
                        _cancellation.Cancel();
                });
            }

            void RecoverGpu(Exception error)
            {
                if (window._smoke is null) ViewerSessionLog.Record("gpu-recovery stage=" + stage, error);
                ResetGpuOutput();
                decoder.Dispose();
                bool lost = error.HResult is unchecked((int)0x887A0005) or unchecked((int)0x887A0007) or unchecked((int)0x887A0026);
                if (lost && retries++ < 2)
                {
                    Diagnostic("GPU device lost; recreating decoder and swapchain");
                    decoder = CreateDecoder(preferHardware: true);
                    generation = -1;
                    KeyFrame();
                    return;
                }
                if (window._smoke?.RequireGpu == true) ExceptionDispatchInfo.Capture(error).Throw();
                gpu = false;
                decoder = CreateDecoder(preferHardware: false);
                KeyFrame();
                window.Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(window._session, _cancellation) || _cancellation.IsCancellationRequested) return;
                    window._displayGpuRepaint = null;
                    window.CloseDisplayWindows(clearFrame: true);
                    window._gpuViewportActive = false;
                    if (window._nativeView is not null) window._nativeView.Visibility = Visibility.Collapsed;
                    window.image.Visibility = Visibility.Visible;
                    window.RefreshPointerPresentation();
                    window.FocusRemoteSurface();
                    LocalizedText.Bind(window.status, "Text", () => Strings.Get("Viewer.CpuFallback") + error.Message);
                });
            }

            try
            {
                bool capH264 = _connection.Capabilities.Contains("h264");
                bool capHevc = _connection.Capabilities.Contains(MediaProtocol.Hevc);
                bool capAv1 = _connection.Capabilities.Contains(MediaProtocol.Av1);
                bool capH264444 = _connection.Capabilities.Contains("h264-444");
                bool capHevc444 = _connection.Capabilities.Contains(MediaProtocol.Hevc444);
                bool capDeflate = _connection.Capabilities.Contains("deflate");
                var nativePointer = new CaptureMetadataCodec.NativePointerDecoder();
                bool allowBusyRetry = _connection.ReorderBudget is not null &&
                    Environment.GetEnvironmentVariable("RELAXDESK_VIDEO_RETRY_BUSY") == "1";
                bool retryBusyPresent = false;
                while (!_cancellation.IsCancellationRequested)
                {
                    if (pendingRead is null)
                    {
                        pendingRead = _connection.Video.Read(_cancellation.Token);
                        if (pendingRead.IsCompleted)
                        {
                            ioReady.Set();
                            ioNotification = null;
                        }
                        else
                        {
                            ioNotification = pendingRead.ContinueWith(static (_, state) => ((AutoResetEvent)state!).Set(),
                                ioReady, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        }
                    }
                    if (!hevcRejected && hevcPendingSince != 0 && Stopwatch.GetElapsedTime(hevcPendingSince).TotalSeconds >= 2)
                    {
                        if (hdrActive) RejectHdr("no Main10 output");
                        else RejectHevc("no decoded frames");
                    }
                    if (hdrActive && Stopwatch.GetElapsedTime(hdrChecked).TotalSeconds >= 1)
                    {
                        hdrChecked = Stopwatch.GetTimestamp();
                        if (!H264Decoder.HasHdrOutput(_hwnd)) RejectHdr("display no longer supports HDR");
                    }
                    if (!av1Rejected && av1PendingSince != 0 && Stopwatch.GetElapsedTime(av1PendingSince).TotalSeconds >= 2)
                        RejectAv1("no decoded frames");
                    bool pollOutput = renderer?.OutputBlocked == true || gpuOutputs.HasBlockedOutput ||
                        (!hevcRejected && hevcPendingSince != 0) || (!av1Rejected && av1PendingSince != 0);
                    // A recovered pair can finish in one refresh interval. Retry the latest
                    // busy surface once, while the in-flight media read still has priority.
                    int signal = WaitHandle.WaitAny(wake, retryBusyPresent ? 12 : pollOutput ? 100 : hdrActive ? 1000 : Timeout.Infinite);
                    retryBusyPresent = false;
                    if (signal == 2) break;
                    if (signal is 1 or WaitHandle.WaitTimeout)
                    {
                        try
                        {
                            stage = "gpu-present";
                            var idleViewport = window.CurrentViewport;
                            bool canDraw = renderer is not null && retained is not null && window.AcceptVideoFrame(retained.Frame);
                            gpuOutputs.Update(Volatile.Read(ref window._displayGpuTargets), canDraw ? retained : null, _connectionPreferences);
                            if (canDraw && renderer!.Present(retained!.Surface, retained.Frame.Metadata, idleViewport, showPointer: window._remotePointerVisible, systemPointer: true))
                            {
                                Interlocked.Increment(ref _idleRepaints);
                                if (!retainedSubmitted) SubmitRetainedFrame(retained, idleViewport, renderer);
                                else _ = window.Dispatcher.BeginInvoke(() =>
                                {
                                    if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested)
                                        window.ViewportDrawn(idleViewport);
                                });
                            }
                            CollectRenderState();
                        }
                        catch (ExternalException e)
                        {
                            if (hdrActive) RejectHdr(e.Message);
                            else RecoverGpu(e);
                        }
                    }
                    if (!pendingRead.IsCompleted) continue;

                    stage = "media-read";
                    var frame = pendingRead.GetAwaiter().GetResult();
                    ioNotification?.GetAwaiter().GetResult();
                    pendingRead = null;
                    ioNotification = null;
                    if (window._smoke?.GatewayProbe == true)
                        Console.WriteLine($"gateway_frame utc_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} transport={_connection.Video.TransportName} sequence={frame.Sequence} key={frame.KeyFrame} bytes={frame.Data.Length}");
                    string? transport = _autoRecoveryTest ? _connection.Video.TransportName : null;

                    stage = "media-validate";
                    long receivedAt = Stopwatch.GetTimestamp();
                    window._pointerFrameForVerification?.Invoke(frame);
                    if (_connection.ShouldReportRelayProgress())
                        window._outgoing.TryWrite(new Packet(RelayVideoBudget.Progress, ++window._sequence, Revision: frame.Sequence));
                    Interlocked.Exchange(ref _lastVideoReceived, frame.Sequence);
                    Interlocked.Increment(ref _receivedFrames);
                    int frameBytes = MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length;
                    Interlocked.Add(ref _videoReceivedBytes, frameBytes);
                    _metrics.Traffic(frameBytes);
                    _metrics.Add("capture", frame.CaptureMicroseconds / 1000d);
                    _metrics.Add("encode", frame.EncodeMicroseconds / 1000d);
                    if (!window.AcceptVideoFrame(frame)) { Interlocked.Increment(ref _skipped); continue; }
                    bool codecNegotiated = frame.Codec switch
                    {
                        MediaCodec.H264 => capH264,
                        MediaCodec.Hevc => capHevc,
                        MediaCodec.Av1 => capAv1,
                        MediaCodec.H264444 => capH264444,
                        MediaCodec.Hevc444 => capHevc444,
                        _ => capDeflate
                    };
                    if (frame.HevcHdr && !_connection.HevcHdrNegotiated || !codecNegotiated ||
                        (frame.Codec == MediaCodec.DeflateBgraTiles && !_connection.SupportsLosslessRgbTiles) ||
                        (frame.Codec == MediaCodec.DeflateBgraDelta && !_connection.SupportsLosslessRgbDelta))
                        throw new InvalidDataException("Unnegotiated codec");
                    if (_codecPreference == VideoCodecPreference.Av1 && frame.Codec != MediaCodec.Av1 ||
                        _codecPreference == VideoCodecPreference.Hevc && frame.Codec != MediaCodec.Hevc ||
                        _codecPreference == VideoCodecPreference.H264 && frame.Codec != MediaCodec.H264)
                        throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
                    _connection.ConfirmVideoPath(frame);
                    if (_connection.TakeRecoveredControlReady() is { } controlReady && !window._outgoing.TryWrite(controlReady))
                        throw new IOException("QUIC control readiness could not be queued");
                    if (frame.Codec == MediaCodec.Hevc && hevcRejected || frame.Codec == MediaCodec.Av1 && av1Rejected) continue;
                    if (window._smoke?.SimulateGap == true && !simulatedGap && _receivedFrames == 15) { simulatedGap = true; continue; }
                    if (frame.HevcHdr && hdrRejected) continue;
                    hdrActive = frame.HevcHdr;
                    if (hdrActive && (!gpu || frame.KeyFrame && !HevcHdrFormat.IsMain10Pq(frame.Data)))
                    {
                        RejectHdr("no HDR output or invalid HEVC parameter sets");
                        continue;
                    }
                    if (_bitmapProbe?.SkipRgbReference(frame) == true) continue;
                    if (_bitmapProbe?.SkipChromaReference(frame, receivedAt) == true) continue;

                    if (gpu)
                    {
                        byte[]? expectedPointerMetadata = window._pointerFrameForVerification is null ? null : CaptureMetadataCodec.Encode(CaptureMetadataCodec.Decode(frame.Metadata));
                        byte[] decodedMetadata = nativePointer.Decode(frame.Metadata);
                        if (!ReferenceEquals(decodedMetadata, frame.Metadata))
                            frame = frame with { Metadata = decodedMetadata };
                        if (expectedPointerMetadata is not null && !frame.Metadata.AsSpan().SequenceEqual(expectedPointerMetadata))
                            throw new InvalidDataException("GPU pointer metadata differs from CPU decode");
                        try
                        {
                            if (window._smoke?.SimulateDeviceLoss == true && _simulatedLosses < 3 && _gpuFrames >= 10 * (_simulatedLosses + 1))
                            {
                                _simulatedLosses++;
                                throw new ExternalException("Simulated device removal for recovery test", unchecked((int)0x887A0005));
                            }
                            retained?.Dispose(); retained = null;
                            stage = "gpu-decode";
                            window.InjectPipelineFault(stage);
                            var surface = decoder.DecodeSurface(frame);
                            TrackHevcOutput(frame, surface is not null);
                            if (surface is null) continue;
                            retained = surface;
                            if (decoder.ReusedFirstFrame) _metrics.Add("decode_h264_generation_reuse", surface.DecodeMilliseconds);
                            retainedSubmitted = false;
                            retainedReceivedAt = receivedAt;
                            retainedTransport = transport;
                            if (generation != decoder.Generation)
                            {
                                // A flushed decoder keeps its D3D11 device and the same output geometry.
                                if (!decoder.ReusedFirstFrame)
                                {
                                    gpuOutputs.Reset();
                                    renderer?.Dispose();
                                    renderer = null;
                                    lastRendererResizes = 0;
                                    _lastHidden = _lastOccluded = _lastBusy = 0;
                                    reportedOcclusion = false;
                                }
                                generation = decoder.Generation;
                            }
                            stage = "gpu-renderer-init";
                            if (renderer is null)
                            {
                                long rendererStarted = Stopwatch.GetTimestamp();
                                renderer = new(surface.Surface, _hwnd);
                                renderer.SetOptions(_connectionPreferences.VerticalSync, _connectionPreferences.ScalingFilter);
                                _metrics.Add("gpu_renderer_init", Stopwatch.GetElapsedTime(rendererStarted).TotalMilliseconds);
                                _rendererGenerations++;
                            }
                            window._nativeView!.SetVideoSize(frame.Width, frame.Height);
                            stage = "gpu-present";
                            window.InjectPipelineFault(stage);
                            var drawnViewport = window.CurrentViewport;
                            bool deferred = window._deferGpuPresentForVerification?.Invoke(frame) == true;
                            var targets = Volatile.Read(ref window._displayGpuTargets);
                            sharedGpuMetrics?.BeginFrame(surface, receivedAt, targets);
                            var canvasBefore = sharedGpuMetrics is null ? default : renderer.Timing;
                            ulong busyBefore = renderer.Timing.Busy;
                            bool shown = !deferred && renderer.Present(surface.Surface, frame.Metadata, drawnViewport, showPointer: window._remotePointerVisible, systemPointer: true);
                            retryBusyPresent = !shown && !deferred && allowBusyRetry &&
                                renderer.Timing.Busy > busyBefore;
                            if (!deferred) sharedGpuMetrics?.RecordCanvas(shown, canvasBefore, renderer.Timing);
                            else _repaintSignal.Set();

                            gpuOutputs.Update(targets, surface, _connectionPreferences, sharedGpuMetrics);
                            sharedGpuMetrics?.EndFrame();
                            if (window._smoke is not null && _receivedFrames == 1) Console.WriteLine("render_environment=" + renderer.Diagnostics());
                            _metrics.Add("decode", surface.DecodeMilliseconds);
                            _metrics.Add("gpu_draw_submit", renderer.Timing.DrawMs);
                            _metrics.Add("present_call", renderer.Timing.PresentMs);
                            _metrics.Add("readback", surface.Timing.ReadbackMs);
                            Interlocked.Add(ref _readbackBytes, checked((long)surface.Timing.ReadbackBytes));
                            CollectRenderState();
                            if (shown) SubmitRetainedFrame(surface, drawnViewport, renderer);
                            else Interlocked.Increment(ref _skipped);
                            BudgetReached();
                            continue;
                        }
                        catch (Exception e) when (e is ExternalException or NotSupportedException)
                        {
                            if (frame.HevcHdr) RejectHdr(e.Message);
                            else if (frame.Codec == MediaCodec.Av1 && stage == "gpu-decode") RejectAv1(e.Message);
                            else if (frame.Codec == MediaCodec.Hevc && stage == "gpu-decode") RejectHevc(e.Message);
                            else RecoverGpu(e);
                            continue;
                        }
                    }

                    stage = "cpu-decode";
                    window.InjectPipelineFault(stage);
                    window._decoderForVerification?.Invoke(decoder, frame);
                    DecodedMedia? pixels;
                    try { pixels = decoder.DecodePooled(frame); }
                    catch (ExternalException error) when (frame.Codec is MediaCodec.Hevc or MediaCodec.Av1)
                    {
                        if (frame.Codec == MediaCodec.Av1) RejectAv1(error.Message);
                        else RejectHevc(error.Message);
                        continue;
                    }
                    TrackHevcOutput(frame, pixels is not null);
                    if (pixels is not null)
                    {
                        _bitmapProbe?.RecordChromaDecode(pixels, receivedAt);
                        if (decoder.ReusedFirstFrame) _metrics.Add("decode_h264_generation_reuse", pixels.DecodeMilliseconds);
                        if (frame.Codec == MediaCodec.H264444)
                        {
                            _metrics.Add("decode_h264_444", pixels.DecodeMilliseconds);
                            if (decoder.ChromaStageTiming is { } stages)
                            {
                                _metrics.Add("decode_h264_444_frame_header", stages.FrameHeaderMs);
                                _metrics.Add("decode_h264_444_pixel_pipe", stages.PixelPipeMs);
                                _metrics.Add("decode_h264_444_bgr_expand", stages.ExpandMs);
                            }
                        }
                        Interlocked.Add(ref _readbackBytes, checked((long)pixels.Timing.ReadbackBytes));
                        if (!_decoded.Write((pixels, transport, receivedAt))) pixels.Dispose();
                        else QueueBitmapSubmit();
                    }
                    BudgetReached();
                }
            }
            catch (Exception error) { Failed("media", stage, error); throw; }
            finally
            {
                // Close this reader without prematurely aborting the control
                // socket: it may already carry an explicit Host-end notice.
                try { _connection.CloseVideo(); } catch (Exception error) { Failed("media", "media-close", error); }
                if (pendingRead is not null) { try { pendingRead.GetAwaiter().GetResult(); } catch (Exception) { } }
                if (ioNotification is not null) { try { ioNotification.GetAwaiter().GetResult(); } catch (Exception) { } }
                if (window._smoke is null && !lifetime.IsCancellationRequested && !window._lockedConsoleInput && !_connection.SignInGrant.HasValue &&
                    retainedSubmitted && retained is not null && renderer is not null &&
                    _pipelineFailures.First is { } failure && ConnectionRecovery.IsTransient(failure.Error))
                    _reconnectFrame = SnapshotVideo(renderer, retained.Surface, _hwnd);
                gpuOutputs.Dispose();
                retained?.Dispose();
                renderer?.Dispose();
                decoder.Dispose();
                sharedGpuMetrics?.Flush();
            }
        }
    }
}
