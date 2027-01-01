using System.Diagnostics;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Viewer;

internal readonly record struct ViewerReorder(bool Adaptive, int WindowMs)
{
    internal static ViewerReorder FromEnvironment(bool adaptive)
    {
        var option = Environment.GetEnvironmentVariable("RELAXDESK_VIDEO_REORDER_MS");
        bool enabled = option is null ? adaptive : option == "auto";
        int window = option is null ? (enabled ? 10 : 0) : option switch
        {
            "2" => 2, "5" => 5, "10" or "auto" => 10, _ => 0
        };
        return new(enabled, window);
    }

    internal int Budget(MediaFrame frame, ViewerVideoSettings? model, long last, bool paused, KeyFrameRecovery recovery)
    {
        if (recovery.Pending || paused || model is not { Ready: true } || last == 0) return 0;
        var settings = model.Current;
        if (settings.Generation != frame.VideoGeneration) return 0;
        int remaining = 100 - (int)Math.Ceiling(Stopwatch.GetElapsedTime(last).TotalMilliseconds);
        return Math.Min(remaining, Math.Min(WindowMs, 500 / settings.FramesPerSecond));
    }
}
