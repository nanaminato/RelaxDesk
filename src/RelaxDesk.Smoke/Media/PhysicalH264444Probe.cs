using System.Diagnostics;
using RelaxDesk.Core;
using RelaxDesk.Windows;

internal static class PhysicalH264444Probe
{
    public static void Run()
    {
        const int warmup = 5, measured = 60;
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
        PipelineMetrics? metrics = null;
        for (int i = 0; i < warmup + measured; i++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (i == warmup) metrics = new();
            long started = Stopwatch.GetTimestamp();
            var frame = CaptureFrameRefresh.Read(capture, requested: true) ??
                throw new IOException("The physical display did not return a frame");
            byte[] source = capture.ReadPixels(frame);
            metrics?.Add("capture", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            started = Stopwatch.GetTimestamp();
            byte[] encoded = encoder.Encode(source, width, height, deadline.Token);
            metrics?.Add("encode", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            started = Stopwatch.GetTimestamp();
            decoder.DecodeInto(encoded, width, height, output, deadline.Token);
            metrics?.Add("decode", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            metrics?.Frame(encoded.Length);
        }
        var result = metrics!.Snapshot(0, 0);
        if (result.Frames != measured || result.ApplicationBytes == 0 ||
            result.Stages.Any(stage => stage.Samples != measured))
            throw new IOException("The physical 4:4:4 probe did not complete every measured frame");
        var rate = PipelineRate.Between(null, result);
        Console.WriteLine(FormattableString.Invariant(
            $"4:4:4 physical {width}x{height} frames={result.Frames} fps={rate.FramesPerSecond:F2} payload_bytes={result.ApplicationBytes} payload_mbps={rate.ApplicationMegabitsPerSecond:F3}"));
        foreach (var stage in result.Stages)
            Console.WriteLine(FormattableString.Invariant(
                $"{stage.Name} p50_ms={stage.P50Milliseconds:F2} p95_ms={stage.P95Milliseconds:F2}"));
    }
}
