using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Presentation;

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
        private readonly ClipboardLimitCard _view = new();
        private TextBlock _body => _view._body;
        private Button _close => _view._close;

        internal LimitNotice(SessionWindow owner, int count, int limit) : base(owner)
        {
            Width = 420;
            Title = Strings.Get("Viewer.ClipboardFileLimitExceededTitle");
            var colors = owner._palette;
            var semantic = SemanticPalette.For(owner.RequestedThemeVariant == Avalonia.Styling.ThemeVariant.Dark
                ? AppearanceTheme.Dark : AppearanceTheme.Light);
            _view._badge.Background = Brush.Parse(semantic.StatusWarningHalo);
            _view._warning.Foreground = Brush.Parse(semantic.WarningText);
            _view._title.Text = Title;
            _view._title.Foreground = Brush.Parse(colors.Text);
            _view._body.Foreground = Brush.Parse(colors.Secondary);
            _view._body.Text = Strings.Format(limit >= ClipboardFiles.MaximumEntries ?
                "Viewer.ClipboardFileLimitExceededMaxHint" : "Viewer.ClipboardFileLimitExceededHint", count, limit);
            _view._card.Background = Brush.Parse(colors.Surface);
            _view._card.BorderBrush = Brush.Parse(colors.Border);
            _view._close.Click += (_, _) => Close();
            Content = _view;
            _view._card.PointerPressed += (_, e) =>
            {
                if (!_view._close.IsPointerOver && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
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
