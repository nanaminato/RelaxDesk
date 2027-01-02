using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Viewer;
using System.Runtime.InteropServices;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly Popup _reconnect = new() { Placement = PlacementMode.Center, IsLightDismissEnabled = false };
    private TextBlock? _reconnectDetail;
    private Bitmap? _still;

    private void SizeReconnect()
    {
        if (_reconnect.Child is null) return;
        _reconnect.Width = Math.Max(1, _canvas.Bounds.Width);
        _reconnect.Height = Math.Max(1, _canvas.Bounds.Height);
    }

    private void BeginReconnect(bool signingIn, DesktopAttempt.Still? frame, string? detail = null)
    {
        if (!_toolbarActive || !IsVisible || _closing) return;
        _reconnectDetail ??= new TextBlock
        {
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 12.5,
            Margin = new(0, 6, 0, 0)
        };
        _reconnectDetail.Foreground = Brush.Parse(_palette.Secondary);
        _reconnectDetail.Text = detail ?? "";
        _reconnectDetail.IsVisible = !string.IsNullOrEmpty(detail);
        if (_reconnect.Child is not null)
        {
            _reconnect.IsOpen = true;
            return;
        }
        _sessionMenu.Hide();
        _chrome.IsEnabled = false;
        _textWindow?.Close();
        if (!signingIn && frame is not null)
        {
            var pinned = GCHandle.Alloc(frame.Pixels, GCHandleType.Pinned);
            try
            {
                _still = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, pinned.AddrOfPinnedObject(),
                    new PixelSize(frame.Width, frame.Height), new Vector(96, 96), frame.Width * 4);
            }
            finally { pinned.Free(); }
        }
        var cancel = new Button
        {
            Content = Strings.Get("Viewer.CancelConnection"), HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new(16, 5)
        };
        cancel.Click += (_, _) => Disconnect();
        var card = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 280, MaxWidth = 420, Margin = new(24), CornerRadius = new(10), Padding = new(24, 20, 24, 18),
            Background = Brush.Parse(_palette.Surface), BorderBrush = Brush.Parse(_palette.Border), BorderThickness = new(1),
            Child = new StackPanel { Children =
            {
                new TextBlock { Text = Strings.Get(signingIn ? "Viewer.WaitingForDesktop" : "Viewer.Reconnecting"),
                    TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 16,
                    FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse(_palette.Text) },
                _reconnectDetail,
                new ProgressBar { IsIndeterminate = true, Height = 4, Margin = new(0, 15, 0, 18) },
                cancel
            }}
        };
        _reconnect.Child = new Grid
        {
            Background = _still is null ? Brush.Parse(_palette.Background) : Brushes.Black,
            Children = { new Image { Source = _still, Stretch = Stretch.Uniform, Opacity = .52 }, card }
        };
        SizeReconnect();
        _reconnect.IsOpen = true;
    }

    private void EndReconnect()
    {
        _reconnect.IsOpen = false;
        _reconnect.Child = null;
        _reconnectDetail = null;
        _still?.Dispose();
        _still = null;
        _chrome.IsEnabled = true;
    }
}
