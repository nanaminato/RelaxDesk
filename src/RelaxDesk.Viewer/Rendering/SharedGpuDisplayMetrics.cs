using System.Diagnostics;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

// Decoder-worker metrics. Only fresh decoded frames participate in the comparison.
internal sealed class SharedGpuDisplayMetrics(Action<string> report)
{
    sealed class Output
    {
        public PipelineMetrics Timing { get; } = new();
        public long Attempts { get; set; }
        public long Presents { get; set; }
        public ulong ReadbackBytes { get; set; }
        public ulong Hidden { get; set; }
        public ulong Occluded { get; set; }
        public ulong Busy { get; set; }
    }

    (long Display, int Video, int Width, int Height) generation;
    DisplayGpuTarget[]? publishedTargets;
    DisplayGpuTarget[] targets = [];
    Dictionary<nint, Output> windows = [];
    Output canvas = new();
    PipelineMetrics skew = new();
    long groupNumber, decodedFrames, receivedAt;
    ulong decodeReadbackBytes;
    int submittedWindows;
    long firstWindow, lastWindow;

    public void BeginFrame(DecodedSurface surface, long received, DisplayGpuTarget[] published)
    {
        var frame = surface.Frame;
        var current = (frame.DisplayGeneration, frame.VideoGeneration, frame.Width, frame.Height);
        if (published != publishedTargets || current != generation)
        {
            var matching = published.Where(target => target.Matches(frame)).ToArray();
            if (current != generation || !targets.SequenceEqual(matching))
            {
                Flush();
                generation = current;
                targets = matching;
                windows = matching.ToDictionary(target => target.Hwnd, _ => new Output());
            }
            publishedTargets = published;
        }
        receivedAt = received;
        decodedFrames++;
        decodeReadbackBytes += surface.Timing.ReadbackBytes;
        submittedWindows = 0;
    }

    public void RecordCanvas(bool submitted, RenderTiming before, RenderTiming after) => Record(canvas, submitted, before, after);

    public void RecordWindow(nint hwnd, bool submitted, RenderTiming before, RenderTiming after)
    {
        long completedAt = Record(windows[hwnd], submitted, before, after);
        if (!submitted) return;
        if (submittedWindows++ == 0) firstWindow = completedAt;
        lastWindow = completedAt;
    }

    long Record(Output output, bool submitted, RenderTiming before, RenderTiming after)
    {
        long completedAt = submitted ? Stopwatch.GetTimestamp() : 0;
        output.Attempts++;
        output.ReadbackBytes += after.FullFrameReadbackBytes - before.FullFrameReadbackBytes;
        output.Hidden += after.Hidden - before.Hidden;
        output.Occluded += after.Occluded - before.Occluded;
        output.Busy += after.Busy - before.Busy;
        if (!submitted) return 0;
        output.Presents++;
        output.Timing.Add("receive_to_submit", Stopwatch.GetElapsedTime(receivedAt, completedAt).TotalMilliseconds);
        return completedAt;
    }

    public void EndFrame()
    {
        if (submittedWindows >= 2 && submittedWindows == targets.Length)
            skew.Add("window_skew", Stopwatch.GetElapsedTime(firstWindow, lastWindow).TotalMilliseconds);
    }

    public void Flush()
    {
        if (decodedFrames == 0) return;
        string group = FormattableString.Invariant(
            $"group={++groupNumber} display_generation={generation.Display} video_generation={generation.Video} frame_width={generation.Width} frame_height={generation.Height} window_count={targets.Length}");
        report(FormattableString.Invariant(
            $"shared_gpu_frame_group {group} decoded_frames={decodedFrames} decode_readback_bytes={decodeReadbackBytes} {Describe(skew, "window_skew")}"));
        ReportOutput("shared_gpu_canvas", canvas);
        foreach (var target in targets)
            ReportOutput($"shared_gpu_window display={Uri.EscapeDataString(target.Region.DisplayId)}", windows[target.Hwnd]);
        canvas = new();
        skew = new();
        decodedFrames = 0;
        decodeReadbackBytes = 0;
        publishedTargets = null;
        targets = [];
        windows.Clear();
        generation = default;

        void ReportOutput(string name, Output output) => report(FormattableString.Invariant(
            $"{name} {group} render_attempts={output.Attempts} gpu_presents={output.Presents} render_readback_bytes={output.ReadbackBytes} hidden={output.Hidden} occluded={output.Occluded} busy={output.Busy} {Describe(output.Timing, "receive_to_submit")}"));
    }

    static string Describe(PipelineMetrics metrics, string name)
    {
        var stage = metrics.Snapshot(0, 0).Stages.SingleOrDefault();
        return stage is null ? $"{name}_samples=0" : FormattableString.Invariant(
            $"{name}_samples={stage.Samples} {name}_p50_ms={stage.P50Milliseconds:F2} {name}_p95_ms={stage.P95Milliseconds:F2}");
    }
}
