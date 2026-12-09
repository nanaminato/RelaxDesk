using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Smoke.Media;

internal static class PhysicalH264444Probe
{
    private const int Warmup = 5, Measured = 60;

    public static void MeasureRetainedRefresh()
    {
        WindowsSessionAccess.EnsureAllowed();
        var selection = new WindowsDisplaySelection(null);
        using var capture = new DxgiCaptureBackend(selection.Device);
        var initial = capture.Capture(150) ?? throw new IOException("The physical display did not return a frame");
        var metrics = new PipelineMetrics();
        int retained = 0;
        const int pairs = 12;
        for (int pair = 0; pair < pairs; pair++)
        {
            if (pair % 2 == 0) Sample(poll: false);
            Sample(poll: true);
            if (pair % 2 != 0) Sample(poll: false);
        }
        Console.WriteLine($"PASS {pairs} refresh pairs {initial.Width}x{initial.Height} retained={retained}/{pairs * 2} capture_color={capture.ColorStatus}");
        foreach (var stage in metrics.Snapshot(0, 0).Stages)
            Console.WriteLine(FormattableString.Invariant(
                $"refresh stage={stage.Name} samples={stage.Samples} p50_ms={stage.P50Milliseconds:F3} p95_ms={stage.P95Milliseconds:F3}"));

        void Sample(bool poll)
        {
            long began = Stopwatch.GetTimestamp();
            var frame = poll ? CaptureFrameRefresh.Read(capture, requested: true) : capture.Capture() ?? capture.CachedFrame();
            metrics.Add(poll ? "poll_then_cache" : "wait_then_cache", Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            if (frame is null || frame.Width != initial.Width || frame.Height != initial.Height)
                throw new IOException("The explicit refresh did not return the current display geometry");
            if (ReferenceEquals(frame.Metadata, initial.Metadata)) retained++;
        }
    }

    public static void MeasureRetainedReadback()
    {
        WindowsSessionAccess.EnsureAllowed();
        var selection = new WindowsDisplaySelection(null);
        using var capture = new DxgiCaptureBackend(selection.Device);
        var frame = capture.Capture() ?? throw new IOException("The physical display did not return a frame");
        byte[]? buffer = null;
        byte[] expected = CaptureFrameRefresh.ReadPixels(capture, frame, ref buffer, out bool initiallyReused);
        if (initiallyReused) throw new IOException("The first capture unexpectedly reused pixels");
        var retained = capture.CachedFrame() ?? throw new IOException("The capture did not retain its last frame");
        var reference = new byte[expected.Length];
        var timings = new PipelineMetrics();
        const int pairs = 30;
        for (int i = 0; i < pairs; i++)
        {
            if (i % 2 == 0) MeasureDirect();
            long started = Stopwatch.GetTimestamp();
            var actual = CaptureFrameRefresh.ReadPixels(capture, retained, ref buffer, out bool reused);
            timings.Add("reuse", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (!reused || !ReferenceEquals(actual, expected))
                throw new IOException("Retained readback did not reuse its buffer");
            if (i % 2 != 0) MeasureDirect();
            if (!reference.AsSpan().SequenceEqual(actual))
                throw new IOException("Retained BGRA pixels differed from a fresh readback of the same frame");
        }
        Console.WriteLine($"PASS {pairs} retained readback pairs {frame.Width}x{frame.Height} capture_color={capture.ColorStatus}");
        foreach (var stage in timings.Snapshot(0, 0).Stages)
            Console.WriteLine(FormattableString.Invariant(
                $"readback stage={stage.Name} samples={stage.Samples} p50_ms={stage.P50Milliseconds:F4} p95_ms={stage.P95Milliseconds:F4}"));

        void MeasureDirect()
        {
            long started = Stopwatch.GetTimestamp();
            capture.ReadPixels(retained, reference);
            timings.Add("direct", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    public static void Run()
    {
        WindowsSessionAccess.EnsureAllowed();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var codec = H264444Codec.Probe(decode: true, deadline.Token) ??
                    throw new InvalidOperationException("A compatible FFmpeg 4:4:4 executable is required");
        var selection = new WindowsDisplaySelection(null);
        using var capture = new GdiCaptureBackend(selection);
        using var encoder = codec.CreateEncoder();
        using var decoder = codec.CreateDecoder();
        int width = selection.Bounds.Width, height = selection.Bounds.Height;
        var output = new byte[checked(width * height * 4)];
        byte[]? readback = null;
        PipelineMetrics? metrics = null;
        for (int i = 0; i < Warmup + Measured; i++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (i == Warmup) metrics = new();
            byte[] encoded = CaptureAndEncode(capture, encoder, width, height, metrics, deadline.Token,
                ref readback, out _, out _, out _);
            long started = Stopwatch.GetTimestamp();
            decoder.DecodeInto(encoded, width, height, output, deadline.Token);
            metrics?.Add("decode", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            metrics?.Frame(encoded.Length);
        }
        Report("physical", width, height, metrics!.Snapshot(0, 0));
    }

    public static async Task RunTls(bool dxgi = false)
    {
        WindowsSessionAccess.EnsureAllowed();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var codec = H264444Codec.Probe(decode: true, token) ??
                    throw new InvalidOperationException("A compatible FFmpeg 4:4:4 executable is required");
        var selection = new WindowsDisplaySelection(null);
        int width = selection.Bounds.Width, height = selection.Bounds.Height;
        using var certificate = SessionCertificate.Create();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var server = await listener.AcceptTcpClientAsync(token);
        client.NoDelay = server.NoDelay = true;
        using var receiver = new SslStream(client.GetStream(), false, (_, peer, _, _) =>
            peer is not null && peer.GetRawCertData().AsSpan().SequenceEqual(certificate.RawData));
        using var sender = new SslStream(server.GetStream());
        await Task.WhenAll(
            sender.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token),
            receiver.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, token));
        var sent = Task.Run(Produce, token);
        var decoded = Task.Run(Consume, token);
        await Task.WhenAll(sent, decoded);
        if (sent.Result.ApplicationBytes != decoded.Result.ApplicationBytes)
            throw new IOException("4:4:4 loopback payload totals differ");
        Report("TLS sender", width, height, sent.Result);
        Report("TLS receiver", width, height, decoded.Result);

        PipelineSnapshot Produce()
        {
            using ICaptureBackend capture = dxgi ? new DxgiCaptureBackend(selection.Device) : new GdiCaptureBackend(selection);
            using var encoder = codec.CreateEncoder();
            var channel = new TcpTlsVideoChannel(sender, displayGeneration: false, videoGeneration: false);
            PipelineMetrics? metrics = null;
            byte[]? readback = null;
            int cacheHits = 0;
            int readbackHits = 0;
            long readbackAllocated = 0;
            for (int i = 0; i < Warmup + Measured; i++)
            {
                if (i == Warmup) metrics = new();
                byte[] payload = CaptureAndEncode(capture, encoder, width, height, metrics, token,
                    ref readback, out bool cached, out long allocated, out bool reusedReadback);
                if (i >= Warmup)
                {
                    if (cached) cacheHits++;
                    if (reusedReadback) readbackHits++;
                    if (dxgi && cached != reusedReadback)
                        throw new IOException("Readback reuse did not match the retained capture frame");
                    readbackAllocated += allocated;
                }
                long started = Stopwatch.GetTimestamp();
                channel.Write(new(MediaCodec.H264444, i + 1, i * 333_333L, width, height, true, false, 0, 0, [], payload), token)
                    .GetAwaiter().GetResult();
                metrics?.Add("tls_write", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                metrics?.Frame(payload.Length);
            }
            PipelineSnapshot result = metrics!.Snapshot(0, 0);
            int freshFrames = Measured - cacheHits;
            Console.WriteLine(FormattableString.Invariant(
                $"capture_backend={capture.Name} fresh={freshFrames} cached={cacheHits} fresh_fps={freshFrames / result.ElapsedSeconds:F2} cached_fps={cacheHits / result.ElapsedSeconds:F2} readback_reused_frames={readbackHits} readback_allocated_bytes={readbackAllocated}"));
            if (capture is DxgiCaptureBackend nativeCapture)
                Console.WriteLine("capture_color=" + nativeCapture.ColorStatus);
            return result;
        }

        PipelineSnapshot Consume()
        {
            using var decoder = codec.CreateDecoder();
            decoder.MeasureStages = true;
            var channel = new TcpTlsVideoChannel(receiver, displayGeneration: false, videoGeneration: false);
            var output = new byte[checked(width * height * 4)];
            PipelineMetrics? metrics = null;
            for (int i = 0; i < Warmup + Measured; i++)
            {
                if (i == Warmup) metrics = new();
                var frame = channel.Read(token).GetAwaiter().GetResult();
                if (frame.Sequence != i + 1 || frame.Codec != MediaCodec.H264444 || !frame.KeyFrame ||
                    frame.Width != width || frame.Height != height)
                    throw new IOException("Unexpected 4:4:4 loopback frame");
                long started = Stopwatch.GetTimestamp();
                decoder.DecodeInto(frame.Data, width, height, output, token);
                metrics?.Add("decode", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                if (metrics is not null)
                {
                    var stages = decoder.LastStages ?? throw new IOException("The decoder did not report pipe timings");
                    metrics.Add("decode_frame_header", stages.FrameHeaderMs);
                    metrics.Add("decode_pixel_pipe", stages.PixelPipeMs);
                    metrics.Add("decode_bgr_expand", stages.ExpandMs);
                }
                metrics?.Frame(frame.Data.Length);
            }
            return metrics!.Snapshot(0, 0);
        }
    }

    private static byte[] CaptureAndEncode(ICaptureBackend capture, H264444Codec.Encoder encoder, int width, int height,
        PipelineMetrics? metrics, CancellationToken token, ref byte[]? readback, out bool cached, out long readbackAllocated,
        out bool reusedReadback)
    {
        token.ThrowIfCancellationRequested();
        long started = Stopwatch.GetTimestamp();
        var fresh = capture.Capture(capture is DxgiCaptureBackend && readback is not null ? 5 : 100);
        cached = fresh is null;
        var frame = fresh ?? capture.CachedFrame() ?? throw new IOException("The physical display did not return a frame");
        long acquired = Stopwatch.GetTimestamp();
        long beforeReadback = GC.GetAllocatedBytesForCurrentThread();
        byte[] source = CaptureFrameRefresh.ReadPixels(capture, frame, ref readback, out reusedReadback);
        readbackAllocated = GC.GetAllocatedBytesForCurrentThread() - beforeReadback;
        long readbackDone = Stopwatch.GetTimestamp();
        metrics?.Add("capture", Stopwatch.GetElapsedTime(started, readbackDone).TotalMilliseconds);
        metrics?.Add("capture_acquire", Stopwatch.GetElapsedTime(started, acquired).TotalMilliseconds);
        metrics?.Add("capture_readback", Stopwatch.GetElapsedTime(acquired, readbackDone).TotalMilliseconds);
        started = Stopwatch.GetTimestamp();
        byte[] payload = encoder.Encode(source, width, height, token);
        metrics?.Add("encode", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return payload;
    }

    private static void Report(string name, int width, int height, PipelineSnapshot result)
    {
        if (result.Frames != Measured || result.ApplicationBytes == 0 ||
            result.Stages.Any(stage => stage.Samples != Measured))
            throw new IOException("The physical 4:4:4 probe did not complete every measured frame");
        var rate = PipelineRate.Between(null, result);
        Console.WriteLine(FormattableString.Invariant(
            $"4:4:4 {name} {width}x{height} frames={result.Frames} fps={rate.FramesPerSecond:F2} payload_bytes={result.ApplicationBytes} payload_mbps={rate.ApplicationMegabitsPerSecond:F3}"));
        foreach (var stage in result.Stages)
            Console.WriteLine(FormattableString.Invariant(
                $"{stage.Name} p50_ms={stage.P50Milliseconds:F2} p95_ms={stage.P95Milliseconds:F2}"));
    }
}