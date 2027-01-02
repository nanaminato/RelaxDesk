using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private LimitNotice? _limitNotice;

    private void ShowClipboardLimit(int count, int limit)
    {
        _limitNotice?.Close();
        var notice = new LimitNotice(this, count, limit);
        _limitNotice = notice;
        notice.Closed += (_, _) =>
        {
            if (ReferenceEquals(_limitNotice, notice)) _limitNotice = null;
        };
        notice.Show(this);
    }

    private sealed partial class LimitNotice : ClipboardWindow
    {
        private readonly DispatcherTimer _timeout = new() { Interval = TimeSpan.FromSeconds(5) };
        private readonly TextBlock _body = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) };
        private readonly Button _close = new()
        {
            Width = 26, Height = 26, Padding = new(0), Margin = new(8, 0, 0, 0), Background = Brushes.Transparent,
            BorderThickness = new(0), VerticalAlignment = VerticalAlignment.Top, HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = Glyph("\uE8BB", 10)
        };

        internal LimitNotice(SessionWindow owner, int count, int limit) : base(owner)
        {
            Width = 420;
            Title = Strings.Get("Viewer.ClipboardFileLimitExceededTitle");
            var colors = owner._palette;
            var icon = Glyph("\uE7BA", 15);
            icon.Foreground = Brush.Parse("#A15C00");
            var badge = new Border { Width = 34, Height = 34, CornerRadius = new(17), Child = icon,
                Margin = new(0, 0, 12, 0), Background = Brush.Parse("#FFF1CC"), VerticalAlignment = VerticalAlignment.Top };
            _body.Foreground = Brush.Parse(colors.Secondary);
            _body.Text = Strings.Format(limit >= ClipboardFiles.MaximumEntries ?
                "Viewer.ClipboardFileLimitExceededMaxHint" : "Viewer.ClipboardFileLimitExceededHint", count, limit);
            var title = new TextBlock { Text = Title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap,
                Foreground = Brush.Parse(colors.Text) };
            DockPanel.SetDock(_close, Dock.Right);
            _close.Click += (_, _) => Close();
            var card = new Border
            {
                Background = Brush.Parse(colors.Surface), BorderBrush = Brush.Parse(colors.Border), BorderThickness = new(1),
                CornerRadius = new(10), Margin = new(12), Padding = new(16, 14, 14, 14),
                BoxShadow = BoxShadows.Parse("0 4 18 0 #38000000"),
                Child = new DockPanel { Children = { badge, _close, new StackPanel { Children = { title, _body } } } }
            };
            Content = card;
            card.PointerPressed += (_, e) =>
            {
                if (!_close.IsPointerOver && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
            };
            if ((owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary) is { } screen)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                var area = screen.WorkingArea;
                int Px(double value) => (int)Math.Round(value * screen.Scaling);
                int left = area.X + Px(12), top = area.Y + Px(12);
                Position = new PixelPoint(
                    Math.Clamp(owner.Position.X + Px((owner.Bounds.Width - Width) / 2), left, Math.Max(left, area.Right - Px(Width + 12))),
                    Math.Clamp(owner.Position.Y + Px(56), top, Math.Max(top, area.Bottom - Px(160))));
            }
            _timeout.Tick += (_, _) => Close();
            Opened += (_, _) => _timeout.Start();
            Closed += (_, _) => _timeout.Stop();
        }
    }
}
