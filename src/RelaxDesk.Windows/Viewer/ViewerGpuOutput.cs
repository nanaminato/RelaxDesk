using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Viewer;

// Single owner on the decoder worker. Each decoded surface can advance
// presentation feedback once, including when its first submission was busy.
internal sealed class ViewerGpuOutput(nint hwnd, bool verticalSync, VideoScalingFilter scalingFilter,
    Action<Action> post, Action<nint, RenderTiming?>? observe = null) : IDisposable
{
    private readonly DisplayGpuOutput _windows = new(post, observe);
    private int _generation = -1;
    internal D3D11Renderer? Renderer { get; private set; }
    internal DecodedSurface? Retained { get; private set; }
    internal bool Submitted { get; private set; }
    internal long ReceivedAt { get; private set; }
    internal string? Transport { get; private set; }
    internal bool Blocked => Renderer?.OutputBlocked == true || _windows.HasBlockedOutput;

    internal void ReleaseFrame()
    {
        Retained?.Dispose();
        Retained = null;
        Submitted = false;
    }

    internal DecodedSurface? Decode(MediaDecoder decoder, MediaFrame frame, long receivedAt, string? transport)
    {
        // The decoder may need the previous surface slot to produce this frame.
        ReleaseFrame();
        ReceivedAt = receivedAt;
        Transport = transport;
        return Retained = decoder.DecodeSurface(frame);
    }

    internal bool ResetForGeneration(MediaDecoder decoder)
    {
        if (_generation == decoder.Generation) return false;
        _generation = decoder.Generation;
        if (decoder.ReusedFirstFrame) return false;
        _windows.Reset();
        Renderer?.Dispose();
        Renderer = null;
        return true;
    }

    internal void Initialize()
    {
        if (Renderer is not null) return;
        Renderer = new(Retained!.Surface, hwnd);
        Renderer.SetOptions(verticalSync, scalingFilter);
    }

    internal bool Present(ViewportOptions viewport, bool showPointer, out bool first)
    {
        first = false;
        if (Retained is not { } frame || Renderer is null ||
            !Renderer.Present(frame.Surface, frame.Frame.Metadata, viewport, showPointer, systemPointer: true))
            return false;
        first = !Submitted;
        Submitted = true;
        return true;
    }

    // Presentation can race a minimize or detach after the native call.
    // Keep the retained frame pending until its owner accepts the feedback.
    internal void DeferFeedback() => Submitted = false;

    internal readonly record struct Submission(bool Shown, bool First, bool Busy);

    // The caller validates session/display generations before entering and before
    // reporting feedback. Only the primary output advances the frame identity.
    internal Submission Draw(ViewportOptions viewport, bool showPointer, DisplayGpuTarget[] targets,
        bool fresh, bool deferred = false, SharedGpuDisplayMetrics? metrics = null)
    {
        if (Retained is not { } surface || Renderer is not { } renderer)
        {
            UpdateWindows(targets, false);
            return default;
        }
        if (!fresh) UpdateWindows(targets, true);
        else metrics?.BeginFrame(surface, ReceivedAt, targets);
        var before = renderer.Timing;
        bool first = false;
        bool shown = !deferred && Present(viewport, showPointer, out first);
        bool busy = !shown && !deferred && renderer.Timing.Busy > before.Busy;
        if (fresh)
        {
            if (!deferred) metrics?.RecordCanvas(shown, before, renderer.Timing);
            UpdateWindows(targets, true, metrics);
            metrics?.EndFrame();
        }
        return new(shown, first, busy);
    }

    internal void UpdateWindows(DisplayGpuTarget[] targets, bool draw, SharedGpuDisplayMetrics? metrics = null)
        => _windows.Update(targets, draw ? Retained : null, verticalSync, scalingFilter, metrics);

    internal void Reset()
    {
        _windows.Reset();
        ReleaseFrame();
        Renderer?.Dispose();
        Renderer = null;
        _generation = -1;
    }

    public void Dispose() => Reset();
}
