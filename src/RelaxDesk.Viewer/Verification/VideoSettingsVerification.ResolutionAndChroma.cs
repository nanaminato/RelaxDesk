using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private static async Task<bool> TryRunResolutionOrChromaScenarioAsync(
        Application app, ViewerWindow window, string mode, Task running, Func<int> readWorkerTerminated,
        Func<Func<bool>, Task> until, CancellationToken ct)
    {
        switch (mode)
        {
            case "window-resolution" or "window-resolution-gpu":
            {
                bool gpuMode = mode == "window-resolution-gpu";
                if (gpuMode) window.gpuRendering.IsChecked = true;
                var firstFrameTimes = new ConcurrentDictionary<int, long>();
                if (gpuMode)
                    window._pointerFrameForVerification = frame =>
                    {
                        if (frame.KeyFrame) firstFrameTimes.TryAdd(frame.VideoGeneration, Stopwatch.GetTimestamp());
                    };
                bool PresentedSize(int width, int height) => gpuMode
                    ? window._gpuViewportActive && window._viewportVideoWidth == width && window._viewportVideoHeight == height
                    : window.image.Source is BitmapSource bitmap && bitmap.PixelWidth == width && bitmap.PixelHeight == height;
                var model = window._videoSettingsSession!;
                if (!window._allowVideoScaling) throw new IOException("Host did not negotiate resolution scaling");
                if (window._fullScreen) window.ToggleFullScreen();
                window.WindowState = WindowState.Normal;
                window.Width = 600;
                window.Height = 500;
                window.SetAutomaticVideoQuality(false);
                await until(() => model.Ready && !window._restoreVideoPreferences);
                if (!PresentedSize(2560, 1440))
                    throw new IOException("Window resolution fixture did not present its full-size source");
                int windowGeneration = model.Current.Generation;
                int deferredGeneration = windowGeneration + 1;
                int deferredFrames = 0;
                if (gpuMode)
                    window._deferGpuPresentForVerification = frame =>
                    {
                        if (frame.VideoGeneration != deferredGeneration) return false;
                        Interlocked.Increment(ref deferredFrames);
                        return true;
                    };
                void ToggleFollow()
                {
                    string label = Core.Localization.Strings.Get("Viewer.FollowWindowResolution");
                    var item = Enumerable.OfType<MenuItem>(window._sessionToolbar!.VideoSettingsAction.Items)
                        .SelectMany(static menu => menu.Items.OfType<MenuItem>()).Single(entry => Equals(entry.Header, label));
                    item.IsChecked = !item.IsChecked;
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                }
                var transition = Stopwatch.StartNew();
                async Task ObserveTransition(string operation, int? limit, int width, int height)
                {
                    await until(() => model.Current.Generation > windowGeneration);
                    double acknowledgementMs = transition.Elapsed.TotalMilliseconds;
                    await until(() => !model.Pending && model.Current.MaximumHeight == limit && PresentedSize(width, height));
                    double presentationMs = transition.Elapsed.TotalMilliseconds;
                    Console.WriteLine(FormattableString.Invariant(
                        $"window_resolution operation={operation} acknowledgement_ms={acknowledgementMs:F1} presentation_ms={presentationMs:F1} after_ack_ms={presentationMs - acknowledgementMs:F1}"));
                    if (gpuMode && firstFrameTimes.TryGetValue(model.Current.Generation, out long firstFrameAt))
                        Console.WriteLine(FormattableString.Invariant(
                            $"window_resolution operation={operation} first_keyframe_to_presentation_ms={Stopwatch.GetElapsedTime(firstFrameAt).TotalMilliseconds:F1}"));
                }

                ToggleFollow();
                await ObserveTransition("enable-720p", 720, 1280, 720);
                await until(() => window._sessionToolbar?.PresentedVideoForDiagnostics is
                    { Width: 1280, Height: 720, CaptureSize: { Width: 2560, Height: 1440 } });
                if (!window.TryViewportLayout(out var layout) || layout.DestinationWidth >= 1280 || layout.DestinationHeight >= 720)
                    throw new IOException("The resolution fixture did not produce a distinct Viewer presentation size");
                window.OpenStatistics();
                var statistics = window._statisticsWindow ?? throw new IOException("Resolution statistics dialog did not open");
                string sizes = Core.Localization.Strings.Format("Viewer.VideoPipelineSizes",
                    "2560 × 1440", "1280 × 720", $"{layout.DestinationWidth} × {layout.DestinationHeight}");
                await until(() => statistics.DisplayText.Contains(sizes, StringComparison.Ordinal));
                statistics.Close();
                await statistics.Completion;
                Console.WriteLine($"PASS three video sizes: {sizes}");
                if (gpuMode && Volatile.Read(ref deferredFrames) == 0)
                    throw new IOException("GPU test did not exercise the deferred presentation path");

                await until(() => model.Ready);
                windowGeneration = model.Current.Generation;
                transition.Restart();
                window.Width = 1550;
                window.Height = 900;
                window.UpdateLayout();
                await ObserveTransition("resize-1080p", 1080, 1920, 1080);

                await until(() => model.Ready);
                windowGeneration = model.Current.Generation;
                transition.Restart();
                ToggleFollow();
                await ObserveTransition("disable-native", window._preferences.VideoMaximumHeight, 2560, 1440);

                await until(() => model.Ready);
                windowGeneration = model.Current.Generation;
                transition.Restart();
                window.RequestVideoSettings(model.Current.FramesPerSecond, model.Current.Bitrate, 1440);
                await ObserveTransition("limit-at-native-height", 1440, 2560, 1440);

                var windowStats = window._statisticsSource?.Invoke() ?? throw new IOException("Window statistics unavailable");
                if (gpuMode)
                {
                    if (windowStats.GpuFrames < 5 || windowStats.CpuFrames != 0 || windowStats.ReadbackBytes != 0)
                        throw new IOException("GPU resolution switch fell back or read pixels back to the CPU");
                    if (window._sessionToolbar?.MediaPathText.Contains(Core.Localization.Strings.Get("Viewer.HardwareDecodingActive"), StringComparison.Ordinal) != true)
                        throw new IOException("Media path did not report the active GPU decoder");
                }

                string stageName = gpuMode ? "decode_h264_gpu_generation_start" : "decode_h264_generation_start";
                var firstDecodes = Enumerable.SingleOrDefault<StageTiming>(windowStats.Pipeline.Stages, stage => stage.Name == stageName);
                if (firstDecodes is not { Samples: >= 5, P50Milliseconds: > 0 })
                    throw new IOException("Missing first decode timings for presented video generations");
                Console.WriteLine(FormattableString.Invariant(
                    $"window_resolution first_decode_samples={firstDecodes.Samples} first_decode_p50_ms={firstDecodes.P50Milliseconds:F2} first_decode_p95_ms={firstDecodes.P95Milliseconds:F2}"));
                foreach (var timing in Enumerable.Where<StageTiming>(windowStats.Pipeline.Stages, static stage =>
                    stage.Name is "gpu_generation_first_submit" or "gpu_generation_first_draw" or "gpu_generation_first_present" or "gpu_renderer_init"))
                    Console.WriteLine(FormattableString.Invariant(
                        $"window_resolution stage={timing.Name} samples={timing.Samples} p50_ms={timing.P50Milliseconds:F2} p95_ms={timing.P95Milliseconds:F2}"));

                if (gpuMode)
                {
                    await until(() => model.Ready);
                    int hiddenGeneration = model.Current.Generation + 1;
                    window.WindowState = WindowState.Minimized;
                    window.RequestVideoSettings(model.Current.FramesPerSecond, model.Current.Bitrate, 2160);
                    await until(() => model.Current.Generation == hiddenGeneration && firstFrameTimes.ContainsKey(hiddenGeneration));
                    await Task.Delay(150, ct);
                    if (!window.IsLoaded || window.WindowState != WindowState.Minimized || !model.Pending)
                        throw new IOException("A hidden GPU window confirmed a frame before it could present");

                    var restore = Stopwatch.StartNew();
                    window.WindowState = WindowState.Normal;
                    await until(() => !model.Pending && window._viewportInputReady && PresentedSize(2560, 1440));
                    Console.WriteLine(FormattableString.Invariant(
                        $"PASS minimized GPU window retained its pending configuration until restore, restore_to_presentation_ms={restore.Elapsed.TotalMilliseconds:F1}"));
                }
                window.StopConnection(); await running;
                Console.WriteLine("PASS follow-window menu applies 720p, requests 1080p after resize, and restores the manual setting after presentation");
                window.Close(); app.Shutdown(); return true;
            }

            case "video-policy":
            {
                const VideoPolicyLimits limits = VideoPolicyLimits.FrameRate | VideoPolicyLimits.Bitrate | VideoPolicyLimits.Resolution;
                var model = window._videoSettingsSession!;
                if (!window._allowVideoScaling || window._restoreVideoPreferences ||
                    model.Current is not { FramesPerSecond: 15, Bitrate: 2_000_000, MaximumHeight: 720, Generation: 1 } ||
                    model.Limits != limits || window.image.Source is not BitmapSource { PixelWidth: 1280, PixelHeight: 720 })
                    throw new IOException("Host video policy did not constrain initial settings and output geometry");
                if (window._fileClient?.EffectiveRateLimitBytesPerSecond != 62_500)
                    throw new IOException("Initial file budget did not use the Host's 2 Mbit/s grant");
                int generationBeforeRequest = model.Current.Generation;
                var savedPreferences = window._preferences;
                window._preferences = savedPreferences with { AutomaticResolutionReduction = true };
                try
                {
                    for (int i = 0; i <= 6; i++)
                        window.ObserveAutomaticVideoQuality(new(i * 5, 20, i * 75, i * 1_000_000, 0, 0));
                    if (model.Pending || model.Current.Generation != generationBeforeRequest || model.Limits != limits)
                        throw new IOException("Automatic quality requested a generation that the Host policy already capped");
                }
                finally { window._preferences = savedPreferences; }

                if (window._fullScreen) window.ToggleFullScreen();
                window.WindowState = WindowState.Normal;
                window.Width = 600;
                window.Height = 500;
                window.UpdateLayout();
                window.SetViewportZoom(0);
                await until(() => window._viewportInputReady);
                int framesBeforeResize = Volatile.Read(ref window._smokeFrames);
                if (!window.TryViewportLayout(out var beforeResize)) throw new IOException("Initial viewport missing");
                window.Width = 860;
                window.Height = 640;
                window.UpdateLayout();
                await until(() => window._viewportInputReady && Volatile.Read(ref window._smokeFrames) > framesBeforeResize &&
                                  window.TryViewportLayout(out var view) && view.DestinationWidth != beforeResize.DestinationWidth);
                if (model.Current.Generation != generationBeforeRequest || model.Pending ||
                    !window.TryViewportLayout(out var resized) || resized.VideoWidth != 1280 || resized.VideoHeight != 720 ||
                    !resized.TryNormalize(resized.DestinationX + (resized.DestinationWidth - 1) / 2d,
                        resized.DestinationY + (resized.DestinationHeight - 1) / 2d, false, out int x, out int y) ||
                    x != 32767 || y != 32767)
                    throw new IOException("Window resize changed Host configuration or displaced viewport input");

                window.SetFollowWindowResolution(true);
                await until(() => window._windowResolutionLimit == 720 && !window._windowResolutionPending);
                window.Width = 1550;
                window.Height = 900;
                window.UpdateLayout();
                int? largerWindowLimit = window.WindowResolutionLimit();
                if (largerWindowLimit == 720) throw new IOException("Window fixture did not cross the Host's 720p ceiling");
                await until(() => window._windowResolutionLimit == largerWindowLimit && !window._windowResolutionPending);
                if (model.Pending || model.Current.Generation != generationBeforeRequest)
                    throw new IOException("Window following requested a generation already capped by the Host");
                window.SetFollowWindowResolution(false);
                if (model.Pending || model.Current.Generation != generationBeforeRequest)
                    throw new IOException("Disabling window following requested an already capped generation");
                Console.WriteLine("PASS follow-window resize and disable kept the Host-capped 720p generation");

                window.RequestVideoSettings(120, 40_000_000, 2160);
                if (window._fileClient?.EffectiveRateLimitBytesPerSecond != 62_500)
                    throw new IOException("An unconfirmed video request changed the file budget");
                await until(() => model is { Ready: true } && model.Current.Generation > generationBeforeRequest);
                if (model.Current is not { FramesPerSecond: 15, Bitrate: 2_000_000, MaximumHeight: 720 } ||
                    model.Limits != limits || window._sessionToolbar?.VideoSettingsAction.ToolTip is not string notice ||
                    !notice.Contains("720p", StringComparison.Ordinal))
                    throw new IOException("Host video policy did not clamp and display a live settings request");
                Console.WriteLine("PASS automatic quality skipped a capped no-op while an explicit request still received Host limits");

                await until(() => model.Ready);
                window.RequestVideoSettings(15, 100_000, 720);
                string pacingLimit = Core.Localization.Strings.Get("Viewer.BitratePacingLimited");
                await until(() => !model.Pending && model.Current is { FramesPerSecond: 15, Bitrate: 100_000 } &&
                                  window._fileClient?.EffectiveRateLimitBytesPerSecond == 3_125 &&
                                  window._sessionToolbar?.MediaPathText.Contains(" · 6 FPS", StringComparison.Ordinal) == true &&
                                  window._sessionToolbar.MediaPathText.Contains(pacingLimit, StringComparison.Ordinal));
                await until(() => model.Ready);
                window.RequestVideoSettings(15, 2_000_000, 720);
                await until(() => !model.Pending && model.Current is { FramesPerSecond: 15, Bitrate: 2_000_000 } &&
                                  window._fileClient?.EffectiveRateLimitBytesPerSecond == 62_500 &&
                                  window._sessionToolbar?.MediaPathText.Contains(" · 15 FPS", StringComparison.Ordinal) == true &&
                                  !window._sessionToolbar.MediaPathText.Contains(pacingLimit, StringComparison.Ordinal));
                Console.WriteLine("PASS bitrate pacing displayed an effective 6 FPS and recovered to the negotiated 15 FPS");
                Console.WriteLine("PASS adaptive file budget followed initial and live Host grants: 62500, 3125, 62500 bytes/s");
                window.StopConnection(); await running;
                Console.WriteLine("PASS Host video policy: initial geometry, local resize and viewport input, live clamp and Viewer reason");
                window.Close(); app.Shutdown(); return true;
            }

            case "h264-444-decoder-restart":
                await until(() => Volatile.Read(ref window._smokeFrames) >= 30);
                if (readWorkerTerminated() == 0 || window._settingsCodec != MediaCodec.H264444 ||
                    window._videoSettingsSession?.Current.Generation != 1)
                    throw new IOException("Viewer did not resume 4:4:4 at the original generation after worker exit");
                window.StopConnection(); await running;
                Console.WriteLine("PASS Viewer restarted the terminated FFmpeg decoder and continued 4:4:4 at generation 1");
                window.Close(); app.Shutdown(); return true;

            case "h264-444-backpressure":
                await until(() => Volatile.Read(ref window._smokeFrames) >= 30);
                if (window._settingsCodec != MediaCodec.H264444)
                    throw new IOException("Backpressure fixture did not present H.264 4:4:4");
                window.StopConnection(); await running;
                window.Close(); app.Shutdown(); return true;

            case "h264-444-runtime-fallback":
            {
                if (window._settingsCodec != MediaCodec.H264444 || window._videoSettingsSession is not { Current.Generation: 1 })
                    throw new IOException("Runtime fallback fixture did not present 4:4:4 before switching codecs");
                string reason = Core.Localization.Strings.Get("Viewer.Picture444RuntimeFallback");
                await until(() => window._videoSettingsSession is { Ready: true, Current.Generation: 2 } &&
                                  window._settingsCodec == MediaCodec.H264 &&
                                  window._sessionToolbar?.MediaPathText.Contains("4:2:0", StringComparison.Ordinal) == true &&
                                  window._sessionToolbar.MediaPathText.Contains(reason, StringComparison.Ordinal));
                if (window._sessionToolbar?.PresentedVideoForDiagnostics is not
                    { Codec: MediaCodec.H264, Generation: 2, RuntimeFallback: EncoderFallbackReason.HighChromaFailed })
                    throw new IOException("Presented diagnostic path did not follow the 4:4:4 runtime fallback");
                window.StopConnection(); await running;
                Console.WriteLine("PASS runtime 4:4:4 fallback presented H.264 4:2:0 at generation 2");
                window.Close(); app.Shutdown(); return true;
            }

            case "h264-444" or "h264-444-fallback" or "h264-444-host-fallback":
            {
                bool expected444 = mode == "h264-444";
                await until(() => window._sessionToolbar is not null);
                string media = window._sessionToolbar!.MediaPathText;
                string? reason = mode switch
                {
                    "h264-444-fallback" => "Viewer.Picture444LocalFallback",
                    "h264-444-host-fallback" => "Viewer.Picture444HostFallback",
                    _ => null
                };
                if (reason is not null && !media.Contains(Core.Localization.Strings.Get(reason), StringComparison.Ordinal))
                    throw new IOException("Wrong 4:4:4 fallback reason: " + media);
                if (window._settingsCodec != (expected444 ? MediaCodec.H264444 : MediaCodec.H264) ||
                    !media.Contains(expected444 ? "4:4:4" : "4:2:0", StringComparison.Ordinal) ||
                    window.mediaNotice.IsVisible == expected444)
                    throw new IOException("4:4:4 mode, fallback notice or actual format was incorrect: " + media);
                if (expected444) await VerifySustained444PlaybackAsync(window, until, ct);
                else if (window._statisticsSource?.Invoke().Pipeline.Stages.Any(static stage => stage.Name.StartsWith("decode_h264_444", StringComparison.Ordinal)) != false)
                    throw new IOException("4:2:0 fallback reported a 4:4:4 decode sample");
                window.StopConnection(); await running;
                Console.WriteLine($"PASS {mode} negotiated and rendered: {media}");
                window.Close(); app.Shutdown(); return true;
            }

            default:
                return false;
        }
    }

    private static async Task VerifySustained444PlaybackAsync(ViewerWindow window, Func<Func<bool>, Task> until, CancellationToken ct)
    {
        var initialStatistics = window._statisticsSource?.Invoke() ?? throw new IOException("Expected 4:4:4 pipeline statistics");
        int initialFrames = Volatile.Read(ref window._smokeFrames);
        int compositionCallbacks = 0;
        void CountComposition(object? sender, EventArgs args) => compositionCallbacks++;
        var clock = Stopwatch.StartNew();
        CompositionTarget.Rendering += CountComposition;
        try { await until(() => Volatile.Read(ref window._smokeFrames) - initialFrames >= 60 || window._settingsCodec != MediaCodec.H264444); }
        finally { CompositionTarget.Rendering -= CountComposition; }
        clock.Stop();

        var statistics = window._statisticsSource?.Invoke() ?? throw new IOException("Expected 4:4:4 pipeline statistics");
        var pipeline = statistics.Pipeline;
        var decode = Enumerable.SingleOrDefault<StageTiming>(pipeline.Stages, static stage => stage.Name == "decode_h264_444");
        if (window._settingsCodec != MediaCodec.H264444 || decode is not { Samples: >= 60 } ||
            pipeline.ApplicationBytes <= 0 || window._gpuViewportActive)
            throw new IOException("Sustained 4:4:4 playback fell back or did not use the bitmap decoder");

        int displayed = Volatile.Read(ref window._smokeFrames) - initialFrames;
        Console.WriteLine(FormattableString.Invariant(
            $"PASS sustained WPF 4:4:4 frames={displayed} fps={displayed / clock.Elapsed.TotalSeconds:F2} decode_p50_ms={decode.P50Milliseconds:F2} decode_p95_ms={decode.P95Milliseconds:F2}"));
        Console.WriteLine(FormattableString.Invariant(
            $"chroma_loopback elapsed_s={clock.Elapsed.TotalSeconds:F3} received={statistics.Received - initialStatistics.Received} submitted={displayed} dropped={pipeline.Dropped - initialStatistics.Pipeline.Dropped} composition_callbacks={compositionCallbacks}"));
        foreach (var stage in Enumerable.Where<StageTiming>(pipeline.Stages, static stage => stage.Name is "render_submit" or "decode_to_render_submit" or "frame_interval"))
            Console.WriteLine(FormattableString.Invariant(
                $"chroma_loopback_stage stage={stage.Name} samples={stage.Samples} p50_ms={stage.P50Milliseconds:F2} p95_ms={stage.P95Milliseconds:F2}"));

        window.OpenStatistics();
        var panel = window._statisticsWindow ?? throw new IOException("Statistics dialog did not open");
        string bundlePath = Path.Combine(Path.GetTempPath(), $"relaxdesk-444-{Guid.NewGuid():N}.zip");
        try
        {
            await until(() => panel.IsVisible && panel.ExportBundleButton.IsEnabled);
            panel.ChooseBundlePathForVerification = () => bundlePath;
            panel.ExportBundleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await until(() => File.Exists(bundlePath) && panel.ExportBundleButton.IsEnabled);
            using var zip = System.IO.Compression.ZipFile.OpenRead(bundlePath);
            using var entry = (zip.GetEntry("session.json") ?? throw new IOException("Session entry missing")).Open();
            using var json = System.Text.Json.JsonDocument.Parse(entry);
            if (!json.RootElement.TryGetProperty("presentedVideo", out var presented) ||
                presented.ValueKind != System.Text.Json.JsonValueKind.Object ||
                presented.GetProperty("codec").GetString() != "H264444" || presented.GetProperty("gpu").GetBoolean() ||
                presented.GetProperty("hardwareEncoded").GetBoolean() || presented.GetProperty("hardwareDecoded").GetBoolean() ||
                presented.GetProperty("sequence").GetInt64() <= 0 || presented.GetProperty("generation").GetInt32() != 1 ||
                presented.GetProperty("width").GetInt32() != statistics.VideoWidth ||
                presented.GetProperty("height").GetInt32() != statistics.VideoHeight ||
                presented.GetProperty("encoder").GetProperty("rateMode").GetString() != "ConstantQuality" ||
                presented.GetProperty("encoder").GetProperty("gopFrames").GetInt32() != 1 ||
                presented.GetProperty("encoder").TryGetProperty("name", out _))
                throw new IOException("Diagnostic ZIP missing the presented 4:4:4 bitmap path and matched encoder state");
            Console.WriteLine("PASS diagnostic ZIP includes the presented 4:4:4 bitmap path and matched encoder state");
            var stages = json.RootElement.GetProperty("pipeline").GetProperty("stages");
            var exported = stages.EnumerateArray().Single(static stage => stage.GetProperty("name").GetString() == "decode_h264_444");
            int samples = exported.GetProperty("samples").GetInt32();
            double p50 = exported.GetProperty("p50Milliseconds").GetDouble();
            double p95 = exported.GetProperty("p95Milliseconds").GetDouble();
            if (samples < decode.Samples || p50 <= 0 || p95 < p50)
                throw new IOException("Diagnostic bundle contains invalid 4:4:4 timings");
            Console.WriteLine(FormattableString.Invariant($"PASS diagnostic ZIP 4:4:4 decode samples={samples} p50_ms={p50:F2} p95_ms={p95:F2}"));
            foreach (string name in new[] { "frame_header", "pixel_pipe", "bgr_expand" })
            {
                var stage = stages.EnumerateArray().Single(item => item.GetProperty("name").GetString() == $"decode_h264_444_{name}");
                double median = stage.GetProperty("p50Milliseconds").GetDouble();
                double tail = stage.GetProperty("p95Milliseconds").GetDouble();
                if (stage.GetProperty("samples").GetInt32() < 60 || median <= 0 || tail < median)
                    throw new IOException($"Diagnostic bundle contains invalid 4:4:4 {name} timings");
                Console.WriteLine(FormattableString.Invariant($"PASS diagnostic ZIP 4:4:4 {name} p50_ms={median:F2} p95_ms={tail:F2}"));
            }
        }
        finally
        {
            panel.Close();
            File.Delete(bundlePath);
        }

        window.WindowState = WindowState.Minimized;
        await Task.Delay(150, ct);
        var paused = window._statisticsSource!.Invoke();
        await Task.Delay(300, ct);
        if (window._statisticsSource!.Invoke().Received != paused.Received)
            throw new IOException("4:4:4 continued receiving video while minimized");
        if (window._statisticsSource!.Invoke().CpuFrames != paused.CpuFrames)
            throw new IOException("4:4:4 submitted bitmaps while minimized");
        window.WindowState = WindowState.Normal;
        await until(() => window._statisticsSource!.Invoke().CpuFrames >= paused.CpuFrames + 5);
        if (window._settingsCodec != MediaCodec.H264444)
            throw new IOException("4:4:4 did not resume in the same codec after restoring the window");
        Console.WriteLine("PASS 4:4:4 bitmap submission pauses while minimized and resumes on restore");
    }
}
