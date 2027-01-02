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
    private readonly StackPanel _screens = new() { Spacing = 3 };
    private readonly Border _videoSlot = new();
    private readonly VideoHost _video = new() { IsVisible = false };

    private readonly DesktopLibrary _library;
    private readonly CheckBox _clipboardFiles = new() { Content = Strings.Get("Desktop.ClipboardFiles"), IsEnabled = true, IsChecked = true };
    private readonly CheckBox _clipboard = new() { Content = Strings.Get("Desktop.Clipboard"), IsChecked = true };
    private readonly Border _displayUnavailable = new() { IsVisible = false };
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
        _library = devices ?? new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RelaxDesk.Viewer.Desktop"));
        if (manager)
        {
            BuildManager();
            return;
        }
        Title = Strings.Get("Desktop.Title");
        Width = 608;
        Height = 641;
        MinWidth = 490;
        MinHeight = 390;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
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
            if (_textWindow is not null) { _textWindow.Activate(); return; }
            var window = new RemoteTextWindow(attempt.TextModes, _textMode, mode => _textMode = mode,
                (text, mode) => _current == attempt ? attempt.SendText(text, mode) : 0,
                attempt.CanWriteClipboardText ? attempt.WriteClipboardText : null);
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
        var displays = new Button { Content = Strings.Get("Ui.SessionToolbar.Text299"), Flyout = SessionSubmenu(_screens) };
        _sessionMenu.Opened += (_, _) => displays.IsEnabled = _screens.Children.Count != 0;
        var controls = new StackPanel { Spacing = 1, Children =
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
            SessionItem(_statistics, "\uE9D9"), _showHud
        }};
        var bar = BuildToolbar(full, controls);
        DockPanel.SetDock(bar, Dock.Top);
        _displayUnavailable.HorizontalAlignment = HorizontalAlignment.Center;
        _displayUnavailable.VerticalAlignment = VerticalAlignment.Center;
        _displayUnavailable.MaxWidth = 420;
        _displayUnavailable.CornerRadius = new(10);
        _displayUnavailable.Padding = new(24, 20);
        _displayUnavailable.Background = Brush.Parse(_palette.Surface);
        _displayUnavailable.BorderBrush = Brush.Parse(_palette.Border);
        _displayUnavailable.BorderThickness = new(1);
        _displayUnavailable.Child = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = Strings.Get("Viewer.DisplayUnavailableTitle"), FontSize = 16, FontWeight = FontWeight.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = Strings.Get("Viewer.DisplayUnavailableBody"), Foreground = Brush.Parse(_palette.Secondary), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap }
            }
        };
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
                    Width = 1120;
                    Height = 740;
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

    private static bool CredentialError(Exception e) =>
        e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or
            CryptographicException or System.ComponentModel.Win32Exception or System.Security.SecurityException;

    private void RefreshDevices()
    {
        _selectedLogin = null;
        _password.PlaceholderText = Strings.Get("Desktop.Password");
        try
        {
            _entries = _library.Load();
            if (_managerPage is not null) _list = _library.ListView;
            _loadingMode = true;
            try { _previewMode.SelectedIndex = (int)_library.ThumbnailMode; }
            finally { _loadingMode = false; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or NotSupportedException)
        {
            _entries = [];
            _status.Text = Strings.Get("Desktop.LibraryError");
        }
        if (_managerPage is not null) ShowDevices();
    }

    private void ShowDevices()
    {
        ClearWallpapers();
        _devices.Children.Clear();
        _badges.Clear();
        var query = _search.Text?.Trim() ?? "";
        foreach (var entry in VisibleDevices(query))
        {
            var label = entry.Address;
            void UpdateLabel(string name, bool favorite)
            {
                try { _library.UpdateLabel(entry, name, favorite); }
                catch (InvalidDataException) { _status.Text = Strings.Get("Devices.NameRequired"); }
                catch (Exception error) when (CredentialError(error)) { _status.Text = Strings.Get("Devices.StorageError"); }
                RefreshDevices();
            }
            var rename = new MenuItem { Header = Strings.Get("Devices.Rename"), Icon = Glyph("\uE8AC", 15) };
            rename.Click += async (_, _) =>
            {
                var name = new TextBox { Text = entry.Name, MaxLength = 96, PlaceholderText = Strings.Get("Devices.Name") };
                if (await Prompt(Strings.Get("Devices.Rename"), "", name, CancellationToken.None, Strings.Get("Devices.Save")))
                    UpdateLabel(name.Text ?? "", entry.Favorite);
            };
            var favorite = new MenuItem { Header = Strings.Get(entry.Favorite ? "Devices.Unfavorite" : "Devices.Favorite"), Icon = Glyph(entry.Favorite ? "\uE735" : "\uE734", 15) };
            favorite.Click += (_, _) => UpdateLabel(entry.Name, !entry.Favorite);
            MenuItem? forget = null;
            var remove = new MenuItem { Header = Label("Delete"), Icon = Glyph("\uE74D", 15), Foreground = Brushes.IndianRed };
            remove.Click += async (_, _) =>
            {
                if (!await Prompt(Strings.Get("Desktop.Revoke"), entry.Address, null, CancellationToken.None, Strings.Get("Desktop.Remove"))) return;
                try { _library.Forget(entry); }
                catch (Exception e) when (CredentialError(e))
                { _status.Text = Strings.Get("Desktop.RevokeError"); }
                RefreshDevices();
            };
            if (_library.HasPassword(entry))
            {
                forget = new MenuItem { Header = Strings.Get("Desktop.Forget"), Icon = Glyph("\uE72E", 15) };
                forget.Click += async (_, _) =>
                {
                    if (!await Prompt(Strings.Get("Desktop.ForgetHint"), label, null, CancellationToken.None, Strings.Get("Desktop.DeletePassword"))) return;
                    try { _library.SetPassword(entry, null); }
                    catch (Exception e) when (CredentialError(e)) { _status.Text = Strings.Get("Desktop.ForgetError"); }
                    RefreshDevices();
                };
            }
            AddTile(entry, rename, favorite, forget, remove);
        }
        UpdateManagerLayout();
    }

    private void SelectDevice(SavedComputer entry)
    {
        _resetPin.IsEnabled = entry.VerifiedHostFingerprint is not null;
        _pendingReset = false;
        _computerName.Text = entry.Name;
        _family.SelectedIndex = (int)entry.AddressPreference;
        _path.SelectedIndex = (int)entry.PathPreference;
        _additional.Text = string.Join(Environment.NewLine, (entry.AdditionalEndpoints ?? []).Select(e => e.ToString()));
        _required.Text = entry.RequiredDirectEndpoint?.ToString();
        SetRelay(entry.Relay);
        _aliases.Clear();
        _aliases.AddRange(entry.AdditionalDirectoryAliases ?? []);
        _aliasPanel.IsVisible = _editing && entry.VerifiedHostFingerprint is not null;
        RefreshAliases();
        _routes.IsExpanded = entry.PathPreference != ConnectionPathPreference.Automatic || entry.AdditionalEndpoints is { Length: > 0 };
        _credentials.IsExpanded = !_editing;
        _host.Text = entry.Endpoint?.Address ?? "";
        _port.Text = (entry.Endpoint?.Port ?? 48200).ToString();
        _selectedLogin = entry;
        ShowRecentDirect(entry, ApprovedDirectPathCache.Desktop.Find);
        LoadDraft(entry.Preferences);
        _savePassword.IsChecked = _library.HasPassword(entry) && (_editing || !entry.CredentialId.HasValue);
        UpdatePendingHint();
        _password.PlaceholderText = _library.HasPassword(entry) ? Strings.Get("Desktop.SavedHint") : Strings.Get("Desktop.Password");
        _user.Text = entry.UserName;
        _password.Text = "";
        _remember.IsChecked = true;
    }

    private void Disconnect()
    {
        _disconnecting = true;
        _video.Surface.ReleaseInputCapture();
        if (_current is { } attempt) _ = attempt.Disconnect();
        else _lifetime?.Cancel();
    }

    private async Task<int> Connect(string host, int port, SmokeRequest? smoke, Action? authorized = null)
    {
        using var lifetime = new CancellationTokenSource();
        await using var log = smoke is null ? new DesktopSessionLog(_library) : null;
        DesktopIdentity? identity = null;
        var recovery = new ViewerRecovery();
        DesktopAttempt.Still? still = null;
        Dictionary<string, DisplayWindows.Layout>? splitLayout = null;
        SignInHandoff? handoff = null;
        bool endAfterSignIn = false;
        var preferred = smoke is not null ? NetworkMode.Tcp : _network.SelectedIndex switch
        {
            1 => NetworkMode.Tcp, 2 => NetworkMode.Udp, _ => NetworkMode.Auto
        };
        var initial = ReadDraft();
        bool standard = smoke is null && !initial.RgbLossless && !initial.H264444 && !initial.Hevc444;
        var codec = standard ? initial.CodecPreference : VideoCodecPreference.Auto;
        bool offerHevc = false, offerAv1 = false, offerHdr = false;
        H264444Codec? h264Chroma = null;
        Hevc444Codec? hevcChroma = null;
        var requested = initial;
        SavedComputer? preferencesOwner = null;
        bool temporaryTcp = false, requiresTcp = false, routeChanged = false;
        var password = _password.Text ?? "";
        bool savePassword = password.Length != 0 && _remember.IsChecked == true && _savePassword.IsChecked == true;
        bool saveFailed = false;
        Guid? usedCredential = null;
        Guid? selectedHost = null;
        _password.Text = "";
        var user = _user.Text?.Trim() ?? "";
        DeviceRelayTarget? route = null;
        string? approved = null;
        _lifetime = lifetime;
        _disconnecting = false;
        _terminalNotice = false;
        _lastErrorDetails = null;
        try
        {
            initial.Validate();
            bool preferChroma = initial.AutoCodecPriority == AutoCodecPriority.HighChromaFirst &&
                codec == VideoCodecPreference.Auto && !initial.RgbLossless && !initial.HybridTextRefinement;
            if (smoke is null && (initial.Hevc444 || preferChroma))
                hevcChroma = await Task.Run(() => Hevc444Codec.Probe(true, lifetime.Token, initial.ChromaBackend), lifetime.Token);
            if (smoke is null && (initial.H264444 || initial.Hevc444 || preferChroma))
                h264Chroma = await Task.Run(() => H264444Codec.Probe(true, lifetime.Token, initial.ChromaBackend), lifetime.Token);
            if (standard && initial.DecodeMode != VideoDecodeMode.Software && initial.EncoderPreference != VideoEncoderPreference.SoftwareOnly)
            {
                if (codec is VideoCodecPreference.Auto or VideoCodecPreference.Hevc)
                    offerHevc = await Task.Run(H264Decoder.CanDecodeHevc, lifetime.Token);
                offerHdr = offerHevc && initial.Gpu && !initial.HybridTextRefinement &&
                    H264Decoder.HasHdrOutput(this.TryGetPlatformHandle()?.Handle ?? 0) &&
                    await Task.Run(H264Decoder.CanDecodeHdr, lifetime.Token);
                if (initial.AutoCodecPriority is not (AutoCodecPriority.HevcH264 or AutoCodecPriority.H264Hevc) &&
                    codec is VideoCodecPreference.Auto or VideoCodecPreference.Av1)
                    offerAv1 = await Task.Run(H264Decoder.CanDecodeAv1, lifetime.Token);
            }
            lifetime.Token.ThrowIfCancellationRequested();
            if (codec == VideoCodecPreference.Hevc && !offerHevc ||
                codec == VideoCodecPreference.Av1 && !offerAv1)
                throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
            if (smoke is null && host.Length == 0)
            {
                _status.Text = Strings.Get("Desktop.Resolve");
                route = _draftRelay ?? throw new InvalidDataException("Missing Relay target");
                host = route.DeviceId;
            }
            while (true)
            {
                log?.Record(SessionEvent.Connecting);
                try { return await RunAttempt(); }
                catch (Exception error) when (smoke is null && !_disconnecting && approved is not null &&
                    !lifetime.IsCancellationRequested)
                {
                    _weakProbe?.Interrupted(error);
                    if (endAfterSignIn)
                    {
                        _status.Text = Strings.Get("Desktop.LoginEnded");
                        return 0;
                    }
                    bool signingIn = handoff is not null;
                    var decision = recovery.Evaluate(error, true, true, signingIn, requiresTcp, routeChanged,
                        relay: signingIn ? handoff!.Relay is not null : route is not null);
                    if (!decision.Allowed) throw;
                    if (decision.Transport.ForceTcp && preferred == NetworkMode.Auto) temporaryTcp = true;
                    var delay = recovery.Schedule(error, signingIn);
                    var remaining = ConnectionRecovery.RecoveryWindow - recovery.Elapsed;
                    if (delay is null || remaining <= TimeSpan.Zero) throw;
                    log?.Record(SessionEvent.Retrying, error);
                    lifetime.CancelAfter(remaining);
                    var retryDetail = signingIn
                        ? Strings.Format("Desktop.WaitLogin", recovery.Retry)
                        : Strings.Format("Ui.ConnectionLifecycle.Text486", Math.Max(1, (int)Math.Ceiling(delay.Value.TotalSeconds)), recovery.Retry, ConnectionRecovery.MaximumRetries);
                    _status.Text = retryDetail;
                    _screens.Children.Clear();
                    BeginReconnect(signingIn, still, retryDetail);
                    still = null;
                    await Task.Delay(delay.Value, lifetime.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            log?.Record(SessionEvent.Cancelled);
            _status.Text = lifetime.IsCancellationRequested && !_disconnecting ? Strings.Get("Desktop.RecoveryTimeout") : Strings.Get("Desktop.Disconnected");
            return smoke is null && (!lifetime.IsCancellationRequested || _disconnecting) ? 0 : 1;
        }
        catch (Exception error)
        {
            _terminalNotice = error is RemoteSessionEndedException;
            if (!_terminalNotice)
                _lastErrorDetails = ConnectionErrorDetails.Capture(error, "connect", log?.ActivityId);
            log?.Record(SessionEvent.Failed, error);
            _status.Text = DescribeConnectionError(error);
            if (smoke is not null) Console.Error.WriteLine(error.GetType().Name + " " + error.StackTrace);
            return 1;
        }
        finally { EndReconnect(); _lifetime = null; identity?.Dispose(); log?.Record(SessionEvent.Finished); }

        void SaveSelection()
        {
            if (preferencesOwner is null) return;
            try
            {
                if (preferencesOwner.Preferences != requested)
                    preferencesOwner = _library.SaveProfile(preferencesOwner, preferencesOwner with { Preferences = requested });
            }
            catch (Exception error) when (CredentialError(error))
            {
                preferencesOwner = null;
                saveFailed = true;
                _status.Text = Strings.Get("Devices.StorageError");
            }
        }

        async Task<int> RunAttempt()
        {
            lifetime.Token.ThrowIfCancellationRequested();

            var directory = handoff is null ? route : handoff.Relay;
            var endpoint = new ConnectionEndpoint(host, port);
            SavedComputer? LoadLogin()
            {
                var current = smoke is null ? _library.Load().SingleOrDefault(item => DesktopLibrary.Matches(item, endpoint, route)) : null;
                if (current?.Relay is { } known && known.Directory != route?.Directory)
                    throw new System.Security.Authentication.AuthenticationException("Relay settings changed");
                if (usedCredential is not null && current?.CredentialId != usedCredential)
                    throw new System.Security.Authentication.AuthenticationException("Saved password changed");
                if (approved is not null && (selectedHost != current?.Id || current is not null && current.VerifiedHostFingerprint != approved))
                    throw new System.Security.Authentication.AuthenticationException("Saved identity changed");
                return current;
            }
            // Guest route discovery may start ICE before the desktop handshake.
            // Check revocation before contacting the directory and again after discovery.
            var profile = LoadLogin();
            var preference = handoff?.Preference ?? profile?.PathPreference ?? ConnectionPathPreference.Automatic;
            using var guest = await ViewerGuestRoute.Open(directory, preference, WindowsDeviceKey.OpenDesktopViewer, lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            var relay = guest is null ? directory : null;
            var saved = LoadLogin();
            var preview = smoke is null && (saved is not null || _remember.IsChecked == true)
                ? PreviewMode : ThumbnailSourceMode.Off;
            bool requestWallpaper = preview == ThumbnailSourceMode.Wallpaper;
            Task pendingWallpaper = Task.CompletedTask;
            long connectedAt = 0;
            _videoSlot.Child = _video;
            _video.IsVisible = true;
            var surface = _video.Surface;
            DesktopAttempt? active = null;
            DisplaySelection? selection = null;
            SavedComputer? displayOwner = null;
            var defaults = initial;
            var reorder = ViewerReorder.FromEnvironment(defaults.AdaptiveVideoReorder);
            bool available = guest is null && preferred != NetworkMode.Tcp && WindowsQuicDatagrams.ReadTlsProvider() is not null;
            bool startQuic = available && !temporaryTcp;
            bool auto = preferred == NetworkMode.Auto && startQuic;
            bool recover = available && temporaryTcp;
            using var transport = relay is null ? null : new DeviceRelayTransport(relay, handoff is null ? saved?.AdditionalDirectoryAliases : null)
                { OpenViewerKey = WindowsDeviceKey.OpenDesktopViewer };
            using var client = new SessionClient
            {
                ClientPlatform = "Windows",
                Transport = (ISessionTransport?)guest ?? transport,
                DeviceProfileId = saved?.Id ?? Guid.Empty,
                DirectPathCache = guest is null && handoff is null && saved is not null ? ApprovedDirectPathCache.Desktop : null,
                ResumeSignInGrant = handoff?.Grant,
                RequiredDirectEndpoint = handoff is null ? profile?.RequiredDirectEndpoint : handoff.Endpoint,
                AddressPreference = guest is null ? profile?.AddressPreference ?? default : default,
                AdditionalDirectEndpoints = guest is not null || handoff is not null ? null :
                    profile is { Relay: not null, Endpoint: { } direct }
                        ? [direct, .. profile.AdditionalEndpoints ?? []] : profile?.AdditionalEndpoints,
                PathPreference = preference,
                ConnectRelayQuic = startQuic && relay is not null ? WindowsQuicDatagrams.ConnectRelay : null,
                OpenIceVideo = handoff is not null || relay is null ? null : preference => LibjuiceIceVideoPath.TryOpen(preference),
                OpenRecoveryIceVideo = handoff is not null || relay is null ? null :
                    (preference, index) => LibjuiceIceVideoPath.TryOpen(preference, stunAttempt: index),
                Network = guest is not null || temporaryTcp || !available && preferred == NetworkMode.Auto ? NetworkMode.Tcp : preferred,
                ConnectQuic = !available ? null : _weakProbe is null ? WindowsQuicDatagrams.Connect : _weakProbe.Connect,
                RequestQuicRecovery = auto || recover,
                RecoverDirectQuicAfterTcpReconnect = recover,
                RecoverIceAfterTcpReconnect = handoff is null && recover && relay is not null && LibjuiceIceVideoPath.Available,
                RequestControlFallback = smoke is null,
                RequestDirectControlMigration = guest is null && smoke is null && handoff is null,
                RequestQuicControl = available,
                RequestQuicFile = startQuic,
                RequestQuicAttachments = startQuic,
                RequestFileRecovery = true,
                RequestAudioRecovery = true,
                RequestAudioDatagrams = true,
                SupportsSystemOpus = smoke is null && SystemAudioOpus.IsPackaged,
                RequestEncoderStatus = smoke is null,
                RequestVideoScaling = smoke is null,
                RequestVideoPause = smoke is null,
                RequestedVideoProfile = smoke is null ? DesktopVideoOptions.Profile(initial) : null,
                RequestedInitialVideoSettings = smoke is null
                    ? (requested.AutomaticVideoQuality
                        ? AutomaticVideoQuality.Initial(requested.FramesPerSecond, requested.Bitrate, 1,
                            requested.AutomaticResolutionReduction, requested.AutomaticQualityPreference)
                        : DesktopVideoOptions.Settings(requested))
                    : null,
                AudioQuality = defaults.AudioQuality,
                OfferHevc = offerHevc,
                OfferHevcHdr = offerHdr,
                OfferAv1 = offerAv1,
                DeflateOnly = initial.RgbLossless,
                OfferH264444 = h264Chroma is not null,
                OfferH264444SixThreads = H264444Codec.CanUseSixThreads,
                OfferHevc444 = hevcChroma is not null,
                OfferChromaFfmpegBackend = initial.ChromaBackend == ChromaBackendPreference.FfmpegSubprocess,
                OfferLosslessRgbTiles = smoke is null && (initial.RgbLossless || initial.HybridTextRefinement),
                OfferHybridTextRefinement = smoke is null && initial.HybridTextRefinement && h264Chroma is null && hevcChroma is null,
                AdaptRelayVideo = smoke is null && !initial.RgbLossless && h264Chroma is null && hevcChroma is null,
                AllowRelayResolutionReduction = requested.AutomaticVideoQuality && requested.AutomaticResolutionReduction,
                ControlFallbackCommitted = () => Dispatcher.UIThread.Post(() =>
                {
                    if (active is not null && _current == active) active.Release();
                }),
                RequestTcpVideoRebind = true,
                RequestKeyFrameRepair = available,
                RequestPredictionParityBudgetPercent = available ? defaults.PredictionParityBudgetPercent : 0,
                AdaptiveReorder = reorder.Adaptive,
                ReorderBudget = reorder.WindowMs == 0 ? null : frame => active?.ReorderBudget(frame, reorder) ?? 0,
                LargeVideoFrameLost = smoke is null && preferred == NetworkMode.Auto && !initial.RgbLossless &&
                    h264Chroma is null && hevcChroma is null ? () => active?.LargeFrameLost() : null,
                VideoBootstrapStalled = auto ? () => active?.BootstrapStalled() == true : null,
                ProtectControlOnVideoFallback = auto && relay is null,
                RequestWallpaperThumbnail = requestWallpaper,
                RequestTextInjectionPolicy = smoke is null,
                RequestClipboardPull = smoke is null && _clipboard.IsChecked == true && _clipboardFiles.IsChecked == true,
                RequestClipboardRecovery = smoke is null && _clipboard.IsChecked == true,
                RequestClipboardImagePull = smoke is null && _clipboard.IsChecked == true,
                RequestClipboardTextWrite = smoke is null && _clipboard.IsChecked == true,
                RequestPointerSync = smoke is null,
                RequestPointerCompression = true,
                OfferMicrophone = smoke is null && MicrophoneOpusEncoder.IsPackaged,
                OpenDeviceKey = smoke is null ? () => identity!.Open() : null,
                RequestTotp = ct => Dispatcher.UIThread.InvokeAsync(() => Totp(ct, identity?.Id is not null))
            };
            DisplayWindows? windows = null;
            var networkDiagnostics = new Core.Diagnostics.NetworkDiagnosticRecorder();
            client.ConnectionStepChanged += networkDiagnostics.RecordConnectionStep;
            client.IceRecoveryDiagnostic += networkDiagnostics.RecordIceDiagnostic;
            client.PhaseChanged += phase => Dispatcher.UIThread.Post(() =>
            {
                if (_current != active || active is null || active.Token.IsCancellationRequested) return;
                _status.Text = phase switch
                {
                    ConnectionPhase.Connecting => Strings.Get("Viewer.StatusConnecting"),
                    ConnectionPhase.Authenticating => Strings.Get("Viewer.StatusAuthenticating"),
                    ConnectionPhase.AwaitingApproval => Strings.Get("Viewer.StatusAwaitingApproval"),
                    ConnectionPhase.Negotiating => Strings.Get("Viewer.StatusNegotiating"),
                    _ => _status.Text
                };
            });
            using var attempt = active = new DesktopAttempt(client, surface, a => Dispatcher.UIThread.Post(a), Ready, smoke?.Frames ?? 0,
                syncClipboard: smoke is null && _clipboard.IsChecked == true)
            {
                SoftwareOnly = smoke is null && initial.DecodeMode == VideoDecodeMode.Software,
                BitmapDisplay = smoke is null && !initial.Gpu,
                CodecPreference = codec,
                RecommendationGop = smoke is null && initial.NetworkRecommendations ? initial.VideoGopSeconds : null,
                VideoSizeChanged = smoke is not null ? null : (width, height) =>
                {
                    if (_current != active || active is null || active.Token.IsCancellationRequested) return;
                    SetFrameSize(width, height);
                },
                RequestedH264444 = initial.H264444,
                Chroma = h264Chroma, HevcChroma = hevcChroma,
                QualityPreference = initial.AutomaticQualityPreference,
                VerticalSync = initial.VerticalSync, ScalingFilter = initial.ScalingFilter, FileRate = initial.FileRate,
                ClipboardFileLimit = saved?.Preferences.ClipboardFileLimit ?? (smoke is null ? _library.ClipboardLimit : initial.ClipboardFileLimit),
                MarkerProbe = _inputMarkerProbe,
                CaptureReconnectFrame = smoke is null && _toolbarActive && _reconnect.Child is null,
                InputBlockedForReconnect = _reconnect.Child is not null,
                AudioSinkForVerification = _weakProbe is null ? null : () => new ContractAudioSink(),
                FrameForVerification = _weakProbe is null ? null : _weakProbe.Frame,
                PongForVerification = _weakProbe is null ? null : _weakProbe.Pong,
                AllowResolutionReduction = requested.AutomaticResolutionReduction,
                AutomaticCeiling = requested.AutomaticVideoQuality ? client.RequestedInitialVideoSettings : null,
                TextStatus = (sequence, status) =>
                {
                    if (_current == active) _textWindow?.Report(sequence, status);
                },
                ResolutionFailed = () =>
                {
                    if (_current == active && active is not null) _ = ResolutionDialog(this, null, active.Token);
                },
                ClipboardLimitExceeded = (count, limit) =>
                {
                    if (active is not null && _current == active && IsVisible && !active.Token.IsCancellationRequested)
                        ShowClipboardLimit(count, limit);
                },
                PasteStarted = (paste, sending) =>
                {
                    if (active is not null && _current == active && IsVisible && !active.Token.IsCancellationRequested)
                        new PasteWindow(this, paste, sending, active.Token).Show(this);
                },
                RemoteFilesAvailable = () =>
                {
                    if (_current != active || active?.Files?.Enabled != true || !_transfer.IsEnabled) return;
                    _fileStatus.IsVisible = true;
                    _fileStatus.Text = Strings.Get("Desktop.FilesAvailable");
                }
            };
            windows = new DisplayWindows(this, attempt,
                remoteShortcuts: () => _shortcuts.SelectedIndex == (int)WindowsShortcutMode.Remote,
                focusToolbar: () => _video.FocusToolbar?.Invoke());
            windows.TrackVisibility();
            using var registration = lifetime.Token.Register(attempt.Stop);
            _current = attempt;
            _status.Text = Strings.Get("Desktop.Connecting");
            ToolTip.SetTip(_stop, Strings.Get("Common.Cancel"));
            if (smoke is null)
            {
                _view = new(requested.Zoom, 0, 0);
                ShowZoom(requested.Zoom);
                attempt.SetViewport(_view);
            }
            attempt.SetVolume(_volume, _audioMuted);
            attempt.Microphone.Select(requested.MicrophoneDeviceId);
            attempt.Microphone.Adjust(requested.MicrophoneGain, requested.MicrophoneMuted);
            surface.InputFocusLost = attempt.Release;
            surface.InputCaptureLost = attempt.ReleaseButtons;
            surface.RenderInvalidated = attempt.Redraw;
            surface.InputBacklogExceeded = attempt.Stop;
            surface.RichInput = attempt.Input;
            surface.PointerMove = attempt.Move;
            surface.PreparePointerAction = keepHeld => IsActive ? attempt.PreparePointerModifiers(keepHeld) : null;
            try
            {
                if (smoke is null)
                {
                    bool usingPending = false;
                    if (password.Length == 0)
                    {
                        try
                        {
                            var pending = _savePassword.IsChecked == true ? _library.PendingPassword(saved, _selectedLogin, user) : null;
                            password = pending ?? _library.ReadPassword(saved, _selectedLogin, user) ?? "";
                            usingPending = savePassword = pending is not null;
                            usedCredential = saved?.CredentialId;
                        }
                        catch (Exception error) when (CredentialError(error)) { password = ""; }
                        if (password.Length == 0)
                        {
                            _status.Text = Strings.Get("Desktop.NoPassword");
                            return 1;
                        }
                    }
                    bool differentUser = saved?.CredentialId is not null && saved.UserName != user;
                    if (differentUser && savePassword)
                    {
                        _status.Text = Strings.Get("Desktop.OtherPassword");
                        return 1;
                    }
                    identity ??= new DesktopIdentity(differentUser ? null : saved, !differentUser && _remember.IsChecked == true);
                    var pin = approved ?? saved?.VerifiedHostFingerprint ?? "";
                    if (route is not null && pin.Length != 0 && !route.MatchesFingerprint(pin))
                        throw new System.Security.Authentication.AuthenticationException("Relay identity changed");
                    bool StillSelected() => !usingPending ||
                        _library.PendingPassword(LoadLogin(), _selectedLogin, user) == password;
                    async Task<bool> ConfirmFirstContact(string presented, CancellationToken ct) =>
                        await Confirm(presented, ct) && StillSelected();
                    string? deviceCredential = null;
                    try { deviceCredential = PasswordLoginSettings.ReadDeviceCredential(endpoint.ToString()); }
                    catch (Exception error) when (CredentialError(error)) { }
                    await client.ConnectWithPassword(host, port, pin, user, password,
                        (presented, ct) => route is not null && !route.MatchesFingerprint(presented)
                            ? Task.FromResult(false) : Dispatcher.UIThread.InvokeAsync(() => ConfirmFirstContact(presented, ct)),
                        attempt.Token, reconnectOnly: approved is not null,
                        confirmTakeover: approved is not null ? null : ct => ConfirmTakeover(attempt, false, ct),
                        confirmRdpTakeover: approved is not null ? null : ct => ConfirmTakeover(attempt, true, ct),
                        deviceCredential: deviceCredential);
                    if (client.IssuedDeviceCredential is { Length: > 0 } issued)
                    {
                        try { PasswordLoginSettings.SaveDeviceCredential(endpoint.ToString(), issued); }
                        catch (Exception error) when (CredentialError(error)) { }
                    }
                    attempt.Token.ThrowIfCancellationRequested();
                    if (!StillSelected()) throw new System.Security.Authentication.AuthenticationException("Pending login revoked");
                    if (client.SignInGrant is null &&
                        (codec == VideoCodecPreference.Hevc && !client.Capabilities.Contains(MediaProtocol.Hevc) ||
                         codec == VideoCodecPreference.Av1 && !client.Capabilities.Contains(MediaProtocol.Av1) ||
                         codec == VideoCodecPreference.H264 && !client.Capabilities.Contains("h264")))
                        throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
                    if (approved is null && !differentUser && (saved is not null || _remember.IsChecked == true))
                    {
                        var record = _library.Remember(endpoint, user, client.VerifiedFingerprint, saved, route, identity.Id);
                        identity.Committed();
                        preferencesOwner = record;
                        if (savePassword)
                        {
                            try
                            {
                                usedCredential = _library.SetPassword(record, password);
                                preferencesOwner = record with { CredentialId = usedCredential };
                            }
                            catch (Exception error) when (CredentialError(error)) { saveFailed = true; }
                        }
                        if (_selectedLogin is { } selected && selected.Id == record.Id)
                            preferencesOwner = preferencesOwner is null ? null : preferencesOwner with { Preferences = selected.Preferences };
                        SaveSelection();
                    }
                    displayOwner = differentUser ? null : approved is null ? preferencesOwner : saved;
                    selection = new DisplaySelection(displayOwner?.PreferredDisplay);
                    _changeZoom = percent =>
                    {
                        if (_current != attempt || attempt.Token.IsCancellationRequested) return;
                        requested = VideoExperiencePresets.WithMatchingPreset(requested with { Zoom = percent });
                        LoadDraft(requested);
                        ApplyZoom(percent);
                        SaveSelection();
                    };
                    _saveMic = () =>
                    {
                        if (_current != attempt || attempt.Token.IsCancellationRequested) return;
                        var mic = attempt.Microphone;
                        requested = requested with { MicrophoneDeviceId = mic.DeviceId,
                            MicrophoneGain = mic.Gain, MicrophoneMuted = mic.Muted };
                        _draft = requested;
                        SaveSelection();
                    };
                    _preferredHeight = () => requested.VideoMaximumHeight;
                    _refreshQuality = () => RefreshQuality(attempt, requested, initial, client.SupportsVideoScaling);
                    _changeQuality = (next, target) =>
                    {
                        if (_current != attempt || attempt.Token.IsCancellationRequested) return;
                        var applied = next.AutomaticVideoQuality
                            ? AutomaticVideoQuality.Initial(target.FramesPerSecond, target.Bitrate, target.Generation,
                                next.AutomaticResolutionReduction, next.AutomaticQualityPreference)
                            : target;
                        if (!attempt.RequestQuality(applied, next.AutomaticVideoQuality, next.AutomaticResolutionReduction, next.AutomaticQualityPreference))
                        {
                            _status.Text = Strings.Get("Desktop.NotReady");
                            return;
                        }
                        if (next.AutomaticVideoQuality) attempt.AutomaticCeiling = target;
                        if (requested.Zoom != next.Zoom) ApplyZoom(next.Zoom);
                        requested = next;
                        LoadDraft(next);
                        _status.Text = RequiresReconnect(next, initial)
                            ? Strings.Get("Viewer.PresetReconnectNotice") : Strings.Get("Desktop.QualityRequested");
                        SaveSelection();
                    };
                    selectedHost = saved?.Id ?? identity.Id;
                    if (requestWallpaper && !differentUser && selectedHost is Guid wallpaperId)
                    {
                        string fingerprint = client.VerifiedFingerprint;
                        attempt.WallpaperReceived = (jpeg, digest) =>
                            pendingWallpaper = StoreWallpaper(wallpaperId, fingerprint, jpeg, digest);
                    }
                    if (preview != ThumbnailSourceMode.Off &&
                        !differentUser && selectedHost is Guid desktopId && !client.SignInGrant.HasValue &&
                        !client.SupportsLockedConsoleSas && !client.EndAfterSignIn)
                    {
                        string fingerprint = client.VerifiedFingerprint;
                        attempt.AutomaticThumbnail = preview == ThumbnailSourceMode.Automatic;
                        attempt.ThumbnailReceived = image =>
                            pendingWallpaper = StoreDesktop(attempt, pendingWallpaper, desktopId, fingerprint, preview, image);
                    }
                    approved = client.VerifiedFingerprint;
                    handoff = null;
                    endAfterSignIn = client.EndAfterSignIn;
                    connectedAt = Stopwatch.GetTimestamp();
                    log?.Record(SessionEvent.Connected);
                    EnableStatistics(attempt, client, log!.ActivityId, networkDiagnostics);
                    lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                }
                else
                {
                    if (host != "127.0.0.1" || smoke.Frames is < 1 or > 1800 ||
                        string.IsNullOrEmpty(smoke.Fingerprint) || string.IsNullOrEmpty(smoke.Token)) throw new InvalidDataException();
                    await client.Connect(host, port, smoke.Fingerprint, smoke.Token, attempt.Token);
                }
                if (authorized is not null)
                {
                    attempt.Token.ThrowIfCancellationRequested();
                    authorized();
                    authorized = null;
                }
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                await attempt.Run();
                if (smoke is not null)
                {
                    Content = null;
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    bool released = GraphicsDiagnostics.Resources().Empty;
                    string renderer = attempt.BitmapFrames == 0 ? "d3d11" : "cpu-or-fallback";
                    bool pass = released && (!smoke.RequireGpu || attempt.BitmapFrames == 0 && attempt.ReadbackBytes == 0) && attempt.Submitted >= smoke.Frames * .9 && attempt.Received == smoke.Frames;
                    Console.WriteLine("viewer_result " + JsonSerializer.Serialize(new
                    {
                        client = "avalonia",
                        pid = Environment.ProcessId,
                        scenario = smoke.RequireGpu ? "gpu" : "compatibility",
                        renderer,
                        received = attempt.Received,
                        submitted = attempt.Submitted
                    }));
                    Console.WriteLine((pass ? "PASS Avalonia " : "FAIL Avalonia ") + $"renderer={renderer} gpu_frames={attempt.Submitted - attempt.BitmapFrames} cpu_frames={attempt.BitmapFrames} full_frame_readback_bytes={attempt.ReadbackBytes} gpu_busy={attempt.Busy} resources_empty={released} received_frames={attempt.Received} " +
                        attempt.Metrics.Report(attempt.Received - attempt.Submitted, 0));
                    return pass ? 0 : 1;
                }
                _status.Text = saveFailed ? Strings.Get("Desktop.SaveUnconfirmed") : Strings.Get("Desktop.Disconnected");
                return 0;
            }
            catch (Exception error) when (connectedAt != 0 && !endAfterSignIn && ConnectionRecovery.IsTransient(error))
            {
                handoff = SignInHandoff.From(client);
                still = attempt.ReconnectFrame;
                if (windows.Count > 0 && handoff is null) splitLayout = windows.SaveLayout();
                throw;
            }
            finally
            {
                log?.Frames(attempt.Received, attempt.Submitted, attempt.BitmapFrames, attempt.Busy);
                if (connectedAt != 0 && attempt.Received > 0 && Stopwatch.GetElapsedTime(connectedAt) >= TimeSpan.FromSeconds(30))
                    recovery.Stable();
                requiresTcp = client.RequiresTcpRecovery;
                routeChanged = attempt.RouteProbe.ChangePending;
                _limitNotice?.Close();
                DisableStatistics();
                await windows.End();
                _textWindow?.Close();
                _secureAttention.IsVisible = false;
                _remoteShortcuts.Hide();
                _sessionMenu.Hide();
                _saveMic = null;
                _changeQuality = null;
                _resizeQuality.Stop();
                _followWindow = false;
                _windowHeight = null;
                _preferredHeight = null;
                _refreshQuality = null;
                _qualityMenu.Items.Clear();
                _changeZoom = null;
                HideRefreshOffer();
                _current = null;
                SetFrameSize(0, 0);
                _capturePreview.IsVisible = false;
                RefreshMicrophone();
                _transfer.IsEnabled = true;
                _fileStatus.IsVisible = _cancelTransfer.IsVisible = false;
                _fileStatus.Text = "";
                _video.IsVisible = false;
                _displayUnavailable.IsVisible = false;
                surface.RichInput = null;
                surface.PointerMove = null;
                surface.PreparePointerAction = null;
                surface.InputBacklogExceeded = surface.InputFocusLost = surface.InputCaptureLost = surface.RenderInvalidated = null;
                surface.ReleaseInputCapture();
                surface.SetHostPointer(false);
                // The worker has retired. Drop the native child and its last
                // pixels before a new login can attach to the same window.
                _videoSlot.Child = null;
                await pendingWallpaper;
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }

            void RememberDisplay(string identity)
            {
                if (displayOwner is null || displayOwner.VerifiedHostFingerprint != approved ||
                    displayOwner.PreferredDisplay == identity) return;
                try { displayOwner = _library.RememberDisplay(displayOwner, identity); }
                catch (Exception error) when (CredentialError(error))
                {
                    saveFailed = true;
                    _status.Text = Strings.Get("Desktop.SaveUnconfirmed");
                }
            }

            void Ready(DisplaySessionInfo? state)
            {
                if (active is null || _current != active || active.Token.IsCancellationRequested || state is null) return;
                if (_reconnect.Child is not null)
                {
                    EndReconnect();
                    active.CaptureReconnectFrame = true;
                    active.InputBlockedForReconnect = false;
                    if (IsActive) _video.Surface.FocusInput();
                }
                _displayUnavailable.IsVisible = state.Unavailable;
                _video.IsVisible = !state.Unavailable;
                _status.Text = state.Unavailable ? Strings.Get("Desktop.DisplayMissing") : active.BitmapFrames > 0 ? Strings.Get("Desktop.Bitmap") : Strings.Get("Desktop.Connected");
                if (saveFailed) _status.Text += Strings.Get("Desktop.SaveWarning");
                _capturePreview.IsVisible = active.ThumbnailReceived is not null && active.BitmapFrames > 0;
                _managerOwner?.UpdateBadges();
                ToolTip.SetTip(_stop, Strings.Get("Desktop.Disconnect"));
                RefreshMicrophone();
                if (smoke is null && !state.Unavailable && (_view.PanX != 0 || _view.PanY != 0))
                    UpdateViewport(_view with { PanX = 0, PanY = 0 });
                _textWindow?.Close();
                windows!.CountChanged = null;
                windows.CloseAll();
                _screens.Children.Clear();
                if (selection?.Presented(state, RememberDisplay) is { } restore &&
                    active.Select(restore, state.Generation)) return;
                bool mixed = state.Displays.Select(item => (item.DpiX, item.DpiY, item.Rotation)).Distinct().Skip(1).Any();
                foreach (var id in state.Allowed)
                {
                    var label = id == "all" ? Strings.Get("Ui.SessionToolbar.Text119") :
                        state.Displays.Single(display => display.Id == id).ToString();
                    var button = new Button
                    {
                        Content = new TextBlock { Text = (id == state.Selected ? "✓  " : "    ") + label,
                            TextWrapping = TextWrapping.Wrap, MaxWidth = 252 },
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    if (id == "all" && mixed) ToolTip.SetTip(button, Strings.Get("Viewer.MixedDisplayLayout"));
                    button.Click += (_, _) =>
                    {
                        if (_current != active || active.Token.IsCancellationRequested) return;
                        _sessionMenu.Hide();
                        if (id == state.Selected && !state.Unavailable)
                        {
                            if (!active.IsPresented(state.Generation)) return;
                            selection?.Requested(state, id);
                            selection?.Presented(state, RememberDisplay);
                            return;
                        }
                        if (!active.Select(id, state.Generation)) return;
                        _textWindow?.Close();
                        selection?.Requested(state, id);
                        windows.CloseAll();
                        _screens.Children.Clear();
                    };
                    _screens.Children.Add(button);
                }
                var resolution = ResolutionOptions(state, active, windows);
                if (resolution is not null) _screens.Children.Add(resolution);
                var separate = new Avalonia.Controls.Primitives.ToggleButton
                {
                    Content = Strings.Get("Viewer.SeparateDisplayWindows"),
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                if (active.Regions(state).Length > 1)
                {
                    ToolTip.SetTip(separate, Strings.Get("Viewer.SeparateDisplayWindowsTip"));
                    separate.Click += (_, _) =>
                    {
                        if (_current != active || !active.IsPresented(state.Generation)) return;
                        _sessionMenu.Hide();
                        if (windows.Count > 0) windows.CloseAll();
                        else windows.Open(state);
                    };
                    _screens.Children.Add(separate);
                }
                void UpdateSplit()
                {
                    separate.IsChecked = windows.Count != 0;
                    if (resolution is not null) resolution.IsEnabled = windows.Count == 0;
                }
                windows.CountChanged = UpdateSplit;
                if (splitLayout is not null && !state.Unavailable)
                {
                    windows.Open(state, splitLayout);
                    splitLayout = null;
                }
                UpdateSplit();
                if (!state.Unavailable) surface.FocusInput();
            }
        }

    }

    private void RefreshSecureAttention() => _secureAttention.IsVisible = _current?.CanSendSecureAttention == true;

    private Expander? ResolutionOptions(DisplaySessionInfo state, DesktopAttempt attempt, DisplayWindows windows)
    {
        if (state.Resolution is not { } menu || HostResolutionMenu.Target(state) is not { } target) return null;
        var current = new DesktopSize(target.Bounds.Width, target.Bounds.Height);
        var options = new StackPanel { Spacing = 3 };
        foreach (var mode in menu.Modes)
        {
            var button = new Button
            {
                Content = mode == menu.Original ? Strings.Format("Viewer.RestoreResolution", mode) : mode.ToString(),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            button.Click += async (_, _) =>
            {
                if (_current != attempt || !attempt.InputReady || !attempt.IsPresented(state.Generation) ||
                    windows.Count != 0) return;
                _sessionMenu.Hide();
                string message = Strings.Format("Viewer.ConfirmResolution", target.Id, current, mode);
                if (!await ResolutionDialog(this, message, attempt.Token)) return;
                if (_current != attempt || attempt.Token.IsCancellationRequested) return;
                if (windows.Count != 0 || !attempt.ChangeResolution(state.Generation, mode))
                    await ResolutionDialog(this, null, attempt.Token);
            };
            options.Children.Add(button);
        }
        return new Expander
        {
            Header = $"{Strings.Get("Viewer.HostResolution")} · {current}",
            HorizontalAlignment = HorizontalAlignment.Stretch, Content = options
        };
    }

    internal static async Task<bool> ResolutionDialog(Window owner, string? confirmation, CancellationToken token)
    {
        if (!owner.IsVisible || token.IsCancellationRequested) return false;
        var cancel = new Button { Content = Strings.Get(confirmation is null ? "Common.Close" : "Admission.Cancel"),
            IsCancel = true, IsDefault = true };
        var apply = new Button { Content = Strings.Get("Ui.SessionToolbar.Text228"), IsVisible = confirmation is not null };
        var dialog = new Window
        {
            Title = Strings.Get("Viewer.HostResolution"), Width = 480, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new(22), Spacing = 18, Children =
            {
                new TextBlock { Text = confirmation ?? Strings.Get("Viewer.ResolutionFailed"), TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8, Children = { cancel, apply } }
            }}
        };
        cancel.Click += (_, _) => dialog.Close(false);
        apply.Click += (_, _) => dialog.Close(true);
        dialog.Opened += (_, _) => cancel.Focus();
        using var registration = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close(false);
        }));
        return await dialog.ShowDialog<bool>(owner) && !token.IsCancellationRequested && confirmation is not null;
    }

    private Task<bool> ConfirmTakeover(DesktopAttempt attempt, bool rdp, CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_current != attempt || attempt.Token.IsCancellationRequested || ct.IsCancellationRequested) return false;
            var warning = rdp ? Strings.Get("Desktop.RdpWarning") : Strings.Get("Desktop.ViewerWarning");
            return await Prompt(Strings.Get("Desktop.Takeover"), warning, null, ct, Strings.Get("Desktop.ConfirmTakeover")) &&
                _current == attempt && !attempt.Token.IsCancellationRequested;
        });

    private async Task<bool> Confirm(string pin, CancellationToken ct) =>
        await Prompt(Strings.Get("Desktop.VerifyPin"), pin, null, ct);

    private static string DescribeConnectionError(Exception error) => error switch
    {
        RemoteSessionEndedException { Reason: SessionEndReason.ReplacedByViewer } => Strings.Get("Desktop.Replaced"),
        RemoteSessionEndedException { Reason: SessionEndReason.WindowsLocked } => Strings.Get("Viewer.SessionEndedLocked"),
        RemoteSessionEndedException { Reason: SessionEndReason.WindowsSessionChanged } => Strings.Get("Viewer.SessionEndedSessionChanged"),
        RemoteSessionEndedException { Reason: SessionEndReason.MaximumDuration } => Strings.Get("Viewer.SessionEndedMaxDuration"),
        RemoteSessionEndedException { Reason: SessionEndReason.InputIdleTimeout } => Strings.Get("Viewer.SessionEndedIdle"),
        RemoteSessionEndedException => Strings.Get("Desktop.Ended"),
        NotSupportedException unsupported when unsupported.Message == Strings.Get("Viewer.CodecUnavailable") => unsupported.Message,
        UdpMediaUnavailableException => Strings.Get("Desktop.UdpError"),
        HostAdmissionException { Reason: "takeover-cancel-v5" } => Strings.Get("Desktop.TakeoverCancelled"),
        HostAdmissionException { Reason: "admission-busy-v5" or "admission-pending-v5" } => Strings.Get("Desktop.Busy"),
        HostAdmissionException { Reason: "admission-rdp-takeover-failed-v1" } => Strings.Get("Desktop.RdpError"),
        HostAdmissionException { Reason: "admission-rdp-taken-over-v1" } => Strings.Get("Viewer.RdpTakenOver"),
        HostAdmissionException { Reason: "admission-stale-v5" } => Strings.Get("Desktop.Stale"),
        HostAdmissionException { Reason: "admission-rate-limited-v5" } => Strings.Get("Viewer.RateLimited"),
        HostAdmissionException { Reason: "admission-desktop-unavailable-v5" } => Strings.Get("Viewer.DesktopUnavailable"),
        HostAdmissionException { Reason: "locked-console-unsupported-v1" } => Strings.Get("Viewer.LockedConsoleUnsupported"),
        HostAdmissionException { Reason: "locked-console-occupied-v1" } => Strings.Get("Viewer.LockedConsoleOccupied"),
        HostConsentRejectedException => Strings.Get("Desktop.Denied"),
        FullControlInputUnavailableException => Strings.Get("Viewer.FullControlUnavailable"),
        DirectAddressFamilyUnavailableException => Strings.Get("Viewer.AddressFamilyUnavailable"),
        RequiredConnectionPathUnavailableException => Strings.Get("Viewer.RequiredPathUnavailable"),
        System.Security.Authentication.AuthenticationException => Strings.Get("Desktop.AuthFailed"),
        _ => Strings.Format("Desktop.ConnectFailed", error.GetType().Name)
    };

    private async Task<TotpAnswer?> Totp(CancellationToken ct, bool persistent)
    {
        ct.ThrowIfCancellationRequested();
        var code = new TextBox { MaxLength = 6, PasswordChar = '●' };
        var errorText = new TextBlock { Foreground = Brushes.IndianRed, FontSize = 12, IsVisible = false };
        var remember = new CheckBox { Content = Strings.Get("Desktop.RememberOtp"), IsVisible = persistent };
        var yes = new Button { Content = Strings.Get("Desktop.Verify"), IsDefault = true };
        var no = new Button { Content = Strings.Get("Common.Cancel"), IsCancel = true };
        var panel = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock { Text = Strings.Get("Desktop.Otp"), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = Strings.Get("Admission.EnterTotp"), TextWrapping = TextWrapping.Wrap },
                code, errorText, remember,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 12, Children = { no, yes } }
            }
        };
        var dialog = new Window
        {
            Title = Strings.Get("Desktop.Otp"), Width = 420, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel
        };
        yes.Click += (_, _) =>
        {
            if (!TotpExchange.IsCode(code.Text ?? ""))
            {
                errorText.Text = Strings.Get("Admission.InvalidTotp");
                errorText.IsVisible = true;
                code.Focus();
                return;
            }
            dialog.Close(true);
        };
        no.Click += (_, _) => dialog.Close(false);
        dialog.Opened += (_, _) => code.Focus();
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(false); }));
        return await dialog.ShowDialog<bool>(this) && !ct.IsCancellationRequested
            ? new(code.Text ?? "", persistent && remember.IsChecked == true) : null;
    }

    private async Task<bool> Prompt(string title, string text, Control? field, CancellationToken ct, string? accept = null, Window? owner = null)
    {
        ct.ThrowIfCancellationRequested();
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 14 };
        var dialog = new Window
        {
            Title = title,
            Width = 680,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel
        };
        panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (text.Length > 0) panel.Children.Add(new SelectableTextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        if (field is not null) panel.Children.Add(field);
        var yes = new Button { Content = accept ?? (field is null ? Strings.Get("Desktop.ConfirmPin") : Strings.Get("Desktop.Verify")) };
        var no = new Button { Content = Strings.Get("Common.Cancel") };
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { no, yes } });
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(false); }));
        return await dialog.ShowDialog<bool>(owner ?? this) && !ct.IsCancellationRequested;
    }
}
