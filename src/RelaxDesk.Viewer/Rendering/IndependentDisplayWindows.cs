using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Media;
using RelaxDesk.Viewer.Rendering;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private static readonly TimeSpan IndependentRecoveryWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IndependentFirstFrameTimeout = TimeSpan.FromSeconds(5);
    private SessionClient? _independentDisplayClient;
    private long _independentDisplayClock;
    private Action<string>? _independentGpuStartForVerification;
    private Action<string, MediaFrame>? _independentBitmapHardwareDecodeForVerification;
    private Action<string>? _independentMetricsForVerification;
    private int CurrentIndependentVideoGeneration => _videoSettingsSession?.Current.Generation ?? VideoSettingsProtocol.Default.Generation;

    private sealed class IndependentDisplayMetrics
    {
        public PipelineMetrics Pipeline { get; } = new();
        public long DecodedFrames { get; private set; }
        public ulong DecodeReadbackBytes { get; private set; }
        public long BitmapDecodeManagedBytes { get; set; }
        public int BitmapSurfacesCreated { get; set; }
        public RenderTiming? RendererTiming { get; set; }

        public void RecordDecode(double milliseconds, bool decoded, H264Decoder decoder)
        {
            Pipeline.Add("decode", milliseconds);
            if (!decoded) return;
            DecodedFrames++;
            var timing = decoder.Timing;
            DecodeReadbackBytes += timing.ReadbackBytes;
            if (timing.ConversionMs > 0) Pipeline.Add("decode_color_conversion", timing.ConversionMs);
        }
    }

    private void RequestIndependentDisplay(DisplayWindow window, int generation)
    {
        if (_independentDisplayClient?.DirectControlEndpoint is null) return;
        var region = window.Region;
        var request = new Packet(DisplayVideoChannel.RequestKind, ++_sequence,
            DisplayId: region.DisplayId, DisplayGeneration: region.Generation);
        if (!_outgoing.TryWrite(request)) return;
        window.IndependentRequest = request;
        window.IndependentVideoGeneration = generation;
    }

    private void RefreshIndependentDisplaySettings(int generation)
    {
        if (generation != CurrentIndependentVideoGeneration || _session is not { IsCancellationRequested: false } active) return;
        foreach (var window in _displayWindows.Where(view => view.IndependentOnly && !view.Closing &&
            view.IndependentVideoGeneration != 0 && view.IndependentVideoGeneration != generation &&
            view.DesiredIndependentGeneration != generation).ToArray())
        {
            window.DesiredIndependentGeneration = generation;
            window.IndependentRequest = null;
            if (window.IndependentFrame) ReleaseDisplayWindowInputs(window);
            window.IndependentFrame = false;
            window.Brush.ImageSource = null;
            window.IndependentStop?.Cancel();
            _ = RebindIndependentDisplay(window, generation, active.Token);
        }
    }

    private async Task RebindIndependentDisplay(DisplayWindow window, int generation, CancellationToken cancellation)
    {
        if (window.RebindingIndependentGeneration == generation) return;
        window.RebindingIndependentGeneration = generation;
        long started = Stopwatch.GetTimestamp();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(IndependentRecoveryWindow);
            while (CanRebind())
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (window.IndependentStop is not null)
                {
                    var changed = window.IndependentBindingChanged ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                    await changed.Task.WaitAsync(deadline.Token);
                    continue;
                }
                if (window.IndependentRequest is null)
                {
                    RequestIndependentDisplay(window, generation);
                    if (window.IndependentRequest is { } request &&
                        (_independentMetricsForVerification is not null || DiagnosticLogSetting.Viewer.Detailed))
                    {
                        long queued = Stopwatch.GetTimestamp();
                        string sample = FormattableString.Invariant(
                            $"display_rebind_request display={window.Region.DisplayId} display_generation={window.Region.Generation} video_generation={generation} request_sequence={request.Sequence} rebind_start_session_ms={Stopwatch.GetElapsedTime(_independentDisplayClock, started).TotalMilliseconds:F3} request_session_ms={Stopwatch.GetElapsedTime(_independentDisplayClock, queued).TotalMilliseconds:F3} ready_to_request_ms={Stopwatch.GetElapsedTime(Math.Max(started, window.IndependentRetiredAt), queued).TotalMilliseconds:F3}");
                        _independentMetricsForVerification?.Invoke(sample);
                        if (DiagnosticLogSetting.Viewer.Detailed) ViewerSessionLog.Record(sample);
                    }
                }
                await Task.Delay(150, deadline.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (window.RebindingIndependentGeneration == generation)
            {
                window.RebindingIndependentGeneration = 0;
                if (!window.IndependentFrame && window.IndependentVideoGeneration == generation)
                    window.IndependentRequest = null;
            }
        }

        bool CanRebind() => _displayWindows.Contains(window) && !window.Closing && !window.IndependentFrame &&
            window.DesiredIndependentGeneration == generation && CurrentIndependentVideoGeneration == generation &&
            _displaySession?.Generation == window.Region.Generation;
    }

    private async Task ReceiveIndependentDisplay(SessionClient connection, Packet offer, CancellationToken sessionToken)
    {
        var window = _displayWindows.FirstOrDefault(view =>
            view.IndependentRequest is { } request && request.Sequence == offer.Sequence);
        if (window?.IndependentRequest is not { } pending || !ReferenceEquals(_independentDisplayClient, connection))
            return;
        window.IndependentRequest = null;
        window.IndependentUnavailable = offer == new Packet(DisplayVideoChannel.UnavailableKind, pending.Sequence,
            DisplayId: pending.DisplayId, DisplayGeneration: pending.DisplayGeneration);
        if (offer.Kind != DisplayVideoChannel.OfferKind ||
            _displaySession is not { Ready: true } display || display.Generation != pending.DisplayGeneration)
            return;
        var layout = display.Snapshot;
        var settings = _videoSettingsSession?.Current ?? VideoSettingsProtocol.Default;
        if (settings.Generation != window.IndependentVideoGeneration) return;
        int? maximumHeight = settings.MaximumHeight;
        var region = DisplayWindowLayout.CalculateIndependent(layout, maximumHeight)
            .FirstOrDefault(item => item.DisplayId == pending.DisplayId);
        if (region is null) return;
        window.Native?.SetVideoSize(region.VideoRegion.Width, region.VideoRegion.Height);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        using var firstFrameDeadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var frameToken = firstFrameDeadline.Token;
        window.IndependentStop = stop;
        nint nativeHandle = window.Native?.Handle ?? 0;
        var renderPreferences = _sessionVideoPreferences ?? _preferences;
        bool preferBitmapHardware = renderPreferences.DecodeMode != VideoDecodeMode.Software && !window.IndependentBitmapHardwareFailed;
        bool? bitmapHardware = null;
        bool bitmapHardwareFailed = false;
        bool fallbackToBitmap = false;
        bool transportLost = false;
        long firstDecodedAt = 0;
        IndependentDisplayMetrics? metrics = null;
        long timeline = _independentDisplayClock;
        double? firstSubmitMilliseconds = null;
        var bitmapBuffers = nativeHandle == 0 ? new BitmapFrameBuffer(PixelFormats.Bgra32) : null;
        try
        {
            using var scope = new DisplayVideoSession(layout, maximumHeight);
            var pendingAttachment = connection.AttachDisplayVideo(pending, offer, region, scope, stop.Token);
            if (bitmapBuffers is not null)
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (CanPresentIndependentFrame(window, region.Generation, settings.Generation))
                        bitmapBuffers.Prepare(region.VideoRegion.Width, region.VideoRegion.Height);
                }, DispatcherPriority.Background, stop.Token);
            }
            using var attachment = await pendingAttachment;
            firstFrameDeadline.CancelAfter(IndependentFirstFrameTimeout);
            if (_independentMetricsForVerification is not null || DiagnosticLogSetting.Viewer.Detailed) metrics = new();
            await Task.Run(() =>
            {
                if (nativeHandle != 0)
                {
                    _independentGpuStartForVerification?.Invoke(region.DisplayId);
                    PresentIndependentGpu(window, nativeHandle, region, attachment.Channel, renderPreferences,
                        settings.Generation, metrics, MarkFirstDecoded, MarkFirstSubmit, frameToken);
                    return;
                }
                using var decoder = CreateBitmapDecoder();
                using var bufferWait = new VideoFrameWait(frameToken);
                bitmapHardware = decoder.Hardware;
                byte[]? pixels = null;
                while (true)
                {
                    var frame = attachment.Channel.Read(frameToken).GetAwaiter().GetResult();
                    if (frame.Codec != MediaCodec.H264 || frame.VideoGeneration != settings.Generation)
                        throw new InvalidDataException("Independent bitmap frame has an unexpected codec or video generation");
                    metrics?.Pipeline.Frame(MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length);
                    long started = Stopwatch.GetTimestamp();
                    long allocationStart = metrics is null ? 0 : GC.GetAllocatedBytesForCurrentThread();
                    pixels ??= new byte[checked(region.VideoRegion.Width * region.VideoRegion.Height * 4)];
                    bool decoded;
                    try
                    {
                        if (decoder.Hardware) _independentBitmapHardwareDecodeForVerification?.Invoke(region.DisplayId, frame);
                        decoded = decoder.DecodeInto(frame.Data, frame.Timestamp100Ns, pixels);
                    }
                    catch (ExternalException error) when (decoder.Hardware && !stop.IsCancellationRequested)
                    {
                        ViewerSessionLog.Record($"independent-display-bitmap-decode-fallback display={region.DisplayId}", error);
                        bitmapHardwareFailed = true;
                        return;
                    }
                    if (metrics is not null) metrics.BitmapDecodeManagedBytes += GC.GetAllocatedBytesForCurrentThread() - allocationStart;
                    metrics?.RecordDecode(Stopwatch.GetElapsedTime(started).TotalMilliseconds, decoded, decoder);
                    if (!decoded) continue;
                    MarkFirstDecoded();
                    started = Stopwatch.GetTimestamp();
                    if (SubmitBitmap(bitmapBuffers!, pixels, frame.Width, frame.Height, bufferWait))
                        metrics?.Pipeline.Add("bitmap_submit", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
            }, frameToken);
        }
        catch (Exception error) when (nativeHandle != 0 && !stop.IsCancellationRequested &&
            error is NotSupportedException or DllNotFoundException or EntryPointNotFoundException or
            ExternalException)
        {
            ViewerSessionLog.Record("independent-display-gpu-fallback", error);
            fallbackToBitmap = true;
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidDataException or AuthenticationException or
            OperationCanceledException or ObjectDisposedException or NotSupportedException or ExternalException)
        {
            if (!stop.IsCancellationRequested)
            {
                bool firstFrameTimedOut = error is OperationCanceledException && frameToken.IsCancellationRequested;
                ViewerSessionLog.Record(firstFrameTimedOut ? "independent-display-first-frame-timeout" : "independent-display-ended", error);
                transportLost = firstFrameTimedOut || error is (IOException or SocketException) and not InvalidDataException;
            }
        }
        finally
        {
            if (metrics is not null)
            {
                var snapshot = metrics.Pipeline.Snapshot(0, 0);
                var timing = string.Join(' ', snapshot.Stages.Select(stage => FormattableString.Invariant(
                    $"{stage.Name}_samples={stage.Samples} {stage.Name}_p50_ms={stage.P50Milliseconds:F2} {stage.Name}_p95_ms={stage.P95Milliseconds:F2}")));
                string report = FormattableString.Invariant(
                    $"display_media_receive display={region.DisplayId} display_generation={region.Generation} video_generation={settings.Generation} frames={snapshot.Frames} application_bytes={snapshot.ApplicationBytes} elapsed_s={snapshot.ElapsedSeconds:F3} frame_width={region.VideoRegion.Width} frame_height={region.VideoRegion.Height} decoded_frames={metrics.DecodedFrames} decode_readback_bytes={metrics.DecodeReadbackBytes}");
                if (firstSubmitMilliseconds is { } first)
                    report += FormattableString.Invariant($" first_submit_session_ms={first:F3}");
                if (bitmapHardware is { } hardware)
                    report += FormattableString.Invariant($" bitmap_decoder={(hardware ? "hardware" : "software")} bitmap_decode_managed_bytes={metrics.BitmapDecodeManagedBytes} bitmap_surfaces_created={metrics.BitmapSurfacesCreated}");
                if (metrics.RendererTiming is { } renderer)
                    report += FormattableString.Invariant($" gpu_presents={renderer.Presents} render_readback_bytes={renderer.FullFrameReadbackBytes}");
                report += FormattableString.Invariant($" request_sequence={pending.Sequence} ") + timing;
                _independentMetricsForVerification?.Invoke(report);
                if (DiagnosticLogSetting.Viewer.Detailed) ViewerSessionLog.Record(report);
            }
            if (window.IndependentOnly && window.IndependentFrame && _displayWindows.Contains(window))
                ReleaseDisplayWindowInputs(window);
            if (bitmapHardwareFailed) window.IndependentBitmapHardwareFailed = true;
            window.IndependentStop = null;
            window.IndependentRetiredAt = Stopwatch.GetTimestamp();
            window.IndependentFrame = false;
            SignalIndependentBindingChange(window);
            if (window.Closing) window.FinishClose?.Invoke();
            _updateVideoPause?.Invoke();
            if (!window.IndependentOnly && _displayWindows.Contains(window) && _displayWindowFrame?.Bitmap is { } fallback)
                SetDisplayWindowBrush(window, fallback);
        }
        if (sessionToken.IsCancellationRequested || !ReferenceEquals(_independentDisplayClient, connection) ||
            !_displayWindows.Contains(window) || window.Closing || _displaySession?.Generation != region.Generation ||
            (_videoSettingsSession?.Current.Generation ?? 1) != settings.Generation)
            return;

        if (fallbackToBitmap && window.Native is { } native)
        {
            window.Surface.Child = null;
            native.Dispose();
            window.Native = null;
            window.Surface.Background = window.Brush;
        }
        else
        {
            bool rebindForSoftware = bitmapHardware == true && bitmapHardwareFailed;
            bool canRecoverTransport = transportLost && window.IndependentOnly &&
                (window.IndependentRecoveryGeneration != settings.Generation ||
                 (firstDecodedAt != 0 && Stopwatch.GetElapsedTime(firstDecodedAt) >= IndependentRecoveryWindow));
            if (!rebindForSoftware && !canRecoverTransport) return;
            if (canRecoverTransport) window.IndependentRecoveryGeneration = settings.Generation;
            if (window.IndependentOnly) window.Brush.ImageSource = null;
        }
        window.DesiredIndependentGeneration = settings.Generation;
        await RebindIndependentDisplay(window, settings.Generation, sessionToken);

        H264Decoder CreateBitmapDecoder()
        {
            if (preferBitmapHardware)
            {
                try { return new(region.VideoRegion.Width, region.VideoRegion.Height, hardware: true); }
                catch (ExternalException error)
                {
                    bitmapHardwareFailed = true;
                    ViewerSessionLog.Record($"independent-display-bitmap-decoder-unavailable display={region.DisplayId}", error);
                }
            }
            return new(region.VideoRegion.Width, region.VideoRegion.Height);
        }

        void MarkFirstDecoded()
        {
            if (firstDecodedAt != 0) return;
            firstDecodedAt = Stopwatch.GetTimestamp();
            firstFrameDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
        }

        void MarkFirstSubmit()
        {
            if (metrics is not null)
                firstSubmitMilliseconds ??= Stopwatch.GetElapsedTime(timeline).TotalMilliseconds;
        }

        bool SubmitBitmap(BitmapFrameBuffer buffers, byte[] pixels, int width, int height, VideoFrameWait bufferWait)
        {
            WriteableBitmap? target = null;
            nint backBuffer = 0;
            int destinationStride = 0;
            long bufferRequestedAt = metrics is null ? 0 : Stopwatch.GetTimestamp();
            long bufferReadyAt = 0;
            double uiMs = 0;
            bool copied = false, submitted = false;
            try
            {
                // WPF owns the lock and dirty rectangle. The decode worker copies while the buffer is locked.
                while (target is null)
                {
                    bool eligible = Dispatcher.InvokeAsync(() =>
                    {
                        if (!CanPresentIndependentFrame(window, region.Generation, settings.Generation)) return false;
                        long uiStarted = metrics is null ? 0 : Stopwatch.GetTimestamp();
                        target = buffers.TryLockUnpublished(width, height);
                        if (target is not null)
                        {
                            backBuffer = target.BackBuffer;
                            destinationStride = target.BackBufferStride;
                        }
                        else if (buffers.StagingUnavailable)
                        {
                            Publish(buffers.Write(pixels, width, height, out _));
                        }
                        RecordUiTime(uiStarted);
                        return true;
                    }, DispatcherPriority.Render, frameToken).Task.GetAwaiter().GetResult();
                    if (!eligible) return false;
                    if (submitted) return true;
                    if (target is null && bufferWait.WaitForCancellation(TimeSpan.FromMilliseconds(2)))
                        frameToken.ThrowIfCancellationRequested();
                }

                if (metrics is not null) bufferReadyAt = Stopwatch.GetTimestamp();
                int sourceStride = checked(width * 4);
                if (backBuffer == 0 || destinationStride < sourceStride)
                    throw new InvalidDataException("Invalid independent WPF bitmap buffer");
                if (destinationStride == sourceStride)
                    Marshal.Copy(pixels, 0, backBuffer, checked(sourceStride * height));
                else
                    for (int row = 0; row < height; row++)
                        Marshal.Copy(pixels, row * sourceStride, backBuffer + row * destinationStride, sourceStride);
                copied = true;
            }
            finally
            {
                if (target is not null)
                {
                    long publishRequestedAt = metrics is null ? 0 : Stopwatch.GetTimestamp();
                    Dispatcher.InvokeAsync(() =>
                    {
                        long uiStarted = metrics is null ? 0 : Stopwatch.GetTimestamp();
                        bool publish = copied && !frameToken.IsCancellationRequested &&
                            CanPresentIndependentFrame(window, region.Generation, settings.Generation);
                        try { if (publish) target.AddDirtyRect(new(0, 0, width, height)); }
                        finally { target.Unlock(); }
                        if (!publish) return;
                        buffers.Commit(target);
                        Publish(target);
                        if (metrics is not null)
                        {
                            metrics.Pipeline.Add("bitmap_buffer_wait", Stopwatch.GetElapsedTime(bufferRequestedAt, bufferReadyAt).TotalMilliseconds);
                            metrics.Pipeline.Add("bitmap_buffer_copy", Stopwatch.GetElapsedTime(bufferReadyAt, publishRequestedAt).TotalMilliseconds);
                            metrics.Pipeline.Add("bitmap_publish_wait", Stopwatch.GetElapsedTime(publishRequestedAt, uiStarted).TotalMilliseconds);
                        }
                        RecordUiTime(uiStarted);
                    }, DispatcherPriority.Render).Task.GetAwaiter().GetResult();
                }
            }
            return submitted;

            void Publish(WriteableBitmap bitmap)
            {
                if (!ReferenceEquals(window.Brush.ImageSource, bitmap)) window.Brush.ImageSource = bitmap;
                var bounds = new Rect(0, 0, width, height);
                if (window.Brush.Viewbox != bounds) window.Brush.Viewbox = bounds;
                MarkIndependentPresented(window);
                MarkFirstSubmit();
                submitted = true;
            }

            void RecordUiTime(long started)
            {
                if (metrics is null) return;
                metrics.BitmapSurfacesCreated = buffers.SurfacesCreated;
                uiMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (submitted) metrics.Pipeline.Add("bitmap_ui", uiMs);
            }
        }
    }

    private bool CanPresentIndependentFrame(DisplayWindow window, long displayGeneration, int videoGeneration) =>
        _displayWindows.Contains(window) && !window.Closing && _displaySession?.Generation == displayGeneration &&
        CurrentIndependentVideoGeneration == videoGeneration;

    private void MarkIndependentPresented(DisplayWindow window)
    {
        if (window.IndependentFrame) return;
        window.IndependentFrame = true;
        SignalIndependentBindingChange(window);
        _updateVideoPause?.Invoke();
    }

    private static void SignalIndependentBindingChange(DisplayWindow window)
    {
        var changed = window.IndependentBindingChanged;
        window.IndependentBindingChanged = null;
        changed?.TrySetResult();
    }

    private void PresentIndependentGpu(DisplayWindow window, nint hwnd, DisplayWindowRegion region, IVideoFrameChannel channel,
        ViewerPreferences renderPreferences, int videoGeneration, IndependentDisplayMetrics? metrics,
        Action markFirstDecoded, Action markFirstSubmit, CancellationToken cancellation)
    {
        var size = region.VideoRegion;
        using var decoder = new H264Decoder(size.Width, size.Height, hardware: true);
        D3D11Renderer? renderer = null;
        GpuVideoFrame? retained = null;
        bool presented = false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var read = channel.Read(lifetime.Token);
        var repaint = window.IndependentRepaint.WaitAsync(lifetime.Token);
        try
        {
            while (true)
            {
                var wake = Task.WhenAny(read, repaint).GetAwaiter().GetResult();
                cancellation.ThrowIfCancellationRequested();
                bool newFrame = wake == read;
                if (newFrame)
                {
                    var frame = read.GetAwaiter().GetResult();
                    if (frame.Codec != MediaCodec.H264 || frame.VideoGeneration != videoGeneration)
                        throw new InvalidDataException("Independent GPU frame has an unexpected codec or video generation");
                    metrics?.Pipeline.Frame(MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length);
                    long started = Stopwatch.GetTimestamp();
                    var decoded = decoder.DecodeGpu(frame.Data, frame.Timestamp100Ns);
                    double decodeMilliseconds = metrics is null ? 0 : Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (decoded is not null)
                    {
                        retained?.Dispose();
                        retained = decoded;
                    }
                    metrics?.RecordDecode(decodeMilliseconds, decoded is not null, decoder);
                    read = channel.Read(lifetime.Token);
                    if (decoded is null) continue;
                    markFirstDecoded();
                }
                else repaint = window.IndependentRepaint.WaitAsync(lifetime.Token);
                if (retained is null) continue;
                if (renderer is null)
                {
                    renderer = new(retained, hwnd);
                    renderer.SetOptions(renderPreferences.VerticalSync, renderPreferences.ScalingFilter);
                }
                long presentStarted = Stopwatch.GetTimestamp();
                if (!renderer.Present(retained, [], showPointer: false)) continue;
                metrics?.Pipeline.Add(newFrame ? "gpu_present" : "gpu_repaint", Stopwatch.GetElapsedTime(presentStarted).TotalMilliseconds);
                _displayGpuOutputForVerification?.Invoke(hwnd, renderer.Timing);
                if (presented) continue;
                markFirstSubmit();
                Dispatcher.InvokeAsync(() =>
                {
                    if (CanPresentIndependentFrame(window, region.Generation, videoGeneration))
                        MarkIndependentPresented(window);
                },
                    System.Windows.Threading.DispatcherPriority.Render, cancellation).Task.GetAwaiter().GetResult();
                presented = true;
            }
        }
        finally
        {
            lifetime.Cancel();
            if (renderer is not null)
            {
                if (metrics is not null) metrics.RendererTiming = renderer.Timing;
                renderer.Dispose();
                _displayGpuOutputForVerification?.Invoke(hwnd, null);
            }
            retained?.Dispose();
        }
    }
}
