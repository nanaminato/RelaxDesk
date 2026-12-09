using System.Diagnostics;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Rendering;

// Decoder-worker metrics. Only fresh decoded frames participate in the comparison.
internal sealed class SharedGpuDisplayMetrics(Action<string> report)
{
    private sealed class Output
    {
        public PipelineMetrics Timing { get; } = new();
        public long Attempts { get; set; }
        public long Presents { get; set; }
        public ulong ReadbackBytes { get; set; }
        public ulong Hidden { get; set; }
        public ulong Occluded { get; set; }
        public ulong Busy { get; set; }
    }

    private (long Display, int Video, int Width, int Height) _generation;
    private DisplayGpuTarget[]? _publishedTargets;
    private DisplayGpuTarget[] _targets = [];
    private Dictionary<nint, Output> _windows = [];
    private Output _canvas = new();
    private PipelineMetrics _skew = new();
    private long _groupNumber, _decodedFrames, _receivedAt;
    private ulong _decodeReadbackBytes;
    private int _submittedWindows;
    private long _firstWindow, _lastWindow;

    public void BeginFrame(DecodedSurface surface, long received, DisplayGpuTarget[] published)
    {
        var frame = surface.Frame;
        var current = (frame.DisplayGeneration, frame.VideoGeneration, frame.Width, frame.Height);
        if (published != _publishedTargets || current != _generation)
        {
            var matching = published.Where(target => target.Matches(frame)).ToArray();
            if (current != _generation || !_targets.SequenceEqual(matching))
            {
                Flush();
                _generation = current;
                _targets = matching;
                _windows = matching.ToDictionary(target => target.Hwnd, _ => new Output());
            }
            _publishedTargets = published;
        }
        _receivedAt = received;
        _decodedFrames++;
        _decodeReadbackBytes += surface.Timing.ReadbackBytes;
        _submittedWindows = 0;
    }

    public void RecordCanvas(bool submitted, RenderTiming before, RenderTiming after) => Record(_canvas, submitted, before, after);

    public void RecordWindow(nint hwnd, bool submitted, RenderTiming before, RenderTiming after)
    {
        long completedAt = Record(_windows[hwnd], submitted, before, after);
        if (!submitted) return;
        if (_submittedWindows++ == 0) _firstWindow = completedAt;
        _lastWindow = completedAt;
    }

    private long Record(Output output, bool submitted, RenderTiming before, RenderTiming after)
    {
        long completedAt = submitted ? Stopwatch.GetTimestamp() : 0;
        output.Attempts++;
        output.ReadbackBytes += after.FullFrameReadbackBytes - before.FullFrameReadbackBytes;
        output.Hidden += after.Hidden - before.Hidden;
        output.Occluded += after.Occluded - before.Occluded;
        output.Busy += after.Busy - before.Busy;
        if (!submitted) return 0;
        output.Presents++;
        output.Timing.Add("receive_to_submit", Stopwatch.GetElapsedTime(_receivedAt, completedAt).TotalMilliseconds);
        return completedAt;
    }

    public void EndFrame()
    {
        if (_submittedWindows >= 2 && _submittedWindows == _targets.Length)
            _skew.Add("window_skew", Stopwatch.GetElapsedTime(_firstWindow, _lastWindow).TotalMilliseconds);
    }

    public void Flush()
    {
        if (_decodedFrames == 0) return;
        string group = FormattableString.Invariant(
            $"group={++_groupNumber} display_generation={_generation.Display} video_generation={_generation.Video} frame_width={_generation.Width} frame_height={_generation.Height} window_count={_targets.Length}");
        report(FormattableString.Invariant(
            $"shared_gpu_frame_group {group} decoded_frames={_decodedFrames} decode_readback_bytes={_decodeReadbackBytes} {Describe(_skew, "window_skew")}"));
        ReportOutput("shared_gpu_canvas", _canvas);
        foreach (var target in _targets)
            ReportOutput($"shared_gpu_window display={Uri.EscapeDataString(target.Region.DisplayId)}", _windows[target.Hwnd]);
        _canvas = new();
        _skew = new();
        _decodedFrames = 0;
        _decodeReadbackBytes = 0;
        _publishedTargets = null;
        _targets = [];
        _windows.Clear();
        _generation = default;

        void ReportOutput(string name, Output output) => report(FormattableString.Invariant(
            $"{name} {group} render_attempts={output.Attempts} gpu_presents={output.Presents} render_readback_bytes={output.ReadbackBytes} hidden={output.Hidden} occluded={output.Occluded} busy={output.Busy} {Describe(output.Timing, "receive_to_submit")}"));
    }

    private static string Describe(PipelineMetrics metrics, string name)
    {
        var stage = metrics.Snapshot(0, 0).Stages.SingleOrDefault();
        return stage is null ? $"{name}_samples=0" : FormattableString.Invariant(
            $"{name}_samples={stage.Samples} {name}_p50_ms={stage.P50Milliseconds:F2} {name}_p95_ms={stage.P95Milliseconds:F2}");
    }
}
