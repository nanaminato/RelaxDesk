using System.Diagnostics;
using System.Text.Json;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Smoke.Media;

internal static class DesktopCaptureCadenceProbe
{
    public static void Run(int framesPerSecond = 30)
    {
        const int warmupFrames = 5, sampleFrames = 90;
        const int captureTimeoutMilliseconds = 16;
        var deadline = TimeSpan.FromSeconds(12);
        var metrics = new PipelineMetrics();
        int frames = 0, timeouts = 0, unchanged = 0;
        long previousSource = 0, previousDelivery = 0;
        var elapsed = Stopwatch.StartNew();
        string colorStatus;
        using (var capture = new DxgiCaptureBackend())
        {
            capture.SetFrameRateHint(framesPerSecond);
            while (frames < warmupFrames + sampleFrames && elapsed.Elapsed < deadline)
            {
                long started = Stopwatch.GetTimestamp();
                var frame = capture.Capture(captureTimeoutMilliseconds);
                long ready = Stopwatch.GetTimestamp();
                if (frame is null) { timeouts++; continue; }
                long source = frame.Metadata.Timestamp;
                if (source <= previousSource) { unchanged++; continue; }
                if (++frames > warmupFrames)
                {
                    metrics.Add("source_interval", Stopwatch.GetElapsedTime(previousSource, source).TotalMilliseconds);
                    metrics.Add("delivery_interval", Stopwatch.GetElapsedTime(previousDelivery, ready).TotalMilliseconds);
                    metrics.Add("capture_call", Stopwatch.GetElapsedTime(started, ready).TotalMilliseconds);
                }
                previousSource = source;
                previousDelivery = ready;
            }
            colorStatus = capture.ColorStatus;
        }

        if (frames != warmupFrames + sampleFrames)
            throw new IOException($"Desktop cadence collected {frames} of {warmupFrames + sampleFrames} changing frames ({timeouts} waits timed out)");
        if (!GraphicsDiagnostics.Resources().Empty)
            throw new IOException("Desktop cadence probe left native resources active");

        using var color = JsonDocument.Parse(colorStatus);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            frames, warmupFrames, timeouts, unchanged, capture = color.RootElement,
            timings = metrics.Snapshot(0, 0).Stages
        }));
    }
}