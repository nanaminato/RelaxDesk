using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaxDesk.Core;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    sealed class DisplayWindow(Window window, Border surface, DisplayWindowRegion region)
    {
        public Window Window { get; } = window;
        public Border Surface { get; } = surface;
        public DisplayWindowRegion Region { get; set; } = region;
        public ImageBrush Brush { get; } = new() { ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
        public nint Handle { get; set; }
    }

    readonly List<DisplayWindow> displayWindows = [];
    (BitmapSource Bitmap, long Generation, int? MaximumHeight)? displayWindowFrame;

    bool CanOpenDisplayWindows =>
        displaySession is { Ready: true } current && displayWindowFrame is { } frame &&
        frame.Generation == current.Generation && !gpuViewportActive &&
        DisplayWindowLayout.Calculate(current.Snapshot, frame.MaximumHeight).Length > 1;

    void ToggleDisplayWindows()
    {
        if (displayWindows.Count != 0)
        {
            CloseDisplayWindows();
            RefreshDisplayMenu();
            return;
        }
        if (!CanOpenDisplayWindows || displayWindowFrame is not { } frame || displaySession is not { } current) return;
        foreach (var region in DisplayWindowLayout.Calculate(current.Snapshot, frame.MaximumHeight))
            OpenDisplayWindow(region, frame.Bitmap);
        RefreshDisplayMenu();
    }

    void UpdateDisplayWindows(MediaFrame frame, bool gpu)
    {
        if (gpu || image.Source is not BitmapSource bitmap ||
            displaySession is not { Ready: true } current || current.Generation != frame.DisplayGeneration) return;
        var presentation = (bitmap, frame.DisplayGeneration, videoSettingsSession?.Current.MaximumHeight);
        if (displayWindowFrame == presentation) return;
        if (current.Snapshot.Selected != "all") return;
        displayWindowFrame = presentation;
        if (displayWindows.Count != 0)
        {
            var layout = DisplayWindowLayout.Calculate(current.Snapshot, presentation.Item3);
            foreach (var window in displayWindows.ToArray())
            {
                var region = layout.FirstOrDefault(item => item.DisplayId == window.Region.DisplayId);
                if (region is null)
                {
                    CloseDisplayWindows(clearFrame: true);
                    break;
                }
                window.Region = region;
                SetDisplayWindowBrush(window, bitmap);
            }
        }
        RefreshDisplayMenu();
    }

    void OpenDisplayWindow(DisplayWindowRegion region, BitmapSource bitmap)
    {
        var container = new Grid { Background = Brushes.Black };
        var surface = new Border { Focusable = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        container.Children.Add(surface);
        var window = new Window
        {
            Owner = this, ShowActivated = false, Title = Strings.Format("Viewer.DisplayWindowTitle", region.DisplayId),
            Width = 640, Height = 480, MinWidth = 160, MinHeight = 120,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = Left + 36 * (displayWindows.Count + 1), Top = Top + 36 * (displayWindows.Count + 1),
            Content = container
        };
        var view = new DisplayWindow(window, surface, region);
        surface.Background = view.Brush;
        SetDisplayWindowBrush(view, bitmap);
        InputMethod.SetIsInputMethodEnabled(surface, false);
        container.SizeChanged += (_, _) => Resize();
        window.DpiChanged += (_, _) => Resize();
        window.Deactivated += (_, _) => ReleaseDisplayWindowInputs(view);
        window.Closed += (_, _) =>
        {
            if (Mouse.Captured == view.Surface) Mouse.Capture(null);
            displayWindows.Remove(view);
            RefreshDisplayMenu();
        };
        surface.MouseMove += (_, input) => Move(input, standalone: true);
        surface.MouseDown += (_, input) =>
        {
            if (!Move(input, standalone: false)) return;
            surface.Focus();
            var cleanup = PreparePointerModifiers(surface.IsKeyboardFocusWithin);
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
        displayWindows.Add(view);
        window.Show();
        view.Handle = new WindowInteropHelper(window).Handle;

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

    bool DisplayWindowInputReady(DisplayWindow window) =>
        window.Handle != 0 && GetForegroundWindow() == window.Handle &&
        inputVersion == InputProtocol.Version && inputAuthorized && viewportInputReady &&
        displaySession is { Ready: true } display && display.Generation == window.Region.Generation &&
        session is { IsCancellationRequested: false };

    static bool TryMapDisplayWindowInput(DisplayWindow view, Point point, bool dragging, out int x, out int y)
    {
        var dpi = VisualTreeHelper.GetDpi(view.Surface);
        int width = Math.Max(1, (int)Math.Round(view.Surface.ActualWidth * dpi.DpiScaleX));
        int height = Math.Max(1, (int)Math.Round(view.Surface.ActualHeight * dpi.DpiScaleY));
        var bounds = view.Region.DisplayBounds;
        var layout = new ViewportLayout(0, 0, bounds.Width, bounds.Height, 0, 0, width, height)
        {
            VideoWidth = bounds.Width, VideoHeight = bounds.Height
        };
        return view.Region.TryMapInput(view.Region.Generation, layout, point.X * dpi.DpiScaleX, point.Y * dpi.DpiScaleY,
            dragging, out x, out y);
    }

    void SetDisplayWindowBrush(DisplayWindow window, BitmapSource bitmap)
    {
        var area = window.Region.VideoRegion;
        window.Brush.ImageSource = bitmap;
        window.Brush.Viewbox = new(area.X, area.Y, area.Width, area.Height);
        RenderOptions.SetBitmapScalingMode(window.Surface, (sessionVideoPreferences ?? preferences).ScalingFilter switch
        {
            VideoScalingFilter.NearestNeighbor => BitmapScalingMode.NearestNeighbor,
            VideoScalingFilter.Linear => BitmapScalingMode.Linear,
            _ => BitmapScalingMode.HighQuality
        });
    }

    void ReleaseDisplayWindowInputs(DisplayWindow window)
    {
        if (Mouse.Captured == window.Surface) Mouse.Capture(null);
        ReleaseHeldInputs();
    }

    void CloseDisplayWindows(bool clearFrame = false)
    {
        if (clearFrame) displayWindowFrame = null;
        foreach (var window in displayWindows.ToArray()) window.Window.Close();
    }

    bool FilterDisplayWindowKeyboard(MSG message, ref bool handled)
    {
        var window = displayWindows.FirstOrDefault(view => view.Handle == message.hwnd && view.Window.IsActive);
        if (window is null) return false;
        if (message.message == 0x20E) return HandleHorizontalDisplayWindowWheel(window, message, ref handled);
        if (!window.Surface.IsKeyboardFocusWithin) return false;
        if (HandleConnectionKeys(message, Keyboard.Modifiers, auxiliary: true))
        {
            handled = true;
            return true;
        }
        if (message.message is 0x100 or 0x101 or 0x104 or 0x105)
        {
            int key = (int)message.wParam;
            bool up = message.message is 0x101 or 0x105;
            if (LetWindowsHandleKey(key, message.lParam, up, localWindow: true)) return true;
            if (key == 0xE5) key = (int)ImmGetVirtualKey(message.hwnd);
            if (DisplayWindowInputReady(window) && key is > 0 and < 255 and not 0xE5) SendRawKey(key, message.lParam, up);
            handled = true;
        }
        else if (message.message is 0x102 or 0x103 or 0x106 or 0x107 or 0x286) handled = true;
        return true;
    }

    bool HandleHorizontalDisplayWindowWheel(DisplayWindow view, MSG message, ref bool handled)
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

    void SendDisplayWindowWheel(DisplayWindow view, int vertical, int horizontal)
    {
        view.Surface.Focus();
        var cleanup = PreparePointerModifiers(view.Surface.IsKeyboardFocusWithin);
        try { SendRich(new("wheel", WheelX: horizontal, WheelY: vertical)); }
        finally { cleanup?.Invoke(); }
    }
}
