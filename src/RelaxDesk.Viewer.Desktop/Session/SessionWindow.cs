using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Audio;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Input;
using RelaxDesk.Windows.Transport;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Viewer;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal sealed record SmokeRequest(string Host, int Port, string Fingerprint, string Token, int Frames,
    bool RequireGpu, bool FixedMediaBudget);

internal sealed partial class SessionWindow : Window
{
    private RemoteTextWindow? _textWindow;
    private string _textMode = TextInjectionProtocol.ModeAuto;
    private readonly Button _secureAttention = new() { Content = Strings.Get("Viewer.SecureAttentionShortcut"), IsVisible = false };
    private readonly MenuFlyout _remoteShortcuts = new();
    private readonly ComboBox _network = new()
    {
        ItemsSource = new[] { Strings.Get("Common.Automatic"), "TCP", "UDP" }, SelectedIndex = 0
    };
    private readonly TextBox _host = new() { PlaceholderText = Strings.Get("Desktop.Address"), Width = 210 };
    private readonly TextBox _port = new() { Text = "48200", Width = 82 };
    private readonly TextBox _user = new() { PlaceholderText = Strings.Get("Desktop.User"), Width = 165 };
    private readonly TextBox _password = new() { PlaceholderText = Strings.Get("Desktop.Password"), PasswordChar = '●', Width = 165 };
    private readonly Button _connect = new() { Content = Strings.Get("Desktop.Connect") };
    private readonly Button _stop = new() { Content = Strings.Get("Common.Cancel"), IsVisible = false };
    private readonly TextBlock _status = new() { Text = Strings.Get("Desktop.Welcome"), VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _screens = new();
    private readonly Border _videoSlot = new();
    private readonly VideoHost _video = new() { IsVisible = false };

    private readonly DesktopLibrary _library;
    private readonly CheckBox _clipboardFiles = new() { Content = Strings.Get("Desktop.ClipboardFiles"), IsEnabled = true, IsChecked = true };
    private readonly CheckBox _clipboard = new() { Content = Strings.Get("Desktop.Clipboard"), IsChecked = true };
    private SavedComputer? _selectedLogin;
    private readonly CheckBox _savePassword = new() { Content = Strings.Get("Desktop.SavePassword") };
    private readonly CheckBox _remember = new() { Content = Strings.Get("Desktop.Remember") };
    private readonly WrapPanel _devices = new();
    private readonly TextBox _search = new() { PlaceholderText = Strings.Get("Desktop.Search") };
    private SavedComputer[] _entries = [];
    private DesktopAttempt? _current;
    private CancellationTokenSource? _lifetime;
    private bool _disconnecting;
    private bool _closing;
    private bool _terminalNotice;

    internal SessionWindow(SmokeRequest? smoke, DesktopLibrary? devices = null, bool manager = false)
    {
        InitializeComponent();
        _library = devices ?? new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RelaxDesk.Viewer.Desktop"));
        if (manager)
        {
            BuildManager();
            return;
        }
        Title = Strings.Get("Desktop.Title");
        var theme = _library.ReadAppearance();
        _palette = RelaxDesk.Core.Presentation.AppearancePalette.For(theme);
        RequestedThemeVariant = theme == RelaxDesk.Core.Presentation.AppearanceTheme.Dark
            ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
        Background = Brush.Parse(_palette.Background);
        Foreground = Brush.Parse(_palette.Text);
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        FontSize = 13;
        _host.PlaceholderText = null;
        _host.Width = _port.Width = _user.Width = _password.Width = double.NaN;
        _connect.MinWidth = 96;
        ToolTip.SetTip(_host, Strings.Get("Desktop.Example"));
        foreach (var option in new[] { _remember, _savePassword, _clipboard, _clipboardFiles })
            option.Content = new TextBlock { Text = option.Content as string, TextWrapping = TextWrapping.Wrap };
        _connect.HorizontalContentAlignment = HorizontalAlignment.Center;
        _connect.Classes.Add("accent");
        _clipboard.IsCheckedChanged += (_, _) =>
        {
            _clipboardFiles.IsEnabled = _clipboard.IsChecked == true;
            if (!_clipboardFiles.IsEnabled) _clipboardFiles.IsChecked = false;
        };
        var address = new Grid { ColumnDefinitions = new("*,12,106") };
        _remember.IsCheckedChanged += (_, _) =>
        {
            _savePassword.IsVisible = _remember.IsChecked == true;
            if (!_savePassword.IsVisible) _savePassword.IsChecked = false;
        };
        _savePassword.IsVisible = false;
        var home = BuildEditor(address);
        ConfigurePreviews();
        if (smoke is null) RefreshDevices();
        var full = new Button { Content = Strings.Get("Ui.SessionToolbar.Text116"), IsVisible = false };
        full.Click += (_, _) => ToggleFull();
        _video.ToggleFullscreen = ToggleFull;

        _video.Surface.LetWindowsHandleKey = new ShortcutRouting(() =>
            _shortcuts.SelectedIndex == (int)WindowsShortcutMode.Remote ||
            _shortcuts.SelectedIndex == (int)WindowsShortcutMode.FullScreenOnly && WindowState == WindowState.FullScreen).IsLocal;
        void ToggleFull()
        {
            if (_current is null) return;
            WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
        }
        var audio = BuildAudioMenu();
        var zoom = BuildZoomMenu();
        var quality = BuildQualityMenu();
        var refresh = new Button { Content = Strings.Get("Viewer.RefreshRemoteScreen") };
        refresh.Click += (_, _) =>
        {
            if (_current is not { } attempt) return;
            _sessionMenu.Hide();
            attempt.RefreshScreen();
            if (IsActive) _video.Surface.FocusInput();
        };
        var sendText = new Button { Content = Strings.Get("Ui.SessionToolbar.Text334") };
        sendText.Click += (_, _) =>
        {
            if (_current is not { InputReady: true } attempt) return;
            _sessionMenu.Hide();
            attempt.Release();
            if (_textWindow is { } existing)
            {
                if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
                existing.Activate();
                return;
            }
            var window = new RemoteTextWindow(attempt.TextModes, _textMode, mode => _textMode = mode,
                (text, mode) => _current == attempt ? attempt.SendText(text, mode) : 0,
                attempt.CanWriteClipboardText ? attempt.WriteClipboardText : null, _palette)
            {
                RequestedThemeVariant = RequestedThemeVariant,
                Icon = Icon
            };
            _textWindow = window;
            window.Closed += (_, _) => { if (_textWindow == window) _textWindow = null; };
            window.Show(this);
        };
        ConfigureTransfers();
        ConfigureMicrophone();
        _secureAttention.Click += (_, _) =>
        {
            _sessionMenu.Hide();
            if (!IsActive || _current is not { } attempt || !attempt.SendSecureAttention()) return;
            _video.Surface.FocusInput();
        };
        foreach (var (shortcut, label) in new (RemoteShortcut, string)[]
        {
            (RemoteShortcut.Copy, Strings.Get("Ui.SessionToolbar.Text166")), (RemoteShortcut.Paste, Strings.Get("Ui.SessionToolbar.Text415")),
            (RemoteShortcut.Cut, Strings.Get("Ui.SessionToolbar.Text134")), (RemoteShortcut.SelectAll, Strings.Get("Ui.SessionToolbar.Text117")),
            (RemoteShortcut.Undo, Strings.Get("Ui.SessionToolbar.Text244")), (RemoteShortcut.Redo, Strings.Get("Ui.SessionToolbar.Text500")),
            (RemoteShortcut.Save, Strings.Get("Ui.SessionToolbar.Text097")), (RemoteShortcut.Find, Strings.Get("Ui.SessionToolbar.Text342")),
            (RemoteShortcut.AddressBar, Strings.Get("Ui.SessionToolbar.Text160")), (RemoteShortcut.TaskManager, Strings.Get("Ui.SessionToolbar.Text086")),
            (RemoteShortcut.CloseWindow, Strings.Get("Ui.SessionToolbar.Text125")), (RemoteShortcut.SwitchWindow, Strings.Get("Ui.SessionToolbar.Text129")),
            (RemoteShortcut.Explorer, Strings.Get("Ui.SessionToolbar.Text277")), (RemoteShortcut.Desktop, Strings.Get("Ui.SessionToolbar.Text303")),
            (RemoteShortcut.Run, Strings.Get("Ui.SessionToolbar.Text470"))
        })
        {
            var item = new MenuItem { Header = label, Tag = shortcut };
            item.Click += (_, _) =>
            {
                _sessionMenu.Hide();
                if (!IsActive || _current is not { } attempt || !attempt.SendShortcut(shortcut))
                {
                    _status.Text = Strings.Get("Desktop.ShortcutFailed");
                    return;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsActive && _current == attempt && !attempt.Token.IsCancellationRequested) _video.Surface.FocusInput();
                });
            };
            _remoteShortcuts.Items.Add(item);
        }
        var sendShortcut = new Button { Content = Strings.Get("Ui.SessionToolbar.Text476"), Flyout = _remoteShortcuts };
        _sessionMenu.Opened += (_, _) =>
        {
            _current?.Release();
            sendShortcut.IsEnabled = sendText.IsEnabled = _current?.InputReady == true;
            RefreshSecureAttention();
        };
        _statistics.Click += (_, _) =>
        {
            _sessionMenu.Hide();
            _openStatistics?.Invoke();
        };
        var displayMenu = SessionSubmenu(_screens);
        ConfigureSessionNavigation(_screens, displayMenu, nested: true);
        var displays = new Button { Content = Strings.Get("Ui.SessionToolbar.Text299"), Flyout = displayMenu };
        _sessionMenu.Opened += (_, _) =>
        {
            displays.IsEnabled = _screens.Children.Count != 0;
            displays.Content = Strings.Get(displays.IsEnabled ? "Ui.SessionToolbar.Text298" : "Ui.SessionToolbar.Text299");
        };
        var controls = new StackPanel { Children =
        {
            SessionItem(sendShortcut, "\uE765"), SessionItem(_secureAttention, "\uE72E"),
            SessionItem(sendText, "\uE8D2"), SessionItem(_prepareCopy, "\uE8C8"),
            SessionItem(_transfer, "\uE8B7"), SessionItem(_cancelTransfer, "\uE711"),
            new Separator(),
            SessionItem(displays, "\uE7F4"), SessionItem(zoom, "\uE71E"), SessionItem(quality, "\uE714"),
            SessionItem(refresh, "\uE72C"), SessionItem(_capturePreview, "\uE722"),
            new Separator(),
            SessionItem(audio, "\uE767"), SessionItem(_microphoneButton, "\uE720"),
            new Separator(),
            SessionItem(_statistics, "\uE9D9"), SessionItem(_showHud, "\uE9D2")
        }};
        var bar = BuildToolbar(full, controls);
        DockPanel.SetDock(bar, Dock.Top);
        _rootHost.Children.Remove(_displayUnavailable);
        _displayUnavailable.Background = Brush.Parse(_palette.Surface);
        _displayUnavailable.BorderBrush = Brush.Parse(_palette.Border);
        _displayUnavailableTitle.Text = Strings.Get("Viewer.DisplayUnavailableTitle");
        _displayUnavailableBody.Text = Strings.Get("Viewer.DisplayUnavailableBody");
        _displayUnavailableBody.Foreground = Brush.Parse(_palette.Secondary);
        var workspace = new DockPanel { Children = { bar, new Grid { Children = { home, BuildViewport(), _displayUnavailable } } } };
        Content = workspace;
        _connect.Click += async (_, _) =>
        {
            if (_editing && !await SaveEditor()) return;
            if (_editing && _managerOwner is { } manager && _selectedLogin is { } edited && _managerId != edited.Id)
            {
                if (FinishSave()) manager.OpenDevice(edited);
                return;
            }
            ConnectionEndpoint? endpoint = null;
            if (_draftRelay is null && (!int.TryParse(_port.Text, out int port) ||
                !ConnectionHistory.TryEndpoint(_host.Text?.Trim(), port, out endpoint)))
            {
                _status.Text = Strings.Get("Desktop.InvalidAddress");
                return;
            }
            if (string.IsNullOrWhiteSpace(_user.Text) || string.IsNullOrEmpty(_password.Text) && (_selectedLogin is null || !_library.HasPassword(_selectedLogin)))
            {
                _editorTabs.SelectedIndex = 0;
                _credentials.IsExpanded = true;
                Dispatcher.UIThread.Post(() =>
                {
                    var target = string.IsNullOrWhiteSpace(_user.Text) ? _user : _password;
                    target.Focus();
                    target.BringIntoView();
                });
                _status.Text = Strings.Get("Desktop.InvalidLogin");
                return;
            }
            if (_editing && _selectedLogin is { } profile) Title = profile.Name + " — RelaxDesk";
            DetachEditorForSession();
            ClearWallpapers();
            void ShowDesktop()
            {
                home.IsVisible = false;
                Content = workspace;
                if (WindowState == WindowState.Normal && Width < 880)
                {
                    MinWidth = 680;
                    MinHeight = 480;
                    Width = 1100;
                    Height = 720;
                }
                if (_startFull.IsChecked == true) WindowState = WindowState.FullScreen;
                ShowZoom(_draft.Zoom);
                SetToolbar(true);
                audio.IsVisible = true;
            }
            Action? authorized = null;
            if (_managerOwner is not null && _selectedLogin is { } device)
            {
                _status.Text = Strings.Get("Viewer.StatusConnecting");
                ShowConnectionCard(device, connecting: true);
                authorized = ShowDesktop;
            }
            else ShowDesktop();
            var session = Connect(endpoint?.Address ?? "", endpoint?.Port ?? 48200, null, authorized);
            _managerOwner?.UpdateBadges();
            var outcome = await session;
            _managerOwner?.UpdateBadges();
            _savePassword.IsChecked = false;
            if (_managerOwner is not null && _disconnecting) _closing = true;
            if (!_closing)
            {
                var selected = _selectedLogin?.Id;
                RefreshDevices();
                if (_entries.SingleOrDefault(item => item.Id == selected) is { } current) SelectDevice(current);
            }
            if (_editing) Title = Label("Edit");
            home.IsVisible = true;
            SetToolbar(false);
            audio.IsVisible = false;
            if (WindowState == WindowState.FullScreen) WindowState = WindowState.Normal;
            _screens.Children.Clear();
            if (_closing) Close();
            else if (outcome != 0 && !_terminalNotice && _managerOwner is not null && _selectedLogin is { } failed)
                ShowConnectionCard(failed, connecting: false);
            else Content = workspace;
        };
        _stop.Click += (_, _) => Disconnect();
        Closing += (_, e) =>
        {
            if (_lifetime is null) return;
            e.Cancel = true;
            _closing = true;
            Disconnect();
        };
        if (smoke is not null)
        {
            home.IsVisible = bar.IsVisible = false;
            WindowState = WindowState.FullScreen;
            Opened += async (_, _) =>
            {
                await Task.Delay(150);
                int code = await Connect(smoke.Host, smoke.Port, smoke);
                Environment.ExitCode = code;
                Close();
            };
        }
    }
}
