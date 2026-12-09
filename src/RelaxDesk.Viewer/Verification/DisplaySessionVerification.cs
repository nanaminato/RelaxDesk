using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Media;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    internal static void VerifyDisplaySession(Application app,string hostPath,bool topology=false,bool initializationRace=false,bool gpu=false,
        bool independent=false, bool oversized=false, bool gpuFallback=false, bool capped=false, bool recoverStream=false,
        bool stallFirstFrame=false, bool sustainedBitmap=false, VideoDecodeMode? bitmapDecodeMode = null, bool bitmapDecodeFallback = false)
    {
        var reserve=new TcpListener(IPAddress.Loopback,0);reserve.Start();int port=((IPEndPoint)reserve.LocalEndpoint).Port;reserve.Stop();
        var start=new ProcessStartInfo(hostPath.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)?hostPath:"dotnet"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        if (independent) start.Environment["RELAXDESK_TEST_INDEPENDENT_DISPLAYS"] =
            sustainedBitmap ? "4k-bitmap-sustained" : stallFirstFrame ? "4k-first-frame-stall" : recoverStream ? "4k-recovery" : capped ? "4k-capped" : oversized ? "4k" : "1";
        if(!hostPath.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))start.ArgumentList.Add(hostPath);foreach(string arg in new[]{"127.0.0.1",port.ToString(),initializationRace?"test-topology-init-race":topology?"test-topology":"test-displays"})start.ArgumentList.Add(arg);
        using var host=Process.Start(start)??throw new IOException("Display test Host launch failed");using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string Read()=>host.StandardOutput.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult()??throw new IOException("Host bootstrap missing");
        string pin=Read().Split(": ")[1],token=Read().Split(": ")[1];_=Read();
        var logs=Task.Run(async()=>
        {
            string prompt=await host.StandardOutput.ReadLineAsync(timeout.Token)??"";if(!prompt.Contains("APPROVE"))throw new IOException("Consent missing");
            await host.StandardInput.WriteLineAsync("APPROVE");await host.StandardInput.FlushAsync();return await host.StandardOutput.ReadToEndAsync(timeout.Token);
        });
        var window=new ViewerWindow{ShowActivated=false};window.host.Text="127.0.0.1";window.port.Text=port.ToString();window.fingerprint.Text=pin;window.token.Password=token;window.pinnedConnection.IsChecked=true;window.gpuRendering.IsChecked=gpu;
        var independentMetrics = new List<string>();
        if (bitmapDecodeMode is { } requestedDecodeMode) window.videoDecodeMode.SelectedIndex = (int)requestedDecodeMode;
        if (bitmapDecodeFallback)
            window._independentBitmapHardwareDecodeForVerification = (id, frame) =>
            {
                if (id == "test-left" && frame.Sequence == 4) throw new ExternalException("Synthetic independent hardware decode failure");
            };
        if (capped)
        {
            window.videoGopSeconds.SelectedValue = 2;
            window.videoRateControl.SelectedIndex = (int)VideoRateControlPreference.ConstrainedVariableBitrate;
        }
        if (oversized) window._independentMetricsForVerification = independentMetrics.Add;
        if (gpuFallback)
            window._independentGpuStartForVerification = id =>
            {
                if (id == "test-left") throw new NotSupportedException("Synthetic GPU initialization failure");
            };
        var gpuPresents = new System.Collections.Concurrent.ConcurrentDictionary<nint, RenderTiming>();
        var gpuRetired = new System.Collections.Concurrent.ConcurrentDictionary<nint, byte>();
        var sharedGpuReports = new System.Collections.Concurrent.ConcurrentQueue<string>();
        if (gpu && !oversized) window._sharedGpuMetricsForVerification = sharedGpuReports.Enqueue;
        if (gpu) window._displayGpuOutputForVerification = (hwnd, timing) =>
        {
            if (timing is { } counters) gpuPresents[hwnd] = counters;
            else gpuRetired[hwnd] = 0;
        };
        var remembered = new List<string>();
        if (!topology && !initializationRace && !oversized)
        {
            window._rememberedDisplay = new string('B', 64);
            window._managedSessionFingerprint = pin;
            window.ManagedDisplayChanged = (_, selected) => remembered.Add(selected);
        }
        Task? running=null;
        async Task Until(Func<bool> condition){while(!condition()){if(running?.IsCompleted==true)throw new IOException("Viewer ended early: "+window.status.Text);await Task.Delay(20,timeout.Token);}}
        window.Loaded+=async(_,_)=>
        {
            try
            {
                running=window.ConnectVideo();await Until(()=>window._displaySession?.Ready==true);
                if (oversized)
                {
                    await Until(() => window._videoSettingsSession is { Ready: true });
                    if (capped && (window._videoSettingsSession is not { Current.Bitrate: 2_000_000 } policy ||
                        !policy.Limits.HasFlag(VideoPolicyLimits.Bitrate)))
                        throw new IOException("Primary preview did not get one third of the 6 Mbit/s Host cap");
                    var layout = window._displaySession!.Snapshot;
                    int initialVideoGeneration = window._videoSettingsSession!.Current.Generation;
                    bool primaryReady = gpu ? window._gpuViewportActive && window._viewportVideoWidth == 3840 &&
                        window._viewportVideoHeight == 2160 : window.image.Source is BitmapSource { PixelWidth: 3840, PixelHeight: 2160 };
                    if (layout.Selected != "test-primary" || layout.Allowed is not ["test-primary", "test-left"] || !primaryReady)
                        throw new IOException("Oversized layout did not share both displays with a primary preview");
                    Enumerable.OfType<MenuItem>(window._sessionToolbar!.DisplaysAction.Items)
                        .Single(item => Equals(item.Header, Strings.Get("Viewer.SeparateDisplayWindows")))
                        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    var openedWindows = window._displayWindows.ToArray();
                    if (stallFirstFrame)
                    {
                        var stalled = Enumerable.Single<DisplayWindow>(window._displayWindows, view => view.Region.DisplayId == "test-left");
                        var unaffected = Enumerable.Single<DisplayWindow>(window._displayWindows, view => view.Region.DisplayId == "test-primary");
                        await Until(() => stalled.IndependentStop is not null && unaffected.IndependentFrame)
                            .WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
                        var stalledStream = stalled.IndependentStop;
                        var activeStream = unaffected.IndependentStop;
                        if (stalled.IndependentFrame || window.DisplayWindowInputReady(stalled))
                            throw new IOException("Stalled independent display was enabled before its first frame");
                        await Until(() => stalled.IndependentFrame).WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);
                        if (!window._displayWindows.Contains(stalled) || stalled.IndependentStop is null ||
                            ReferenceEquals(stalled.IndependentStop, stalledStream) ||
                            stalled.IndependentVideoGeneration != initialVideoGeneration ||
                            !unaffected.IndependentFrame || !ReferenceEquals(unaffected.IndependentStop, activeStream))
                            throw new IOException("First-frame timeout did not isolate and recover the stalled stream");
                        Console.WriteLine("PASS stalled independent first frame times out and rebinds without disturbing the other stream");
                    }
                    await Until(() => Enumerable.Count<DisplayWindow>(window._displayWindows, view => view.IndependentFrame) == 2)
                        .WaitAsync(TimeSpan.FromSeconds(12), timeout.Token);
                    if (sustainedBitmap)
                    {
                        byte[] marker = new byte[4];
                        await Until(() => Enumerable.All<DisplayWindow>(window._displayWindows, view =>
                        {
                            if (view.Brush.ImageSource is not BitmapSource source) return false;
                            source.CopyPixels(new Int32Rect(1920, 1080, 1, 1), marker, 4, 0);
                            return marker[1] > 100;
                        })).WaitAsync(TimeSpan.FromSeconds(12), timeout.Token);
                        if (bitmapDecodeFallback)
                        {
                            if (!Enumerable.SequenceEqual<DisplayWindow>(window._displayWindows, openedWindows) ||
                                !Enumerable.Single<DisplayWindow>(openedWindows, view => view.Region.DisplayId == "test-left").IndependentBitmapHardwareFailed ||
                                independentMetrics.Any(report => report.Contains("display=test-primary ")) ||
                                !independentMetrics.Any(report => report.Contains("display=test-left ") &&
                                    report.Contains("frames=4 ") && report.Contains("bitmap_decoder=hardware ") &&
                                    report.Contains("bitmap_submit_samples=3 ")))
                                throw new IOException("Hardware decode did not recover only the failed display in its original window");
                            Console.WriteLine("PASS independent hardware decode failure rebinds only the failed display for software decode");
                        }
                        Console.WriteLine("PASS both independent bitmap windows present the final changed frame");
                    }
                    foreach (var view in window._displayWindows)
                    {
                        if (gpu && (!gpuFallback || view.Region.DisplayId != "test-left"))
                        {
                            if (!view.IndependentOnly || view.Native is not { Handle: not 0 } target ||
                                !gpuPresents.TryGetValue(target.Handle, out var timing) ||
                                timing.Presents == 0 || timing.FullFrameReadbackBytes != 0)
                                throw new IOException("Independent GPU display did not present without frame readback");
                            continue;
                        }
                        if (!view.IndependentOnly || view.Brush.ImageSource is not BitmapSource { PixelWidth: 3840, PixelHeight: 2160 } bitmap)
                            throw new IOException("Oversized layout did not show full-resolution independent media");
                        byte[] pixel = new byte[4];
                        bitmap.CopyPixels(new Int32Rect(1920, 1080, 1, 1), pixel, 4, 0);
                        bool red = view.Region.DisplayId == "test-primary";
                        if (pixel[red ? 2 : 0] <= 160 || pixel[red ? 0 : 2] >= 60)
                            throw new IOException("Oversized independent display received the wrong pixels");
                        if (!TryMapDisplayWindowInput(view, new Point(0, 0), false, out int x, out int y) ||
                            x != 0 || y != 0)
                            throw new IOException("Independent window did not report display-local input coordinates");
                    }
                    if (gpuFallback)
                    {
                        var fallbackView = Enumerable.Single<DisplayWindow>(window._displayWindows, view => view.Region.DisplayId == "test-left");
                        if (fallbackView.Native is not null)
                            throw new IOException("Independent GPU failure left the native child active");
                        Console.WriteLine("PASS one independent display fell back to bitmap while the other kept its GPU swapchain");
                    }
                    if (recoverStream)
                    {
                        var interrupted = Enumerable.Single<DisplayWindow>(window._displayWindows, view => view.Region.DisplayId == "test-left");
                        var unaffected = Enumerable.Single<DisplayWindow>(window._displayWindows, view => view.Region.DisplayId == "test-primary");
                        var originalStream = interrupted.IndependentStop;
                        var otherStream = unaffected.IndependentStop;
                        nint originalHandle = interrupted.Native?.Handle ?? 0;
                        await Until(() => !interrupted.IndependentFrame).WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
                        if (window.DisplayWindowInputReady(interrupted))
                            throw new IOException("Interrupted display was still enabled for input");
                        await Until(() => interrupted.IndependentFrame).WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
                        if (!window._displayWindows.Contains(interrupted) || interrupted.IndependentStop is null ||
                            ReferenceEquals(interrupted.IndependentStop, originalStream) ||
                            interrupted.IndependentVideoGeneration != initialVideoGeneration ||
                            interrupted.Native?.Handle != originalHandle ||
                            !unaffected.IndependentFrame || !ReferenceEquals(unaffected.IndependentStop, otherStream))
                            throw new IOException("Interrupted display did not recover in its existing GPU window");
                        Console.WriteLine("PASS one independent transport loss rebinds its original GPU window without replacing the other stream");
                    }
                    if (gpu)
                    {
                        var resized = Enumerable.First<DisplayWindow>(window._displayWindows, view => view.Native is not null);
                        nint handle = resized.Native!.Handle;
                        var beforeResize = gpuPresents[handle];
                        resized.Window.Width += 100;
                        resized.Window.Height += 100;
                        await Until(() => gpuPresents.TryGetValue(handle, out var timing) &&
                            timing.Presents > beforeResize.Presents && timing.Resizes > beforeResize.Resizes &&
                            timing.FullFrameReadbackBytes == 0).WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
                        Console.WriteLine("PASS static independent GPU frame repainted on resize with zero readback");
                    }
                    foreach (string id in new[] { "test-primary", "test-left", "unauthorized" })
                        if (!window._outgoing.TryWrite(InputProtocol.Encode(new("move", X: 32000, Y: 32000),
                            ++window._sequence, layout.Generation, id)))
                            throw new IOException("Tagged input could not be queued");
                    await Until(() => window._outgoing.Depth == 0);
                    await Task.Delay(250, timeout.Token);
                    var retired = window._displayWindows[0];
                    var surviving = window._displayWindows[1];
                    retired.Window.Close();
                    await Until(() => !window._displayWindows.Contains(retired));
                    var placeholder = gpu ? null : BitmapSource.Create(1, 1, 96, 96,
                        System.Windows.Media.PixelFormats.Bgra32, null, new byte[4], 4);
                    using (var reopenDeadline = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
                    {
                        reopenDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                        while (true)
                        {
                            reopenDeadline.Token.ThrowIfCancellationRequested();
                            window.OpenDisplayWindow(retired.Region, placeholder, independentOnly: true);
                            var reopened = window._displayWindows[^1];
                            await Until(() => reopened.IndependentFrame || reopened.IndependentUnavailable)
                                .WaitAsync(reopenDeadline.Token);
                            if (reopened.IndependentFrame) break;
                            reopened.Window.Close();
                            await Task.Delay(100, reopenDeadline.Token);
                        }
                    }
                    if (!window._displayWindows.Contains(surviving) || !surviving.IndependentFrame)
                        throw new IOException("Reopening one independent stream disturbed the other display");
                    Console.WriteLine("PASS static independent stream closes and reopens while the second display stays live");
                    var rebindWindows = window._displayWindows.ToArray();
                    await Until(() => window._videoSettingsSession is { Ready: true });
                    var priorSettings = window._videoSettingsSession!.Current;
                    window.RequestVideoSettings(15, capped ? 7_000_000 : 2_000_000, priorSettings.MaximumHeight);
                    if (!window._videoSettingsSession.Pending)
                        throw new IOException("Viewer did not queue the video settings request");
                    await Until(() => window._videoSettingsSession is { Ready: true } updated &&
                        updated.Current.Generation > priorSettings.Generation && updated.Current.FramesPerSecond == 15 &&
                        updated.Current.Bitrate == 2_000_000 && (!capped || updated.Limits.HasFlag(VideoPolicyLimits.Bitrate)) &&
                        Enumerable.SequenceEqual<DisplayWindow>(window._displayWindows, rebindWindows) &&
                        Enumerable.All<DisplayWindow>(rebindWindows, view => view.IndependentFrame &&
                                                                                                       view.IndependentVideoGeneration == updated.Current.Generation))
                        .WaitAsync(TimeSpan.FromSeconds(10), timeout.Token);
                    Console.WriteLine("PASS settings generation change rebinds both independent streams in their existing windows");
                    int updatedVideoGeneration = window._videoSettingsSession!.Current.Generation;
                    window.StopConnection();
                    await running;
                    await UntilWindowsClosed();
                    string[] testDisplays = ["test-primary", "test-left"];
                    bool SubmittedRebind(string report, string id) =>
                        report.StartsWith($"display_media_receive display={id} ", StringComparison.Ordinal) &&
                        report.Contains($" video_generation={updatedVideoGeneration} ") &&
                        report.Contains(" first_submit_session_ms=");
                    using (var metricsDeadline = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
                    {
                        metricsDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                        while (testDisplays.Any(id => !independentMetrics.Any(report => SubmittedRebind(report, id))))
                            await Task.Delay(20, metricsDeadline.Token);
                    }
                    foreach (string id in testDisplays)
                    {
                        var submit = independentMetrics.First(report => SubmittedRebind(report, id));
                        var sequence = ReadCounter(submit, "request_sequence");
                        var request = independentMetrics.SingleOrDefault(report => report.StartsWith($"display_rebind_request display={id} ", StringComparison.Ordinal) &&
                            ReadCounter(report, "request_sequence") == sequence);
                        if (request is null) throw new IOException($"No measured rebind request matches the new submission for {id}");
                        Console.WriteLine(submit);
                    }
                    foreach (var sample in independentMetrics.Where(report => report.StartsWith("display_rebind_request ", StringComparison.Ordinal)))
                        Console.WriteLine(sample);
                    var firstSubmissions = new List<double>();
                    foreach (string id in testDisplays)
                    {
                        string stage = gpu && (!gpuFallback || id != "test-left") ? "gpu_present" : "bitmap_submit";
                        const string timestamp = "first_submit_session_ms=";
                        var reports = independentMetrics.Where(report => report.StartsWith($"display_media_receive display={id} ",
                            StringComparison.Ordinal) && report.Contains($" video_generation={initialVideoGeneration} ") &&
                            report.Contains("decode_p95_ms=") && report.Contains(stage + "_p95_ms=")).ToArray();
                        var samples = reports.SelectMany(report => report.Split(' ')).Where(field => field.StartsWith(timestamp, StringComparison.Ordinal))
                            .Select(field => double.Parse(field[timestamp.Length..], System.Globalization.CultureInfo.InvariantCulture))
                            .ToArray();
                        if (samples.Length == 0 || samples.Any(sample => !double.IsFinite(sample) || sample < 0))
                            throw new IOException($"Missing independent Viewer diagnostics for {id}");
                        firstSubmissions.Add(samples.Min());
                        foreach (var report in reports)
                        {
                            ulong decodedFrames = ReadCounter(report, "decoded_frames");
                            ulong expectedReadback = report.Contains(" bitmap_decoder=hardware ", StringComparison.Ordinal)
                                ? decodedFrames * 3840 * 2160 * 4 : 0;
                            if (ReadCounter(report, "frame_width") != 3840 || ReadCounter(report, "frame_height") != 2160 ||
                                decodedFrames == 0 || decodedFrames > ReadCounter(report, "frames") ||
                                ReadCounter(report, "decode_readback_bytes") != expectedReadback ||
                                (stage == "gpu_present" && (ReadCounter(report, "gpu_presents") == 0 || ReadCounter(report, "render_readback_bytes") != 0)))
                                throw new IOException($"Incorrect independent decode or GPU readback counters: {report}");
                            if (!sustainedBitmap) Console.WriteLine(report);
                        }
                        if (sustainedBitmap)
                        {
                            const string allocation = "bitmap_decode_managed_bytes=";
                            var measurement = independentMetrics.FirstOrDefault(report =>
                                report.StartsWith($"display_media_receive display={id} ", StringComparison.Ordinal) &&
                                report.Contains($" video_generation={initialVideoGeneration} frames=12 ", StringComparison.Ordinal) &&
                                report.Contains("bitmap_submit_samples=12 ", StringComparison.Ordinal));
                            string? allocated = measurement?.Split(' ').SingleOrDefault(field => field.StartsWith(allocation, StringComparison.Ordinal));
                            if (allocated is null || !long.TryParse(allocated.AsSpan(allocation.Length),
                                    System.Globalization.CultureInfo.InvariantCulture, out long bytes) || bytes < 0 ||
                                bytes >= 2L * 3840 * 2160 * 4 || ReadCounter(measurement!, "decoded_frames") != 12)
                                throw new IOException($"Expected one reused 4K decode buffer across 12 frames for {id}: {measurement}");
                            if (ReadCounter(measurement!, "bitmap_ui_samples") != 12 ||
                                ReadCounter(measurement!, "bitmap_surfaces_created") is < 1 or > 2)
                                throw new IOException($"Expected at most two WPF bitmap surfaces across 12 frames for {id}: {measurement}");
                            if (bitmapDecodeMode is { } mode)
                            {
                                string expectedDecoder = mode == VideoDecodeMode.Software || (bitmapDecodeFallback && id == "test-left")
                                    ? "software" : "hardware";
                                if (!measurement!.Contains($"bitmap_decoder={expectedDecoder} ", StringComparison.Ordinal) ||
                                    !independentMetrics.Any(report => report.Contains($"display={id} ") &&
                                        report.Contains($"video_generation={updatedVideoGeneration} ") && report.Contains($"bitmap_decoder={expectedDecoder} ")))
                                    throw new IOException($"Expected {expectedDecoder} bitmap decode before and after a settings rebind for {id}. " +
                                        string.Join(Environment.NewLine, independentMetrics));
                            }
                            Console.WriteLine(measurement);
                        }
                    }
                    Console.WriteLine("PASS independent Viewer streams report separate decode and presentation timings");
                    Console.WriteLine(FormattableString.Invariant(
                        $"independent_first_submit_skew_ms={Math.Abs(firstSubmissions[0] - firstSubmissions[1]):F3} renderer={(gpu ? "gpu" : "bitmap")}"));
                    window.Close();
                    Console.WriteLine(gpuFallback
                        ? "PASS WPF dual 4K mixed GPU/bitmap presentation and disconnect cleanup"
                        : gpu
                        ? "PASS WPF dual 4K independent GPU swapchains, zero frame readback, and disconnect cleanup"
                        : "PASS WPF dual 4K primary preview, two independent full-resolution windows, and disconnect cleanup");
                    app.Shutdown();
                    return;
                }
                string initialDisplay = topology || initializationRace ? "all" : "test-left";
                if(window._sessionToolbar?.DisplaysAction.Items.OfType<MenuItem>().Count(item => item.Tag is string)!=4||
                    window._displaySession!.Snapshot.Selected!=initialDisplay)throw new IOException("Negotiated display selection missing");
                if(initializationRace)
                {
                    var original=window._session;await Until(()=>window._displaySession!.Ready&&window._displaySession.Generation==2);
                    if(!ReferenceEquals(original,window._session)||window._displaySession!.Snapshot.Selected!="all")throw new IOException("Capture initialization race restarted or expanded the session");
                    window.StopConnection();await running;window.Close();Console.WriteLine("PASS production topology initialization-race injection: bounded output-not-found retry, same authorized target/new generation, configuration+frame acknowledgement, same TLS session and resource cleanup; no access-denied retry or physical capture claim");app.Shutdown();return;
                }
                if(topology)
                {
                    var identity=window._session;
                    void Select(string id)=>Enumerable.Cast<MenuItem>(window._sessionToolbar!.DisplaysAction.Items).Single(item=>(string)item.Tag==id).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Select("test-left");await Until(()=>window._displaySession!.Ready&&window._displaySession.Snapshot.Selected=="test-left");
                    await Until(()=>window._displaySession!.Ready&&Enumerable.Single<DisplayInfo>(window._displaySession.Snapshot.Displays, d=>d.Primary).Bounds.Width==800);
                    if(window._displaySession!.Snapshot.Selected!="test-left"||Enumerable.Single<DisplayInfo>(window._displaySession.Snapshot.Displays, d=>d.Primary).DpiX!=144)throw new IOException("Topology resize/DPI update lost selected target");
                    await Until(()=>window._displaySession.Snapshot.Unavailable&&window.displayUnavailable.IsVisible);
                    long pausedSequence=window._sequence;window.SendRich(new("key",VirtualKey:65));if(window._sequence!=pausedSequence||window.image.Source is not null||!window._displaySession.CanSelect||window._sessionToolbar!.TextInputAction.IsEnabled)throw new IOException("Removed screen retained pixels/input or blocked explicit selection");
                    Select("test-primary");await Until(()=>window._displaySession.Ready&&window._displaySession.Snapshot.Selected=="test-primary");
                    if(window.displayUnavailable.IsVisible||window.image.Source is null)throw new IOException("Explicit reselection left the paused overlay or blank surface active");
                    await Until(()=>window._displaySession.Snapshot.Displays.Length==0&&window.displayUnavailable.IsVisible);
                    if(window._displaySession.CanSelect||window._displaySession.Ready||window._displayDeadline?.IsEnabled==true)throw new IOException("Headless state kept input/frame timeout active");
                    await Until(()=>window._displaySession.Snapshot.Displays is[{} replacement]&&replacement.Identity==new string('D',64));
                    if(!window._displaySession.Snapshot.Unavailable||window._displaySession.Snapshot.Allowed.Length!=0||window.image.Source is not null)throw new IOException("Reused display name expanded authorization");
                    await Until(()=>window._displaySession.Ready&&window._displaySession.Snapshot.Displays.Length==4);
                    if(window._displaySession.Snapshot.Selected!="test-primary"||MemoryExtensions.Contains(window._displaySession.Snapshot.Allowed, "all")||MemoryExtensions.Contains(window._displaySession.Snapshot.Allowed, "test-new")||window.image.Source is not BitmapSource resumed||resumed.PixelWidth!=640)throw new IOException("Original screen restoration leaked a newly attached screen");
                    await Until(()=>window._displaySession.Ready&&window._displaySession.Snapshot.Displays.Length==3&&MemoryExtensions.Contains(window._displaySession.Snapshot.Allowed, "all"));
                    if(!ReferenceEquals(window._session,identity)||window.displayUnavailable.IsVisible||window._displaySession.Snapshot.Selected!="test-primary")throw new IOException("Topology refresh restarted session or changed preferred screen");
                    window.StopConnection();await running;window.Close();Console.WriteLine("PASS actual WPF/Host/TLS topology lifecycle: resize/DPI, selected-screen removal, explicit surviving-screen choice, all screens absent, reused name/new identity denied, original target restored without new-screen/all-union leakage, original all-scope recovered; one session, synthetic surfaces/no system input");app.Shutdown();return;
                }
                var initialState = window._displaySession.Snapshot;
                var left = Enumerable.Single<DisplayInfo>(initialState.Displays, display => display.Id == "test-left");
                var changedId = initialState with
                {
                    Displays = [left with { Id = "new-id" }],
                    Allowed = ["new-id"]
                };
                if (window._displaySession.Generation != 2 || remembered.Count != 0 ||
                    ResolveRememberedDisplay(changedId, window._rememberedDisplay) != "new-id" ||
                    ResolveRememberedDisplay(changedId with { Allowed = [] }, window._rememberedDisplay) is not null ||
                    ResolveRememberedDisplay(changedId with { Displays = [left with { Id = "new-id", Identity = new string('D', 64) }] },
                        window._rememberedDisplay) is not null)
                    throw new IOException("Remembered display must use an authorized physical identity");
                long expected=2;
                foreach(string id in new[]{"test-primary","test-portrait","all","test-left","test-primary"})
                {
                    var item=Enumerable.OfType<MenuItem>(window._sessionToolbar.DisplaysAction.Items).Single(item=>Equals(item.Tag,id));
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    if(window._sessionToolbar.TextInputAction.IsEnabled||Enumerable.OfType<MenuItem>(window._sessionToolbar.RemoteKeyItems).Any(item=>item.Tag is RemoteShortcut&&item.IsEnabled))throw new IOException("Input menu remained enabled while switching");
                    if(window._displaySession.Ready)throw new IOException("Input not paused for switch");
                    long sequence=window._sequence;window.SendRich(new("key",VirtualKey:65));if(window._sequence!=sequence)throw new IOException("Input queued while display pending");
                    expected++;await Until(()=>window._displaySession.Ready&&window._displaySession.Generation==expected);
                    var state=window._displaySession.Snapshot;var bounds=DisplayTopology.Select(state.Displays,state.Selected);
                    var bitmap = window.image.Source as BitmapSource;
                    if (state.Selected != id || (gpu
                        ? !window._gpuViewportActive || window._viewportVideoWidth != bounds.Width || window._viewportVideoHeight != bounds.Height
                        : bitmap is null || bitmap.PixelWidth != bounds.Width || bitmap.PixelHeight != bounds.Height))
                        throw new IOException("Presented image does not match selected display");
                    if(Enumerable.Cast<MenuItem>(window._sessionToolbar.DisplaysAction.Items).Count(item=>item.IsChecked)!=1)throw new IOException("Selected display mark lost");
                    switch (id)
                    {
                        case "all" when window._sessionToolbar.DisplaysAction.ToolTip is not string { Length: > 0 }:
                            throw new IOException("Mixed DPI and rotation hint missing on the all-display canvas");
                        case "all":
                        {
                            if (gpu)
                            {
                                window.MinWidth = 160;
                                window.MinHeight = 120;
                                TileGpuTestWindow(window, 0);
                                await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
                            }
                            var split = Enumerable.OfType<MenuItem>(window._sessionToolbar.DisplaysAction.Items).Single(item => item.Tag is null);
                            split.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                            if (gpu)
                            {
                                if (window._displayWindows.Count != state.Displays.Length ||
                                    Enumerable.Any<DisplayWindow>(window._displayWindows, view => view.Native is not { Handle: not 0 }))
                                    throw new IOException("GPU display windows did not create native child surfaces");
                                for (int index = 0; index < window._displayWindows.Count; index++)
                                    TileGpuTestWindow(window._displayWindows[index].Window, index + 1);
                                await Until(() => Enumerable.All<DisplayWindow>(window._displayWindows, view => gpuPresents.ContainsKey(view.Native!.Handle)) &&
                                                  GraphicsDiagnostics.Resources().Renderers == state.Displays.Length + 1);
                                if (gpuPresents.Values.Any(timing => timing.FullFrameReadbackBytes != 0))
                                    throw new IOException("GPU display windows did not retain independent zero-readback swapchains");
                                await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
                                var closing = window._displayWindows[0];
                                nint closingHandle = closing.Native!.Handle;
                                closing.Window.Close();
                                await Until(() => !window._displayWindows.Contains(closing));
                                if (!gpuRetired.ContainsKey(closingHandle))
                                    throw new IOException("GPU child HWND was destroyed before decoder worker retirement");
                                var remaining = GraphicsDiagnostics.Resources();
                                if (remaining.Renderers > state.Displays.Length)
                                    throw new IOException($"GPU display window retirement left {remaining.Renderers} renderers, expected at most {state.Displays.Length}");
                                await Until(() => GraphicsDiagnostics.Resources().Renderers == state.Displays.Length);
                                await Until(() => sharedGpuReports.Count(report =>
                                    report.StartsWith("shared_gpu_window ", StringComparison.Ordinal) &&
                                    report.Contains($" display_generation={state.Generation} ") &&
                                    report.Contains($" window_count={state.Displays.Length} ")) == state.Displays.Length);
                                VerifySharedGpuMetrics(sharedGpuReports.ToArray(), state);
                                continue;
                            }
                            bitmap = window.image.Source as BitmapSource;
                            if (bitmap is null || window._displayWindows.Count != state.Displays.Length || Enumerable.Any<DisplayWindow>(window._displayWindows, view =>
                                    !view.Window.IsVisible || !view.IndependentFrame && (!ReferenceEquals(view.Brush.ImageSource, bitmap) ||
                                        view.Brush.Viewbox.X != view.Region.VideoRegion.X || view.Brush.Viewbox.Y != view.Region.VideoRegion.Y) ||
                                    !TryMapDisplayWindowInput(view, new Point(0, 0), false, out _, out _)))
                                throw new IOException("Separate windows did not share the presented frame and authorized display regions");
                            await Until(() => Enumerable.All<DisplayWindow>(window._displayWindows, view => view.IndependentRequest is null));
                            if (independent)
                            {
                                await Until(() => Enumerable.Count<DisplayWindow>(window._displayWindows, view => view.IndependentFrame) == 2)
                                    .WaitAsync(TimeSpan.FromSeconds(8), timeout.Token);
                                foreach (var view in Enumerable.Where<DisplayWindow>(window._displayWindows, view => view.IndependentFrame))
                                {
                                    var independentBitmap = (BitmapSource)view.Brush.ImageSource;
                                    byte[] pixel = new byte[4];
                                    independentBitmap.CopyPixels(new Int32Rect(independentBitmap.PixelWidth / 2,
                                        independentBitmap.PixelHeight / 2, 1, 1), pixel, 4, 0);
                                    bool red = view.Region.DisplayId == "test-primary";
                                    if (pixel[red ? 2 : 0] <= 160 || pixel[red ? 0 : 2] >= 60)
                                        throw new IOException("An independent display window received the wrong pixels");
                                }
                                var independentSources = Enumerable.ToDictionary(Enumerable.Where<DisplayWindow>(window._displayWindows, view => view.IndependentFrame), view => view, view => view.Brush.ImageSource);
                                var canvas = (BitmapSource)window.image.Source;
                                var replacement = new WriteableBitmap(canvas.PixelWidth, canvas.PixelHeight,
                                    canvas.DpiX, canvas.DpiY, canvas.Format, canvas.Palette);
                                var canvasFrame = new MediaFrame(MediaCodec.H264, 1, 0, canvas.PixelWidth, canvas.PixelHeight,
                                    true, false, 0, 0, [], [], state.Generation);
                                // A busy WPF buffer can change the primary BitmapSource without changing the layout.
                                window.image.Source = replacement;
                                window.UpdateDisplayWindows(canvasFrame, gpu: false);
                                if (Enumerable.Any(independentSources, entry => !entry.Key.IndependentFrame ||
                                        !ReferenceEquals(entry.Key.Brush.ImageSource, entry.Value)) ||
                                    Enumerable.Any(Enumerable.Where<DisplayWindow>(window._displayWindows, view => !view.IndependentFrame), view =>
                                        !ReferenceEquals(view.Brush.ImageSource, replacement)))
                                    throw new IOException("Changing the canvas bitmap did not preserve independent streams and refresh shared crops");
                                window.image.Source = canvas;
                                window.UpdateDisplayWindows(canvasFrame, gpu: false);
                                bitmap = canvas;
                                Console.WriteLine("PASS WPF displayed two independent TLS media streams in their bound windows");
                                Console.WriteLine("PASS canvas bitmap replacement refreshes shared crops and preserves independent bitmap windows");
                            }
                            else if (window._independentDisplayClient?.DirectControlEndpoint is not null &&
                                     Enumerable.Any<DisplayWindow>(window._displayWindows, view => !view.IndependentUnavailable || view.IndependentFrame))
                                throw new IOException("Unavailable independent media replaced the canvas fallback");
                            foreach (var view in Enumerable.Where<DisplayWindow>(window._displayWindows, view => !view.IndependentFrame))
                            {
                                var container = (FrameworkElement)view.Window.Content;
                                int width = (int)container.ActualWidth, height = (int)container.ActualHeight;
                                var rendered = new RenderTargetBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                                rendered.Render(container);
                                byte[] actual = new byte[4], source = new byte[4];
                                var center = view.Surface.TranslatePoint(new(view.Surface.ActualWidth / 2, view.Surface.ActualHeight / 2), container);
                                rendered.CopyPixels(new Int32Rect((int)center.X, (int)center.Y, 1, 1), actual, 4, 0);
                                var region = view.Region.VideoRegion;
                                bitmap!.CopyPixels(new Int32Rect(region.X + region.Width / 2, region.Y + region.Height / 2, 1, 1), source, 4, 0);
                                if (Enumerable.Range(0, 3).Any(channel => Math.Abs(actual[channel] - source[channel]) > 15))
                                    throw new IOException($"Independent window {view.Region.DisplayId} pixel differs from the shared frame region: actual {string.Join(',', actual)}, expected {string.Join(',', source)}, area {region}");
                            }

                            break;
                        }
                        default:
                            await Until(() => window._displayWindows.Count == 0);
                            break;
                    }

                    if (remembered.Count != expected - 2 || remembered[^1] != DisplayPreferenceIdentity(state, id))
                        throw new IOException("Display preference saved before the chosen display was presented or missed the selection");
                }
                long displayGeneration=window._displaySession.Generation;
                Enumerable.OfType<MenuItem>(window._sessionToolbar.ZoomAction.Items).Single(item=>item.Tag is int zoom&&zoom==200).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                long before=window._sequence;window.SendRich(new("key",VirtualKey:65));if(window._sequence!=before||window._viewportInputReady)throw new IOException("Input escaped while viewport was changing");
                await Until(()=>window._viewportInputReady);window.horizontalPan.Value=window.horizontalPan.Maximum;await Until(()=>window._viewportInputReady);
                if(window._displaySession.Generation!=displayGeneration||window.CurrentViewport.Zoom!=200)throw new IOException("Local zoom changed remote screen generation");
                window.ToggleFullScreen();window.ToggleFullScreen();await Until(()=>window._viewportInputReady);if(!window._displaySession.Ready)throw new IOException("Fullscreen lost display readiness");
                window.SendRich(new("move",X:65535,Y:65535));
                window.StopConnection();await running;
                if(window._displaySession is not null||window._displayDeadline is not null||window._sessionToolbar is not null||
                    window._displayWindows.Count != 0 || !GraphicsDiagnostics.Resources().Empty)throw new IOException("Display UI/state leaked after disconnect");
                Console.WriteLine($"PASS WPF/Host/TLS display switching and independent {(gpu ? "GPU swapchains, zero frame readbacks and window retirement" : "bitmap crops and input geometry")}; synthetic Host surfaces");
                window.Close();app.Shutdown();
            }
            catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;window.StopConnection();if(running is not null)try{await running;}catch(Exception){}window.Close();app.Shutdown(1);}
        };
        async Task UntilWindowsClosed()
        {
            while (window._displayWindows.Count != 0 || !GraphicsDiagnostics.Resources().Empty)
                await Task.Delay(20, timeout.Token);
        }
        static ulong ReadCounter(string report, string name)
        {
            string prefix = name + "=";
            string? field = report.Split(' ').SingleOrDefault(value => value.StartsWith(prefix, StringComparison.Ordinal));
            if (field is null || !ulong.TryParse(field.AsSpan(prefix.Length), System.Globalization.CultureInfo.InvariantCulture, out ulong counter))
                throw new IOException($"Missing or invalid {name} in display diagnostics: {report}");
            return counter;
        }

        static void TileGpuTestWindow(Window output, int slot)
        {
            var work = SystemParameters.WorkArea;
            output.Topmost = true;
            output.Width = work.Width / 2 - 12;
            output.Height = work.Height / 2 - 12;
            output.Left = work.Left + slot % 2 * work.Width / 2 + 6;
            output.Top = work.Top + slot / 2 * work.Height / 2 + 6;
        }

        static void VerifySharedGpuMetrics(string[] reports, DisplaySessionInfo state)
        {
            var generation = reports.Where(report => report.Contains($" display_generation={state.Generation} ")).ToArray();
            var baseline = generation.Where(report => report.Contains(" window_count=0 ")).ToArray();
            var split = generation.Where(report => report.Contains($" window_count={state.Displays.Length} ")).ToArray();
            var baselineFrames = baseline.Single(report => report.StartsWith("shared_gpu_frame_group "));
            var splitFrames = split.Single(report => report.StartsWith("shared_gpu_frame_group "));
            var baselineCanvas = baseline.Single(report => report.StartsWith("shared_gpu_canvas "));
            var splitCanvas = split.Single(report => report.StartsWith("shared_gpu_canvas "));
            var windows = split.Where(report => report.StartsWith("shared_gpu_window ")).ToArray();
            foreach (string report in baseline.Concat(split)) Console.WriteLine(report);
            if (ReadCounter(baselineFrames, "video_generation") != ReadCounter(splitFrames, "video_generation") ||
                ReadCounter(baselineFrames, "frame_width") != ReadCounter(splitFrames, "frame_width") ||
                ReadCounter(baselineFrames, "frame_height") != ReadCounter(splitFrames, "frame_height") ||
                ReadCounter(baselineFrames, "decoded_frames") < 5 || ReadCounter(splitFrames, "decoded_frames") < 5 ||
                ReadCounter(baselineFrames, "decode_readback_bytes") != 0 || ReadCounter(splitFrames, "decode_readback_bytes") != 0 ||
                ReadCounter(baselineFrames, "window_skew_samples") != 0 || ReadCounter(splitFrames, "window_skew_samples") < 5 ||
                !splitFrames.Contains(" window_skew_p95_ms=") ||
                windows.Length != state.Displays.Length || state.Displays.Any(display =>
                    !windows.Any(report => report.Contains($" display={Uri.EscapeDataString(display.Id)} "))) ||
                windows.Append(baselineCanvas).Append(splitCanvas).Any(report =>
                    ReadCounter(report, "render_readback_bytes") != 0 || ReadCounter(report, "receive_to_submit_samples") < 5 ||
                    !report.Contains(" receive_to_submit_p95_ms=") ||
                    ReadCounter(report, "gpu_presents") + ReadCounter(report, "hidden") + ReadCounter(report, "occluded") +
                    ReadCounter(report, "busy") > ReadCounter(report, "render_attempts")) ||
                windows.Append(splitCanvas).Any(report => ReadCounter(report, "render_attempts") != ReadCounter(splitFrames, "decoded_frames")))
                throw new IOException("Shared GPU canvas and windows did not report comparable zero-readback submissions");
            if (ReadCounter(splitFrames, "window_skew_samples") * 2 < ReadCounter(splitFrames, "decoded_frames"))
                throw new IOException("The shared GPU windows submitted fewer than half of the same decoded frames together");
            Console.WriteLine("PASS shared GPU canvas and per-window submission timing, same-frame window skew and one decode per shared frame");
        }
        try
        {
            app.Run(window);host.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();string text=logs.GetAwaiter().GetResult();
            bool displayEvents = oversized || (initializationRace ? text.Contains("topology_capture_retry attempt=1") :
                topology ? text.Split("display_topology generation=").Length == 7 : text.Split("display_switch generation=").Length == 7);
            if (host.ExitCode != 0 || !displayEvents || !text.Contains("native_live_resources=0"))
                throw new IOException("Display switch Host lifecycle/cleanup failed");
            if (recoverStream && !text.Contains("test_display_stream_dropped display=test-left", StringComparison.Ordinal))
                throw new IOException("The independent display transport was not interrupted by the Host");
            if (stallFirstFrame && !text.Contains("test_display_first_frame_stalled display=test-left", StringComparison.Ordinal))
                throw new IOException("The Host did not stall the first independent display frame");
            if (oversized &&
                (!text.Contains("test_independent_display_input display=test-primary") ||
                 !text.Contains("test_independent_display_input display=test-left") ||
                 text.Contains("test_independent_display_input display=unauthorized")))
                throw new IOException("The Host did not enforce independent display input routing");
            if (capped)
            {
                if (!text.Contains("test_display_encoder display=test-primary bitrate=2000000") ||
                    !text.Contains("test_display_encoder display=test-left bitrate=2000000"))
                    throw new IOException("Independent displays did not honor their share of the Host bitrate cap");
                foreach (string id in new[] { "test-primary", "test-left" })
                {
                    foreach (var (generation, fps, gop) in new[] { (1, 30, 60), (2, 15, 30) })
                        if (!text.Contains($"test_display_encoder display={id} bitrate=2000000 generation={generation} fps={fps} gop={gop} rate_mode=1 mean_bitrate=2000000", StringComparison.Ordinal))
                            throw new IOException("Independent display did not honor the requested GOP and constrained VBR after binding: " + id);
                }
                Console.WriteLine("PASS 6 Mbit/s Host budget: 2 Mbit/s configured for each of three encoders");
                Console.WriteLine("PASS both independent encoders preserved the two-second GOP across frame-rate changes");
                Console.WriteLine("PASS both independent encoders confirmed peak-constrained VBR at 2 Mbit/s across frame-rate changes");
            }
            if (oversized)
            {
                foreach (string id in new[] { "test-primary", "test-left" })
                {
                    var report = text.Split('\n').FirstOrDefault(line => line.Contains($"display_media_metrics display={id} ") &&
                        line.Contains(sustainedBitmap ? " frames=12 " : " frames=1 ") && line.Contains("encode_p95_ms=") && line.Contains("send_p95_ms=") &&
                        !line.Contains("capture_p95_ms="));
                    if (report is null || (sustainedBitmap && !report.Contains(" send_interval_samples=11 ")))
                        throw new IOException($"Missing independent media diagnostics for {id}");
                    if (sustainedBitmap) Console.WriteLine(report.TrimEnd());
                }
                Console.WriteLine("PASS independent Host streams report separate frame bytes and encode/send timings");
            }
            Console.WriteLine("PASS display-switch Host worker join and zero native resources; loopback synthetic source only");
        }
        catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}
        finally{if(!host.HasExited)host.Kill(true);}
    }
}
