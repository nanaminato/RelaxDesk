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
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private Action<MediaFrame>? _videoPresentedForPauseVerification;
    private Action<bool>? _videoPauseAcknowledgedForVerification;

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendNoticeMessage(nint window, int message, nint wParam, nint lParam);

    public static void VerifyVideoSettings(Application app,string hostApplication,string mode)
    {
        bool minimizeTest = mode is "minimize-bandwidth" or "minimize-bandwidth-udp";
        bool sameSizeDecode = mode is "same-size-decoder-gpu" or "same-size-decoder-bitmap";
        if(!minimizeTest && !sameSizeDecode && mode is not ("h264" or "video-quality" or "video-quality-budget" or "video-quality-initial-budget" or "video-quality-budget-rgb" or "video-quality-budget-rgb-auto" or "video-rate-control" or "video-gop" or "software-encode" or "software-encode-budget" or "software-resolution-budget" or "hardware-encode-fallback" or "encoder-runtime-fallback" or "encoder-runtime-fallback-gpu" or "encoder-pending-fallback" or "host-encoder-policy" or "host-444-policy" or "host-rgb-policy" or "video-policy" or "window-resolution" or "window-resolution-gpu" or "experience-preset" or "software-decode" or "deflate" or "lossless" or "h264-444" or "h264-444-fallback" or "h264-444-host-fallback" or "h264-444-runtime-fallback" or "h264-444-backpressure" or "h264-444-decoder-restart" or "h264-444-low-bitrate" or "deflate-low-bitrate" or "audio" or "static" or "remember" or "automatic"))throw new ArgumentException("Video settings mode");
        bool autoRgb = mode == "video-quality-budget-rgb-auto";
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int number=((IPEndPoint)listener.LocalEndpoint).Port;listener.Stop();
        string path=Path.GetFullPath(hostApplication);var info=new ProcessStartInfo(path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)?path:"dotnet"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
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
        foreach (string value in new[] { "127.0.0.1", number.ToString(), backend }) info.ArgumentList.Add(value);
        switch (mode)
        {
            case "h264-444-host-fallback":
                info.Environment.Remove(H264444Codec.PathVariable);
                break;
            case "video-quality-budget-rgb" or "video-quality-budget-rgb-auto":
                info.Environment["RELAXDESK_TEST_CBR_INIT_FAILURE"] = autoRgb ? "oversized" : "1";
                break;
        }

        using var host=Process.Start(info)??throw new IOException("Settings Host launch failed");using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(40));
        // The child Host has already inherited the configured FFmpeg path.
        if (mode == "h264-444-fallback")
            Environment.SetEnvironmentVariable(H264444Codec.PathVariable, null);
        string Read()=>host.StandardOutput.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult()??throw new IOException("Host closed");string pin=Read().Split(": ")[1],token=Read().Split(": ")[1];_=Read();
        var logs=Task.Run(async()=>
        {
            string? line;while((line=await host.StandardOutput.ReadLineAsync(timeout.Token)) is not null)
            {
                if(!line.Contains("Type APPROVE",StringComparison.Ordinal))continue;
                await host.StandardInput.WriteLineAsync("APPROVE");await host.StandardInput.FlushAsync();break;
            }
            return await host.StandardOutput.ReadToEndAsync(timeout.Token);
        });
        var window=new ViewerWindow{ShowActivated=false};Task? running=null;TestAudioSink? audio=null;
        window._chromaStageTimingForVerification = mode == "h264-444";
        int workerTerminated = 0;
        if (mode == "h264-444-decoder-restart")
            window._decoderForVerification = (decoder, frame) =>
            {
                if (frame.Codec != MediaCodec.H264444 || frame.Sequence < 15 || workerTerminated != 0) return;
                decoder.TerminateChromaWorkerForVerification();
                Volatile.Write(ref workerTerminated, 1);
            };
        window.image.IsHitTestVisible=false; // Synthetic Host rejects physical input; this fixture exercises settings only.
        switch (mode)
        {
            case "automatic":
                window.videoFrameRate.SelectedValue=144;window.videoBitrate.SelectedValue=100_000_000;
                window.autoConnectionQuality.IsChecked=true;window.networkMode.SelectedIndex=1;
                window.automaticResolutionReduction.IsChecked = false;
                window.videoMaximumHeight.SelectedValue = 720;
                break;
            case "remember" or "video-policy":
            {
                if (mode == "video-policy") window.automaticResolutionReduction.IsChecked = false;
                window._preferences=window._preferences with{FramesPerSecond=60,Bitrate=20_000_000,AutomaticVideoQuality=mode=="video-policy",
                    VideoMaximumHeight=mode=="video-policy"?2160:null};
                // Match the saved-preference load path; later connection UI changes
                // snapshot these controls back into preferences.
                window.ApplyVideoPreferenceValues();
                break;
            }
            case "h264-444-low-bitrate" or "deflate-low-bitrate":
                window._preferences = window._preferences with { FramesPerSecond = 30, Bitrate = 100_000, AutomaticVideoQuality = false };
                window.ApplyVideoPreferenceValues();
                break;
        }

        window.host.Text="127.0.0.1";window.port.Text=number.ToString();window.fingerprint.Text=pin;window.token.Password=token;window.pinnedConnection.IsChecked=true;window.gpuRendering.IsChecked=false;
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
            {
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
            }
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
                window.pictureMode.SelectedIndex = 2;
                break;
            case "lossless" or "host-rgb-policy":
            {
                window.pictureMode.SelectedIndex = 1;
                if (!window._preferences.RgbLossless) throw new IOException("Lossless selection was not stored");
                break;
            }
        }

        if(mode=="audio" || minimizeTest){window.AudioSinkForVerification=()=>audio=new(()=>0,0);}
        if (minimizeTest || mode == "static")
        {
            window.pictureMode.SelectedIndex = 0;
            window.networkMode.SelectedIndex = mode == "minimize-bandwidth-udp" ? 0 : 1;
        }
        async Task Until(Func<bool> condition){while(!condition()){if(running?.IsCompleted==true || mode is ("video-quality-budget-rgb" or "video-quality-budget-rgb-auto") && window._lastPipelineFailure is not null)throw new IOException("Viewer ended: "+window.status.Text, window._lastPipelineFailure?.Error);await Task.Delay(20,timeout.Token);}}
        void Click(int category,string label)=>((MenuItem)window._sessionToolbar!.VideoSettingsAction.Items[category]).Items.OfType<MenuItem>().Single(item=>Equals(item.Header,label)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        window.Loaded+=async(_,_)=>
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
                if (minimizeTest)
                {
                    await Until(() => audio?.Writes > 0 && window._statisticsSource is not null);
                    var statistics = window._statisticsSource!;
                    string transport = statistics().Transport;
                    if ((mode == "minimize-bandwidth-udp") != (transport == "UDP"))
                        throw new IOException($"Unexpected video transport {transport}");
                    long receivedBytes = 0;
                    long Bytes() => Interlocked.Read(ref receivedBytes);
                    var pauseAcknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    window._videoPauseAcknowledgedForVerification = paused =>
                    {
                        if (paused) pauseAcknowledged.TrySetResult();
                    };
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
                        await Task.Delay(400, timeout.Token);
                        long foregroundBytes = Bytes() - foregroundStart;
                        if (foregroundBytes <= 0) throw new IOException("Foreground fixture has no video traffic");
                        totalForegroundBytes += foregroundBytes;
                        window.WindowState = WindowState.Minimized;
                        await pauseAcknowledged.Task.WaitAsync(timeout.Token);
                        pauseAcknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        await Task.Delay(150, timeout.Token);
                        long pausedStart = Bytes();
                        int audioStart = audio!.Writes;
                        await Task.Delay(400, timeout.Token);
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
                                await Task.Delay(1_000, timeout.Token);
                                if (Bytes() != pausedStart || Volatile.Read(ref audio.Writes) <= writes ||
                                    statistics().Transport != transport)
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
                        samples.Add(await restored.Task.WaitAsync(timeout.Token));
                    }
                    samples.Sort();
                    Console.WriteLine(FormattableString.Invariant(
                        $"PASS minimize bandwidth transport={transport} codec={window._settingsCodec} samples={samples.Count} foreground_4s_rdm2_bytes={totalForegroundBytes} minimized_4s_rdm2_bytes={totalPausedBytes} restore_p50_ms={samples[4]:F2} restore_p95_ms={samples[9]:F2} continuous_system_audio=true"));
                    window.StopConnection(); await running;
                    window.Close(); app.Shutdown(); return;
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
                        await Until(() => model.Ready && model.Current.Generation == nextGeneration && model.Current.Bitrate == bitrate);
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
                    window.Close(); app.Shutdown(); return;
                }
                switch (mode)
                {
                    case "h264-444-low-bitrate" or "deflate-low-bitrate":
                    {
                        var expectedCodec = mode == "h264-444-low-bitrate" ? MediaCodec.H264444 : MediaCodec.DeflateBgra;
                        await Until(() => window._sessionToolbar?.MediaPathText.Contains("×", StringComparison.Ordinal) == true);
                        string media = window._sessionToolbar!.MediaPathText;
                        if (window._settingsCodec != expectedCodec ||
                            window._videoSettingsSession?.Current is not { FramesPerSecond: 30, Bitrate: 100_000, Generation: 1 } ||
                            !media.Contains(" · 30 FPS", StringComparison.Ordinal) ||
                            media.Contains(Core.Localization.Strings.Get("Viewer.BitratePacingLimited"), StringComparison.Ordinal))
                            throw new IOException("A saved H.264 bitrate incorrectly paced an original picture codec: " + media);
                        window.StopConnection(); await running;
                        Console.WriteLine($"PASS {mode}: saved bitrate preserved without reducing the 30 FPS ceiling");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "software-encode-budget":
                    {
                        string pacingNotice = Core.Localization.Strings.Get("Viewer.SoftwareEncodePacingLimited");
                        await Until(() => window._sessionToolbar is { } toolbar &&
                                          System.Text.RegularExpressions.Regex.IsMatch((string)toolbar.MediaPathText, @" · (?:[5-9]|1[0-4]) FPS") &&
                                          toolbar.MediaPathText.Contains(pacingNotice, StringComparison.Ordinal));
                        var beforeRecovery = window._videoSettingsSession!.Current;
                        if (beforeRecovery.FramesPerSecond != 30)
                            throw new IOException("CPU pacing changed the negotiated frame-rate setting");
                        Console.WriteLine("PASS CPU pressure reduced the effective software encode rate: " + window._sessionToolbar!.MediaPathText);
                        await Until(() => window._sessionToolbar is { } toolbar &&
                                          toolbar.MediaPathText.Contains(" · 30 FPS", StringComparison.Ordinal) &&
                                          !toolbar.MediaPathText.Contains(pacingNotice, StringComparison.Ordinal));
                        if (window._videoSettingsSession.Current != beforeRecovery)
                            throw new IOException("CPU pacing recovery changed the negotiated generation or settings");
                        Console.WriteLine("PASS software encode rate returned to 30 FPS and cleared the CPU pacing notice");
                        window.StopConnection(); await running;
                        window.Close(); app.Shutdown(); return;
                    }
                    case "software-resolution-budget":
                    {
                        var model = window._videoSettingsSession!;
                        await Until(() => model is { Ready: true, Current: { MaximumHeight: 1080 } } &&
                                          window.image.Source is BitmapSource { PixelWidth: 1920, PixelHeight: 1080 });
                        var initial = model.Current;
                        var transition = Stopwatch.StartNew();
                        await Until(() => !model.Pending && model.Current is { MaximumHeight: 720 } &&
                                          window.image.Source is BitmapSource { PixelWidth: 1280, PixelHeight: 720 });
                        if (model.Current.Bitrate != initial.Bitrate || model.Current.FramesPerSecond != initial.FramesPerSecond ||
                            model.Current.Generation != initial.Generation + 1)
                            throw new IOException("CPU-only downgrade changed other video settings or missed its generation");
                        Console.WriteLine(FormattableString.Invariant(
                            $"PASS sustained software encoder pressure changed presented H.264 from 1080p to 720p in {transition.Elapsed.TotalSeconds:F2}s"));
                        window.StopConnection(); await running;
                        window.Close(); app.Shutdown(); return;
                    }
                    case "host-encoder-policy" or "host-444-policy":
                    {
                        string policyText = Core.Localization.Strings.Get(mode == "host-444-policy"
                            ? "Viewer.HostDisallowsH264444" : "Viewer.HostRequiresSoftwareEncoder");
                        await Until(() => window._sessionToolbar?.MediaPathText.Contains(policyText, StringComparison.Ordinal) == true);
                        string mediaPath = window._sessionToolbar!.MediaPathText;
                        if (window._settingsCodec != MediaCodec.H264 || !mediaPath.Contains("Microsoft software H264 MFT", StringComparison.Ordinal) ||
                            mediaPath.Contains(Core.Localization.Strings.Get("Viewer.HardwareEncoderUnavailable"), StringComparison.Ordinal))
                            throw new IOException("Host policy override used the wrong encoding path or displayed a hardware fault");
                        window.StopConnection(); await running;
                        Console.WriteLine($"PASS {mode}: Host policy reported for the actual software H.264 stream");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "video-quality-initial-budget":
                    {
                        string reason = Core.Localization.Strings.Get("Viewer.QualityBudgetExceeded");
                        await Until(() => window._videoSettingsSession is
                                              { Ready: true, Current: { Bitrate: 100_000, Generation: 2 }, PresentedRuntimeFallback: EncoderFallbackReason.QualityBudgetExceeded } &&
                                          window._sessionToolbar?.MediaPathText.Contains("CBR", StringComparison.Ordinal) == true);
                        if (!window.mediaNotice.IsVisible || window.mediaNoticeText.Text != reason)
                            throw new IOException("Presented CBR fallback did not open the quality budget notice");
                        await Until(() => !window.mediaNotice.IsVisible);
                        int frameCount = Volatile.Read(ref window._smokeFrames);
                        await Until(() => Volatile.Read(ref window._smokeFrames) > frameCount);
                        if (window.mediaNotice.IsVisible || window._sessionToolbar?.MediaPathText.Contains(reason, StringComparison.Ordinal) != true)
                            throw new IOException("Quality budget notice repeated or disappeared from the persistent media path");
                        window.StopConnection(); await running;
                        Console.WriteLine("PASS unsolicited quality budget fallback presented CBR at generation 2");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "video-quality" or "video-quality-budget" or "video-quality-budget-rgb" or "video-quality-budget-rgb-auto":
                    {
                        string qp = mode == "video-quality" ? "QP 28" : "QP 1";
                        string budgetLabel = Core.Localization.Strings.Get("Viewer.QualityBitrateBudget");
                        await Until(() => window._sessionToolbar?.MediaPathText.Contains(qp, StringComparison.Ordinal) == true &&
                                          window._sessionToolbar.MediaPathText.Contains(budgetLabel, StringComparison.Ordinal));
                        if (mode is "video-quality-budget" or "video-quality-budget-rgb" or "video-quality-budget-rgb-auto")
                        {
                            if (autoRgb && window._statisticsSource?.Invoke().Transport != "UDP")
                                throw new IOException("Quality budget Auto fixture did not initially use UDP");
                            int qualityGeneration = window._videoSettingsSession!.Current.Generation;
                            window.ChangeVideoSettings(30, VideoSettingsProtocol.MinimumBitrate);
                            bool rgb = mode is "video-quality-budget-rgb" or "video-quality-budget-rgb-auto";
                            string exceeded = Core.Localization.Strings.Get(rgb ? "Viewer.SoftwareEncoderUnavailable" : "Viewer.QualityBudgetExceeded");
                            await Until(() => window._videoSettingsSession is { Ready: true } model &&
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
                        Console.WriteLine(mode is "video-quality-budget-rgb" or "video-quality-budget-rgb-auto" ? "PASS CQ budget and CBR initialization failure presented RGB and the matching notice"
                            : $"PASS {mode}: software MFT QP and video budget feedback");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "video-rate-control":
                    {
                        string rateLabel = Core.Localization.Strings.Get("Viewer.PeakVbr");
                        string adjusted = Core.Localization.Strings.Get("Viewer.RateControlAdjusted");
                        await Until(() => window._sessionToolbar?.MediaPathText.Contains(rateLabel, StringComparison.Ordinal) == true);
                        if (window._sessionToolbar!.MediaPathText.Contains(adjusted, StringComparison.Ordinal))
                            throw new IOException("Software encoder did not confirm bounded VBR");
                        window.ChangeVideoSettings(30, 2_000_000);
                        await Until(() => window._videoSettingsSession is { Ready: true, Current.Bitrate: 2_000_000 } &&
                                          window._sessionToolbar?.MediaPathText.Contains(rateLabel, StringComparison.Ordinal) == true &&
                                          window._sessionToolbar.MediaPathText.Contains("2 Mbps", StringComparison.Ordinal));
                        window.StopConnection(); await running;
                        Console.WriteLine("PASS MFT confirmed peak VBR before and after changing the configured bitrate");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "video-gop":
                    {
                        await Until(() => window._sessionToolbar?.MediaPathText.Contains("GOP 60", StringComparison.Ordinal) == true);
                        if (window._preferences.VideoGopSeconds != 2 ||
                            window._sessionToolbar!.MediaPathText.Contains(Core.Localization.Strings.Get("Viewer.VideoGopAdjusted"), StringComparison.Ordinal))
                            throw new IOException("Software encoder did not confirm the requested GOP");
                        window.StopConnection(); await running;
                        Console.WriteLine("PASS requested two-second H.264 GOP reached the software MFT and was read back as 60 frames");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "window-resolution-gpu":
                        window.gpuRendering.IsChecked = true;
                        break;
                    case "experience-preset":
                    {
                        await Until(() => window._videoSettingsSession is { Ready: true, Current: { FramesPerSecond: 30,
                                              Bitrate: 6_000_000, MaximumHeight: 1080, Generation: 1 } } &&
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
                        await Until(() => window._videoSettingsSession is { Ready: true, Current: { FramesPerSecond: 15,
                                              Bitrate: 2_000_000, MaximumHeight: 720, Generation: 2 } } &&
                                          window._sessionToolbar?.MediaPathText.Contains("Microsoft software H264 MFT", StringComparison.Ordinal) == true);
                        if (!FindPreset(VideoExperiencePreset.LowBandwidth).IsChecked || window._nativeView is not null ||
                            window._preferences is not { ExperiencePreset: VideoExperiencePreset.LowBandwidth,
                                Gpu: true, EncoderPreference: VideoEncoderPreference.Auto })
                            throw new IOException("Live preset did not persist reconnect-only settings without disturbing the active media path");
                        FindPreset(VideoExperiencePreset.Custom).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        if (window._videoSettingsSession is not { Pending: false, Current.Generation: 2 } ||
                            window._preferences.ExperiencePreset != VideoExperiencePreset.Custom)
                            throw new IOException("Switching to Custom modified the live parameters");
                        window.StopConnection(); await running;
                        Console.WriteLine("PASS experience presets: connection defaults, live settings, labeled deferred media changes and Custom");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "encoder-pending-fallback":
                    {
                        var model = window._videoSettingsSession!;
                        var initial = model.Current;
                        const int requestedBitrate = 6_000_000;
                        window.RequestVideoSettings(initial.FramesPerSecond, requestedBitrate);
                        if (!model.Pending)
                            throw new IOException("Expected a settings request in flight before the injected failure");
                        await Until(() => model.Ready && model.Current.Generation == initial.Generation + 1 &&
                                          model.Current.Bitrate == requestedBitrate &&
                                          window._sessionToolbar?.MediaPathText.Contains("Microsoft software H264 MFT", StringComparison.Ordinal) == true &&
                                          window._sessionToolbar.MediaPathText.Contains(
                                              Core.Localization.Strings.Get("Viewer.HardwareEncoderFailed"), StringComparison.Ordinal));
                        window.StopConnection(); await running;
                        Console.WriteLine("PASS pending video settings settled at a software keyframe after hardware encoder failure");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "encoder-runtime-fallback" or "encoder-runtime-fallback-gpu":
                    {
                        await Until(() => window._videoSettingsSession is { Ready: true, Current.Generation: 2 } &&
                                          window._sessionToolbar?.MediaPathText.Contains(
                                              Core.Localization.Strings.Get("Viewer.HardwareEncoderFailed"), StringComparison.Ordinal) == true);
                        if (!window._sessionToolbar!.MediaPathText.Contains("Microsoft software H264 MFT", StringComparison.Ordinal))
                            throw new IOException("Runtime fallback name did not match the software encoder");
                        GpuMediaNotice? GpuNotice() => Enumerable.OfType<GpuMediaNotice>(window.OwnedWindows).SingleOrDefault();
                        if (mode == "encoder-runtime-fallback-gpu")
                        {
                            if (!window._gpuViewportActive || GpuNotice() is not { IsVisible: true } notice ||
                                !window._sessionToolbar.MediaPathText.Contains(
                                    Core.Localization.Strings.Get("Viewer.DisplayModeGpu"), StringComparison.Ordinal))
                                throw new IOException("Runtime fallback did not show an owned notice on the GPU path");
                            nint handle = new System.Windows.Interop.WindowInteropHelper(notice).Handle;
                            if (SendNoticeMessage(handle, 0x84, 0, 0) != -1)
                                throw new IOException("GPU notice intercepted the native hit test");
                        }
                        else if (!window.mediaNotice.IsVisible || window.mediaNoticeText.Text !=
                                 Core.Localization.Strings.Get("Viewer.HardwareEncoderFailed"))
                            throw new IOException("Presented hardware encoder fallback did not show a session notice");
                        await Until(() => !window.mediaNotice.IsVisible && GpuNotice() is null);
                        int frameCount = Volatile.Read(ref window._smokeFrames);
                        await Until(() => Volatile.Read(ref window._smokeFrames) > frameCount);
                        if (window.mediaNotice.IsVisible || GpuNotice() is not null)
                            throw new IOException("Later software frames reopened the fallback notice");
                        window.StopConnection(); await running;
                        Console.WriteLine("PASS runtime hardware failure reported the new software MFT after a software frame was presented");
                        if (mode == "encoder-runtime-fallback-gpu")
                            Console.WriteLine("PASS owned GPU fallback notice is input-transparent and closes once");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "software-encode" or "hardware-encode-fallback":
                    {
                        await Until(() => window._sessionToolbar?.MediaPathText.Contains("Microsoft software H264 MFT", StringComparison.Ordinal) == true);
                        bool fallbackExpected = mode == "hardware-encode-fallback";
                        string media = window._sessionToolbar?.MediaPathText ?? "";
                        if (window._settingsCodec != MediaCodec.H264 ||
                            !media.Contains(Core.Localization.Strings.Get("Ui.SessionToolbar.Text469"), StringComparison.Ordinal) ||
                            media.Contains(Core.Localization.Strings.Get("Viewer.HardwareEncoderUnavailable"), StringComparison.Ordinal) != fallbackExpected)
                            throw new IOException("Wrong H.264 encoder path or fallback feedback: " + media);
                        window.StopConnection(); await running;
                        Console.WriteLine($"PASS {mode}: negotiated and presented H.264 software encoding");
                        window.Close(); app.Shutdown(); return;
                    }
                }

                switch (mode)
                {
                    case "window-resolution" or "window-resolution-gpu":
                    {
                        bool gpuMode = mode == "window-resolution-gpu";
                        var firstFrameTimes = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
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
                        await Until(() => model.Ready && !window._restoreVideoPreferences);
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
                                .SelectMany(menu => menu.Items.OfType<MenuItem>()).Single(entry => Equals(entry.Header, label));
                            item.IsChecked = !item.IsChecked;
                            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        }
                        var transition = Stopwatch.StartNew();
                        async Task ObserveTransition(string operation, int? limit, int width, int height)
                        {
                            await Until(() => model.Current.Generation > windowGeneration);
                            double acknowledgementMs = transition.Elapsed.TotalMilliseconds;
                            await Until(() => !model.Pending && model.Current.MaximumHeight == limit && PresentedSize(width, height));
                            double presentationMs = transition.Elapsed.TotalMilliseconds;
                            Console.WriteLine(FormattableString.Invariant(
                                $"window_resolution operation={operation} acknowledgement_ms={acknowledgementMs:F1} presentation_ms={presentationMs:F1} after_ack_ms={presentationMs - acknowledgementMs:F1}"));
                            if (gpuMode && firstFrameTimes.TryGetValue(model.Current.Generation, out long firstFrameAt))
                                Console.WriteLine(FormattableString.Invariant(
                                    $"window_resolution operation={operation} first_keyframe_to_presentation_ms={Stopwatch.GetElapsedTime(firstFrameAt).TotalMilliseconds:F1}"));
                        }
                        ToggleFollow();
                        await ObserveTransition("enable-720p", 720, 1280, 720);
                        await Until(() => window._sessionToolbar?.PresentedVideoForDiagnostics is
                            { Width: 1280, Height: 720, CaptureSize: { Width: 2560, Height: 1440 } });
                        if (!window.TryViewportLayout(out var layout) || layout.DestinationWidth >= 1280 ||
                            layout.DestinationHeight >= 720)
                            throw new IOException("The resolution fixture did not produce a distinct Viewer presentation size");
                        window.OpenStatistics();
                        var statistics = window._statisticsWindow ?? throw new IOException("Resolution statistics dialog did not open");
                        string sizes = Core.Localization.Strings.Format("Viewer.VideoPipelineSizes",
                            "2560 × 1440", "1280 × 720", $"{layout.DestinationWidth} × {layout.DestinationHeight}");
                        await Until(() => statistics.DisplayText.Contains(sizes, StringComparison.Ordinal));
                        statistics.Close();
                        await statistics.Completion;
                        Console.WriteLine($"PASS three video sizes: {sizes}");
                        if (gpuMode && Volatile.Read(ref deferredFrames) == 0)
                            throw new IOException("GPU test did not exercise the deferred presentation path");
                        await Until(() => model.Ready);
                        windowGeneration = model.Current.Generation;
                        transition.Restart();
                        window.Width = 1550;
                        window.Height = 900;
                        window.UpdateLayout();
                        await ObserveTransition("resize-1080p", 1080, 1920, 1080);
                        await Until(() => model.Ready);
                        windowGeneration = model.Current.Generation;
                        transition.Restart();
                        ToggleFollow();
                        await ObserveTransition("disable-native", window._preferences.VideoMaximumHeight, 2560, 1440);
                        await Until(() => model.Ready);
                        windowGeneration = model.Current.Generation;
                        transition.Restart();
                        window.RequestVideoSettings(model.Current.FramesPerSecond, model.Current.Bitrate, 1440);
                        await ObserveTransition("limit-at-native-height", 1440, 2560, 1440);
                        var windowStats = window._statisticsSource?.Invoke() ?? throw new IOException("Window statistics unavailable");
                        switch (gpuMode)
                        {
                            case true when (windowStats.GpuFrames < 5 || windowStats.CpuFrames != 0 || windowStats.ReadbackBytes != 0):
                                throw new IOException("GPU resolution switch fell back or read pixels back to the CPU");
                            case true when (window._sessionToolbar?.MediaPathText.Contains(
                                Core.Localization.Strings.Get("Viewer.HardwareDecodingActive"), StringComparison.Ordinal) != true):
                                throw new IOException("Media path did not report the active GPU decoder");
                        }

                        string stageName = gpuMode ? "decode_h264_gpu_generation_start" : "decode_h264_generation_start";
                        var firstDecodes = Enumerable.SingleOrDefault<StageTiming>(windowStats.Pipeline.Stages, stage => stage.Name == stageName);
                        if (firstDecodes is not { Samples: >= 5, P50Milliseconds: > 0 })
                            throw new IOException("Missing first decode timings for presented video generations");
                        Console.WriteLine(FormattableString.Invariant(
                            $"window_resolution first_decode_samples={firstDecodes.Samples} first_decode_p50_ms={firstDecodes.P50Milliseconds:F2} first_decode_p95_ms={firstDecodes.P95Milliseconds:F2}"));
                        foreach (var timing in Enumerable.Where<StageTiming>(windowStats.Pipeline.Stages, stage =>
                                     stage.Name is "gpu_generation_first_submit" or "gpu_generation_first_draw" or
                                         "gpu_generation_first_present" or "gpu_renderer_init"))
                            Console.WriteLine(FormattableString.Invariant(
                                $"window_resolution stage={timing.Name} samples={timing.Samples} p50_ms={timing.P50Milliseconds:F2} p95_ms={timing.P95Milliseconds:F2}"));
                        if (gpuMode)
                        {
                            await Until(() => model.Ready);
                            int hiddenGeneration = model.Current.Generation + 1;
                            window.WindowState = WindowState.Minimized;
                            window.RequestVideoSettings(model.Current.FramesPerSecond, model.Current.Bitrate, 2160);
                            await Until(() => model.Current.Generation == hiddenGeneration && firstFrameTimes.ContainsKey(hiddenGeneration));
                            await Task.Delay(150, timeout.Token);
                            if (!window.IsLoaded || window.WindowState != WindowState.Minimized || !model.Pending)
                                throw new IOException("A hidden GPU window confirmed a frame before it could present");

                            var restore = Stopwatch.StartNew();
                            window.WindowState = WindowState.Normal;
                            await Until(() => !model.Pending && window._viewportInputReady && PresentedSize(2560, 1440));
                            Console.WriteLine(FormattableString.Invariant(
                                $"PASS minimized GPU window retained its pending configuration until restore, restore_to_presentation_ms={restore.Elapsed.TotalMilliseconds:F1}"));
                        }
                        window.StopConnection(); await running;
                        Console.WriteLine("PASS follow-window menu applies 720p, requests 1080p after resize, and restores the manual setting after presentation");
                        window.Close(); app.Shutdown(); return;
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
                        await Until(() => window._viewportInputReady);
                        int framesBeforeResize = Volatile.Read(ref window._smokeFrames);
                        if (!window.TryViewportLayout(out var beforeResize))
                            throw new IOException("Initial viewport missing");
                        window.Width = 860;
                        window.Height = 640;
                        window.UpdateLayout();
                        await Until(() => window._viewportInputReady && Volatile.Read(ref window._smokeFrames) > framesBeforeResize &&
                                          window.TryViewportLayout(out var view) && view.DestinationWidth != beforeResize.DestinationWidth);
                        if (model.Current.Generation != generationBeforeRequest || model.Pending ||
                            !window.TryViewportLayout(out var resized) || resized.VideoWidth != 1280 || resized.VideoHeight != 720 ||
                            !resized.TryNormalize(resized.DestinationX + (resized.DestinationWidth - 1) / 2d,
                                resized.DestinationY + (resized.DestinationHeight - 1) / 2d, false, out int x, out int y) ||
                            x != 32767 || y != 32767)
                            throw new IOException("Window resize changed Host configuration or displaced viewport input");
                        window.SetFollowWindowResolution(true);
                        await Until(() => window._windowResolutionLimit == 720 && !window._windowResolutionPending);
                        window.Width = 1550;
                        window.Height = 900;
                        window.UpdateLayout();
                        int? largerWindowLimit = window.WindowResolutionLimit();
                        if (largerWindowLimit == 720)
                            throw new IOException("Window fixture did not cross the Host's 720p ceiling");
                        await Until(() => window._windowResolutionLimit == largerWindowLimit && !window._windowResolutionPending);
                        if (model.Pending || model.Current.Generation != generationBeforeRequest)
                            throw new IOException("Window following requested a generation already capped by the Host");
                        window.SetFollowWindowResolution(false);
                        if (model.Pending || model.Current.Generation != generationBeforeRequest)
                            throw new IOException("Disabling window following requested an already capped generation");
                        Console.WriteLine("PASS follow-window resize and disable kept the Host-capped 720p generation");
                        window.RequestVideoSettings(120, 40_000_000, 2160);
                        if (window._fileClient?.EffectiveRateLimitBytesPerSecond != 62_500)
                            throw new IOException("An unconfirmed video request changed the file budget");
                        await Until(() => model is { Ready: true } && model.Current.Generation > generationBeforeRequest);
                        if (model.Current is not { FramesPerSecond: 15, Bitrate: 2_000_000, MaximumHeight: 720 } ||
                            model.Limits != limits || window._sessionToolbar?.VideoSettingsAction.ToolTip is not string notice ||
                            !notice.Contains("720p", StringComparison.Ordinal))
                            throw new IOException("Host video policy did not clamp and display a live settings request");
                        Console.WriteLine("PASS automatic quality skipped a capped no-op while an explicit request still received Host limits");
                        await Until(() => model.Ready);
                        window.RequestVideoSettings(15, 100_000, 720);
                        string pacingLimit = Core.Localization.Strings.Get("Viewer.BitratePacingLimited");
                        await Until(() => !model.Pending && model.Current is { FramesPerSecond: 15, Bitrate: 100_000 } &&
                                          window._fileClient?.EffectiveRateLimitBytesPerSecond == 3_125 &&
                                          window._sessionToolbar?.MediaPathText.Contains(" · 6 FPS", StringComparison.Ordinal) == true &&
                                          window._sessionToolbar.MediaPathText.Contains(pacingLimit, StringComparison.Ordinal));
                        await Until(() => model.Ready);
                        window.RequestVideoSettings(15, 2_000_000, 720);
                        await Until(() => !model.Pending && model.Current is { FramesPerSecond: 15, Bitrate: 2_000_000 } &&
                                          window._fileClient?.EffectiveRateLimitBytesPerSecond == 62_500 &&
                                          window._sessionToolbar?.MediaPathText.Contains(" · 15 FPS", StringComparison.Ordinal) == true &&
                                          !window._sessionToolbar.MediaPathText.Contains(pacingLimit, StringComparison.Ordinal));
                        Console.WriteLine("PASS bitrate pacing displayed an effective 6 FPS and recovered to the negotiated 15 FPS");
                        Console.WriteLine("PASS adaptive file budget followed initial and live Host grants: 62500, 3125, 62500 bytes/s");
                        window.StopConnection(); await running;
                        Console.WriteLine("PASS Host video policy: initial geometry, local resize and viewport input, live clamp and Viewer reason");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "software-decode" when (window._gpuViewportActive || window._nativeView is not null ||
                                                 window._preferences.DecodeMode != VideoDecodeMode.Software ||
                                                 window._settingsCodec != MediaCodec.H264 ||
                                                 window._sessionToolbar?.MediaPathText.Contains(
                                                     Core.Localization.Strings.Get("Viewer.SoftwareDecodingActive"), StringComparison.Ordinal) != true):
                        throw new IOException("Software decoding did not select the H.264 bitmap path");
                    case "h264-444-decoder-restart":
                    {
                        await Until(() => Volatile.Read(ref window._smokeFrames) >= 30);
                        if (Volatile.Read(ref workerTerminated) == 0 || window._settingsCodec != MediaCodec.H264444 ||
                            window._videoSettingsSession?.Current.Generation != 1)
                            throw new IOException("Viewer did not resume 4:4:4 at the original generation after worker exit");
                        window.StopConnection(); await running;
                        Console.WriteLine("PASS Viewer restarted the terminated FFmpeg decoder and continued 4:4:4 at generation 1");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "h264-444-backpressure":
                    {
                        await Until(() => Volatile.Read(ref window._smokeFrames) >= 30);
                        if (window._settingsCodec != MediaCodec.H264444)
                            throw new IOException("Backpressure fixture did not present H.264 4:4:4");
                        window.StopConnection(); await running;
                        window.Close(); app.Shutdown(); return;
                    }
                    case "h264-444-runtime-fallback":
                    {
                        if (window._settingsCodec != MediaCodec.H264444 ||
                            window._videoSettingsSession is not { Current.Generation: 1 })
                            throw new IOException("Runtime fallback fixture did not present 4:4:4 before switching codecs");
                        string reason = Core.Localization.Strings.Get("Viewer.Picture444RuntimeFallback");
                        await Until(() => window._videoSettingsSession is { Ready: true, Current.Generation: 2 } &&
                                          window._settingsCodec == MediaCodec.H264 &&
                                          window._sessionToolbar?.MediaPathText.Contains("4:2:0", StringComparison.Ordinal) == true &&
                                          window._sessionToolbar.MediaPathText.Contains(reason, StringComparison.Ordinal));
                        if (window._sessionToolbar?.PresentedVideoForDiagnostics is not
                            { Codec: MediaCodec.H264, Generation: 2, RuntimeFallback: EncoderFallbackReason.HighChromaFailed })
                            throw new IOException("Presented diagnostic path did not follow the 4:4:4 runtime fallback");
                        window.StopConnection(); await running;
                        Console.WriteLine("PASS runtime 4:4:4 fallback presented H.264 4:2:0 at generation 2");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "h264-444" or "h264-444-fallback" or "h264-444-host-fallback":
                    {
                        bool expected444 = mode == "h264-444";
                        await Until(() => window._sessionToolbar is not null);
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
                        if (expected444)
                        {
                            var initialStatistics = window._statisticsSource?.Invoke() ??
                                                    throw new IOException("Expected 4:4:4 pipeline statistics");
                            int initialFrames = Volatile.Read(ref window._smokeFrames);
                            int compositionCallbacks = 0;
                            void CountComposition(object? sender, EventArgs args) => compositionCallbacks++;
                            var clock = Stopwatch.StartNew();
                            System.Windows.Media.CompositionTarget.Rendering += CountComposition;
                            try
                            {
                                await Until(() => Volatile.Read(ref window._smokeFrames) - initialFrames >= 60 ||
                                                  window._settingsCodec != MediaCodec.H264444);
                            }
                            finally { System.Windows.Media.CompositionTarget.Rendering -= CountComposition; }
                            clock.Stop();
                            var statistics = window._statisticsSource?.Invoke() ??
                                             throw new IOException("Expected 4:4:4 pipeline statistics");
                            var pipeline = statistics.Pipeline;
                            var decode = Enumerable.SingleOrDefault<StageTiming>(pipeline.Stages, stage => stage.Name == "decode_h264_444");
                            if (window._settingsCodec != MediaCodec.H264444 || decode is not { Samples: >= 60 } ||
                                pipeline.ApplicationBytes <= 0 || window._gpuViewportActive)
                                throw new IOException("Sustained 4:4:4 playback fell back or did not use the bitmap decoder");
                            int displayed = Volatile.Read(ref window._smokeFrames) - initialFrames;
                            Console.WriteLine(FormattableString.Invariant(
                                $"PASS sustained WPF 4:4:4 frames={displayed} fps={displayed / clock.Elapsed.TotalSeconds:F2} decode_p50_ms={decode.P50Milliseconds:F2} decode_p95_ms={decode.P95Milliseconds:F2}"));
                            Console.WriteLine(FormattableString.Invariant(
                                $"chroma_loopback elapsed_s={clock.Elapsed.TotalSeconds:F3} received={statistics.Received - initialStatistics.Received} submitted={displayed} dropped={pipeline.Dropped - initialStatistics.Pipeline.Dropped} composition_callbacks={compositionCallbacks}"));
                            foreach (var stage in Enumerable.Where<StageTiming>(pipeline.Stages, stage => stage.Name is "render_submit" or "decode_to_render_submit" or "frame_interval"))
                                Console.WriteLine(FormattableString.Invariant(
                                    $"chroma_loopback_stage stage={stage.Name} samples={stage.Samples} p50_ms={stage.P50Milliseconds:F2} p95_ms={stage.P95Milliseconds:F2}"));
                            window.OpenStatistics();
                            var panel = window._statisticsWindow ?? throw new IOException("Statistics dialog did not open");
                            string bundlePath = Path.Combine(Path.GetTempPath(), $"relaxdesk-444-{Guid.NewGuid():N}.zip");
                            try
                            {
                                await Until(() => panel.IsVisible && panel.ExportBundleButton.IsEnabled);
                                panel.ChooseBundlePathForVerification = () => bundlePath;
                                panel.ExportBundleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                await Until(() => File.Exists(bundlePath) && panel.ExportBundleButton.IsEnabled);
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
                                var exported = stages.EnumerateArray().Single(stage => stage.GetProperty("name").GetString() == "decode_h264_444");
                                int samples = exported.GetProperty("samples").GetInt32();
                                double p50 = exported.GetProperty("p50Milliseconds").GetDouble();
                                double p95 = exported.GetProperty("p95Milliseconds").GetDouble();
                                if (samples < decode.Samples || p50 <= 0 || p95 < p50)
                                    throw new IOException("Diagnostic bundle contains invalid 4:4:4 timings");
                                Console.WriteLine(FormattableString.Invariant(
                                    $"PASS diagnostic ZIP 4:4:4 decode samples={samples} p50_ms={p50:F2} p95_ms={p95:F2}"));
                                foreach (string name in new[] { "frame_header", "pixel_pipe", "bgr_expand" })
                                {
                                    var stage = stages.EnumerateArray().Single(item => item.GetProperty("name").GetString() == $"decode_h264_444_{name}");
                                    double median = stage.GetProperty("p50Milliseconds").GetDouble();
                                    double tail = stage.GetProperty("p95Milliseconds").GetDouble();
                                    if (stage.GetProperty("samples").GetInt32() < 60 || median <= 0 || tail < median)
                                        throw new IOException($"Diagnostic bundle contains invalid 4:4:4 {name} timings");
                                    Console.WriteLine(FormattableString.Invariant(
                                        $"PASS diagnostic ZIP 4:4:4 {name} p50_ms={median:F2} p95_ms={tail:F2}"));
                                }
                            }
                            finally
                            {
                                panel.Close();
                                File.Delete(bundlePath);
                            }
                            window.WindowState = WindowState.Minimized;
                            await Task.Delay(150, timeout.Token);
                            var paused = window._statisticsSource!.Invoke();
                            await Task.Delay(300, timeout.Token);
                            if (window._statisticsSource!.Invoke().Received != paused.Received)
                                throw new IOException("4:4:4 continued receiving video while minimized");
                            if (window._statisticsSource!.Invoke().CpuFrames != paused.CpuFrames)
                                throw new IOException("4:4:4 submitted bitmaps while minimized");
                            window.WindowState = WindowState.Normal;
                            await Until(() => window._statisticsSource!.Invoke().CpuFrames >= paused.CpuFrames + 5);
                            if (window._settingsCodec != MediaCodec.H264444)
                                throw new IOException("4:4:4 did not resume in the same codec after restoring the window");
                            Console.WriteLine("PASS 4:4:4 bitmap submission pauses while minimized and resumes on restore");
                        }
                        else if (window._statisticsSource?.Invoke().Pipeline.Stages.Any(stage => stage.Name.StartsWith("decode_h264_444", StringComparison.Ordinal)) != false)
                            throw new IOException("4:2:0 fallback reported a 4:4:4 decode sample");
                        window.StopConnection(); await running;
                        Console.WriteLine($"PASS {mode} negotiated and rendered: {media}");
                        window.Close(); app.Shutdown(); return;
                    }
                    case "lossless" when
                        (window._settingsCodec != MediaCodec.DeflateBgra || window._allowVideoScaling ||
                         window._videoSettingsSession?.Current.MaximumHeight is not null):
                        throw new IOException("Lossless selection did not negotiate original-size RGB video");
                    case "remember":
                    {
                        await Until(()=>window._videoSettingsSession is{Ready:true,Current:{FramesPerSecond:60,Bitrate:20_000_000,Generation:1}});
                        await Until(()=>window._sessionToolbar?.VideoSettingsAction.IsEnabled==true);
                        if(window._restoreVideoPreferences)throw new IOException("Remembered settings not restored exactly once");
                        break;
                    }
                }

                if(window._sessionToolbar?.VideoSettingsAction.IsEnabled!=true)throw new IOException("Video settings menu missing");
                var toolbar=window._sessionToolbar;toolbar.ShortcutMenu.PlacementTarget=toolbar.ShortcutsButton;toolbar.ShortcutMenu.IsOpen=true;
                var settingsAction = toolbar.VideoSettingsAction;
                await Until(() => PresentationSource.FromVisual(settingsAction) is not null);
                settingsAction.IsSubmenuOpen = true;
                FrameworkElement? popup = null;
                await Until(() => (popup = PresentationSource.FromVisual((MenuItem)settingsAction.Items[0])?.RootVisual as FrameworkElement)
                    is { ActualWidth: > 0, ActualHeight: > 0 });
                var rendered = popup ?? throw new IOException("Video settings popup did not render");
                var image=new RenderTargetBitmap((int)Math.Ceiling(rendered.ActualWidth),(int)Math.Ceiling(rendered.ActualHeight),96,96,System.Windows.Media.PixelFormats.Pbgra32);image.Render(rendered);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(image));string screenshots=Path.Combine(Environment.CurrentDirectory,"build","video-settings-menu-verification");Directory.CreateDirectory(screenshots);using(var file=File.Create(Path.Combine(screenshots,mode+"-"+Guid.NewGuid().ToString("N")+".png")))png.Save(file);toolbar.ShortcutMenu.IsOpen=false;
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
                        await Until(() => window._smokeFrames > baseline);
                        await Task.Delay(300, timeout.Token);
                        if (window._smokeFrames != baseline + 1 || window._videoSettingsSession!.Current != initialSettings)
                            throw new IOException("Remote refresh should present one new static frame without changing settings");

                        await Task.Delay(1_000, timeout.Token);
                        var beforeMinimize = window._statisticsSource!.Invoke();
                        window.WindowState = WindowState.Minimized;
                        toolbar.RefreshScreenAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        await Task.Delay(300, timeout.Token);
                        var paused = window._statisticsSource!.Invoke();
                        if (paused.Received != beforeMinimize.Received || paused.CpuFrames != beforeMinimize.CpuFrames)
                            throw new IOException("Minimized bitmap window did not hold the single refreshed frame");
                        window.WindowState = WindowState.Normal;
                        await Until(() => window._statisticsSource!.Invoke().CpuFrames > paused.CpuFrames);
                        if (window._statisticsSource!.Invoke().Received <= paused.Received)
                            throw new IOException("Restored bitmap window did not receive a fresh frame");
                        Console.WriteLine("PASS manual remote refresh through the session menu on a static TLS connection");
                        Console.WriteLine("PASS restored bitmap window requested and presented a fresh static frame");
                        if (window._settingsCodec == MediaCodec.DeflateBgra)
                        {
                            // RGB fallback has no encoder bitrate control. The H.264 mode covers that menu.
                            window.StopConnection(); await running;
                            window.Close(); app.Shutdown(); return;
                        }

                        break;
                    }
                    case "audio":
                        await Until(()=>audio?.Writes>0);
                        break;
                    case "deflate" or "lossless" when ((MenuItem)window._sessionToolbar.VideoSettingsAction.Items[1]).IsEnabled:
                        throw new IOException("Deflate advertised bitrate effect");
                }

                int generation=1;
                if(mode=="automatic")
                {
                    if (window._videoSettingsSession?.Current is not { FramesPerSecond: 30, Bitrate: 8_000_000, Generation: 1, MaximumHeight: 720 } ||
                        window._viewportVideoWidth != 1280 || window._viewportVideoHeight != 720)
                        throw new IOException("Automatic startup exceeded the manually saved 720p cap");
                    ConnectionQualitySample Sample(int i,double rtt)=>new(i*5,rtt,i*100,i*1_000_000,0,0);
                    window.ObserveAutomaticVideoQuality(Sample(0,20));window.ObserveAutomaticVideoQuality(Sample(1,150));window.ObserveAutomaticVideoQuality(Sample(2,150));
                    await Until(()=>window._videoSettingsSession is{Ready:true,Current:{FramesPerSecond:22,Bitrate:6_000_000,Generation:2,MaximumHeight:720}});generation=2;
                    if(window._preferences is not{FramesPerSecond:144,Bitrate:100_000_000,AutomaticVideoQuality:true})throw new IOException("Automatic adjustment changed saved caps");
                    if(window._fileClient?.EffectiveRateLimitBytesPerSecond!=187_500)throw new IOException("Automatic file budget did not follow video target");
                    Click(0,"60 FPS");await Until(()=>window._videoSettingsSession?.Current.Generation==3&&window._videoSettingsSession.Ready);generation=3;
                    if(window._preferences.AutomaticVideoQuality||!Equals(window.videoFrameRate.SelectedValue,60))throw new IOException("Manual menu did not synchronize Advanced");
                    if(window._fileClient?.EffectiveRateLimitBytesPerSecond!=20*1024*1024)throw new IOException("Manual quality retained adaptive file ceiling");
                    string automaticLabel = Core.Localization.Strings.Get("Viewer.AutomaticQuality");
                    var auto = Enumerable.OfType<MenuItem>(window._sessionToolbar!.VideoSettingsAction.Items)
                        .Single(item => Equals(item.Header, automaticLabel));
                    auto.IsChecked=true;auto.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await Until(()=>window._videoSettingsSession is{Ready:true,Current:{FramesPerSecond:30,Bitrate:6_000_000,Generation:4,MaximumHeight:720}});generation=4;
                    if(!window._preferences.AutomaticVideoQuality)throw new IOException("Automatic menu did not synchronize Advanced");
                }
                else foreach(int fps in new[]{120,144,30})
                {
                    Click(0,$"{fps} FPS");window.ChangeVideoSettings(5,8_000_000);
                    await Until(()=>window._videoSettingsSession?.Current.Generation==generation+1&&window._videoSettingsSession.Ready);generation++;
                    if(window._videoSettingsSession!.Current.FramesPerSecond!=fps)throw new IOException("Pending request was replayed or wrong FPS applied");
                    if(mode=="audio"){int count=audio!.Writes;await Until(()=>audio.Writes>count);}
                }
                if(mode is not ("deflate" or "lossless" or "automatic"))
                {
                    foreach (int bitrate in new[] { 500_000, 1_000_000, 40_000_000, 100_000_000, 8_000_000 })
                    {
                        if (!Enumerable.OfType<ComboBoxItem>(window.videoBitrate.Items).Any(item => Equals(item.Tag, bitrate)))
                            throw new IOException("Bitrate preset missing from the pre-connection menu");
                        var choice = ((MenuItem)toolbar.VideoSettingsAction.Items[1]).Items.OfType<MenuItem>()
                            .Single(item => Equals(item.Tag, bitrate));
                        choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        await Until(() => window._videoSettingsSession?.Current.Generation == generation + 1 && window._videoSettingsSession.Ready);
                        generation++;
                        if (window._videoSettingsSession!.Current.Bitrate != bitrate ||
                            window._preferences.Bitrate != bitrate || !Equals(window.videoBitrate.SelectedValue, bitrate))
                            throw new IOException("Bitrate target not acknowledged and synchronized to preferences");
                    }
                }
                else if(mode is "deflate" or "lossless"){window.ChangeVideoSettings(30,2_000_000);if(window._videoSettingsSession!.Pending)throw new IOException("Deflate accepted irrelevant bitrate action");}
                if(window._smokeFrames<generation)throw new IOException("Settings stalled media");window.StopConnection();await running;
                if(window._videoSettingsSession is not null||mode=="audio"&&audio?.Disposed!=true)throw new IOException("Settings/audio cleanup missing");
                Console.WriteLine($"PASS actual WPF video settings mode={mode}: FPS/bitrate/automatic menu, pending/cooldown/keyframe-present confirmation, same-size generation changes, optional audio continuity and clean disconnect; synthetic media, no physical quality claim");window.Close();app.Shutdown();
            }
            catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;window.StopConnection();if(running is not null)try{await running;}catch{}window.Close();app.Shutdown(1);}
        };
        try
        {
            app.Run(window);
            host.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            string output = logs.GetAwaiter().GetResult();
            if (host.ExitCode != 0 || (mode != "host-rgb-policy" && !output.Contains("native_live_resources=0", StringComparison.Ordinal)))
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
                case "h264-444-runtime-fallback" when
                    !output.Contains("h264_444_fallback type=", StringComparison.Ordinal):
                    throw new IOException("Host did not report the interrupted FFmpeg encoder");
                case "h264-444":
                {
                    foreach (string line in output.Split('\n').Where(line => line.StartsWith("media frames=", StringComparison.Ordinal) ||
                                                                             line.StartsWith("encode_stages ", StringComparison.Ordinal))) Console.WriteLine(line.TrimEnd());
                    break;
                }
                case "h264-444-backpressure":
                {
                    foreach (string line in output.Split('\n').Where(line => line.StartsWith("media frames=", StringComparison.Ordinal) ||
                                                                             line.StartsWith("encode_stages ", StringComparison.Ordinal) ||
                                                                             line.StartsWith("h264_444_worker_cpu_ms=", StringComparison.Ordinal)))
                        Console.WriteLine(line.TrimEnd());
                    if (!System.Text.RegularExpressions.Regex.IsMatch(output, @"(?m)^h264_444_worker_cpu_ms=\d+\.\d+"))
                        throw new IOException("FFmpeg worker CPU time was not reported");
                    var encoded = System.Text.RegularExpressions.Regex.Match(output, @"(?m)^encode_stages .*?\bframes=(\d+)");
                    var sent = System.Text.RegularExpressions.Regex.Match(output, @"(?m)^media frames=(\d+).*?\bdropped=(\d+)");
                    if (!encoded.Success || !sent.Success || int.Parse(sent.Groups[1].Value) < 30 ||
                        sent.Groups[2].Value != "0" ||
                        int.Parse(encoded.Groups[1].Value) > int.Parse(sent.Groups[1].Value) + 3)
                        throw new IOException("4:4:4 backpressure did not limit work ahead of the sender");
                    var queued = System.Text.RegularExpressions.Regex.Match(output, @"(?m)^media .*?\bqueue_wait_p50_ms=(\d+[.,]\d+)");
                    // Keep the typical frame's queue wait below half of the injected 100 ms send delay.
                    if (!double.TryParse(queued.Groups[1].Value.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture,
                            out double queueMedian) || queueMedian >= 50)
                        throw new IOException("4:4:4 prepared frames too early during the fixed send delay");
                    Console.WriteLine("PASS 4:4:4 backpressure bounded encoded work without dropping queued frames");
                    break;
                }
                case "window-resolution" or "window-resolution-gpu" or "video-policy":
                {
                    var timings = output.Split('\n').Where(line => line.StartsWith("video_settings generation=", StringComparison.Ordinal) &&
                                                                   line.Contains("apply_to_keyframe_ms=", StringComparison.Ordinal)).ToArray();
                    int expectedChanges = mode switch { "video-policy" => 3, "window-resolution-gpu" => 5, _ => 4 };
                    if (timings.Length < expectedChanges)
                        throw new IOException("Host did not report configuration transition timings");
                    if (mode == "video-policy" &&
                        (!timings[0].StartsWith("video_settings generation=2 ", StringComparison.Ordinal) ||
                         !timings[0].Contains("mft_init_ms=0.00 ", StringComparison.Ordinal) ||
                         timings.Any(line => !line.Contains("codec=H264 ", StringComparison.Ordinal))))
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
                    string? rebuild = lines.SingleOrDefault(line => line.StartsWith(rebuildPrefix, StringComparison.Ordinal));
                    string? settings = lines.SingleOrDefault(line => line.StartsWith("video_settings generation=2 ", StringComparison.Ordinal));
                    string? init = rebuild?.Split(' ').SingleOrDefault(field => field.StartsWith(initField, StringComparison.Ordinal));
                    if (rebuild is null || settings is null || init is null ||
                        !double.TryParse(init[initField.Length..],
                            System.Globalization.CultureInfo.InvariantCulture, out double initMs) || initMs <= 0 ||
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
        finally{if(!host.HasExited)host.Kill(true);}
    }
}
