using RelaxDesk.Core.Media;

namespace RelaxDesk.Core.Display;

public sealed record DisplayWindowRegion(string DisplayId, long Generation, DisplayBounds DesktopBounds,
    DisplayBounds DisplayBounds, DisplayBounds VideoRegion)
{
    public bool TryMapInput(long generation, ViewportLayout viewport, double x, double y, bool dragging,
        out int normalizedX, out int normalizedY)
    {
        normalizedX = normalizedY = 0;
        if (generation != Generation || viewport.VideoWidth != DisplayBounds.Width ||
            viewport.VideoHeight != DisplayBounds.Height ||
            !viewport.TryNormalize(x, y, dragging, out int localX, out int localY))
            return false;
        (normalizedX, normalizedY) = MapNormalizedInput(localX, localY);
        return true;
    }

    public (int X, int Y) MapNormalizedInput(int localX, int localY) =>
        (ToDesktopAxis(localX, DisplayBounds.X - DesktopBounds.X, DisplayBounds.Width, DesktopBounds.Width),
         ToDesktopAxis(localY, DisplayBounds.Y - DesktopBounds.Y, DisplayBounds.Height, DesktopBounds.Height));

    private static int ToDesktopAxis(int local, int offset, int displaySize, int desktopSize)
    {
        long pixel = offset + (local * (long)(displaySize - 1) + 32767) / 65535;
        int span = Math.Max(1, desktopSize - 1);
        return (int)((pixel * 65535 + span / 2) / span);
    }
}

public static class DisplayWindowLayout
{
    // The desktop union is a coordinate space. Each authorized display has its own frame budget.
    public static DisplayWindowRegion[] CalculateIndependent(DisplaySessionInfo session, int? maximumVideoHeight = null)
    {
        var state = DisplayProtocol.Validate(session, allowUnavailable: true);
        if (state.Unavailable) return [];
        var desktop = DisplayTopology.Union(state.Displays);
        var windows = new List<DisplayWindowRegion>();
        foreach (var display in state.Displays)
        {
            if (!state.Allowed.Contains(display.Id, StringComparer.Ordinal)) continue;
            var bounds = display.Bounds;
            if (windows.Any(window => Overlaps(window.DisplayBounds, bounds))) return [];
            var (width, height) = maximumVideoHeight is null ? (bounds.Width, bounds.Height) :
                VideoSettingsProtocol.EncodedSize(bounds.Width, bounds.Height, maximumVideoHeight);
            windows.Add(new(display.Id, state.Generation, desktop, bounds, new(0, 0, width, height)));
        }
        return windows.ToArray();
    }

    // Each window projects a portion of the same authorized, presented frame.
    public static DisplayWindowRegion[] Calculate(DisplaySessionInfo session, int? maximumVideoHeight = null)
    {
        var state = DisplayProtocol.Validate(session, allowUnavailable: true);
        if (state.Unavailable || state.Selected != "all") return [];
        var desktop = DisplayTopology.Select(state.Displays, "all");
        var (videoWidth, videoHeight) = maximumVideoHeight is null ? (desktop.Width, desktop.Height) :
            VideoSettingsProtocol.EncodedSize(desktop.Width, desktop.Height, maximumVideoHeight);
        var windows = new List<DisplayWindowRegion>();
        foreach (var display in state.Displays)
        {
            var bounds = display.Bounds;
            if (!state.Allowed.Contains(display.Id, StringComparer.Ordinal) ||
                windows.Any(window => Overlaps(window.DisplayBounds, bounds))) return [];
            int x = Edge(bounds.X - desktop.X, desktop.Width, videoWidth);
            int y = Edge(bounds.Y - desktop.Y, desktop.Height, videoHeight);
            int right = Edge(bounds.Right - desktop.X, desktop.Width, videoWidth);
            int bottom = Edge(bounds.Bottom - desktop.Y, desktop.Height, videoHeight);
            if (right <= x || bottom <= y) return [];
            windows.Add(new(display.Id, state.Generation, desktop, bounds, new(x, y, right - x, bottom - y)));
        }
        return windows.ToArray();
    }

    private static int Edge(long pixel, int fullSize, int encodedSize) =>
        (int)((pixel * encodedSize + fullSize / 2) / fullSize);

    private static bool Overlaps(DisplayBounds a, DisplayBounds b) =>
        a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;
}
