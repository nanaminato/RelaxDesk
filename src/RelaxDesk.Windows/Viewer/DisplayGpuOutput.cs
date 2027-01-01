using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Viewer;

internal sealed record DisplayGpuTarget(nint Hwnd, DisplayWindowRegion Region, int FrameWidth, int FrameHeight,
    bool Closing, Action Closed)
{
    internal Func<bool>? Attached { get; init; }
    internal Action? OnFirstPresentation { get; init; }
    private volatile bool _presented;
    internal bool HasPresented => _presented;

    internal void Presented(Action<Action> post)
    {
        if (_presented || OnFirstPresentation is null) return;
        _presented = true;
        post(OnFirstPresentation);
    }

    public bool Matches(MediaFrame frame) => !Closing && Attached?.Invoke() != false && Region.Generation == frame.DisplayGeneration &&
        FrameWidth == frame.Width && FrameHeight == frame.Height &&
        Region.VideoRegion.Right <= frame.Width && Region.VideoRegion.Bottom <= frame.Height;
}

// Owned by the decoder worker. The UI keeps a closing HWND alive until its
// renderer has released the swapchain and acknowledged retirement.
internal sealed class DisplayGpuOutput(Action<Action> post, Action<nint, RenderTiming?>? observe) : IDisposable
{
    private readonly Dictionary<nint, (D3D11Renderer Renderer, DisplayBounds Source)> _renderers = [];
    private readonly HashSet<Action> _retirementPosted = [];
    public bool HasBlockedOutput => _renderers.Values.Any(entry => entry.Renderer.OutputBlocked);

    public void Update(DisplayGpuTarget[] targets, DecodedSurface? frame, bool verticalSync, VideoScalingFilter scalingFilter,
        SharedGpuDisplayMetrics? metrics = null)
    {
        if (_retirementPosted.Count > 0)
            _retirementPosted.RemoveWhere(closed => !targets.Any(target => target.Closed == closed));
        foreach (var target in targets)
        {
            if (target.Closing)
            {
                Remove(target.Hwnd);
                if (_retirementPosted.Add(target.Closed))
                {
                    observe?.Invoke(target.Hwnd, null);
                    post(target.Closed);
                }
                continue;
            }
            if (frame is null || !target.Matches(frame.Frame)) continue;
            var source = target.Region.VideoRegion;
            if (!_renderers.TryGetValue(target.Hwnd, out var entry))
            {
                var renderer = new D3D11Renderer(frame.Surface, target.Hwnd);
                _renderers.Add(target.Hwnd, entry = (renderer, source));
                renderer.SetOptions(verticalSync, scalingFilter);
                renderer.SetSourceRegion(source);
            }
            else if (entry.Source != source)
            {
                entry.Renderer.SetSourceRegion(source);
                _renderers[target.Hwnd] = (entry.Renderer, source);
            }
            var before = metrics is null ? default : entry.Renderer.Timing;
            bool submitted = entry.Renderer.Present(frame.Surface, frame.Frame.Metadata, showPointer: false);
            metrics?.RecordWindow(target.Hwnd, submitted, before, entry.Renderer.Timing);
            if (submitted)
            {
                target.Presented(post);
                observe?.Invoke(target.Hwnd, entry.Renderer.Timing);
            }
        }
    }

    private void Remove(nint hwnd)
    {
        if (_renderers.Remove(hwnd, out var entry)) entry.Renderer.Dispose();
    }

    public void Reset()
    {
        foreach (var entry in _renderers.Values) entry.Renderer.Dispose();
        _renderers.Clear();
    }

    public void Dispose() => Reset();
}
