using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private Action<MediaFrame>? _videoPresentedForPauseVerification;
    private Action<bool>? _videoPauseAcknowledgedForVerification;

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendNoticeMessage(nint window, int message, nint wParam, nint lParam);

    private static readonly HashSet<string> SupportedVideoSettingsModes =
    [
        "h264", "video-quality", "video-quality-budget", "video-quality-initial-budget",
        "video-quality-budget-rgb", "video-quality-budget-rgb-auto", "video-rate-control", "video-gop",
        "software-encode", "software-encode-budget", "software-resolution-budget", "hardware-encode-fallback",
        "encoder-runtime-fallback", "encoder-runtime-fallback-gpu", "encoder-pending-fallback",
        "host-encoder-policy", "host-444-policy", "host-rgb-policy", "video-policy",
        "window-resolution", "window-resolution-gpu", "experience-preset", "software-decode",
        "deflate", "lossless", "h264-444", "h264-444-fallback", "h264-444-host-fallback",
        "h264-444-runtime-fallback", "h264-444-backpressure", "h264-444-decoder-restart",
        "h264-444-low-bitrate", "deflate-low-bitrate", "audio", "static", "remember", "automatic",
        "minimize-bandwidth", "minimize-bandwidth-udp", "same-size-decoder-gpu", "same-size-decoder-bitmap"
    ];

    public static void VerifyVideoSettings(Application app, string hostApplication, string mode)
    {
        if (!SupportedVideoSettingsModes.Contains(mode)) throw new ArgumentException("Video settings mode");
        bool minimizeTest = mode is "minimize-bandwidth" or "minimize-bandwidth-udp";
        bool sameSizeDecode = mode is "same-size-decoder-gpu" or "same-size-decoder-bitmap";
        bool autoRgb = mode == "video-quality-budget-rgb-auto";

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int number = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        string path = Path.GetFullPath(hostApplication);
        var info = new ProcessStartInfo(path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? path : "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string backend = mode switch
        {
            "audio" or "minimize-bandwidth" or "minimize-bandwidth-udp" => "test-audio",
            "deflate" or "deflate-low-bitrate" => "test-deflate",
            "static" => "test-video-settings-static",
            "video-policy" => "test-video-policy",
            "window-resolution" or "window-resolution-gpu" or "same-size-decoder-gpu" or "same-size-decoder-bitmap" or "automatic" => "test-window-resolution",
            "software-encode-budget" => "test-software-pressure",
            "software-resolution-budget" => "test-software-resolution-pressure",
            "video-quality-budget" or "video-quality-initial-budget" or "video-quality-budget-rgb" or "video-quality-budget-rgb-auto" => "test-quality-budget",
            "host-encoder-policy" or "host-444-policy" or "host-rgb-policy" => "test-video-codec-policy",
            "hardware-encode-fallback" => "test-software",
            "encoder-runtime-fallback" or "encoder-runtime-fallback-gpu" => "test-runtime-fallback",
            "encoder-pending-fallback" => "test-pending-encoder-fallback",
            "h264-444-runtime-fallback" => "test-h264-444-runtime-fallback",
            "h264-444-backpressure" => "test-h264-444-backpressure",
            _ => "test-hardware"
        };
        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(path);
        info.ArgumentList.Add("127.0.0.1");
        info.ArgumentList.Add(number.ToString());
        info.ArgumentList.Add(backend);
        if (mode == "h264-444-host-fallback") info.Environment.Remove(H264444Codec.PathVariable);
        else if (mode is "video-quality-budget-rgb" or "video-quality-budget-rgb-auto")
            info.Environment["RELAXDESK_TEST_CBR_INIT_FAILURE"] = autoRgb ? "oversized" : "1";

        using var host = Process.Start(info) ?? throw new IOException("Settings Host launch failed");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        // The child Host has already inherited the configured FFmpeg path.
        if (mode == "h264-444-fallback") Environment.SetEnvironmentVariable(H264444Codec.PathVariable, null);

        string Read() => host.StandardOutput.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult() ?? throw new IOException("Host closed");
        string pin = Read().Split(": ")[1], token = Read().Split(": ")[1];
        _ = Read();
        var logs = Task.Run(async () =>
        {
            string? line;
            while ((line = await host.StandardOutput.ReadLineAsync(timeout.Token)) is not null)
            {
                if (!line.Contains("Type APPROVE", StringComparison.Ordinal)) continue;
                await host.StandardInput.WriteLineAsync("APPROVE");
                await host.StandardInput.FlushAsync();
                break;
            }
            return await host.StandardOutput.ReadToEndAsync(timeout.Token);
        });

        var window = new ViewerWindow { ShowActivated = false };
        Task? running = null;
        TestAudioSink? audio = null;
        int workerTerminated = 0;
        ConfigureVideoSettingsVerificationWindow(window, mode, number, pin, token, minimizeTest, sameSizeDecode, autoRgb,
            () => Volatile.Read(ref workerTerminated), () => Volatile.Write(ref workerTerminated, 1),
            () => audio = new(() => 0, 0));

        async Task Until(Func<bool> condition)
        {
            while (!condition())
            {
                if (running?.IsCompleted == true || mode is ("video-quality-budget-rgb" or "video-quality-budget-rgb-auto") && window._lastPipelineFailure is not null)
                    throw new IOException("Viewer ended: " + window.status.Text, window._lastPipelineFailure?.Error);
                await Task.Delay(20, timeout.Token);
            }
        }

        void Click(int category, string label) =>
            ((MenuItem)window._sessionToolbar!.VideoSettingsAction.Items[category]).Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, label)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        window.Loaded += async (_, _) =>
        {
            try
            {
                running = window.ConnectVideo();
                if (mode == "host-rgb-policy")
                {
                    await running;
                    if (window._connectionPhase != ConnectionPhase.Failed || window._smokeFrames != 0 ||
                        window.status.Text != Core.Localization.Strings.Get("Admission.VideoPolicyUnavailable"))
                        throw new IOException("Host policy did not reject the explicit RGB lossless session");
                    Console.WriteLine("PASS Host RGB policy rejected the lossless session before media");
                    window.Close(); app.Shutdown(); return;
                }
                await Until(() => window._videoSettingsSession?.Ready == true);

                if (await TryRunCodecOrBudgetScenarioAsync(app, window, mode, minimizeTest, sameSizeDecode, autoRgb,
                        running, () => audio, Until, timeout.Token))
                    return;

                if (await TryRunResolutionOrChromaScenarioAsync(app, window, mode, running, () => Volatile.Read(ref workerTerminated),
                        Until, timeout.Token))
                    return;

                await RunStandardMenuVerificationAsync(app, window, mode, running, () => audio, Until, Click, timeout.Token);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                Environment.ExitCode = 1;
                window.StopConnection();
                if (running is not null) try { await running; } catch { }
                window.Close();
                app.Shutdown(1);
            }
        };

        try
        {
            app.Run(window);
            host.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            string output = logs.GetAwaiter().GetResult();
            VerifyVideoSettingsHostOutput(mode, autoRgb, host.ExitCode, output);
        }
        finally { if (!host.HasExited) host.Kill(true); }
    }

    private static void ConfigureVideoSettingsVerificationWindow(
        ViewerWindow window, string mode, int port, string pin, string token, bool minimizeTest, bool sameSizeDecode,
        bool autoRgb, Func<int> readWorkerTerminated, Action markWorkerTerminated, Func<TestAudioSink> createAudioSink)
    {
        window._chromaStageTimingForVerification = mode == "h264-444";
        if (mode == "h264-444-decoder-restart")
            window._decoderForVerification = (decoder, frame) =>
            {
                if (frame.Codec != MediaCodec.H264444 || frame.Sequence < 15 || readWorkerTerminated() != 0) return;
                decoder.TerminateChromaWorkerForVerification();
                markWorkerTerminated();
            };
        window.image.IsHitTestVisible = false; // Synthetic Host rejects physical input; this fixture exercises settings only.
        switch (mode)
        {
            case "automatic":
                window.videoFrameRate.SelectedValue = 144;
                window.videoBitrate.SelectedValue = 100_000_000;
                window.autoConnectionQuality.IsChecked = true;
                window.networkMode.SelectedIndex = 1;
                window.automaticResolutionReduction.IsChecked = false;
                window.videoMaximumHeight.SelectedValue = 720;
                break;
            case "remember" or "video-policy":
                if (mode == "video-policy") window.automaticResolutionReduction.IsChecked = false;
                window._preferences = window._preferences with
                {
                    FramesPerSecond = 60,
                    Bitrate = 20_000_000,
                    AutomaticVideoQuality = mode == "video-policy",
                    VideoMaximumHeight = mode == "video-policy" ? 2160 : null
                };
                window.ApplyVideoPreferenceValues();
                break;
            case "h264-444-low-bitrate" or "deflate-low-bitrate":
                window._preferences = window._preferences with { FramesPerSecond = 30, Bitrate = 100_000, AutomaticVideoQuality = false };
                window.ApplyVideoPreferenceValues();
                break;
        }

        window.host.Text = "127.0.0.1";
        window.port.Text = port.ToString();
        window.fingerprint.Text = pin;
        window.token.Password = token;
        window.pinnedConnection.IsChecked = true;
        window.gpuRendering.IsChecked = false;
        window._allowVideoScalingForVerification = mode is "video-policy" or "window-resolution" or "window-resolution-gpu" or "experience-preset" or "software-resolution-budget" or "automatic";
        switch (mode)
        {
            case "software-resolution-budget":
                window.autoConnectionQuality.IsChecked = true;
                window.automaticResolutionReduction.IsChecked = true;
                window.networkMode.SelectedIndex = 1;
                break;
            case "window-resolution-gpu" or "encoder-runtime-fallback-gpu" or "same-size-decoder-gpu":
                window.gpuRendering.IsChecked = true;
                break;
        }

        if (sameSizeDecode) window.networkMode.SelectedIndex = 1;
        switch (mode)
        {
            case "same-size-decoder-bitmap":
                window.videoDecodeMode.SelectedIndex = (int)VideoDecodeMode.Software;
                break;
            case "experience-preset":
                window.experiencePreset.SelectedValue = VideoExperiencePreset.Compatibility;
                break;
            case "software-encode" or "software-encode-budget" or "software-resolution-budget" or "hardware-encode-fallback" or "host-encoder-policy":
                window.videoEncoderPreference.SelectedIndex = (int)(mode is "software-encode" or "software-encode-budget" or "software-resolution-budget"
                    ? VideoEncoderPreference.SoftwareOnly : VideoEncoderPreference.HardwarePreferred);
                break;
            case "video-quality" or "video-quality-budget" or "video-quality-initial-budget" or "video-quality-budget-rgb" or "video-quality-budget-rgb-auto":
                if (mode is "video-quality-budget-rgb" or "video-quality-budget-rgb-auto") window.networkMode.SelectedIndex = autoRgb ? 0 : 1;
                window.videoEncoderPreference.SelectedValue = (int)VideoEncoderPreference.SoftwareOnly;
                window.videoRateControl.SelectedIndex = (int)VideoRateControlPreference.ConstantQuality;
                window.videoQualityQp.SelectedValue = mode == "video-quality" ? 28 : 1;
                if (mode == "video-quality-initial-budget")
                {
                    window._preferences = window._preferences with { FramesPerSecond = 30, Bitrate = 100_000, AutomaticVideoQuality = false };
                    window.ApplyVideoPreferenceValues();
                }
                break;
            case "video-rate-control":
                window.videoEncoderPreference.SelectedValue = (int)VideoEncoderPreference.SoftwareOnly;
                window.videoRateControl.SelectedIndex = (int)VideoRateControlPreference.ConstrainedVariableBitrate;
                break;
            case "video-gop":
                window.videoEncoderPreference.SelectedValue = (int)VideoEncoderPreference.SoftwareOnly;
                window.videoGopSeconds.SelectedValue = 2;
                break;
            case "software-decode":
                window.gpuRendering.IsChecked = true;
                window.videoDecodeMode.SelectedIndex = (int)VideoDecodeMode.Software;
                break;
            case "h264-444" or "h264-444-fallback" or "h264-444-host-fallback" or "h264-444-runtime-fallback" or "h264-444-backpressure" or "h264-444-decoder-restart" or "h264-444-low-bitrate" or "host-444-policy":
                window.pictureMode.SelectedIndex = 4;
                break;
            case "lossless" or "host-rgb-policy":
                window.pictureMode.SelectedIndex = 3;
                if (!window._preferences.RgbLossless) throw new IOException("Lossless selection was not stored");
                break;
        }

        if (mode == "audio" || minimizeTest) window.AudioSinkForVerification = createAudioSink;
        if (minimizeTest || mode == "static")
        {
            window.pictureMode.SelectedIndex = 0;
            window.networkMode.SelectedIndex = mode == "minimize-bandwidth-udp" ? 0 : 1;
        }
    }

    private static async Task RunStandardMenuVerificationAsync(
        Application app, ViewerWindow window, string mode, Task running, Func<TestAudioSink?> getAudio,
        Func<Func<bool>, Task> until, Action<int, string> click, CancellationToken ct)
    {
        switch (mode)
        {
            case "software-decode" when (window._gpuViewportActive || window._nativeView is not null ||
                window._preferences.DecodeMode != VideoDecodeMode.Software ||
                window._settingsCodec != MediaCodec.H264 ||
                window._sessionToolbar?.MediaPathText.Contains(Core.Localization.Strings.Get("Viewer.SoftwareDecodingActive"), StringComparison.Ordinal) != true):
                throw new IOException("Software decoding did not select the H.264 bitmap path");
            case "lossless" when (window._settingsCodec != MediaCodec.DeflateBgra || window._allowVideoScaling ||
                window._videoSettingsSession?.Current.MaximumHeight is not null):
                throw new IOException("Lossless selection did not negotiate original-size RGB video");
            case "remember":
                await until(() => window._videoSettingsSession is { Ready: true, Current: { FramesPerSecond: 60, Bitrate: 20_000_000, Generation: 1 } });
                await until(() => window._sessionToolbar?.VideoSettingsAction.IsEnabled == true);
                if (window._restoreVideoPreferences) throw new IOException("Remembered settings not restored exactly once");
                break;
        }

        if (window._sessionToolbar?.VideoSettingsAction.IsEnabled != true) throw new IOException("Video settings menu missing");
        var toolbar = window._sessionToolbar;
        toolbar.ShortcutMenu.PlacementTarget = toolbar.ShortcutsButton;
        toolbar.ShortcutMenu.IsOpen = true;
        var settingsAction = toolbar.VideoSettingsAction;
        await until(() => PresentationSource.FromVisual(settingsAction) is not null);
        settingsAction.IsSubmenuOpen = true;
        FrameworkElement? popup = null;
        await until(() => (popup = PresentationSource.FromVisual((MenuItem)settingsAction.Items[0])?.RootVisual as FrameworkElement)
            is { ActualWidth: > 0, ActualHeight: > 0 });
        var rendered = popup ?? throw new IOException("Video settings popup did not render");
        var image = new RenderTargetBitmap((int)Math.Ceiling(rendered.ActualWidth), (int)Math.Ceiling(rendered.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        image.Render(rendered);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        string screenshots = Path.Combine(Environment.CurrentDirectory, "build", "video-settings-menu-verification");
        Directory.CreateDirectory(screenshots);
        using (var file = File.Create(Path.Combine(screenshots, mode + "-" + Guid.NewGuid().ToString("N") + ".png"))) png.Save(file);
        toolbar.ShortcutMenu.IsOpen = false;

        switch (mode)
        {
            case "static":
            {
                int baseline = window._smokeFrames;
                var initialSettings = window._videoSettingsSession!.Current;
                if (baseline == 0 || !toolbar.RefreshScreenAction.IsEnabled)
                    throw new IOException("Remote refresh action not ready");
                toolbar.RefreshScreenAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                toolbar.RefreshScreenAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await until(() => window._smokeFrames > baseline);
                await Task.Delay(300, ct);
                if (window._smokeFrames != baseline + 1 || window._videoSettingsSession!.Current != initialSettings)
                    throw new IOException("Remote refresh should present one new static frame without changing settings");

                await Task.Delay(1_000, ct);
                var beforeMinimize = window._statisticsSource!.Invoke();
                window.WindowState = WindowState.Minimized;
                toolbar.RefreshScreenAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Task.Delay(300, ct);
                var paused = window._statisticsSource!.Invoke();
                if (paused.Received != beforeMinimize.Received || paused.CpuFrames != beforeMinimize.CpuFrames)
                    throw new IOException("Minimized bitmap window did not hold the single refreshed frame");
                window.WindowState = WindowState.Normal;
                await until(() => window._statisticsSource!.Invoke().CpuFrames > paused.CpuFrames);
                if (window._statisticsSource!.Invoke().Received <= paused.Received)
                    throw new IOException("Restored bitmap window did not receive a fresh frame");
                Console.WriteLine("PASS manual remote refresh through the session menu on a static TLS connection");
                Console.WriteLine("PASS restored bitmap window requested and presented a fresh static frame");
                if (window._settingsCodec == MediaCodec.DeflateBgra)
                {
                    window.StopConnection(); await running;
                    window.Close(); app.Shutdown(); return;
                }
                break;
            }
            case "audio":
                await until(() => getAudio()?.Writes > 0);
                break;
            case "deflate" or "lossless" when ((MenuItem)window._sessionToolbar.VideoSettingsAction.Items[1]).IsEnabled:
                throw new IOException("Deflate advertised bitrate effect");
        }

        int generation = 1;
        if (mode == "automatic")
        {
            if (window._videoSettingsSession?.Current is not { FramesPerSecond: 30, Bitrate: 8_000_000, Generation: 1, MaximumHeight: 720 } ||
                window._viewportVideoWidth != 1280 || window._viewportVideoHeight != 720)
                throw new IOException("Automatic startup exceeded the manually saved 720p cap");
            ConnectionQualitySample Sample(int i, double rtt) => new(i * 5, rtt, i * 100, i * 1_000_000, 0, 0);
            window.ObserveAutomaticVideoQuality(Sample(0, 20));
            window.ObserveAutomaticVideoQuality(Sample(1, 150));
            window.ObserveAutomaticVideoQuality(Sample(2, 150));
            await until(() => window._videoSettingsSession is { Ready: true, Current: { FramesPerSecond: 22, Bitrate: 6_000_000, Generation: 2, MaximumHeight: 720 } });
            generation = 2;
            if (window._preferences is not { FramesPerSecond: 144, Bitrate: 100_000_000, AutomaticVideoQuality: true })
                throw new IOException("Automatic adjustment changed saved caps");
            if (window._fileClient?.EffectiveRateLimitBytesPerSecond != 187_500)
                throw new IOException("Automatic file budget did not follow video target");
            click(0, "60 FPS");
            await until(() => window._videoSettingsSession?.Current.Generation == 3 && window._videoSettingsSession.Ready);
            generation = 3;
            if (window._preferences.AutomaticVideoQuality || !Equals(window.videoFrameRate.SelectedValue, 60))
                throw new IOException("Manual menu did not synchronize Advanced");
            if (window._fileClient?.EffectiveRateLimitBytesPerSecond != 20 * 1024 * 1024)
                throw new IOException("Manual quality retained adaptive file ceiling");
            string automaticLabel = Core.Localization.Strings.Get("Viewer.AutomaticQuality");
            var auto = Enumerable.OfType<MenuItem>(window._sessionToolbar!.VideoSettingsAction.Items)
                .Single(item => Equals(item.Header, automaticLabel));
            auto.IsChecked = true;
            auto.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await until(() => window._videoSettingsSession is { Ready: true, Current: { FramesPerSecond: 30, Bitrate: 6_000_000, Generation: 4, MaximumHeight: 720 } });
            generation = 4;
            if (!window._preferences.AutomaticVideoQuality) throw new IOException("Automatic menu did not synchronize Advanced");
        }
        else
        {
            foreach (int fps in new[] { 120, 144, 30 })
            {
                click(0, $"{fps} FPS");
                window.ChangeVideoSettings(5, 8_000_000);
                await until(() => window._videoSettingsSession?.Current.Generation == generation + 1 && window._videoSettingsSession.Ready);
                generation++;
                if (window._videoSettingsSession!.Current.FramesPerSecond != fps)
                    throw new IOException("Pending request was replayed or wrong FPS applied");
                if (mode == "audio") { int count = getAudio()!.Writes; await until(() => getAudio()!.Writes > count); }
            }
        }

        if (mode is not ("deflate" or "lossless" or "automatic"))
        {
            foreach (int bitrate in new[] { 1_000_000, 4_000_000, 30_000_000, 50_000_000, 100_000_000, 8_000_000 })
            {
                if (!Enumerable.OfType<ComboBoxItem>(window.videoBitrate.Items).Any(item => Equals(item.Tag, bitrate)))
                    throw new IOException("Bitrate preset missing from the pre-connection menu");
                var choice = ((MenuItem)toolbar.VideoSettingsAction.Items[1]).Items.OfType<MenuItem>()
                    .Single(item => Equals(item.Tag, bitrate));
                choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await until(() => window._videoSettingsSession?.Current.Generation == generation + 1 && window._videoSettingsSession.Ready);
                generation++;
                if (window._videoSettingsSession!.Current.Bitrate != bitrate ||
                    window._preferences.Bitrate != bitrate || !Equals(window.videoBitrate.SelectedValue, bitrate))
                    throw new IOException("Bitrate target not acknowledged and synchronized to preferences");
            }
        }
        else if (mode is "deflate" or "lossless")
        {
            window.ChangeVideoSettings(30, 2_000_000);
            if (window._videoSettingsSession!.Pending) throw new IOException("Deflate accepted irrelevant bitrate action");
        }

        if (window._smokeFrames < generation) throw new IOException("Settings stalled media");
        window.StopConnection(); await running;
        if (window._videoSettingsSession is not null || mode == "audio" && getAudio()?.Disposed != true)
            throw new IOException("Settings/audio cleanup missing");
        Console.WriteLine($"PASS actual WPF video settings mode={mode}: FPS/bitrate/automatic menu, pending/cooldown/keyframe-present confirmation, same-size generation changes, optional audio continuity and clean disconnect; synthetic media, no physical quality claim");
        window.Close(); app.Shutdown();
    }

    private static void VerifyVideoSettingsHostOutput(string mode, bool autoRgb, int exitCode, string output)
    {
        if (exitCode != 0 || (mode != "host-rgb-policy" && !output.Contains("native_live_resources=0", StringComparison.Ordinal)))
            throw new IOException("Settings Host cleanup missing");
        if (mode is "video-quality-budget-rgb" or "video-quality-budget-rgb-auto" &&
            !output.Contains("software_encoder_unavailable=Injected software CBR initialization failure; codec=deflate", StringComparison.Ordinal))
            throw new IOException("Host did not enter the forced RGB fallback");
        if (autoRgb && !output.Contains("udp-frame-too-large", StringComparison.Ordinal))
            throw new IOException("Host did not report the oversized RGB datagram");
        switch (mode)
        {
            case "video-quality-initial-budget" when
                !output.Contains("video_settings_fallback generation=2 request_sequence=0 reason=QualityBudgetExceeded", StringComparison.Ordinal):
                throw new IOException("Host did not publish an unsolicited quality budget state");
            case "h264-444-runtime-fallback" when !output.Contains("h264_444_fallback type=", StringComparison.Ordinal):
                throw new IOException("Host did not report the interrupted FFmpeg encoder");
            case "h264-444":
                foreach (string line in output.Split('\n').Where(static line =>
                    line.StartsWith("media frames=", StringComparison.Ordinal) || line.StartsWith("encode_stages ", StringComparison.Ordinal)))
                    Console.WriteLine(line.TrimEnd());
                break;
            case "h264-444-backpressure":
            {
                foreach (string line in output.Split('\n').Where(static line =>
                    line.StartsWith("media frames=", StringComparison.Ordinal) || line.StartsWith("encode_stages ", StringComparison.Ordinal) ||
                    line.StartsWith("h264_444_worker_cpu_ms=", StringComparison.Ordinal)))
                    Console.WriteLine(line.TrimEnd());
                if (!System.Text.RegularExpressions.Regex.IsMatch(output, @"(?m)^h264_444_worker_cpu_ms=\d+\.\d+"))
                    throw new IOException("FFmpeg worker CPU time was not reported");
                var encoded = System.Text.RegularExpressions.Regex.Match(output, @"(?m)^encode_stages .*?\bframes=(\d+)");
                var sent = System.Text.RegularExpressions.Regex.Match(output, @"(?m)^media frames=(\d+).*?\bdropped=(\d+)");
                if (!encoded.Success || !sent.Success || int.Parse(sent.Groups[1].Value) < 30 ||
                    sent.Groups[2].Value != "0" || int.Parse(encoded.Groups[1].Value) > int.Parse(sent.Groups[1].Value) + 3)
                    throw new IOException("4:4:4 backpressure did not limit work ahead of the sender");
                var queued = System.Text.RegularExpressions.Regex.Match(output, @"(?m)^media .*?\bqueue_wait_p50_ms=(\d+[.,]\d+)");
                if (!double.TryParse(queued.Groups[1].Value.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture,
                        out double queueMedian) || queueMedian >= 50)
                    throw new IOException("4:4:4 prepared frames too early during the fixed send delay");
                Console.WriteLine("PASS 4:4:4 backpressure bounded encoded work without dropping queued frames");
                break;
            }
            case "window-resolution" or "window-resolution-gpu" or "video-policy":
            {
                var timings = output.Split('\n').Where(static line =>
                    line.StartsWith("video_settings generation=", StringComparison.Ordinal) &&
                    line.Contains("apply_to_keyframe_ms=", StringComparison.Ordinal)).ToArray();
                int expectedChanges = mode switch { "video-policy" => 3, "window-resolution-gpu" => 5, _ => 4 };
                if (timings.Length < expectedChanges)
                    throw new IOException("Host did not report configuration transition timings");
                if (mode == "video-policy" &&
                    (!timings[0].StartsWith("video_settings generation=2 ", StringComparison.Ordinal) ||
                     !timings[0].Contains("mft_init_ms=0.00 ", StringComparison.Ordinal) ||
                     timings.Any(static line => !line.Contains("codec=H264 ", StringComparison.Ordinal))))
                    throw new IOException("An unchanged effective video configuration recreated the H.264 encoder");
                if (mode != "video-policy" && !timings[^1].Contains("mft_init_ms=0.00 ", StringComparison.Ordinal))
                    throw new IOException("An unchanged encoded size recreated the H.264 encoder");
                foreach (string timing in timings)
                    Console.WriteLine(timing.Split(" correlation_id=", StringSplitOptions.None)[0].TrimEnd());
                break;
            }
            case "video-rate-control":
            {
                const string rebuildPrefix = "adaptive_bitrate target=2000000 ceiling=2000000 applied=True method=recreate ";
                const string initField = "mft_init_ms=";
                var lines = output.Split('\n');
                string? rebuild = lines.SingleOrDefault(static line => line.StartsWith(rebuildPrefix, StringComparison.Ordinal));
                string? settings = lines.SingleOrDefault(static line => line.StartsWith("video_settings generation=2 ", StringComparison.Ordinal));
                string? init = rebuild?.Split(' ').SingleOrDefault(static field => field.StartsWith(initField, StringComparison.Ordinal));
                if (rebuild is null || settings is null || init is null ||
                    !double.TryParse(init[initField.Length..], System.Globalization.CultureInfo.InvariantCulture, out double initMs) || initMs <= 0 ||
                    !rebuild.Contains("previous_dispose_ms=", StringComparison.Ordinal) ||
                    !settings.Contains($"{init} ", StringComparison.Ordinal))
                    throw new IOException("Changing the VBR target did not report the replacement in the configuration timing");
                foreach (string timing in new[] { rebuild, settings })
                    Console.WriteLine(timing.Split(" correlation_id=", StringSplitOptions.None)[0].TrimEnd());
                break;
            }
            case "software-encode" or "hardware-encode-fallback":
            {
                var requested = mode == "software-encode" ? VideoEncoderPreference.SoftwareOnly : VideoEncoderPreference.HardwarePreferred;
                if (!output.Contains($"requested_encoder={requested}", StringComparison.Ordinal))
                    throw new IOException("Host did not receive the requested encoder preference");
                break;
            }
        }
    }
}
