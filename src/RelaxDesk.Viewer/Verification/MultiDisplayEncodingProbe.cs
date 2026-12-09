using System.Diagnostics;
using System.IO;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Viewer.Verification;

internal static class MultiDisplayEncodingProbe
{
    public static void Run(bool hardware)
    {
        Measure(1);
        Measure(2);
        if (!GraphicsDiagnostics.Resources().Empty)
            throw new InvalidOperationException("The 4K encoding probe left native resources live");

        void Measure(int displayCount)
        {
            using var start = new Barrier(displayCount);
            var runs = Enumerable.Range(0, displayCount).Select(display => Task.Factory.StartNew(
                () => Encode(display, start, hardware), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            foreach (var (result, display) in Task.WhenAll(runs).GetAwaiter().GetResult().Select((result, display) => (result, display)))
                Console.WriteLine(FormattableString.Invariant(
                    $"4K streams={displayCount} index={display} hardware={result.Hardware} fps={result.Fps:F2} p95_ms={result.P95:F2} bytes={result.Bytes}"));
        }
    }

    private static (bool Hardware, double Fps, double P95, long Bytes) Encode(int display, Barrier start, bool hardware)
    {
        const int width = 3840, height = 2160, frames = 60, warmup = 15;
        byte[] pixels = CodecVerification.Pattern(width, height, 17 * display);
        using var encoder = new H264Encoder(null, width, height, hardware, fps: 30, bitrate: 8_000_000);
        var samples = new List<double>(frames);
        long bytes = 0;
        long began = 0;
        for (int frame = 0; frame < warmup + frames; frame++)
        {
            if (frame == warmup)
            {
                if (!start.SignalAndWait(TimeSpan.FromSeconds(20)))
                    throw new IOException("Peer 4K encoder failed to reach the measurement start");
                began = Stopwatch.GetTimestamp();
            }
            pixels.AsSpan((height / 2 * width + (frame - 1 + display) * 32 + 32) * 4, 128).Fill(245);
            pixels.AsSpan((height / 2 * width + (frame + display) * 32 + 32) * 4, 128).Fill(28);
            long started = Stopwatch.GetTimestamp();
            var encoded = encoder.EncodeBgra(pixels, frame * 10_000_000L / 30, frame % 30 == 0);
            if (frame < warmup || encoded is null) continue;
            samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            bytes += encoded.Data.Length;
        }
        double elapsed = Stopwatch.GetElapsedTime(began).TotalSeconds;
        if (samples.Count != frames) throw new IOException($"Expected {frames} encoded frames, got {samples.Count}");
        samples.Sort();
        return (encoder.Hardware, samples.Count / elapsed, samples[(int)Math.Ceiling(samples.Count * .95) - 1], bytes);
    }
}
