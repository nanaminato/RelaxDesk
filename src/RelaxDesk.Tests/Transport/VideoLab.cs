#if WINDOWS || VIDEO_LAB
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Verification;
#if WINDOWS
using RelaxDesk.Windows.Media;
#else
using RelaxDesk.Mobile;
using RelaxDesk.Mobile.Media;
#endif

// Linked only into Windows integration tests and the separate Android QA package.
internal sealed class VideoLab(int window, int delay, int bitrate, int seconds, int budget, bool striped)
{
    public int Delay => delay;
    public int Window => window;
    public bool Adaptive => window == -1;
    public int Seconds => seconds;
    public int RepairPercent => budget;
    public bool Parity => budget is 3 or 6;
    public bool Striped => striped;
    public bool Chart { get; init; }
    public string Blur { get; init; } = "";
    public bool AutoPath { get; init; }
    public bool LegacyQueue { get; init; }
    public bool LoseRecoveryKeys => Blur is "L" or "LT";
    public bool DeferKeyRetry => Blur is "T" or "LT";
    private readonly List<long> damagedFrames = [];
    private int damagedFragments;
    public string InitialPath { get; set; } = "UDP";
    public object? Bridge { get; set; }
    public string? QuicStage { get; set; }
    public string? InitialKeyProgress { get; set; }
    public long FirstReadMs { get; set; }
#if VIDEO_LAB
    BoundedAvcQueue? tabletQueue;
    public bool BootstrapStalled() => last > 0 && tabletQueue?.BootstrapStalled(
        TimeSpan.FromMilliseconds(clock.Elapsed.TotalMilliseconds - last)) == true;
#endif
    public VideoProfile? BlurProfile => Blur.Length == 0 ? null : new(
        GopSeconds: Blur switch { "C" => 6, "C10" => 10, "Q" or "G120" => 120, _ => 0 },
        RateControl: VideoRateControlPreference.ConstantBitrate, QsvIntraRefresh: Blur == "Q");
    private readonly HashSet<long> Repairs = [];
    private readonly HashSet<long> Pairs = [];
    public void Repaired(long sequence, bool pair)
    {
        Repairs.Add(sequence);
        if (pair) Pairs.Add(sequence);
    }
    public int Target => bitrate;
    public VideoSettings Settings => new(Blur.Length == 0 ? 30 : 60, Parity ? bitrate * (100 - budget) / 100 : bitrate, 1);
    public Func<MediaFrame, int>? Budget => window == 0 ? null : _ =>
        recovery.Pending || last == 0 || clock.Elapsed.TotalMilliseconds - last > 90 ? 0 : Adaptive ? 10 : window;

    readonly Stopwatch clock = new();
    readonly KeyFrameRecovery recovery = new();
    double last;
    int injected;

#if WINDOWS
    public static int RunSeconds => Environment.GetEnvironmentVariable("RD_LAB_VIDEO") == "motion" &&
        int.TryParse(Environment.GetEnvironmentVariable("RD_VIDEO_SECONDS"), out int value) && value is >= 5 and <= 1200 ? value : 12;
    public static VideoLab FromEnvironment() => new(
        int.Parse(Environment.GetEnvironmentVariable("RD_VIDEO_WINDOW") ?? "0"),
        int.Parse(Environment.GetEnvironmentVariable("RD_VIDEO_DELAY") ?? "0"),
        int.Parse(Environment.GetEnvironmentVariable("RD_VIDEO_BITRATE") ?? "2000000"),
        RunSeconds,
        int.Parse(Environment.GetEnvironmentVariable("RD_VIDEO_FEC") ?? "0"),
        Environment.GetEnvironmentVariable("RD_VIDEO_STRIPE") == "1")
    {
        AutoPath = Environment.GetEnvironmentVariable("RD_VIDEO_AUTO") == "1",
        LegacyQueue = Environment.GetEnvironmentVariable("RD_VIDEO_LEGACY_QUEUE") == "1",
        Chart = Environment.GetEnvironmentVariable("RD_VIDEO_QUALITY") == "2",
        Blur = Environment.GetEnvironmentVariable("RD_VIDEO_BLUR_SCENE") is "S" or "M"
            ? Environment.GetEnvironmentVariable("RD_VIDEO_BLUR") ?? "A" : ""
    };

    private sealed class Output : IDisposable
    {
        readonly TaskCompletionSource<nint> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly Thread thread;
        System.Windows.Threading.Dispatcher? dispatcher;
        public nint Handle => ready.Task.GetAwaiter().GetResult();
        public Output(bool quality)
        {
            thread = new Thread(() =>
            {
                try
                {
                    dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                    using var window = new System.Windows.Interop.HwndSource(
                        new System.Windows.Interop.HwndSourceParameters("RelaxDesk NetLab", quality ? 1640 : 640, quality ? 640 : 320)
                        { WindowStyle = quality ? unchecked((int)0x90000000) : 0x10C80000, PositionX = 30, PositionY = 50 });
                    ready.SetResult(window.Handle);
                    System.Windows.Threading.Dispatcher.Run();
                }
                catch (Exception error) { ready.TrySetException(error); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            _ = Handle;
        }
        public void Dispose()
        {
            dispatcher!.InvokeShutdown();
            thread.Join();
        }
    }
#endif

    // Controlled cross-frame reorder after QUIC authentication. Copy only the
    // selected tail, never retain the carrier's reusable buffer across receives.
    public Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> Impair(int mtu,
        Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> receive)
    {
        byte[]? tail = null;
        long held = 0, prediction = 0;
        bool release = false;
        int width = mtu - 20;
        return async ct =>
        {
            while (true)
            {
                if (release)
                {
                    release = false;
                    var copy = tail!;
                    tail = null;
                    await Task.Delay(delay, ct);
                    injected++;
                    return copy;
                }
                var packet = await receive(ct);
                var data = packet.Span;
                if (data.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0x31464452) return packet;
                long seq = BinaryPrimitives.ReadInt64LittleEndian(data[4..]);
                int length = BinaryPrimitives.ReadInt32LittleEndian(data[12..]);
                int index = BinaryPrimitives.ReadInt32LittleEndian(data[16..]);
                if (LoseRecoveryKeys)
                {
                    // Start after warmup. Lose the first P header, then two
                    // data shards from the same XOR group of each of two
                    // subsequent IDRs. Leave the IDR header and parity intact.
                    if (index == 0 && clock.ElapsedMilliseconds >= 21000 && damagedFrames.Count < 3 &&
                        (damagedFrames.Count == 0 || seq > damagedFrames[^1]) && length > 7 * width &&
                        MediaProtocol.ReadDatagramParsedHeader(data[20..], seq, length, true, true).KeyFrame ==
                            (damagedFrames.Count > 0))
                        damagedFrames.Add(seq);
                    int position = damagedFrames.IndexOf(seq);
                    if (position == 0 && index == 0 || position > 0 && index is 6 or 7)
                    {
                        damagedFragments++;
                        continue;
                    }
                    return packet;
                }
                if (index == 0 && seq % 30 == 10 && length > width &&
                    MediaProtocol.ReadDatagramParsedHeader(data[20..], seq, length, true, true) is { KeyFrame: false })
                    prediction = seq;
                bool final = (index + 1L) * width >= length;
                if (tail is null && prediction == seq && final)
                {
                    held = seq;
                    tail = packet.ToArray();
                    continue;
                }
                if (tail is not null && seq > held && final) release = true;
                return packet;
            }
        };
    }

#if VIDEO_LAB
    sealed class CopyCallback(Action<int> completed) : Java.Lang.Object, Android.Views.PixelCopy.IOnPixelCopyFinishedListener
    {
        public void OnPixelCopyFinished(int result) => completed(result);
    }

    private static byte[] ReadChart(Android.Views.Surface surface, CancellationToken ct)
    {
        using var bitmap = Android.Graphics.Bitmap.CreateBitmap(VideoLabChart.Width, VideoLabChart.Height,
            Android.Graphics.Bitmap.Config.Argb8888!);
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Android.OS.Handler(Android.OS.Looper.MainLooper!);
        using var callback = new CopyCallback(result => done.TrySetResult(result));
        Android.Views.PixelCopy.Request(surface, bitmap, callback, handler);
        if (done.Task.WaitAsync(TimeSpan.FromSeconds(2), ct).GetAwaiter().GetResult() != 0)
            throw new IOException("Chart Surface copy failed");
        var pixels = new int[bitmap.Width * bitmap.Height];
        bitmap.GetPixels(pixels, 0, bitmap.Width, 0, 0, bitmap.Width, bitmap.Height);
        return System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray();
    }
#endif

    public string Measure(SessionClient viewer, MediaFrame first, CancellationToken ct
#if VIDEO_LAB
        , Android.Views.Surface surface
#endif
    )
    {
        var channel = viewer.MeasurementChannel;
        if (!AutoPath && channel is null) throw new IOException("Missing QUIC video");
        var paths = new List<object>();
        var switchRequests = new List<long>();
        int revision = -1;
        if ((channel?.PredictionRepair ?? false) != Parity || (channel?.StripedRepair ?? false) != striped || viewer.VideoSettings?.Bitrate != Settings.Bitrate)
            throw new IOException("Prediction budget mismatch");
        var display = new DisplayViewerSession(viewer.DisplayState!, viewer.DisplayVersion == DisplayProtocol.TopologyVersion);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = lifetime.Token;
        int requests = 0, keys = 0, received = 0, blocked = 0;
        int retries = 0, recoveredPresents = 0;
        long sequence = AutoPath ? 0 : 1, bytes = 0, prior = 0;
        var presents = new List<double>();
        var stamps = new List<long>();
        int warmup = Blur.Length > 0 && seconds > 16 ? 15 : seconds > 16 ? 10 : 0;
        var relativeAge = new List<double>();
        var decodeAge = new List<double>();
        var arrival = new Dictionary<long, double>();
        int warmOutputs = 0;
        int nextSample = warmup * 1000 + 800;
        var chartErrors = new List<(double Luma, double Color)>();
        using var writer = new SemaphoreSlim(1, 1);
        async Task Send(Packet packet)
        {
            await writer.WaitAsync(token);
            try { await viewer.WriteControl(packet, token); }
            finally { writer.Release(); }
        }
#if VIDEO_LAB
        var stalls = new AndroidVideoRecovery();
        stalls.SetSurface(AutoPath);
        int stallRefreshes = 0;
        int progressDeferrals = 0;
        long lastRefresh = -1000;
#endif
        void Refresh()
        {
#if VIDEO_LAB
            if (AutoPath && clock.ElapsedMilliseconds - lastRefresh < (tabletQueue?.WaitingForBootstrap == true ? 100 : 250))
                return;
            lastRefresh = clock.ElapsedMilliseconds;
#endif
            Send(new Packet("keyframe-v2", ++sequence)).GetAwaiter().GetResult();
            requests++;
        }
        void Presented(MediaFrame frame)
        {
            if (frame.Sequence <= prior) throw new IOException("Presentation order regressed");
            if (AutoPath && prior == 0)
                Send(new Packet("display-ready-v2", ++sequence, DisplayGeneration: frame.DisplayGeneration)).GetAwaiter().GetResult();
            prior = frame.Sequence;
            if (AutoPath) viewer.ReportVideoPresentation(frame);
#if VIDEO_LAB
            if (AutoPath) stalls.Presented();
#endif
            if (frame.KeyFrame) recovery.Reset();
            last = clock.Elapsed.TotalMilliseconds;
            if (last < warmup * 1000) { warmOutputs++; return; }
            if (last > (warmup + seconds) * 1000) return;
            presents.Add(last - warmup * 1000);
            relativeAge.Add(last - frame.Timestamp100Ns / 10000d);
            if (arrival.TryGetValue(prior, out var arrived)) decodeAge.Add(last - arrived);
            stamps.Add(prior);
        }
#if WINDOWS
        bool quality = Environment.GetEnvironmentVariable("RD_VIDEO_QUALITY") == "1" &&
            Environment.GetEnvironmentVariable("RD_VIDEO_SETTLE") is "2" or "6";
        var errors = new Dictionary<int, double>();
        using var output = new Output(quality || Chart);
        using var decoder = new MediaDecoder(Refresh, cancellation: token) { Recovery = recovery };
        D3D11Renderer? renderer = null;
        DecodedSurface? retained = null;
        bool retryBusy = Environment.GetEnvironmentVariable("RD_VIDEO_RETRY") == "1";
        int generation = 0;
        string Device() => "D3D11";
        void Decode(MediaFrame frame)
        {
            retained?.Dispose();
            retained = null;
            var decoded = retained = decoder.DecodeSurface(frame);
            if (decoded is null) return;
            if (generation != decoder.Generation)
            {
                renderer?.Dispose();
                renderer = new D3D11Renderer(decoded.Surface, output.Handle);
                generation = decoder.Generation;
            }
            ulong before = renderer!.Timing.Busy;
            if (renderer.Present(decoded.Surface, frame.Metadata, showPointer: false))
            {
                Presented(frame);
                if (Chart && last >= nextSample)
                {
                    nextSample += 1000;
                    if (renderer.Snapshot(decoded.Surface, VideoLabChart.Width, VideoLabChart.Height) is { } sample)
                        chartErrors.Add(VideoLabChart.Measure(sample));
                }
                if (quality) return;
            }
            else
            {
                blocked++;
                if (retryBusy && renderer.Timing.Busy > before) return;
            }
            decoded.Dispose();
            retained = null;
        }
#else
        var queue = tabletQueue = new BoundedAvcQueue(onKeyFrameNeeded: Refresh);
        int missingTail = 0;
        if (AutoPath) viewer.MissingVideoTailDetected = () => Interlocked.Exchange(ref missingTail, 1);
        bool started = false;
        using var decoder = new LiveVideoDecoder(new(), new(), () => { if (started) Refresh(); },
            () => throw new IOException("HEVC rejected"), () => throw new IOException("AV1 rejected"),
            () => throw new IOException("HDR rejected"), () => null, Presented);
        decoder.SetSurface(surface);
        var sampler = Blur.Length == 0 ? null : new BlurSurfaceSampler();
        var sampling = sampler?.Sample(surface, clock, warmup, token);
        started = true;
        string Device() => decoder.ActiveCodecName;
        bool incomingKey = false;
        void Decode(MediaFrame frame)
        {
            if (AutoPath)
            {
                stalls.ObserveFrame(frame.Sequence);
                stalls.Received();
            }
            bool accepted = incomingKey ? queue.TryEnqueuePathStart(frame, out _) : queue.TryEnqueue(frame, out _);
            incomingKey = false;
            if (!accepted) { blocked++; return; }
            if (queue.TryDequeue(out var item)) decoder.ProcessFrame(item, token);
        }
#endif
        // Keep the control plane alive on long synthetic runs. Use the same
        // writer and sequence as refresh requests, including during media stalls.
        int interval = AutoPath ? 250 : 5000;
        long nextPing = interval;
        var pings = new System.Collections.Concurrent.ConcurrentDictionary<long, long>();
        var controlMs = new List<double>();
        void Heartbeat()
        {
#if VIDEO_LAB
            if (AutoPath && Interlocked.Exchange(ref missingTail, 0) != 0)
            {
                if (queue.WaitingForBootstrap) queue.NotifyMissingTail();
                else Refresh();
            }
#endif
            if ((!AutoPath && seconds <= 16) || clock.ElapsedMilliseconds < nextPing) return;
            bool probe = false;
#if VIDEO_LAB
            if (AutoPath && viewer.Video.TransportName == "UDP" && last > 0)
            {
                if (DeferKeyRetry && queue.WaitingForBootstrap && viewer.MeasurementChannel?.ReceivingAvcKey == true)
                    progressDeferrals++;
                else
                    queue.PollBootstrap();
                viewer.PollVideoBootstrap();
            }
            if (AutoPath)
            {
                var action = stalls.Poll(Environment.TickCount64, sequence + 1, routePending: false, lossless: false);
                probe = action == VideoStallAction.Probe;
                if (action == VideoStallAction.Refresh)
                {
                    stallRefreshes++;
                    if (queue.WaitingForBootstrap) queue.NotifyMissingTail();
                    else Refresh();
                }
                if (action == VideoStallAction.Reconnect)
                    throw new IOException("Control and video stalled during automatic recovery");
            }
#endif
            long ping = ++sequence;
            if (AutoPath && clock.ElapsedMilliseconds >= warmup * 1000) pings[ping] = Stopwatch.GetTimestamp();
            Send(new Packet("ping-v2", ping, QueryVideoQueue: probe ? true : null)).GetAwaiter().GetResult();
            nextPing = clock.ElapsedMilliseconds + interval;
        }
        async Task DrainControl()
        {
            Task probe = Task.CompletedTask;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var packet = await viewer.ReadControl(token);
                    if (probe.IsCompleted) await probe;
                    if (AutoPath && packet.Kind == QuicRecoveryProtocol.OfferKind)
                    {
                        if (!probe.IsCompleted) throw new InvalidDataException("Overlapping QUIC probes");
                        probe = Task.Run(async () => await Send(await viewer.ProbeQuicRecovery(packet, token)), token);
                    }
                    else if (AutoPath && packet.Kind == "pong-v2")
                    {
#if VIDEO_LAB
                        if (!stalls.Reply(packet.Sequence, Environment.TickCount64, packet.VideoQueue is { Depth: > 0 }))
#endif
                            viewer.ObserveControlPong(packet);
                        if (pings.TryRemove(packet.Sequence, out long at))
                            controlMs.Add(Math.Round(Stopwatch.GetElapsedTime(at).TotalMilliseconds, 2));
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                try { await probe; }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }
        var control = AutoPath || seconds > 16 ? DrainControl() : Task.CompletedTask;
        Task<MediaFrame>? pending = null;
        try
        {
            clock.Start();
            lifetime.CancelAfter(TimeSpan.FromSeconds(seconds + warmup));
            var current = first;
            while (!token.IsCancellationRequested)
            {
                if (!display.AcceptFrame(current) || current.VideoGeneration != first.VideoGeneration ||
                    current.Codec != MediaCodec.H264 || !AutoPath && viewer.Video.TransportName != "UDP")
                    throw new IOException($"Changed at {received} frames/{presents.Count} presents: {viewer.Video.TransportName} {viewer.VideoFallback} {current.Codec} v={current.VideoGeneration} d={current.DisplayGeneration} keys={keys} drops={blocked} reason={viewer.ReadVideoNetworkStatistics()?.Quic?.ReceiverQueueDrops}");
                int beforeAdmission = requests;
                bool handoff = AutoPath && revision >= 0 && revision != viewer.VideoTransportRevision;
                if (AutoPath && revision != viewer.VideoTransportRevision)
                {
                    if (!current.KeyFrame || viewer.Video.TransportName is not ("UDP" or "TCP/TLS"))
                        throw new IOException("Path did not begin with an independent frame");
#if VIDEO_LAB
                    if (revision >= 0)
                    {
                        if (LegacyQueue) queue.RequestRecovery();
                        else incomingKey = true;
                    }
#endif
                    viewer.ConfirmVideoPath(current);
                    revision = viewer.VideoTransportRevision;
                    paths.Add(new { revision, path = viewer.Video.TransportName, seq = current.Sequence,
                        ms = clock.ElapsedMilliseconds - warmup * 1000, fallback = viewer.VideoFallback });
                }
                if (current.KeyFrame) keys++;
                bytes += current.Data.Length;
                received++;
                arrival[current.Sequence] = clock.Elapsed.TotalMilliseconds;
                Decode(current);
                if (handoff && requests > beforeAdmission) switchRequests.Add(current.Sequence);
#if VIDEO_LAB
                if (Chart && last >= nextSample)
                {
                    nextSample += 1000;
                    chartErrors.Add(VideoLabChart.Measure(ReadChart(surface, token)));
                }
#endif
                Heartbeat();
                pending = viewer.Video.Read(token);
#if WINDOWS
                if (retryBusy && retained is not null && retained.Frame.Sequence > prior && !pending.Wait(12, CancellationToken.None))
                {
                    retries++;
                    if (renderer!.Present(retained.Surface, retained.Frame.Metadata, showPointer: false))
                    {
                        Presented(retained.Frame);
                        recoveredPresents++;
                    }
                }
#endif
                while (!pending.Wait(5, CancellationToken.None))
                {
                    Heartbeat();
#if WINDOWS
                    // Separate quality runs only. Sample the synthetic backbuffer once per
                    // completed stop, well after presentation. No readback on a moving desktop.
                    if (quality && retained is not null && prior == retained.Frame.Sequence &&
                        clock.Elapsed.TotalMilliseconds - last >= 300)
                    {
                        int step = (int)retained.Metadata.Accumulated;
                        if (step > 0 && step % 24 == 0 && !errors.ContainsKey(step) &&
                            renderer!.Snapshot(retained.Surface, 1640, 640) is { } bgra)
                        {
                            byte[] source = RelaxDesk.Windows.Verification.CodecVerification.Pattern(1640, 640, (step - 1) % 200);
                            long difference = 0;
                            for (int i = 0; i < bgra.Length; i += 4)
                                difference += Math.Abs(29 * (bgra[i] - source[i]) + 150 * (bgra[i + 1] - source[i + 1]) +
                                    77 * (bgra[i + 2] - source[i + 2]));
                            errors.Add(step, difference / (256d * 1640 * 640));
                        }
                        retained.Dispose();
                        retained = null;
                    }
#endif
#if VIDEO_LAB
                    decoder.DrainOutput();
                    if (AutoPath && stalls.TakeDecoderReset() && !queue.WaitingForBootstrap && !pending.IsCompleted)
                        decoder.ResetStalledOutput();
#endif
                    if (recovery.TryRequest(timer: true)) Refresh();
                }
                current = pending.GetAwaiter().GetResult();
            }
        }
        catch (Exception ex) when (ex.GetBaseException() is OperationCanceledException && token.IsCancellationRequested) { }
        finally
        {
            lifetime.Cancel();
            control.GetAwaiter().GetResult();
#if WINDOWS
            retained?.Dispose();
            renderer?.Dispose();
#else
            sampling?.GetAwaiter().GetResult();
#endif
        }
        ct.ThrowIfCancellationRequested();
        if (presents.Count < 2 || !AutoPath && viewer.VideoTransportRevision != 0 || clock.Elapsed.TotalSeconds < seconds + warmup - .1)
            throw new IOException($"Invalid video run ({presents.Count} outputs, {received} in, {Device()}, revision {viewer.VideoTransportRevision})");
        double[] gaps = presents.Append(seconds * 1000d).Zip(presents.Prepend(0d), (a,b) => Math.Max(0,a-b)).Order().ToArray();
        double P(double q) => gaps[(int)Math.Ceiling(q * gaps.Length)-1];
        relativeAge.Sort();
        decodeAge.Sort();
        static double P99(List<double> data) => data[(int)Math.Ceiling(.99 * data.Count) - 1];
        return JsonSerializer.Serialize(new
        {
            device = Device(), first.Width, first.Height, first.HardwareEncoded, settings = viewer.VideoSettings,
            warmup, warmOutputs, relativeAgeP99 = P99(relativeAge) - relativeAge[0],
            decodeP99 = P99(decodeAge),
            window, delay, injected, seconds, received, bytes, keys, requests, blocked, retries, recoveredPresents,
            Holds = channel?.Holds, Salvaged = channel?.Salvaged, LongestHoldMs = channel?.LongestHoldMs,
            RepairedFragments = channel?.RepairedFragments, TransitVetoes = channel?.TransitVetoes,
            budget, striped, RepairedPairs = channel?.RepairedPairs, RepairedPredictions = channel?.RepairedPredictions, repairedOutputs = stamps.Count(Repairs.Contains),
            pairOutputs = stamps.Count(Pairs.Contains),
            chartSamples = chartErrors.Count, chartLuma = chartErrors.Count == 0 ? (double?)null : chartErrors.Average(x => x.Luma),
            chartColor = chartErrors.Count == 0 ? (double?)null : chartErrors.Average(x => x.Color),
#if WINDOWS
            samples = errors.Count, lumaMae = errors.Count == 0 ? (double?)null : errors.Values.Average(),
#else
            stallRefreshes, progressDeferrals, switchRequests, legacyQueue = LegacyQueue, initialKeyProgress = InitialKeyProgress, controlMs, pendingPings = pings.Count,
            damagedFrames, damagedFragments, retryGuard = "stripe",
            usbAtFirstRead = Bridge, quicStage = QuicStage, autoPath = AutoPath, initialPath = InitialPath, firstReadMs = FirstReadMs, paths,
            blur = Blur, surfaceSamples = sampler?.Samples, surfaceFailures = sampler?.Failures,
#endif
            path = viewer.ReadVideoNetworkStatistics(), frames = presents.Count, fps = presents.Count / (double)seconds,
            p95 = P(.95), p99 = P(.99), max = gaps[^1], over100 = gaps.Count(g => g > 100),
            freeze = gaps.Sum(g => Math.Max(0, g - 100)) / (10 * seconds), presents, stamps
        });
    }
}
#endif
