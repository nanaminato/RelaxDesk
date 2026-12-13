using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using RelaxDesk.Core.Media;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private static async Task<bool> TryRunCodecOrBudgetScenarioAsync(
        Application app, ViewerWindow window, string mode, bool minimizeTest, bool sameSizeDecode, bool autoRgb,
        Task running, Func<TestAudioSink?> getAudio, Func<Func<bool>, Task> until, CancellationToken ct)
    {
        if (minimizeTest)
        {
            await until(() => getAudio()?.Writes > 0 && window._statisticsSource is not null);
            var audio = getAudio()!;
            var statistics = window._statisticsSource!;
            string transport = statistics().Transport;
            if ((mode == "minimize-bandwidth-udp") != (transport == "UDP"))
                throw new IOException($"Unexpected video transport {transport}");
            long receivedBytes = 0;
            long Bytes() => Interlocked.Read(ref receivedBytes);
            var pauseAcknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window._videoPauseAcknowledgedForVerification = paused => { if (paused) pauseAcknowledged.TrySetResult(); };
            long observedSequence = 0;
            window._pointerFrameForVerification = frame =>
            {
                Interlocked.Exchange(ref observedSequence, frame.Sequence);
                Interlocked.Add(ref receivedBytes, MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length);
            };
            long totalForegroundBytes = 0, totalPausedBytes = 0;
            var samples = new List<double>();
            for (int i = 0; i < 10; i++)
            {
                long foregroundStart = Bytes();
                await Task.Delay(400, ct);
                long foregroundBytes = Bytes() - foregroundStart;
                if (foregroundBytes <= 0) throw new IOException("Foreground fixture has no video traffic");
                totalForegroundBytes += foregroundBytes;
                window.WindowState = WindowState.Minimized;
                await pauseAcknowledged.Task.WaitAsync(ct);
                pauseAcknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await Task.Delay(150, ct);
                long pausedStart = Bytes();
                int audioStart = audio.Writes;
                await Task.Delay(400, ct);
                long pausedBytes = Bytes() - pausedStart;
                totalPausedBytes += pausedBytes;
                if (pausedBytes != 0 || audio.Writes <= audioStart || statistics().Transport != transport)
                    throw new IOException("Minimized video continued, audio stalled or video transport changed");
                if (i == 0)
                {
                    // Exceed the Datagram video silence deadline while audio still plays.
                    for (int interval = 0; interval < 4; interval++)
                    {
                        int writes = Volatile.Read(ref audio.Writes);
                        await Task.Delay(1_000, ct);
                        if (Bytes() != pausedStart || Volatile.Read(ref audio.Writes) <= writes || statistics().Transport != transport)
                            throw new IOException("Long minimize interrupted the media session");
                    }
                }
                long previousSequence = Interlocked.Read(ref observedSequence);
                var restored = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
                long restoreStarted = Stopwatch.GetTimestamp();
                window._videoPresentedForPauseVerification = frame =>
                {
                    if (frame.Sequence > previousSequence && frame.KeyFrame)
                        restored.TrySetResult(Stopwatch.GetElapsedTime(restoreStarted).TotalMilliseconds);
                };
                window.WindowState = WindowState.Normal;
                samples.Add(await restored.Task.WaitAsync(ct));
            }
            samples.Sort();
            Console.WriteLine(FormattableString.Invariant(
                $"PASS minimize bandwidth transport={transport} codec={window._settingsCodec} samples={samples.Count} foreground_4s_rdm2_bytes={totalForegroundBytes} minimized_4s_rdm2_bytes={totalPausedBytes} restore_p50_ms={samples[4]:F2} restore_p95_ms={samples[9]:F2} continuous_system_audio=true"));
            window.StopConnection(); await running;
            window.Close(); app.Shutdown(); return true;
        }

        if (sameSizeDecode)
        {
            var model = window._videoSettingsSession!;
            bool gpuMode = mode == "same-size-decoder-gpu";
            var initial = model.Current;
            foreach (int bitrate in new[] { 6_000_000, 8_000_000, 6_000_000, 8_000_000 })
            {
                int nextGeneration = model.Current.Generation + 1;
                window.RequestVideoSettings(initial.FramesPerSecond, bitrate, initial.MaximumHeight);
                await until(() => model.Ready && model.Current.Generation == nextGeneration && model.Current.Bitrate == bitrate);
            }
            var stats = window._statisticsSource?.Invoke() ?? throw new IOException("Decoder statistics unavailable");
            var stageName = gpuMode ? "decode_h264_gpu_generation_start" : "decode_h264_generation_start";
            var decode = Enumerable.Single<StageTiming>(stats.Pipeline.Stages, stage => stage.Name == stageName);
            var reused = Enumerable.SingleOrDefault<StageTiming>(stats.Pipeline.Stages, stage => stage.Name == "decode_h264_generation_reuse");
            if (decode.Samples != 5 || stats.VideoWidth != 2560 || stats.VideoHeight != 1440 ||
                (gpuMode ? stats.GpuFrames == 0 || stats.CpuFrames != 0 || stats.ReadbackBytes != 0 : stats.CpuFrames == 0))
                throw new IOException("Same-size changes did not present all five video generations on the selected path");
            Console.WriteLine(FormattableString.Invariant(
                $"same_size_decode renderer={(gpuMode ? "gpu" : "bitmap")} samples={decode.Samples} p50_ms={decode.P50Milliseconds:F2} p95_ms={decode.P95Milliseconds:F2}"));
            if (reused is not { Samples: 4 })
                throw new IOException("Same-size video changes did not reuse the H.264 decoder four times");
            Console.WriteLine(FormattableString.Invariant(
                $"PASS same-size H.264 decoder reuse renderer={(gpuMode ? "gpu" : "bitmap")} reused={reused.Samples} p50_ms={reused.P50Milliseconds:F2} p95_ms={reused.P95Milliseconds:F2}"));
            if (gpuMode)
            {
                var submit = Enumerable.Single<StageTiming>(stats.Pipeline.Stages, stage => stage.Name == "gpu_generation_first_submit");
                if (submit.Samples != 5)
                    throw new IOException("Same-size GPU changes did not record all five first submissions");
                Console.WriteLine(FormattableString.Invariant(
                    $"same_size_gpu_submit samples={submit.Samples} p50_ms={submit.P50Milliseconds:F2} p95_ms={submit.P95Milliseconds:F2} renderer_creations={stats.RendererGenerations}"));
                if (stats.RendererGenerations != 1)
                    throw new IOException("Same-size GPU changes recreated the renderer");
                Console.WriteLine("PASS one GPU swapchain presented all five same-size video generations");
            }
            window.StopConnection(); await running;
            window.Close(); app.Shutdown(); return true;
        }

        switch (mode)
        {
            case "h264-444-low-bitrate" or "deflate-low-bitrate":
            {
                var expectedCodec = mode == "h264-444-low-bitrate" ? MediaCodec.H264444 : MediaCodec.DeflateBgra;
                await until(() => window._sessionToolbar?.MediaPathText.Contains("×", StringComparison.Ordinal) == true);
                string media = window._sessionToolbar!.MediaPathText;
                if (window._settingsCodec != expectedCodec ||
                    window._videoSettingsSession?.Current is not { FramesPerSecond: 30, Bitrate: 100_000, Generation: 1 } ||
                    !media.Contains(" · 30 FPS", StringComparison.Ordinal) ||
                    media.Contains(Core.Localization.Strings.Get("Viewer.BitratePacingLimited"), StringComparison.Ordinal))
                    throw new IOException("A saved H.264 bitrate incorrectly paced an original picture codec: " + media);
                window.StopConnection(); await running;
                Console.WriteLine($"PASS {mode}: saved bitrate preserved without reducing the 30 FPS ceiling");
                window.Close(); app.Shutdown(); return true;
            }
            case "software-encode-budget":
            {
                string pacingNotice = Core.Localization.Strings.Get("Viewer.SoftwareEncodePacingLimited");
                await until(() => window._sessionToolbar is { } toolbar &&
                                  System.Text.RegularExpressions.Regex.IsMatch(toolbar.MediaPathText, @" · (?:[5-9]|1[0-4]) FPS") &&
                                  toolbar.MediaPathText.Contains(pacingNotice, StringComparison.Ordinal));
                var beforeRecovery = window._videoSettingsSession!.Current;
                if (beforeRecovery.FramesPerSecond != 30)
                    throw new IOException("CPU pacing changed the negotiated frame-rate setting");
                Console.WriteLine("PASS CPU pressure reduced the effective software encode rate: " + window._sessionToolbar!.MediaPathText);
                await until(() => window._sessionToolbar is { } toolbar &&
                                  toolbar.MediaPathText.Contains(" · 30 FPS", StringComparison.Ordinal) &&
                                  !toolbar.MediaPathText.Contains(pacingNotice, StringComparison.Ordinal));
                if (window._videoSettingsSession.Current != beforeRecovery)
                    throw new IOException("CPU pacing recovery changed the negotiated generation or settings");
                Console.WriteLine("PASS software encode rate returned to 30 FPS and cleared the CPU pacing notice");
                window.StopConnection(); await running;
                window.Close(); app.Shutdown(); return true;
            }
            case "software-resolution-budget":
            {
                var model = window._videoSettingsSession!;
                await until(() => model is { Ready: true, Current: { MaximumHeight: 1080 } } &&
                                  window.image.Source is BitmapSource { PixelWidth: 1920, PixelHeight: 1080 });
                var initial = model.Current;
                var transition = Stopwatch.StartNew();
                await until(() => !model.Pending && model.Current is { MaximumHeight: 720 } &&
                                  window.image.Source is BitmapSource { PixelWidth: 1280, PixelHeight: 720 });
                if (model.Current.Bitrate != initial.Bitrate || model.Current.FramesPerSecond != initial.FramesPerSecond ||
                    model.Current.Generation != initial.Generation + 1)
                    throw new IOException("CPU-only downgrade changed other video settings or missed its generation");
                Console.WriteLine(FormattableString.Invariant(
                    $"PASS sustained software encoder pressure changed presented H.264 from 1080p to 720p in {transition.Elapsed.TotalSeconds:F2}s"));
                window.StopConnection(); await running;
                window.Close(); app.Shutdown(); return true;
            }
            case "host-encoder-policy" or "host-444-policy":
            {
                string policyText = Core.Localization.Strings.Get(mode == "host-444-policy"
                    ? "Viewer.HostDisallowsH264444" : "Viewer.HostRequiresSoftwareEncoder");
                await until(() => window._sessionToolbar?.MediaPathText.Contains(policyText, StringComparison.Ordinal) == true);
                string mediaPath = window._sessionToolbar!.MediaPathText;
                if (window._settingsCodec != MediaCodec.H264 || !mediaPath.Contains("Microsoft software H264 MFT", StringComparison.Ordinal) ||
                    mediaPath.Contains(Core.Localization.Strings.Get("Viewer.HardwareEncoderUnavailable"), StringComparison.Ordinal))
                    throw new IOException("Host policy override used the wrong encoding path or displayed a hardware fault");
                window.StopConnection(); await running;
                Console.WriteLine($"PASS {mode}: Host policy reported for the actual software H.264 stream");
                window.Close(); app.Shutdown(); return true;
            }
            case "video-quality-initial-budget":
            {
                string reason = Core.Localization.Strings.Get("Viewer.QualityBudgetExceeded");
                await until(() => window._videoSettingsSession is
                                      { Ready: true, Current: { Bitrate: 100_000, Generation: 2 }, PresentedRuntimeFallback: EncoderFallbackReason.QualityBudgetExceeded } &&
                                  window._sessionToolbar?.MediaPathText.Contains("CBR", StringComparison.Ordinal) == true);
                if (!window.mediaNotice.IsVisible || window.mediaNoticeText.Text != reason)
                    throw new IOException("Presented CBR fallback did not open the quality budget notice");
                await until(() => !window.mediaNotice.IsVisible);
                int frameCount = Volatile.Read(ref window._smokeFrames);
                await until(() => Volatile.Read(ref window._smokeFrames) > frameCount);
                if (window.mediaNotice.IsVisible || window._sessionToolbar?.MediaPathText.Contains(reason, StringComparison.Ordinal) != true)
                    throw new IOException("Quality budget notice repeated or disappeared from the persistent media path");
                window.StopConnection(); await running;
                Console.WriteLine("PASS unsolicited quality budget fallback presented CBR at generation 2");
                window.Close(); app.Shutdown(); return true;
            }
            case "video-quality" or "video-quality-budget" or "video-quality-budget-rgb" or "video-quality-budget-rgb-auto":
            {
                string qp = mode == "video-quality" ? "QP 28" : "QP 1";
                string budgetLabel = Core.Localization.Strings.Get("Viewer.QualityBitrateBudget");
                await until(() => window._sessionToolbar?.MediaPathText.Contains(qp, StringComparison.Ordinal) == true &&
                                  window._sessionToolbar.MediaPathText.Contains(budgetLabel, StringComparison.Ordinal));
                if (mode is "video-quality-budget" or "video-quality-budget-rgb" or "video-quality-budget-rgb-auto")
                {
                    if (autoRgb && window._statisticsSource?.Invoke().Transport != "UDP")
                        throw new IOException("Quality budget Auto fixture did not initially use UDP");
                    int qualityGeneration = window._videoSettingsSession!.Current.Generation;
                    window.ChangeVideoSettings(30, VideoSettingsProtocol.MinimumBitrate);
                    bool rgb = mode is "video-quality-budget-rgb" or "video-quality-budget-rgb-auto";
                    string exceeded = Core.Localization.Strings.Get(rgb ? "Viewer.SoftwareEncoderUnavailable" : "Viewer.QualityBudgetExceeded");
                    await until(() => window._videoSettingsSession is { Ready: true } model &&
                                      model.Current.Generation > qualityGeneration && model.Current.Bitrate == VideoSettingsProtocol.MinimumBitrate &&
                                      window._sessionToolbar?.MediaPathText.Contains(exceeded, StringComparison.Ordinal) == true);
                    if (window._sessionToolbar!.MediaPathText.Contains("CBR", StringComparison.Ordinal) == rgb ||
                        window._sessionToolbar.MediaPathText.Contains("QP 1", StringComparison.Ordinal) ||
                        window._videoSettingsSession?.PresentedRuntimeFallback != EncoderFallbackReason.QualityBudgetExceeded)
                        throw new IOException("Quality budget fallback did not present the expected codec");
                    if (rgb && (window._settingsCodec != MediaCodec.DeflateBgra ||
                                !window.mediaNotice.IsVisible || window.mediaNoticeText.Text != exceeded))
                        throw new IOException("Quality budget fallback did not present RGB and the matching notice");
                    if (autoRgb)
                    {
                        var paths = window._statisticsSource?.Invoke();
                        if (paths is not { Transport: "TCP/TLS", TransportRevision: > 0, VideoWidth: 2560, VideoHeight: 1440 })
                            throw new IOException("Oversized RGB fallback did not present through TCP within the original session");
                        Console.WriteLine("PASS Auto presented 1440p RGB after switching from UDP to TCP");
                    }
                }
                window.StopConnection(); await running;
                Console.WriteLine(mode is "video-quality-budget-rgb" or "video-quality-budget-rgb-auto"
                    ? "PASS CQ budget and CBR initialization failure presented RGB and the matching notice"
                    : $"PASS {mode}: software MFT QP and video budget feedback");
                window.Close(); app.Shutdown(); return true;
            }
            case "video-rate-control":
            {
                string rateLabel = Core.Localization.Strings.Get("Viewer.PeakVbr");
                string adjusted = Core.Localization.Strings.Get("Viewer.RateControlAdjusted");
                await until(() => window._sessionToolbar?.MediaPathText.Contains(rateLabel, StringComparison.Ordinal) == true);
                if (window._sessionToolbar!.MediaPathText.Contains(adjusted, StringComparison.Ordinal))
                    throw new IOException("Software encoder did not confirm bounded VBR");
                window.ChangeVideoSettings(30, 2_000_000);
                await until(() => window._videoSettingsSession is { Ready: true, Current.Bitrate: 2_000_000 } &&
                                  window._sessionToolbar?.MediaPathText.Contains(rateLabel, StringComparison.Ordinal) == true &&
                                  window._sessionToolbar.MediaPathText.Contains("2 Mbps", StringComparison.Ordinal));
                window.StopConnection(); await running;
                Console.WriteLine("PASS MFT confirmed peak VBR before and after changing the configured bitrate");
                window.Close(); app.Shutdown(); return true;
            }
            case "video-gop":
            {
                await until(() => window._sessionToolbar?.MediaPathText.Contains("GOP 60", StringComparison.Ordinal) == true);
                if (window._preferences.VideoGopSeconds != 2 ||
                    window._sessionToolbar!.MediaPathText.Contains(Core.Localization.Strings.Get("Viewer.VideoGopAdjusted"), StringComparison.Ordinal))
                    throw new IOException("Software encoder did not confirm the requested GOP");
                window.StopConnection(); await running;
                Console.WriteLine("PASS requested two-second H.264 GOP reached the software MFT and was read back as 60 frames");
                window.Close(); app.Shutdown(); return true;
            }
            case "experience-preset":
            {
                await until(() => window._videoSettingsSession is { Ready: true, Current: { FramesPerSecond: 30, Bitrate: 6_000_000, MaximumHeight: 1080, Generation: 1 } } &&
                                  window._sessionToolbar?.MediaPathText.Contains("Microsoft software H264 MFT", StringComparison.Ordinal) == true);
                if (window._nativeView is not null || window._preferences.ExperiencePreset != VideoExperiencePreset.Compatibility)
                    throw new IOException("Compatibility preset did not preserve its bitmap and saved settings");
                MenuItem FindPreset(VideoExperiencePreset preset) =>
                    ((MenuItem)window._sessionToolbar!.VideoSettingsAction.Items[^1]).Items.OfType<MenuItem>()
                    .Single(item => Equals(item.Tag, preset));
                var saver = FindPreset(VideoExperiencePreset.LowBandwidth);
                string saverLabel = Core.Localization.Strings.Format("Viewer.PresetReconnectOption",
                    Core.Localization.Strings.Get("Viewer.Preset.LowBandwidth"));
                if (!Equals(saver.Header, saverLabel)) throw new IOException("Session preset hid deferred encoder and renderer changes");
                saver.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await until(() => window._videoSettingsSession is { Ready: true, Current: { FramesPerSecond: 15, Bitrate: 2_000_000, MaximumHeight: 720, Generation: 2 } } &&
                                  window._sessionToolbar?.MediaPathText.Contains("Microsoft software H264 MFT", StringComparison.Ordinal) == true);
                if (!FindPreset(VideoExperiencePreset.LowBandwidth).IsChecked || window._nativeView is not null ||
                    window._preferences is not { ExperiencePreset: VideoExperiencePreset.LowBandwidth, Gpu: true, EncoderPreference: VideoEncoderPreference.Auto })
                    throw new IOException("Live preset did not persist reconnect-only settings without disturbing the active media path");
                FindPreset(VideoExperiencePreset.Custom).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                if (window._videoSettingsSession is not { Pending: false, Current.Generation: 2 } ||
                    window._preferences.ExperiencePreset != VideoExperiencePreset.Custom)
                    throw new IOException("Switching to Custom modified the live parameters");
                window.StopConnection(); await running;
                Console.WriteLine("PASS experience presets: connection defaults, live settings, labeled deferred media changes and Custom");
                window.Close(); app.Shutdown(); return true;
            }
            case "encoder-pending-fallback":
            {
                var model = window._videoSettingsSession!;
                var initial = model.Current;
                const int requestedBitrate = 6_000_000;
                window.RequestVideoSettings(initial.FramesPerSecond, requestedBitrate);
                if (!model.Pending)
                    throw new IOException("Expected a settings request in flight before the injected failure");
                await until(() => model.Ready && model.Current.Generation == initial.Generation + 1 &&
                                  model.Current.Bitrate == requestedBitrate &&
                                  window._sessionToolbar?.MediaPathText.Contains("Microsoft software H264 MFT", StringComparison.Ordinal) == true &&
                                  window._sessionToolbar.MediaPathText.Contains(Core.Localization.Strings.Get("Viewer.HardwareEncoderFailed"), StringComparison.Ordinal));
                window.StopConnection(); await running;
                Console.WriteLine("PASS pending video settings settled at a software keyframe after hardware encoder failure");
                window.Close(); app.Shutdown(); return true;
            }
            case "encoder-runtime-fallback" or "encoder-runtime-fallback-gpu":
            {
                await until(() => window._videoSettingsSession is { Ready: true, Current.Generation: 2 } &&
                                  window._sessionToolbar?.MediaPathText.Contains(Core.Localization.Strings.Get("Viewer.HardwareEncoderFailed"), StringComparison.Ordinal) == true);
                if (!window._sessionToolbar!.MediaPathText.Contains("Microsoft software H264 MFT", StringComparison.Ordinal))
                    throw new IOException("Runtime fallback name did not match the software encoder");
                GpuMediaNotice? GpuNotice() => Enumerable.OfType<GpuMediaNotice>(window.OwnedWindows).SingleOrDefault();
                if (mode == "encoder-runtime-fallback-gpu")
                {
                    if (!window._gpuViewportActive || GpuNotice() is not { IsVisible: true } notice ||
                        !window._sessionToolbar.MediaPathText.Contains(Core.Localization.Strings.Get("Viewer.DisplayModeGpu"), StringComparison.Ordinal))
                        throw new IOException("Runtime fallback did not show an owned notice on the GPU path");
                    nint handle = new System.Windows.Interop.WindowInteropHelper(notice).Handle;
                    if (SendNoticeMessage(handle, 0x84, 0, 0) != -1)
                        throw new IOException("GPU notice intercepted the native hit test");
                }
                else if (!window.mediaNotice.IsVisible || window.mediaNoticeText.Text != Core.Localization.Strings.Get("Viewer.HardwareEncoderFailed"))
                    throw new IOException("Presented hardware encoder fallback did not show a session notice");
                await until(() => !window.mediaNotice.IsVisible && GpuNotice() is null);
                int frameCount = Volatile.Read(ref window._smokeFrames);
                await until(() => Volatile.Read(ref window._smokeFrames) > frameCount);
                if (window.mediaNotice.IsVisible || GpuNotice() is not null)
                    throw new IOException("Later software frames reopened the fallback notice");
                window.StopConnection(); await running;
                Console.WriteLine("PASS runtime hardware failure reported the new software MFT after a software frame was presented");
                if (mode == "encoder-runtime-fallback-gpu")
                    Console.WriteLine("PASS owned GPU fallback notice is input-transparent and closes once");
                window.Close(); app.Shutdown(); return true;
            }
            case "software-encode" or "hardware-encode-fallback":
            {
                await until(() => window._sessionToolbar?.MediaPathText.Contains("Microsoft software H264 MFT", StringComparison.Ordinal) == true);
                bool fallbackExpected = mode == "hardware-encode-fallback";
                string media = window._sessionToolbar?.MediaPathText ?? "";
                if (window._settingsCodec != MediaCodec.H264 ||
                    !media.Contains(Core.Localization.Strings.Get("Ui.SessionToolbar.Text469"), StringComparison.Ordinal) ||
                    media.Contains(Core.Localization.Strings.Get("Viewer.HardwareEncoderUnavailable"), StringComparison.Ordinal) != fallbackExpected)
                    throw new IOException("Wrong H.264 encoder path or fallback feedback: " + media);
                window.StopConnection(); await running;
                Console.WriteLine($"PASS {mode}: negotiated and presented H.264 software encoding");
                window.Close(); app.Shutdown(); return true;
            }
            default:
                return false;
        }
    }
}
