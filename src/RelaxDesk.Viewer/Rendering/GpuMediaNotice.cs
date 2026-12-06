using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using RelaxDesk.SharedUI;

namespace RelaxDesk.Viewer;

// The native video HWND sits above the WPF visual tree. The notice needs
// its own owned, input-transparent HWND to appear over the video surface.
internal sealed class GpuMediaNotice : Window
{
    const int ExtendedStyle = -20;
    const int Transparent = 0x20;
    const int NoActivate = 0x08000000;
    readonly FrameworkElement viewport;
    readonly Window owner;
    nint handle;

    public GpuMediaNotice(Window owner, FrameworkElement viewport, string warning)
    {
        Owner = owner;
        this.owner = owner;
        this.viewport = viewport;
        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = false;
        IsHitTestVisible = false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        SizeToContent = SizeToContent.WidthAndHeight;
        var text = new TextBlock { Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        LocalizedText.Bind(text, "Text", warning);
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x17, 0x27, 0x40)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            Child = text
        };
        owner.LocationChanged += OwnerChanged;
        owner.SizeChanged += OwnerChanged;
        owner.Deactivated += OwnerDeactivated;
        SizeChanged += OwnerChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        handle = new WindowInteropHelper(this).Handle;
        SetWindowLongPtr(handle, ExtendedStyle, GetWindowLongPtr(handle, ExtendedStyle) | Transparent | NoActivate);
        ((HwndSource)PresentationSource.FromVisual(this)).AddHook(HitTest);
        Position();
    }

    static nint HitTest(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != 0x84) return 0; // WM_NCHITTEST
        handled = true;
        return -1; // HTTRANSPARENT
    }

    void OwnerChanged(object? sender, EventArgs e) => Position();
    void OwnerDeactivated(object? sender, EventArgs e) => Hide();

    void Position()
    {
        if (handle == 0 || !viewport.IsVisible || owner.WindowState == WindowState.Minimized) return;
        MaxWidth = Math.Clamp(viewport.ActualWidth - 32, 1, 620);
        Point origin = viewport.PointToScreen(new Point(Math.Max(0, (viewport.ActualWidth - ActualWidth) / 2), 42));
        SetWindowPos(handle, 0, (int)Math.Round(origin.X), (int)Math.Round(origin.Y), 0, 0,
            0x0015); // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
    }

    protected override void OnClosed(EventArgs e)
    {
        owner.LocationChanged -= OwnerChanged;
        owner.SizeChanged -= OwnerChanged;
        owner.Deactivated -= OwnerDeactivated;
        SizeChanged -= OwnerChanged;
        handle = 0;
        base.OnClosed(e);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
