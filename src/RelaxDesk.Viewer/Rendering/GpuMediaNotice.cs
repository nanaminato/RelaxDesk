using RelaxDesk.SharedUI;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace RelaxDesk.Viewer.Rendering;

// The native video HWND sits above the WPF visual tree. The notice needs
// its own owned, input-transparent HWND to appear over the video surface.
internal sealed class GpuMediaNotice : Window
{
    private const int ExtendedStyle = -20;
    private const int Transparent = 0x20;
    private const int NoActivate = 0x08000000;
    private readonly FrameworkElement _viewport;
    private readonly Window _owner;
    private nint _handle;

    public GpuMediaNotice(Window owner, FrameworkElement viewport, string warning)
    {
        Owner = owner;
        _owner = owner;
        _viewport = viewport;
        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = false;
        IsHitTestVisible = false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        FontFamily = Application.Current?.TryFindResource("FluentTextFont") as FontFamily ?? owner.FontFamily;
        FontSize = 13;
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.ForegroundProperty, "ControlText");
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        LocalizedText.Bind(text, "Text", warning);
        var notice = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 9, 14, 9),
            Child = text
        };
        notice.SetResourceReference(Border.BackgroundProperty, "CardSurface");
        notice.SetResourceReference(Border.BorderBrushProperty, "CardBorder");
        Content = notice;
        Loaded += (_, _) => FluentMotion.PlaySlideIn(notice, offsetY: -10, durationMs: 180);
        owner.LocationChanged += OwnerChanged;
        owner.SizeChanged += OwnerChanged;
        owner.Deactivated += OwnerDeactivated;
        SizeChanged += OwnerChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        SetWindowLongPtr(_handle, ExtendedStyle, GetWindowLongPtr(_handle, ExtendedStyle) | Transparent | NoActivate);
        ((HwndSource)PresentationSource.FromVisual(this)).AddHook(HitTest);
        Position();
    }

    private static nint HitTest(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != 0x84) return 0; // WM_NCHITTEST
        handled = true;
        return -1; // HTTRANSPARENT
    }

    private void OwnerChanged(object? sender, EventArgs e) => Position();
    private void OwnerDeactivated(object? sender, EventArgs e) => Hide();

    private void Position()
    {
        if (_handle == 0 || !_viewport.IsVisible || _owner.WindowState == WindowState.Minimized) return;
        MaxWidth = Math.Clamp(_viewport.ActualWidth - 32, 1, 620);
        Point origin = _viewport.PointToScreen(new Point(Math.Max(0, (_viewport.ActualWidth - ActualWidth) / 2), 48));
        SetWindowPos(_handle, 0, (int)Math.Round(origin.X), (int)Math.Round(origin.Y), 0, 0,
            0x0015); // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
    }

    protected override void OnClosed(EventArgs e)
    {
        _owner.LocationChanged -= OwnerChanged;
        _owner.SizeChanged -= OwnerChanged;
        _owner.Deactivated -= OwnerDeactivated;
        SizeChanged -= OwnerChanged;
        _handle = 0;
        base.OnClosed(e);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
