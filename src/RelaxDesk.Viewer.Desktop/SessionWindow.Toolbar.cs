using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly ToggleButton _pin = new() { IsChecked = true };
    private readonly Border _chrome = new();
    private readonly TextBlock _endpoint = new() { FontWeight = FontWeight.SemiBold,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Flyout _sessionMenu = new();

    private Control BuildToolbar(Button full, StackPanel controls, TextBlock details)
    {
        static void Caption(Button button, string icon, string key)
        {
            button.Content = Glyph(icon, 15);
            button.Width = 40;
            button.Height = 36;
            button.Background = Brushes.Transparent;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            button.IsVisible = true;
            ToolTip.SetTip(button, Strings.Get(key));
        }
        foreach (var control in controls.Children) control.HorizontalAlignment = HorizontalAlignment.Stretch;
        _sessionMenu.Content = new ScrollViewer { MaxHeight = 470, Width = 310, Content = controls,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        var menu = new Button { Flyout = _sessionMenu };
        var minimize = new Button();
        Caption(_pin, "\uE718", "Ui.SessionToolbar.Text147");
        Caption(menu, "\uE712", "Ui.SessionToolbar.Text091");
        Caption(minimize, "\uE921", "Ui.SessionToolbar.Text306");
        Caption(full, "\uE740", "Ui.SessionToolbar.Text128");
        Caption(_stop, "\uE8BB", "Viewer.Disconnect");
        minimize.Click += (_, _) => WindowState = WindowState.Minimized;
        _pin.IsCheckedChanged += (_, _) =>
        {
            ToolTip.SetTip(_pin, Strings.Get(_pin.IsChecked == true ? "Ui.SessionToolbar.Text147" : "Ui.SessionToolbar.Text157"));
            if (_pin.IsChecked == true) _chrome.Height = 40;
        };
        _chrome.PointerEntered += (_, _) => _chrome.Height = 40;
        _chrome.PointerExited += (_, _) =>
        {
            if (_pin.IsChecked != true && !_sessionMenu.IsOpen && !_chrome.IsKeyboardFocusWithin) _chrome.Height = 5;
        };
        _video.FocusToolbar = () => { _chrome.Height = 40; menu.Focus(); };
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Children = { menu, minimize, full, _stop } };
        DockPanel.SetDock(commands, Dock.Right);
        DockPanel.SetDock(_pin, Dock.Left);
        _chrome.Child = new DockPanel { Children = { _pin, commands, _endpoint } };
        _chrome.ClipToBounds = true;
        _chrome.Height = 40;
        _chrome.MaxWidth = 660;
        _chrome.Background = Brush.Parse(_palette.Surface);
        _chrome.CornerRadius = new(0, 0, 8, 8);
        _chrome.BorderThickness = new(1, 0, 1, 1);
        _chrome.BorderBrush = Brush.Parse(_palette.Border);
        _chrome.IsVisible = false;
        _status.Margin = new(12, 4);
        _status.TextWrapping = _micStatus.TextWrapping = details.TextWrapping = TextWrapping.Wrap;
        return new StackPanel { Children = { _chrome, _status, details, _fileStatus, _micStatus } };
    }

    private void SetToolbar(bool active)
    {
        _chrome.IsVisible = active;
        _chrome.Height = 40;
        _endpoint.Text = _selectedLogin?.Name ?? (_relay.IsVisible ? Strings.Get("Desktop.Relay") : _host.Text);
        if (!active) _sessionMenu.Hide();
    }
}
