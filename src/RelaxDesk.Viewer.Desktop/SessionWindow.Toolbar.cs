using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.Media;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private static void ToolbarLabel(Button button, string key)
    {
        var text = Strings.Get(key);
        ToolTip.SetTip(button, text);
        AutomationProperties.SetName(button, text);
    }

    private static bool _savedPin = true;
    private static double _savedToolbarPosition = .5;
    private readonly ToggleButton _pin = new() { IsChecked = _savedPin };
    private readonly Border _chrome = new();
    private readonly TextBlock _endpoint = new() { FontWeight = FontWeight.SemiBold,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Flyout _sessionMenu = new();

    private readonly Border _toolbarSlot = new();
    private readonly Popup _floating = new() { Placement = PlacementMode.BottomEdgeAlignedLeft, IsLightDismissEnabled = false };
    private readonly DispatcherTimer _collapse = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _reveal = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private double ToolbarHeight => _hud.IsVisible ? 82 : 40;
    private double _toolbarPosition = _savedToolbarPosition;
    private bool _toolbarActive;
    private string _baseEndpoint = "";
    private Button? _minimizeButton;

    // WM_SYSCOMMAND reserves the low four bits and values from 0xF000 up.
    private const int SessionCommand = 0x1D00;
    private nint _systemMenu;

    [DllImport("user32.dll")]
    private static extern nint GetSystemMenu(nint hwnd, bool revert);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string label);

    [DllImport("user32.dll")]
    private static extern bool RemoveMenu(nint menu, uint position, uint flags);

    private void UpdateSessionCommand(bool active)
    {
        if (active == (_systemMenu != 0)) return;
        if (!active)
        {
            Win32Properties.RemoveWndProcHookCallback(this, SessionCommandMessage);
            RemoveMenu(_systemMenu, SessionCommand, 0);
            _systemMenu = 0;
            return;
        }
        if (TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == 0) return;
        var menu = GetSystemMenu(hwnd, false);
        if (menu == 0 || !AppendMenuW(menu, 0, SessionCommand, Strings.Get("Ui.SessionToolbar.Text091") + "\tCtrl+Alt+Home")) return;
        _systemMenu = menu;
        Win32Properties.AddWndProcHookCallback(this, SessionCommandMessage);
    }

    private nint SessionCommandMessage(nint hwnd, uint message, nint command, nint data, ref bool handled)
    {
        if (message == 0x0112 && (command & 0xFFF0) == SessionCommand)
        {
            handled = true;
            Dispatcher.UIThread.Post(() => _video.FocusToolbar?.Invoke());
        }
        return 0;
    }

    private static Flyout SessionSubmenu(Control content) => new()
    {
        Placement = PlacementMode.RightEdgeAlignedTop,
        Content = new ScrollViewer { Content = content, MaxHeight = 420, Width = 272 }
    };

    private static Button SessionItem(Button button, string icon)
    {
        button.Background = Brushes.Transparent;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new(8, 4);
        if (button.Flyout is PopupFlyoutBase popup) popup.Placement = PlacementMode.RightEdgeAlignedTop;
        button.ContentTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((label, _) =>
        {
            var row = new DockPanel();
            var symbol = Glyph(icon, 16);
            symbol.Margin = new(0, 0, 12, 0);
            row.Children.Add(symbol);
            if (button.Flyout is not null)
            {
                var arrow = Glyph("\uE76C", 10);
                DockPanel.SetDock(arrow, Dock.Right);
                row.Children.Add(arrow);
            }
            row.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center });
            return row;
        });
        return button;
    }

    private Control BuildToolbar(Button full, StackPanel controls)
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
            ToolbarLabel(button, key);
        }
        var enterFull = new Button { Content = Strings.Get("Ui.SessionToolbar.Text116") };
        enterFull.Click += (_, _) => { _sessionMenu.Hide(); _video.ToggleFullscreen?.Invoke(); };
        var disconnect = new Button { Content = Strings.Get("Viewer.Disconnect") };
        disconnect.Click += (_, _) => { _sessionMenu.Hide(); Disconnect(); };
        controls.Children.Insert(0, SessionItem(enterFull, "\uE740"));
        controls.Children.Add(SessionItem(disconnect, "\uE8BB"));
        _sessionMenu.Opened += (_, _) => enterFull.IsVisible = disconnect.IsVisible = !_floating.IsOpen;
        foreach (var control in controls.Children) control.HorizontalAlignment = HorizontalAlignment.Stretch;
        _sessionMenu.Content = new ScrollViewer { MaxHeight = 470, Width = 310, Content = controls,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        var menu = new Button { Flyout = _sessionMenu };
        var minimize = _minimizeButton = new Button();
        Caption(_pin, _savedPin ? "\uE840" : "\uE718", _savedPin ? "Ui.SessionToolbar.Text147" : "Ui.SessionToolbar.Text157");
        Caption(menu, "\uE712", "Ui.SessionToolbar.Text091");
        Caption(minimize, "\uE921", "Ui.SessionToolbar.Text306");
        Caption(full, "\uE740", "Ui.SessionToolbar.Text116");
        Caption(_stop, "\uE8BB", "Viewer.Disconnect");
        minimize.Click += (_, _) => WindowState = WindowState.Minimized;
        _pin.IsCheckedChanged += (_, _) =>
        {
            _savedPin = _pin.IsChecked == true;
            _pin.Content = Glyph(_savedPin ? "\uE840" : "\uE718", 15);
            ToolbarLabel(_pin, _savedPin ? "Ui.SessionToolbar.Text147" : "Ui.SessionToolbar.Text157");
            ExpandToolbar();
            ScheduleCollapse();
        };
        _collapse.Tick += (_, _) =>
        {
            _collapse.Stop();
            if (CanCollapseToolbar && !_sessionMenu.IsOpen && !_chrome.IsPointerOver)
                CollapseToolbar();
        };
        _reveal.Tick += (_, _) =>
        {
            _reveal.Stop();
            if (_chrome.IsPointerOver) ExpandToolbar();
        };
        _chrome.PointerEntered += (_, _) =>
        {
            _collapse.Stop();
            _current?.Release();
            if (_chrome.Height < ToolbarHeight) _reveal.Start();
        };
        _chrome.PointerExited += (_, _) => { _reveal.Stop(); ScheduleCollapse(); };
        _video.Surface.LocalPointerOverlay = (_, _) => _toolbarActive &&
            (_chrome.IsPointerOver || _sessionMenu.IsOpen || _reconnect.IsOpen);
        Deactivated += (_, _) =>
        {
            if (!_toolbarActive) return;
            _sessionMenu.Hide();
            if (_floating.IsOpen) _floating.IsOpen = false;
        };
        Activated += (_, _) =>
        {
            if (_toolbarActive && WindowState == WindowState.FullScreen) PlaceToolbar();
        };
        _sessionMenu.Closed += (_, _) =>
        {
            foreach (var button in controls.Children.OfType<Button>())
                if (button.Flyout is { IsOpen: true } submenu) submenu.Hide();
            ScheduleCollapse();
        };
        _video.FocusToolbar = () =>
        {
            if (!_toolbarActive || !_chrome.IsEnabled || _sessionMenu.IsOpen || !IsVisible) return;
            _current?.Release();
            _collapse.Stop();
            _chrome.Height = ToolbarHeight;
            _sessionMenu.ShowAt(_floating.IsOpen ? menu : _toolbarSlot);
        };
        Border Divider() => new() { Width = 1, Height = 18, Margin = new(3, 0), Background = Brush.Parse(_palette.Border) };
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Children = { Divider(), menu, minimize, full, _stop } };
        Grid.SetColumn(_endpoint, 1);
        var device = new Grid { ColumnDefinitions = new("Auto,*"), HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 240, Children = { new Border { Width = 7, Height = 7, CornerRadius = new(4),
                Background = Brush.Parse("#0F8A45"), Margin = new(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center }, _endpoint } };
        _endpoint.TextAlignment = TextAlignment.Center;
        var region = new Border { Background = Brushes.Transparent, ClipToBounds = true, Child = device };
        var resize = new Cursor(StandardCursorType.SizeWestEast);
        var separator = Divider();
        DockPanel.SetDock(separator, Dock.Left);
        ToolTip.SetTip(region, Strings.Get("Ui.SessionToolbar.Text190"));
        double? origin = null;
        region.PointerEntered += (_, _) =>
        {
            string hint = Strings.Get("Ui.SessionToolbar.Text190");
            if (_current?.VideoPath.Read() is { } video) hint += Environment.NewLine + video.Format();
            ToolTip.SetTip(region, hint);
        };
        region.PointerPressed += (_, e) =>
        {
            if (!_floating.IsOpen || !e.GetCurrentPoint(region).Properties.IsLeftButtonPressed) return;
            origin = e.GetPosition(region).X;
            e.Pointer.Capture(region);
            e.Handled = true;
        };
        region.PointerMoved += (_, e) =>
        {
            if (origin is not double initial || !_floating.IsOpen) return;
            var available = Bounds.Width - _floating.Width;
            if (available <= 0) return;
            _toolbarPosition = _savedToolbarPosition = Math.Clamp((_floating.HorizontalOffset + e.GetPosition(region).X - initial) / available, 0, 1);
            PositionToolbar();
        };
        region.PointerReleased += (_, e) =>
        {
            if (origin is not null) e.Pointer.Capture(null);
            origin = null;
        };
        region.PointerCaptureLost += (_, _) => origin = null;
        DockPanel.SetDock(commands, Dock.Right);
        DockPanel.SetDock(_pin, Dock.Left);
        _chrome.Child = new StackPanel
        {
            Children = { new DockPanel { Height = 39, Margin = new(3, 0), Children = { _pin, commands, separator, region } }, _hud }
        };
        _showHud.IsCheckedChanged += (_, _) =>
        {
            _hud.IsVisible = _showHud.IsChecked == true;
            UpdateToolbarVisibility();
            _chrome.Height = ToolbarHeight;
            ScheduleCollapse();
        };
        _chrome.ClipToBounds = true;
        _chrome.Height = ToolbarHeight;
        _chrome.MaxWidth = 480;
        _chrome.Background = Brush.Parse(_palette.Surface);
        _chrome.CornerRadius = new(0, 0, 8, 8);
        _chrome.BorderThickness = new(1, 0, 1, 1);
        _chrome.BorderBrush = Brush.Parse(_palette.Border);
        _chrome.IsVisible = false;
        _status.Margin = new(12, 4);
        _status.IsVisible = !string.IsNullOrWhiteSpace(_status.Text);
        _status.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty) UpdateStatusVisibility();
        };
        _status.TextWrapping = _micStatus.TextWrapping = TextWrapping.Wrap;
        _floating.PlacementTarget = _toolbarSlot;
        _toolbarSlot.Child = _chrome;
        SizeChanged += (_, _) => PositionToolbar();
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            bool fullscreen = WindowState == WindowState.FullScreen;
            region.Cursor = fullscreen ? resize : null;
            full.Content = Glyph(fullscreen ? "\uE73F" : "\uE740", 15);
            ToolbarLabel(full, fullscreen ? "Ui.SessionToolbar.Text473" : "Ui.SessionToolbar.Text116");
            if (_toolbarActive) PlaceToolbar();
        };
        Closed += (_, _) => SetToolbar(false);
        return new StackPanel { Children = { _toolbarSlot, _floating, _status, _fileStatus, _micStatus } };
    }

    private void ExpandToolbar()
    {
        _chrome.Height = ToolbarHeight;
        _chrome.Background = Brush.Parse(_palette.Surface);
        if (_chrome.Child is { } child) child.Opacity = 1;
    }

    private void CollapseToolbar()
    {
        _chrome.Height = 2;
        _chrome.Background = Brush.Parse(_palette.Accent);
        if (_chrome.Child is { } child) child.Opacity = 0;
    }

    private void SetToolbar(bool active)
    {
        _toolbarActive = active;
        UpdateSessionCommand(active);
        ExpandToolbar();
        _baseEndpoint = _selectedLogin?.Name ?? (_draftRelay is not null ? Strings.Get("Desktop.Relay") : _host.Text ?? "");
        RefreshToolbarPath();
        if (!active) _sessionMenu.Hide();
        PlaceToolbar();
    }

    private void RefreshToolbarPath(string? prefix = null, string? detail = null)
    {
        if (!_toolbarActive) return;
        _endpoint.Text = string.IsNullOrEmpty(prefix) ? _baseEndpoint : $"{prefix} · {_baseEndpoint}";
        var tip = string.IsNullOrEmpty(detail) ? _baseEndpoint : $"{_baseEndpoint}{Environment.NewLine}{detail}";
        ToolTip.SetTip(_endpoint, tip);
    }

    private bool CanCollapseToolbar => _floating.IsOpen && _pin.IsChecked != true && !_hud.IsVisible;

    private void ScheduleCollapse()
    {
        _collapse.Stop();
        if (CanCollapseToolbar) _collapse.Start();
    }

    private void PositionToolbar()
    {
        if (!_toolbarActive || WindowState != WindowState.FullScreen) return;
        _floating.Width = Math.Min(Bounds.Width, 480);
        _floating.HorizontalOffset = Math.Round((Bounds.Width - _floating.Width) * _toolbarPosition);
    }

    private void UpdateStatusVisibility()
    {
        var text = _status.Text;
        bool normal = text == Strings.Get("Desktop.Connected") || text == Strings.Get("Desktop.Bitmap");
        _status.IsVisible = !string.IsNullOrWhiteSpace(text) && (!_toolbarActive ||
            (WindowState != WindowState.FullScreen && !normal));
    }

    private void UpdateToolbarVisibility()
    {
        bool fullscreen = WindowState == WindowState.FullScreen;
        _pin.IsVisible = fullscreen;
        if (_minimizeButton is not null) _minimizeButton.IsVisible = fullscreen;
        _chrome.IsVisible = _toolbarActive && (fullscreen || _hud.IsVisible || _systemMenu == 0);
    }

    private void PlaceToolbar()
    {
        _collapse.Stop();
        _reveal.Stop();
        _chrome.Height = ToolbarHeight;
        UpdateToolbarVisibility();
        bool overlay = _toolbarActive && WindowState == WindowState.FullScreen;
        UpdateStatusVisibility();
        if (overlay == _floating.IsOpen) return;
        _sessionMenu.Hide();
        if (overlay)
        {
            _toolbarSlot.Child = null;
            _floating.Child = _chrome;
            PositionToolbar();
            _floating.IsOpen = true;
            ScheduleCollapse();
        }
        else
        {
            _floating.IsOpen = false;
            _floating.Child = null;
            _toolbarSlot.Child = _chrome;
        }
    }
}
