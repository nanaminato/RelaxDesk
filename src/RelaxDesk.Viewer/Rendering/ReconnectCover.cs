using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaxDesk.SharedUI;

namespace RelaxDesk.Viewer.Rendering;

// An owned window also covers the D3D child HWND. Never capture the local desktop:
// other applications can overlap the Viewer, including authentication prompts.
internal sealed class ReconnectCover : Window
{
    private readonly FrameworkElement _viewport;
    private readonly Window _viewer;
    private readonly Image _still;
    private readonly Action _cancel;
    private bool _dismissed;
    internal Button CancelButton { get; }
    internal bool HasFrame => _still.Source is not null;

    internal ReconnectCover(Window viewer, FrameworkElement viewport, BitmapSource? frame, Action cancel)
    {
        _viewer = viewer;
        _viewport = viewport;
        _cancel = cancel;
        Owner = viewer;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowActivated = false;
        ShowInTaskbar = false;
        AllowsTransparency = true;
        Background = Brushes.Black;
        Width = Math.Max(1, viewport.ActualWidth);
        Height = Math.Max(1, viewport.ActualHeight);

        _still = new Image { Source = frame, Stretch = Stretch.Uniform, Opacity = .52 };
        var label = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 16, FontWeight = FontWeights.SemiBold };
        label.SetResourceReference(TextBlock.ForegroundProperty, "ControlText");
        LocalizedText.Bind(label, "Text", "Viewer.Reconnecting");
        CancelButton = new Button { HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(16, 5, 16, 5) };
        LocalizedText.Bind(CancelButton, "Content", "Viewer.CancelConnection");
        CancelButton.Click += (_, _) => _cancel();
        var card = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(10), Padding = new Thickness(24, 20, 24, 18),
            Child = new StackPanel
            {
                Children =
                {
                    label,
                    new ProgressBar { IsIndeterminate = true, Height = 3, Margin = new Thickness(0, 15, 0, 18) },
                    CancelButton
                }
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardSurface");
        Content = new Grid { Children = { _still, card } };
        SourceInitialized += Align;
        ContentRendered += Align;
        viewer.LocationChanged += Align;
        viewer.StateChanged += Align;
        viewport.SizeChanged += Align;
        Closed += (_, _) =>
        {
            viewer.LocationChanged -= Align;
            viewer.StateChanged -= Align;
            viewport.SizeChanged -= Align;
            ClearFrame();
            if (!_dismissed) _cancel();
        };
    }

    internal void ClearFrame() => _still.Source = null;

    internal void Dismiss()
    {
        _dismissed = true;
        ClearFrame();
        if (IsLoaded) Close();
    }

    private void Align(object? sender, EventArgs args)
    {
        if (_viewer.WindowState == WindowState.Minimized || PresentationSource.FromVisual(_viewport) is null) return;
        var origin = _viewport.PointToScreen(new Point());
        var end = _viewport.PointToScreen(new Point(_viewport.ActualWidth, _viewport.ActualHeight));
        const uint noActivateOrReorder = 0x0010 | 0x0004;
        SetWindowPos(new WindowInteropHelper(this).Handle, 0, (int)origin.X, (int)origin.Y,
            Math.Max(1, (int)(end.X - origin.X)), Math.Max(1, (int)(end.Y - origin.Y)), noActivateOrReorder);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
