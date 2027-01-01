using RelaxDesk.Windows.Viewer;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Media;
using RelaxDesk.Viewer.Rendering;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private sealed class DisplayWindow(Window window, Border surface, DisplayWindowRegion region)
    {
        public Window Window { get; } = window;
        public Border Surface { get; } = surface;
        public DisplayWindowRegion Region { get; set; } = region;
        public ImageBrush Brush { get; } = new() { ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
        public nint Handle { get; set; }
        public NativeVideoHost? Native { get; set; }
        public bool Closing { get; set; }
        public Action? FinishClose { get; set; }
        public Packet? IndependentRequest { get; set; }
        public CancellationTokenSource? IndependentStop { get; set; }
        public TaskCompletionSource? IndependentBindingChanged { get; set; }
        public bool IndependentFrame { get; set; }
        public bool IndependentUnavailable { get; set; }
        public bool IndependentOnly { get; init; }
        public int IndependentVideoGeneration { get; set; }
        public int DesiredIndependentGeneration { get; set; }
        public int RebindingIndependentGeneration { get; set; }
        public long IndependentRetiredAt { get; set; }
        public int IndependentRecoveryGeneration { get; set; }
        public bool IndependentBitmapHardwareFailed { get; set; }
        public SemaphoreSlim IndependentRepaint { get; } = new(0, 1);
    }

    private readonly List<DisplayWindow> _displayWindows = [];
    private Action? _updateVideoPause;
    private (BitmapSource? Bitmap, long Generation, int? MaximumHeight, int Width, int Height)? _displayWindowFrame;
    private DisplayGpuTarget[] _displayGpuTargets = [];
    private Action? _displayGpuRepaint;
    private Action<nint, RenderTiming?>? _displayGpuOutputForVerification;
    private Action<string>? _sharedGpuMetricsForVerification;

    private bool CanOpenDisplayWindows => CanOpenSharedDisplayWindows || IndependentOnlyRegions().Length > 1;

    private bool CanOpenSharedDisplayWindows =>
        _displaySession is { Ready: true } current && _displayWindowFrame is { } frame &&
        frame.Generation == current.Generation &&
        DisplayWindowLayout.Calculate(current.Snapshot, frame.MaximumHeight).Length > 1;

    private DisplayWindowRegion[] IndependentOnlyRegions()
    {
        if (_displaySession is not { Ready: true } current || _independentDisplayClient?.DirectControlEndpoint is null)
            return [];
        var state = current.Snapshot;
        if (state.Allowed.Length < 2 || state.Allowed.Contains("all") ||
            DisplayTopology.FitsFrame(DisplayTopology.Union(state.Displays))) return [];
        return DisplayWindowLayout.CalculateIndependent(state, _videoSettingsSession?.Current.MaximumHeight).Take(2).ToArray();
    }

    private void ToggleDisplayWindows()
    {
        if (_displayWindows.Count != 0)
        {
            CloseDisplayWindows();
            RefreshDisplayMenu();
            return;
        }
        var independent = IndependentOnlyRegions();
        if (independent.Length > 1)
        {
            var blank = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
            foreach (var region in independent)
                OpenDisplayWindow(region, _gpuViewportActive ? null : blank, independentOnly: true);
        }
        else
        {
            if (!CanOpenSharedDisplayWindows || _displayWindowFrame is not { } frame || _displaySession is not { } current) return;
            foreach (var region in DisplayWindowLayout.Calculate(current.Snapshot, frame.MaximumHeight))
                OpenDisplayWindow(region, frame.Bitmap);
        }
        RefreshDisplayMenu();
    }

    private void UpdateDisplayWindows(MediaFrame frame, bool gpu)
    {
        if (_displaySession is not { Ready: true } current || current.Generation != frame.DisplayGeneration) return;
        var bitmap = gpu ? null : image.Source as BitmapSource;
        if (!gpu && bitmap is null) return;
        var presentation = (bitmap, frame.DisplayGeneration, _videoSettingsSession?.Current.MaximumHeight, frame.Width, frame.Height);
        if (_displayWindowFrame == presentation) return;
        if (current.Snapshot.Selected != "all") return;
        _displayWindowFrame = presentation;
        if (_displayWindows.Count != 0)
        {
            var layout = DisplayWindowLayout.Calculate(current.Snapshot, presentation.Item3);
            foreach (var window in _displayWindows.Where(view => !view.Closing).ToArray())
            {
                var region = layout.FirstOrDefault(item => item.DisplayId == window.Region.DisplayId);
                if (region is null || (bitmap is null) != (window.Native is not null))
                {
                    CloseDisplayWindows(clearFrame: true);
                    break;
                }
                window.Region = region;
                if (window.Native is { } native) native.SetVideoSize(region.VideoRegion.Width, region.VideoRegion.Height);
                else if (bitmap is not null && !window.IndependentFrame) SetDisplayWindowBrush(window, bitmap);
            }
            PublishDisplayGpuTargets();
        }
        RefreshDisplayMenu();
    }

    private void OpenDisplayWindow(DisplayWindowRegion region, BitmapSource? bitmap, bool independentOnly = false)
    {
        var container = new Grid { Background = Brushes.Black };
        var surface = new Border { Focusable = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        container.Children.Add(surface);
        var window = new Window
        {
            Owner = this, ShowActivated = false, Title = Strings.Format("Viewer.DisplayWindowTitle", region.DisplayId),
            Width = 640, Height = 480, MinWidth = 160, MinHeight = 120,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = Left + 36 * (_displayWindows.Count + 1), Top = Top + 36 * (_displayWindows.Count + 1),
            Content = container
        };
        RelaxDesk.SharedUI.DesktopAppearance.ApplyWindowChrome(window);
        var view = new DisplayWindow(window, surface, region) { IndependentOnly = independentOnly };
        if (bitmap is not null)
        {
            surface.Background = view.Brush;
            SetDisplayWindowBrush(view, bitmap);
        }
        else
        {
            var nativeSurface = new NativeVideoHost
            {
                RichInput = input =>
                {
                    if (!DisplayWindowInputReady(view)) return;
                    if (input.Kind == "move" && !view.IndependentOnly)
                    {
                        var mapped = view.Region.MapNormalizedInput(input.X, input.Y);
                        input = input with { X = mapped.X, Y = mapped.Y };
                    }
                    SendRich(input);
                },
                PointerMove = (x, y) =>
                {
                    if (!DisplayWindowInputReady(view)) return;
                    var mapped = view.IndependentOnly ? (X: x, Y: y) : view.Region.MapNormalizedInput(x, y);
                    SendPointerMove(mapped.X, mapped.Y);
                },
                PreparePointerAction = keepHeld => PrepareDisplayPointerModifiers(view, keepHeld),
                InputFocusLost = ReleaseHeldInputs,
                InputCaptureLost = ReleaseMouseButtons,
                InputBacklogExceeded = () => _session?.Cancel(),
                LetWindowsHandleKey = (key, flags, up) => LetWindowsHandleKey(key, flags, up, localWindow: true),
                RenderInvalidated = () =>
                {
                    if (!view.IndependentOnly) _displayGpuRepaint?.Invoke();
                    else if (view.IndependentRepaint.CurrentCount == 0) view.IndependentRepaint.Release();
                }
            };
            nativeSurface.SetVideoSize(region.VideoRegion.Width, region.VideoRegion.Height);
            view.Native = nativeSurface;
            surface.Child = nativeSurface;
            view.FinishClose = FinishClose;
            window.Closing += (_, args) =>
            {
                if (view.IndependentOnly)
                {
                    if (view.IndependentStop is not { } stop || view.FinishClose is null) return;
                    args.Cancel = true;
                    ReleaseDisplayWindowInputs(view);
                    view.Closing = true;
                    stop.Cancel();
                    return;
                }
                if (_displayGpuRepaint is null || view.FinishClose is null) return;
                args.Cancel = true;
                if (view.Closing) return;
                ReleaseDisplayWindowInputs(view);
                view.Closing = true;
                PublishDisplayGpuTargets();
            };
        }
        InputMethod.SetIsInputMethodEnabled(surface, false);
        container.SizeChanged += (_, _) => Resize();
        window.DpiChanged += (_, _) => Resize();
        window.Deactivated += (_, _) => ReleaseDisplayWindowInputs(view);
        window.Closed += (_, _) =>
        {
            view.IndependentStop?.Cancel();
            if (Mouse.Captured == view.Surface) Mouse.Capture(null);
            _displayWindows.Remove(view);
            _updateVideoPause?.Invoke();
            view.Native?.Dispose();
            PublishDisplayGpuTargets();
            RefreshDisplayMenu();
        };
        surface.MouseMove += (_, input) => Move(input, standalone: true);
        surface.MouseDown += (_, input) =>
        {
            if (!Move(input, standalone: false)) return;
            surface.Focus();
            var cleanup = PrepareDisplayPointerModifiers(view, surface.IsKeyboardFocusWithin);
            try
            {
                if (!Mouse.Capture(surface)) return;
                SendPointerButton(input.ChangedButton, false);
            }
            finally { cleanup?.Invoke(); }
            input.Handled = true;
        };
        surface.MouseUp += (_, input) =>
        {
            if (Move(input, standalone: false)) SendPointerButton(input.ChangedButton, true);
            if (Mouse.Captured == surface && input.LeftButton == MouseButtonState.Released &&
                input.RightButton == MouseButtonState.Released && input.MiddleButton == MouseButtonState.Released &&
                input.XButton1 == MouseButtonState.Released && input.XButton2 == MouseButtonState.Released)
                Mouse.Capture(null);
            input.Handled = true;
        };
        surface.LostMouseCapture += (_, _) => ReleaseMouseButtons();
        surface.MouseWheel += (_, input) =>
        {
            if (Move(input, standalone: false)) SendDisplayWindowWheel(view, input.Delta, 0);
            input.Handled = true;
        };
        _displayWindows.Add(view);
        window.StateChanged += (_, _) => _updateVideoPause?.Invoke();
        window.IsVisibleChanged += (_, _) => _updateVideoPause?.Invoke();
        window.Show();
        view.Handle = new WindowInteropHelper(window).Handle;
        PublishDisplayGpuTargets();
        if (bitmap is not null || independentOnly)
            RequestIndependentDisplay(view, _videoSettingsSession?.Current.Generation ?? 1);

        void FinishClose()
        {
            if (!_displayWindows.Contains(view)) return;
            view.FinishClose = null;
            window.Close();
        }

        void Resize()
        {
            var dpi = VisualTreeHelper.GetDpi(container);
            double scale = Math.Min(container.ActualWidth * dpi.DpiScaleX / region.DisplayBounds.Width,
                container.ActualHeight * dpi.DpiScaleY / region.DisplayBounds.Height);
            surface.Width = region.DisplayBounds.Width * scale / dpi.DpiScaleX;
            surface.Height = region.DisplayBounds.Height * scale / dpi.DpiScaleY;
        }

        bool Move(MouseEventArgs input, bool standalone)
        {
            if (!window.IsActive || !DisplayWindowInputReady(view) ||
                !TryMapDisplayWindowInput(view, input.GetPosition(surface), Mouse.Captured == surface, out int x, out int y))
                return false;
            if (standalone) SendPointerMove(x, y);
            else Send(0, false, x, y);
            return true;
        }
    }

    private bool DisplayWindowInputReady(DisplayWindow window) =>
        !window.Closing &&
        (!window.IndependentOnly || window.IndependentFrame && window.IndependentVideoGeneration == CurrentIndependentVideoGeneration) &&
        window.Handle != 0 && GetForegroundWindow() == window.Handle &&
        _inputVersion == InputProtocol.Version && _inputAuthorized && _viewportInputReady &&
        _displaySession is { Ready: true } display && display.Generation == window.Region.Generation &&
        _session is { IsCancellationRequested: false };

    private Action? PrepareDisplayPointerModifiers(DisplayWindow view, bool keepHeld) =>
        DisplayWindowInputReady(view) ? SynchronizePointerModifiers(keepHeld) : null;

    private static bool TryMapDisplayWindowInput(DisplayWindow view, Point point, bool dragging, out int x, out int y)
    {
        var dpi = VisualTreeHelper.GetDpi(view.Surface);
        int width = Math.Max(1, (int)Math.Round(view.Surface.ActualWidth * dpi.DpiScaleX));
        int height = Math.Max(1, (int)Math.Round(view.Surface.ActualHeight * dpi.DpiScaleY));
        var bounds = view.Region.DisplayBounds;
        var layout = new ViewportLayout(0, 0, bounds.Width, bounds.Height, 0, 0, width, height)
        {
            VideoWidth = bounds.Width, VideoHeight = bounds.Height
        };
        if (view.IndependentOnly)
            return layout.TryNormalize(point.X * dpi.DpiScaleX, point.Y * dpi.DpiScaleY, dragging, out x, out y);
        return view.Region.TryMapInput(view.Region.Generation, layout, point.X * dpi.DpiScaleX, point.Y * dpi.DpiScaleY,
            dragging, out x, out y);
    }

    private void SetDisplayWindowBrush(DisplayWindow window, BitmapSource bitmap)
    {
        var area = window.Region.VideoRegion;
        window.Brush.ImageSource = bitmap;
        window.Brush.Viewbox = new(area.X, area.Y, area.Width, area.Height);
        RenderOptions.SetBitmapScalingMode(window.Surface, (_sessionVideoPreferences ?? _preferences).ScalingFilter switch
        {
            VideoScalingFilter.NearestNeighbor => BitmapScalingMode.NearestNeighbor,
            VideoScalingFilter.Linear => BitmapScalingMode.Linear,
            _ => BitmapScalingMode.HighQuality
        });
    }

    private void ReleaseDisplayWindowInputs(DisplayWindow window)
    {
        if (Mouse.Captured == window.Surface) Mouse.Capture(null);
        window.Native?.ReleaseInputCapture();
        ReleaseHeldInputs();
    }

    private void CloseDisplayWindows(bool clearFrame = false)
    {
        if (clearFrame) _displayWindowFrame = null;
        foreach (var window in _displayWindows.ToArray()) window.Window.Close();
    }

    private void PublishDisplayGpuTargets()
    {
        var frame = _displayWindowFrame;
        var targets = _displayWindows.Where(view => !view.IndependentOnly && view.Native is { Handle: not 0 } && view.FinishClose is not null)
            .Select(view => new DisplayGpuTarget(view.Native!.Handle, view.Region, frame?.Width ?? 0, frame?.Height ?? 0,
                view.Closing, view.FinishClose!)).ToArray();
        Volatile.Write(ref _displayGpuTargets, targets);
        _displayGpuRepaint?.Invoke();
    }

    private bool FilterDisplayWindowKeyboard(MSG message, ref bool handled)
    {
        var window = _displayWindows.FirstOrDefault(view => view.Window.IsActive &&
            (view.Handle == message.hwnd || view.Native?.Handle == message.hwnd));
        if (window is null) return false;
        if (window.Native is { } nativeSurface)
        {
            if (nativeSurface.OwnsKeyboard && HandleConnectionKeys(message, Keyboard.Modifiers, auxiliary: true))
            {
                handled = true;
                return true;
            }
            return false;
        }
        if (message.message == 0x20E) return HandleHorizontalDisplayWindowWheel(window, message, ref handled);
        if (!window.Surface.IsKeyboardFocusWithin) return false;
        if (HandleConnectionKeys(message, Keyboard.Modifiers, auxiliary: true))
        {
            handled = true;
            return true;
        }
        switch (message.message)
        {
            case 0x100 or 0x101 or 0x104 or 0x105:
            {
                int key = (int)message.wParam;
                bool up = message.message is 0x101 or 0x105;
                if (LetWindowsHandleKey(key, message.lParam, up, localWindow: true)) return true;
                if (key == 0xE5) key = (int)ImmGetVirtualKey(message.hwnd);
                if (DisplayWindowInputReady(window) && key is > 0 and < 255 and not 0xE5) SendRawKey(key, message.lParam, up);
                handled = true;
                break;
            }
            case 0x102 or 0x103 or 0x106 or 0x107 or 0x286:
                handled = true;
                break;
        }
        return true;
    }

    private bool HandleHorizontalDisplayWindowWheel(DisplayWindow view, MSG message, ref bool handled)
    {
        int delta = (short)((long)message.wParam >> 16);
        var position = new Point((short)((long)message.lParam & 65535), (short)((long)message.lParam >> 16));
        if (delta == 0 || !DisplayWindowInputReady(view) ||
            !TryMapDisplayWindowInput(view, view.Surface.PointFromScreen(position), Mouse.Captured == view.Surface, out int x, out int y))
            return true;
        Send(0, false, x, y);
        SendDisplayWindowWheel(view, 0, delta);
        handled = true;
        return true;
    }

    private void SendDisplayWindowWheel(DisplayWindow view, int vertical, int horizontal)
    {
        view.Surface.Focus();
        var cleanup = PrepareDisplayPointerModifiers(view, view.Surface.IsKeyboardFocusWithin);
        try { SendRich(new("wheel", WheelX: horizontal, WheelY: vertical)); }
        finally { cleanup?.Invoke(); }
    }
}
