using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

internal sealed record DisplayGpuTarget(nint Hwnd, DisplayWindowRegion Region, int FrameWidth, int FrameHeight,
    bool Closing, Action Closed);

// Owned by the decoder worker. The UI keeps a closing HWND alive until its
// renderer has released the swapchain and acknowledged retirement.
internal sealed class DisplayGpuOutput(Action<Action> post, Action<nint, RenderTiming?>? observe) : IDisposable
{
    readonly Dictionary<nint, (D3D11Renderer Renderer, DisplayBounds Source)> renderers = [];
    readonly HashSet<Action> retirementPosted = [];
    public bool HasBlockedOutput => renderers.Values.Any(entry => entry.Renderer.OutputBlocked);

    public void Update(DisplayGpuTarget[] targets, DecodedSurface? frame, ViewerPreferences preferences)
    {
        if (retirementPosted.Count > 0)
            retirementPosted.RemoveWhere(closed => !targets.Any(target => target.Closed == closed));
        foreach (var target in targets)
        {
            if (target.Closing)
            {
                Remove(target.Hwnd);
                if (retirementPosted.Add(target.Closed))
                {
                    observe?.Invoke(target.Hwnd, null);
                    post(target.Closed);
                }
                continue;
            }
            if (frame is null || frame.Frame.DisplayGeneration != target.Region.Generation ||
                frame.Frame.Width != target.FrameWidth || frame.Frame.Height != target.FrameHeight) continue;
            var source = target.Region.VideoRegion;
            if (source.Right > frame.Frame.Width || source.Bottom > frame.Frame.Height) continue;
            if (!renderers.TryGetValue(target.Hwnd, out var entry))
            {
                var renderer = new D3D11Renderer(frame.Surface, target.Hwnd);
                renderers.Add(target.Hwnd, entry = (renderer, source));
                renderer.SetOptions(preferences.VerticalSync, preferences.ScalingFilter);
                renderer.SetSourceRegion(source);
            }
            else if (entry.Source != source)
            {
                entry.Renderer.SetSourceRegion(source);
                renderers[target.Hwnd] = (entry.Renderer, source);
            }
            if (entry.Renderer.Present(frame.Surface, frame.Frame.Metadata, showPointer: false))
                observe?.Invoke(target.Hwnd, entry.Renderer.Timing);
        }
    }

    void Remove(nint hwnd)
    {
        if (renderers.Remove(hwnd, out var entry)) entry.Renderer.Dispose();
    }

    public void Reset()
    {
        foreach (var entry in renderers.Values) entry.Renderer.Dispose();
        renderers.Clear();
    }

    public void Dispose() => Reset();
}
