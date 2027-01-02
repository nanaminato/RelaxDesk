using Avalonia;
using Avalonia.Controls;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

// A shared canvas has one decoder. Each window owns only an HWND and a crop.
internal sealed class DisplayWindows(Window owner, DesktopAttempt attempt, bool interactive = true)
{
    internal sealed record Layout(PixelPoint Position, Size Size, WindowState State);

    internal static Layout InitialLayout(PixelPoint origin, PixelRect area, double scale, int index, int count)
    {
        // WPF requests a 640 x 480 outer window. Avalonia sizes the client area.
        var size = new Size(Math.Clamp(Math.Floor(area.Width / scale) - 16, 144, 624),
            Math.Clamp(Math.Floor(area.Height / scale) - 39, 81, 441));
        int spareX = Math.Max(0, area.Width - (int)Math.Ceiling((size.Width + 16) * scale));
        int spareY = Math.Max(0, area.Height - (int)Math.Ceiling((size.Height + 39) * scale));
        int offset = (int)Math.Round(36 * scale);
        int Place(int start, int minimum, int spare)
        {
            int step = Math.Min(offset, spare / Math.Max(1, count - 1));
            return Math.Clamp(start + offset, minimum, minimum + spare - step * (count - 1)) + step * index;
        }
        return new Layout(new PixelPoint(Place(origin.X, area.X, spareX), Place(origin.Y, area.Y, spareY)),
            size, WindowState.Normal);
    }

    internal Dictionary<string, Layout> SaveLayout() => _views
        .Where(view => !view.Retired && view.Target is { Closing: false })
        .ToDictionary(view => view.Region.DisplayId,
            view => new Layout(view.Position, view.Size, view.Window.WindowState));

    private sealed class View(Window window, VideoHost video, DisplayWindowRegion region)
    {
        internal readonly Window Window = window;
        internal readonly VideoHost Video = video;
        internal readonly DisplayWindowRegion Region = region;
        internal DisplayGpuTarget? Target;
        internal bool Ready;
        internal bool Retired;
        internal PixelPoint Position = window.Position;
        internal Size Size = new(window.Width, window.Height);
        internal void RememberBounds()
        {
            if (Window.WindowState != WindowState.Normal || !Window.IsVisible) return;
            Position = Window.Position;
            Size = Window.ClientSize;
        }
    }

    private readonly List<View> _views = [];
    private bool _ended;
    internal Action? CountChanged { get; set; }
    internal int Count => _views.Count;
    internal int Presented => _views.Count(view => view.Ready);
    internal DisplayGpuTarget Target(int index) =>
        _views[index].Target ?? throw new InvalidOperationException("Window not attached");

    internal void Open(DisplaySessionInfo state, IReadOnlyDictionary<string, Layout>? restore = null)
    {
        if (_ended) return;
        var regions = attempt.Regions(state);
        if (regions.Length < 2) return;
        var screen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
        for (int index = 0; index < regions.Length; index++)
        {
            var region = regions[index];
            var layout = restore?.GetValueOrDefault(region.DisplayId);
            if (restore is not null && layout is null) continue;
            var existing = _views.Find(view => view.Region == region);
            if (existing is not null)
            {
                if (existing.Target is { Closing: false }) existing.Window.Activate();
                continue;
            }
            var video = new VideoHost();
            if (screen is not null && (layout is null || owner.Screens.ScreenFromPoint(layout.Position) is null))
            {
                var initial = InitialLayout(owner.Position, screen.WorkingArea, screen.Scaling, index, regions.Length);
                layout = layout is null ? initial : layout with { Position = initial.Position };
            }
            var window = new Window
            {
                Title = Strings.Format("Viewer.DisplayWindowTitle", region.DisplayId),
                Content = video, ShowActivated = false,
                Width = layout?.Size.Width ?? 624, Height = layout?.Size.Height ?? 441,
                MinWidth = 144, MinHeight = 81,
                WindowStartupLocation = layout is null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.Manual
            };
            if (layout is not null) window.Position = layout.Position;
            var view = new View(window, video, region);
            window.PositionChanged += (_, _) => view.RememberBounds();
            window.SizeChanged += (_, _) => view.RememberBounds();
            _views.Add(view);
            CountChanged?.Invoke();
            window.Closing += (_, e) =>
            {
                if (view.Retired) return;
                e.Cancel = true;
                Retire(view);
            };
            window.Opened += (_, _) => Attach(view);
            window.Show(owner);
            view.RememberBounds();
            if (layout is not null) window.WindowState = layout.State;
        }
    }

    private void Attach(View view)
    {
        if (_ended || view.Retired) return;
        var surface = view.Video.Surface;
        nint hwnd = surface.Handle;
        if (hwnd == 0) { Finish(view); return; }
        long generation = surface.Generation;
        var region = view.Region;
        attempt.AddCursorTarget(surface);
        surface.SetVideoSize(region.VideoRegion.Width, region.VideoRegion.Height);
        surface.LetWindowsHandleKey = new ShortcutRouting(() => false).IsLocal;
        surface.InputFocusLost = attempt.Release;
        surface.InputCaptureLost = attempt.ReleaseButtons;
        surface.RenderInvalidated = attempt.Redraw;
        surface.InputBacklogExceeded = attempt.Stop;
        view.Video.ToggleFullscreen = () =>
        {
            if (!view.Retired && view.Target is { Closing: false })
                view.Window.WindowState = view.Window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
        };
        view.Video.FocusToolbar = () => { if (!_ended) owner.Activate(); };
        view.Window.Deactivated += (_, _) =>
        {
            if (!view.Ready || view.Retired) return;
            surface.ReleaseInputCapture();
            attempt.Release();
        };
        view.Target = attempt.CreateTarget(hwnd, region, () => Finish(view), () => surface.Matches(hwnd, generation),
            () =>
            {
                if (!view.Retired && view.Target is { Closing: false } && surface.Matches(hwnd, generation))
                    view.Ready = true;
            });
        if (!interactive)
        {
            Publish();
            return;
        }
        surface.PreparePointerAction = keepHeld => view.Ready && view.Window.IsActive ?
            attempt.PreparePointerModifiers(keepHeld) : null;
        surface.PointerMove = (x, y) =>
        {
            if (view.Ready && view.Target is { Closing: false } target)
                attempt.TryWindowInput(target, new("move", X: x, Y: y), standaloneMove: true);
        };
        surface.RichInput = input =>
        {
            if (view.Ready && view.Target is { Closing: false } target) attempt.TryWindowInput(target, input);
        };
        Publish();
    }

    private void Publish()
    {
        if (!_ended) attempt.SetTargets(_views.Select(view => view.Target).OfType<DisplayGpuTarget>().ToArray());
    }

    private void Retire(View view)
    {
        if (view.Retired || view.Target?.Closing == true) return;
        view.Ready = false;
        var surface = view.Video.Surface;
        surface.RichInput = null;
        surface.PointerMove = null;
        surface.PreparePointerAction = null;
        surface.InputFocusLost = surface.InputCaptureLost = surface.InputBacklogExceeded = surface.RenderInvalidated = null;
        surface.ReleaseInputCapture();
        attempt.Release();
        if (view.Target is null) { Finish(view); return; }
        view.Target = view.Target with { Closing = true };
        view.Window.Hide();
        Publish();
    }

    private void Finish(View view)
    {
        if (view.Retired) return;
        view.Retired = true;
        attempt.RemoveCursorTarget(view.Video.Surface);
        _views.Remove(view);
        CountChanged?.Invoke();
        Publish();
        view.Window.Content = null;
        view.Window.Close();
    }

    internal void CloseAll()
    {
        foreach (var view in _views.ToArray()) Retire(view);
    }

    // Called only once the session worker has joined and disposed all outputs.
    internal void End()
    {
        _ended = true;
        foreach (var view in _views.ToArray())
        {
            Retire(view);
            Finish(view);
        }
    }
}
