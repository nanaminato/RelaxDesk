using System.Diagnostics;
using System.Text.Json;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;

namespace RelaxDesk.Host.Verification;

internal static class DxgiIdleSample
{
    public static void Run(TimeSpan duration, int waitMilliseconds)
    {
        WindowsInputPrivilege.EnsureOrdinaryProcess();
        using var process = Process.GetCurrentProcess();
        var display = new WindowsDisplaySelection(device: null);
        using var capture = new DxgiCaptureBackend(display.Device, reusePointerShape: true);
        bool warmupFrame = capture.Capture(1000) is not null;
        bool wgc = capture.UsesWindowsGraphicsCapture;
        var timings = new PipelineMetrics();
        int polls = 0, timeouts = 0, desktopChanges = 0, pointerOnly = 0, unclassified = 0;
        ulong copiedPixels = 0;
        var initialCpuTime = process.TotalProcessorTime;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < duration)
        {
            long started = Stopwatch.GetTimestamp();
            var frame = capture.Capture(waitMilliseconds);
            polls++;
            if (wgc) capture.SampleWgcPointer();
            if (frame is null)
            {
                timeouts++;
                timings.Add("timeout", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                continue;
            }
            if (frame.Metadata.DirtyRectangles.Length != 0 || frame.Metadata.MoveRectangles.Length != 0)
                desktopChanges++;
            else if (frame.Metadata.Accumulated == 0 && frame.CopyPixels == 0)
                pointerOnly++;
            else
                unclassified++;
            copiedPixels += frame.CopyPixels;
        }
        var elapsed = clock.Elapsed;
        var cpu = process.TotalProcessorTime - initialCpuTime;
        var timeout = timings.Snapshot(0, 0).Stages.SingleOrDefault();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            display.Bounds.Width, display.Bounds.Height, wgc, warmupFrame, waitMilliseconds, elapsedSeconds = elapsed.TotalSeconds,
            polls, timeouts, desktopChanges, pointerOnly, unclassified, copiedPixels,
            timeoutP50Milliseconds = timeout?.P50Milliseconds, timeoutP95Milliseconds = timeout?.P95Milliseconds,
            processCpuPercentOfOneCore = cpu.TotalMilliseconds * 100 / elapsed.TotalMilliseconds
        }));
    }
}
