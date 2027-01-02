using System.Diagnostics;
using RelaxDesk.Core.Connection;
using Avalonia;
using Avalonia.Controls;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

// A shared canvas has one decoder. Each window owns only an HWND and a crop.
internal sealed class DisplayWindows(Window owner, DesktopAttempt attempt, bool interactive = true,
    Func<bool>? remoteShortcuts = null, Action? focusToolbar = null)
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
        .Where(view => !view.Retired && (view.Target is { Closing: false } || view.Stream is { IsCancellationRequested: false }))
        .ToDictionary(view => view.Region.DisplayId,
            view => new Layout(view.Position, view.Size, view.Window.WindowState));

    private sealed class View(Window window, VideoHost video, DisplayWindowRegion region)
    {
        internal readonly Window Window = window;
        internal readonly VideoHost Video = video;
        internal DisplayWindowRegion Region = region;
        internal DisplayGpuTarget? Target;
        internal CancellationTokenSource? Stream;
        internal Task? Worker;
        internal Func<RemoteInput, bool>? Send;
        internal DisplayDecodePath Path;
        internal bool AcceptsInput => Ready && !Retired && !Paused && Window.IsVisible &&
            Window.WindowState != WindowState.Minimized;
        internal bool Paused;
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
    internal Func<RemoteInput, bool>? IndependentInput(int index) => _views[index].Send;
    internal int PresentedOn(DisplayDecodePath path) => _views.Count(view => view.Ready && view.Path == path);
    internal int Presented => _views.Count(view => view.Ready);
    internal DisplayGpuTarget Target(int index) =>
        _views[index].Target ?? throw new InvalidOperationException("Window not attached");

    internal void TrackVisibility()
    {
        owner.PropertyChanged += VisibilityChanged;
        UpdateVisibility();
    }

    private void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty) UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        if (_ended) return;
        bool visible = owner.WindowState != WindowState.Minimized;
        foreach (var view in _views)
        {
            bool minimized = view.Window.WindowState == WindowState.Minimized;
            if (view.Target is { Closing: false } && view.Window.IsVisible && !minimized) visible = true;
            if (view.Stream is not { IsCancellationRequested: false } || !view.Ready || minimized == view.Paused) continue;
            view.Paused = minimized;
            attempt.SetDisplayPaused(view.Region, minimized);
        }
        attempt.SetVisible(visible);
    }

    internal Window DisplayWindow(int index) => _views[index].Window;

    internal void Open(DisplaySessionInfo state, IReadOnlyDictionary<string, Layout>? restore = null)
    {
        if (_ended) return;
        var regions = attempt.Regions(state);
        bool independent = attempt.IsIndependentLayout(state);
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
            SessionWindow.ConfigureSessionPresentation(window, () => !_ended && !view.Retired);
            window.PropertyChanged += VisibilityChanged;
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
            window.Opened += (_, _) => Attach(view, independent ? state : null);
            window.Show(owner);
            view.RememberBounds();
            if (layout is not null) window.WindowState = layout.State;
            UpdateVisibility();
        }
    }

    private void Attach(View view, DisplaySessionInfo? independent)
    {
        if (_ended || view.Retired) return;
        var surface = view.Video.Surface;
        nint hwnd = surface.Handle;
        if (hwnd == 0) { Finish(view); return; }
        long generation = surface.Generation;
        var region = view.Region;
        attempt.AddCursorTarget(surface);
        surface.SetVideoSize(region.VideoRegion.Width, region.VideoRegion.Height);
        surface.LetWindowsHandleKey = new ShortcutRouting(remoteShortcuts ?? (() => false)).IsLocal;
        surface.InputFocusLost = attempt.Release;
        surface.InputCaptureLost = attempt.ReleaseButtons;
        surface.RenderInvalidated = attempt.Redraw;
        surface.InputBacklogExceeded = attempt.Stop;
        view.Video.ToggleFullscreen = () =>
        {
            if (!view.Retired && view.Ready)
                view.Window.WindowState = view.Window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
        };
        view.Video.FocusToolbar = () =>
        {
            if (_ended) return;
            owner.Activate();
            focusToolbar?.Invoke();
        };
        view.Window.Deactivated += (_, _) =>
        {
            if (!view.Ready || view.Retired) return;
            surface.ReleaseInputCapture();
            attempt.Release();
        };
        if (independent is not null)
        {
            view.Stream = new();
            view.Worker = RunIndependent(view, independent, hwnd, generation, view.Stream);
            return;
        }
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
        surface.PreparePointerAction = keepHeld => view.AcceptsInput && view.Window.IsActive ?
            attempt.PreparePointerModifiers(keepHeld) : null;
        surface.PointerMove = (x, y) =>
        {
            if (view.AcceptsInput && view.Window.IsActive && view.Target is { Closing: false } target)
                attempt.TryWindowInput(target, new("move", X: x, Y: y), standaloneMove: true);
        };
        surface.RichInput = input =>
        {
            if (view.AcceptsInput && view.Window.IsActive && view.Target is { Closing: false } target) attempt.TryWindowInput(target, input);
        };
        Publish();
    }

    private async Task RunIndependent(View view, DisplaySessionInfo state, nint hwnd, long generation,
        CancellationTokenSource stop)
    {
        var surface = view.Video.Surface;
        using var redraw = new SemaphoreSlim(0, 1);
        surface.RenderInvalidated = () => { if (redraw.CurrentCount == 0) redraw.Release(); };
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, attempt.Token);
            var token = lifetime.Token;
            var recoveryWindow = TimeSpan.FromSeconds(5);
            bool retried = false;
            view.Path = attempt.SoftwareOnly ? DisplayDecodePath.SoftwareBitmap :
                attempt.BitmapDisplay ? DisplayDecodePath.HardwareBitmap : DisplayDecodePath.Gpu;
            while (!token.IsCancellationRequested && surface.Matches(hwnd, generation))
            {
                var quality = attempt.CurrentQuality?.Generation;
                Exception? interrupted = null;
                bool fallback = false;
                long firstPresentation = 0;
                using var binding = CancellationTokenSource.CreateLinkedTokenSource(token);
                try
                {
                    await attempt.RenderDisplay(state, view.Region, hwnd, view.Path, () => surface.Matches(hwnd, generation),
                        redraw, send =>
                        {
                            if (view.Retired || binding.IsCancellationRequested || !surface.Matches(hwnd, generation)) return;
                            firstPresentation = Stopwatch.GetTimestamp();
                            view.Ready = true;
                            bool Route(RemoteInput input) => view.AcceptsInput && !binding.IsCancellationRequested &&
                                (!interactive || view.Window.IsActive) && send(input);
                            view.Send = Route;
                            UpdateVisibility();
                            if (!interactive) return;
                            surface.PreparePointerAction = keepHeld => view.AcceptsInput && view.Window.IsActive ?
                                attempt.PreparePointerModifiers(keepHeld, Route) : null;
                            surface.RichInput = input => Route(input);
                            surface.PointerMove = (x, y) => Route(new("move", X: x, Y: y));
                        }, binding.Token);
                }
                catch (Exception error) when (!token.IsCancellationRequested && view.Path != DisplayDecodePath.SoftwareBitmap &&
                    error is System.Runtime.InteropServices.ExternalException or NotSupportedException or
                        DllNotFoundException or EntryPointNotFoundException)
                {
                    // Retire the old decoder and request a new keyframe on a fresh attachment.
                    view.Path = view.Path == DisplayDecodePath.Gpu ?
                        DisplayDecodePath.HardwareBitmap : DisplayDecodePath.SoftwareBitmap;
                    fallback = true;
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    (ConnectionRecovery.IsTransient(error) || error is TimeoutException or OperationCanceledException))
                {
                    interrupted = error;
                }
                finally
                {
                    binding.Cancel();
                    if (view.Ready && view.Window.IsActive) attempt.Release();
                    view.Ready = false;
                    view.Paused = false;
                    view.Send = null;
                    surface.RichInput = null;
                    surface.PointerMove = null;
                    surface.PreparePointerAction = null;
                    surface.ReleaseInputCapture();
                }
                if (!surface.Matches(hwnd, generation) || !attempt.IsPresented(state.Generation)) break;
                // The Host retires its streams when it applies new settings. Its EOF can
                // arrive before the main decoder submits the first frame at the new size.
                var waiting = Stopwatch.GetTimestamp();
                await Task.Delay(250, token);
                while (!attempt.QualityReady && Stopwatch.GetElapsedTime(waiting) < recoveryWindow)
                    await Task.Delay(40, token);
                if (!attempt.IsPresented(state.Generation) || !attempt.QualityReady) break;
                if (quality != attempt.CurrentQuality?.Generation)
                {
                    var next = attempt.Regions(state).FirstOrDefault(item => item.DisplayId == view.Region.DisplayId);
                    if (next is null) break;
                    view.Region = next;
                    surface.SetVideoSize(next.VideoRegion.Width, next.VideoRegion.Height);
                    retried = false;
                    continue;
                }
                if (fallback) continue;
                if (interrupted is null) break;
                // A stable replacement earns a new recovery window.
                if (retried && (firstPresentation == 0 || Stopwatch.GetElapsedTime(firstPresentation) < recoveryWindow))
                    throw new IOException("Independent display recovery exhausted", interrupted);
                retried = true;
                RecoveryAttempts++;
            }
        }
        catch (Exception) when (stop.IsCancellationRequested || attempt.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            LastStreamError = error;
        }
        finally
        {
            surface.RenderInvalidated = null;
            view.Stream = null;
            stop.Dispose();
            Finish(view);
        }
    }

    internal int RecoveryAttempts { get; private set; }
    internal Exception? LastStreamError { get; private set; }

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
        if (view.Stream is { } stream)
        {
            view.Window.Hide();
            stream.Cancel();
            return;
        }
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
        view.Window.PropertyChanged -= VisibilityChanged;
        _views.Remove(view);
        UpdateVisibility();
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
    internal async Task End()
    {
        _ended = true;
        owner.PropertyChanged -= VisibilityChanged;
        foreach (var view in _views.ToArray())
        {
            Retire(view);
            if (view.Worker is { } worker) await worker;
            Finish(view);
        }
    }
}
