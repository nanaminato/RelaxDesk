using RelaxDesk.SharedUI;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Viewer.Devices;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Viewer.Session;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private DeviceRelayTarget? _relayTarget;
    private string SessionEndpoint => _relayTarget is { } route ? $"{Strings.Get("Directory.DeviceId")} {route.DeviceId}" : host.Text;

    private bool _optionsExpanded, _desktopView, _managedClipboardBusy;
    private Rect _connectionBounds;
    private WindowState _connectionWindowState;
    private readonly ConnectionBarPreferences _connectionBarPreferences = new();

    private void ConfigureInterface()
    {
        InitializeComponent();
        DesktopAppearance.ApplyWindowChrome(this);
        openDirectory.Click += async (_, _) =>
        {
            if (_managedComputer || _connectionRun is not null) return;
            var preferences = new DirectoryPreferences(host: false);
            try
            {
                var library = new ComputerLibrary(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "RelaxDesk", "preferences"));
                var legacy = App.VerificationMode ? null : preferences.Read();
                var collection = await library.Load(legacy);
                if (legacy is not null)
                {
                    try { preferences.Write(null); }
                    catch (Exception error) when (ComputerLibrary.StorageError(error))
                    { ViewerSessionLog.Record("directory-legacy-clear-failed", error); }
                }
                if (_managedComputer || _connectionRun is not null) return;
                var servers = ComputerLibrary.DirectoryChoices(collection);
                var currentServer = _relayTarget?.Directory ?? legacy;
                while (true)
                {
                    var dialog = new DeviceDirectoryWindow(this, _ => { }, currentServer, viewer: true,
                        selected: SetRelayTarget, knownServers: servers, accessStatus: DirectoryAccess.StatusAsync,
                        manageServers: true, rememberServer: async server =>
                        {
                            collection = await library.RememberDirectory(server);
                            currentServer = server;
                        });
                    dialog.ShowDialog();
                    if (!dialog.ManageServersRequested) break;
                    var manager = new RelayServersWindow(this, servers,
                        async server =>
                        {
                            collection = await library.RememberDirectory(server);
                            currentServer = server;
                        },
                        async server =>
                        {
                            if (ComputerLibrary.DirectoryInUse(collection, server)) return false;
                            collection = await library.ForgetDirectory(server);
                            if (currentServer is not null && DeviceDirectoryCatalog.Same(currentServer, server))
                                currentServer = null;
                            return true;
                        });
                    manager.ShowDialog();
                    servers = ComputerLibrary.DirectoryChoices(collection);
                    currentServer = currentServer is null ? servers.FirstOrDefault() :
                        servers.FirstOrDefault(server => DeviceDirectoryCatalog.Same(server, currentServer)) ?? servers.FirstOrDefault();
                    if (_managedComputer || _connectionRun is not null) break;
                }
            }
            catch (Exception error) when (ComputerLibrary.StorageError(error))
            {
                ViewerSessionLog.Record("directory-open-failed", error);
                LocalizedText.Bind<TextBlock>(status, "Text", "Directory.Unavailable");
            }
        };
        clearRelayTarget.Click += (_, _) => SetRelayTarget(null);
        optionsButton.Click += (_, _) => SetOptionsExpanded(!_optionsExpanded);
        connectionSpinnerHost.Content = FluentMotion.CreateProgressRing(14, 1.8);
        managedHeroRingHost.Content = FluentMotion.CreateProgressRing(72, 2.5);
        connectionOptions.SelectionChanged += (_, e) =>
        {
            if (e.Source == connectionOptions && connectionOptions.SelectedContent is UIElement tabContent)
                FluentMotion.PlayEntrance(tabContent, offsetY: 10, durationMs: 180);
        };
        cancelConnection.Click += (_, _) =>
        {
            if (_connectionRun is not null) StopConnection();
            else Close();
        };
        disconnect.IsEnabledChanged += (_, _) => disconnect.Visibility =
            disconnect.IsEnabled && !_managedSession ? Visibility.Visible : Visibility.Collapsed;
        ConfigureErrorDetails();
        ConfigureViewport();
        ConfigurePointerPresentation();
        if (!_managedComputer) ConfigureConnectionHistory();
        resetPin.Click += (_, _) =>
        {
            if (CurrentCredentialEndpoint() is not { } endpoint) return;
            if (!FluentDialog.Confirm(this, Strings.Get("Ui.ViewerWindow.Text376"), Strings.Get("Ui.ViewerWindow.Text378"),
                tone: FluentDialogTone.Warning, destructive: true)) return;
            if (_managedComputer)
            {
                _pendingTrustReset = endpoint;
                resetPin.IsEnabled = false;
                LocalizedText.Bind(status, "Text", "Devices.PendingTrustReset");
                return;
            }
            try
            {
                if (_relayTarget is null) PasswordLoginSettings.ClearServerTrust(endpoint);
                else PasswordLoginSettings.SaveServerPin(endpoint, null);
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException) { LocalizedText.Bind(status,"Text","Ui.ViewerWindow.Text289"); }
        };
        if (!_managedComputer) ConfigureSavedCredentials();
        ConfigurePreferences();
        ConfigureLanguageSelector();
    }

    private void SetRelayTarget(DeviceRelayTarget? target)
    {
        _relayTarget = target;
        directEndpointRow.Visibility = target is null ? Visibility.Visible : Visibility.Collapsed;
        relayEndpointRow.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
        connectionHistoryPanel.IsEnabled = target is null;
        if (_managedComputer) _editorEndpointChanged?.Invoke();
        else LoadSavedCredential(endpointChanged: true);
        if (target is not null)
        {
            LocalizedText.Bind(relayEndpointLabel, "Text", "Directory.RelaySelected", target.DeviceId);
            loginName.Focus();
        }
    }

    private void ConfigureLanguageSelector()
    {
        var manager = LocalizationManager.Current;
        languageSelector.ItemsSource = manager.AvailableLanguages;
        languageSelector.SelectedValue = manager.CurrentLanguageCode;
        languageSelector.SelectionChanged += (_, _) =>
        {
            if (languageSelector.SelectedItem is LanguageOption option && !string.Equals(option.Code, manager.CurrentLanguageCode, StringComparison.OrdinalIgnoreCase))
                manager.SetLanguage(option.Code);
        };
        EventHandler changed = (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                LocalizedText.Bind(optionsButton,"Content",_optionsExpanded ? "Viewer.HideOptions" : "Viewer.ShowOptions");
                if (!string.Equals(languageSelector.SelectedValue as string, manager.CurrentLanguageCode, StringComparison.OrdinalIgnoreCase))
                    languageSelector.SelectedValue = manager.CurrentLanguageCode;
                _videoMenuState=null;RefreshVideoSettingsMenu();RefreshDisplayMenu();
                UpdateViewTitle();
            });
        };
        manager.LanguageChanged += changed;
        Closed += (_, _) => manager.LanguageChanged -= changed;
    }

    internal void SetOptionsExpanded(bool expanded)
    {
        if (expanded == _optionsExpanded) return;
        if (expanded) { basicConnection.Child = null; generalTab.Content = signInForm; }
        else { generalTab.Content = null; basicConnection.Child = signInForm; }
        _optionsExpanded = expanded;
        connectionOptions.SelectedIndex = 0;
        connectionOptions.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        basicConnection.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        FluentMotion.PlayEntrance(expanded ? connectionOptions : basicConnection, offsetY: 10, durationMs: 180);
        LocalizedText.Bind(optionsButton,"Content",expanded ? "Viewer.HideOptions" : "Viewer.ShowOptions");
        Height = Math.Min(expanded ? 610 : 480, SystemParameters.WorkArea.Height);
    }

    private void UpdateConnectionMotion(bool busy, bool animateStatus)
    {
        if (_managedSession)
        {
            connectionProgress.Visibility = Visibility.Collapsed;
            connectionSpinnerHost.Visibility = Visibility.Collapsed;
            managedHeroRingHost.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            managedHeroProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            FluentMotion.SetStatusPulse(managedHeroHalo, busy);

            if (_connectionPhase == ConnectionPhase.Failed)
            {
                managedHeroHalo.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "DangerSurface");
                managedHeroIcon.Text = "\uEA39";
                managedHeroIcon.SetResourceReference(TextBlock.ForegroundProperty, "DangerText");
                managedHeroStatus.SetResourceReference(TextBlock.ForegroundProperty, "DangerText");
                FluentMotion.PlayPopIn(managedHeroHalo, fromScale: 0.85, durationMs: 170);
            }
            else
            {
                managedHeroHalo.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ControlSelection");
                managedHeroIcon.Text = "\uE7F4";
                managedHeroIcon.SetResourceReference(TextBlock.ForegroundProperty, "ControlAccentText");
                managedHeroStatus.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
            }
            if (animateStatus) FluentMotion.PlaySlideIn(managedHeroStatus, offsetY: 6, durationMs: 150);
            return;
        }

        var nextVisibility = busy ? Visibility.Visible : Visibility.Collapsed;
        bool started = busy && connectionProgress.Visibility != Visibility.Visible;
        connectionProgress.Visibility = nextVisibility;
        connectionSpinnerHost.Visibility = nextVisibility;
        if (started) FluentMotion.PlaySlideIn(connectionProgress, offsetY: -3, durationMs: 140);
        if (animateStatus) FluentMotion.PlaySlideIn(status, offsetY: 5, durationMs: 140);
    }

    private SessionToolbar? _sessionToolbar;
    internal SessionToolbar? Toolbar => _sessionToolbar;
    internal bool DesktopFillsClient => windowToolbar.Visibility == Visibility.Collapsed && connectionFooter.Visibility == Visibility.Collapsed;
    internal void AddToolbarTestSurface(NativeVideoHost surface) => renderPanel.Children.Add(surface);
    internal bool ConnectionPanelVisible => connectionOverlay.Visibility == Visibility.Visible;
    internal bool BasicConnectionReady => host.IsVisible && port.IsVisible && pinnedConnection.IsChecked != true;
    internal void SetConnectionText(string text) => invitation.Text = text;

    private Task<bool> ConfirmPasswordServer(string pin, CancellationToken cancellation) =>
        ConfirmAdmissionDecision(Strings.Format("Ui.ViewerWindow.Text457", pin),
            "Ui.ViewerWindow.Text344", "Admission.Continue", cancellation);

    private Task<TotpAnswer?> RequestTotpCode(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _reconnectCover?.ClearFrame();
        var body = new StackPanel();
        var prompt = new TextBlock { Text = Strings.Get("Admission.EnterTotp"), TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
        prompt.SetResourceReference(TextBlock.ForegroundProperty, "ControlText");
        body.Children.Add(prompt);
        var input = new TextBox { MaxLength = 6, Margin = new Thickness(0, 12, 0, 12) };
        body.Children.Add(input);
        var remember = new CheckBox { Content = Strings.Get("Admission.RememberDevice") };
        body.Children.Add(remember);

        var dialog = FluentDialog.CreateShell(this, Strings.Get("Admission.Authentication"), body, out var actions,
            width: 440, headerTone: FluentDialogTone.Security, headerTitle: Strings.Get("Admission.Authentication"));
        var proceed = FluentDialog.CreateButton(Strings.Get("Admission.Continue"), primary: true, isDefault: true, margin: new Thickness(0, 0, 8, 0));
        var cancel = FluentDialog.CreateButton(Strings.Get("Admission.Cancel"), isCancel: true);
        proceed.Click += (_, _) =>
        {
            if (TotpExchange.IsCode(input.Text)) dialog.DialogResult = true;
        };
        cancel.Click += (_, _) => dialog.DialogResult = false;
        actions.Children.Add(proceed);
        actions.Children.Add(cancel);

        dialog.Loaded += (_, _) => input.Focus();
        using var registration = ct.Register(() => _ = Dispatcher.BeginInvoke(() => { if (dialog.IsVisible) dialog.Close(); }));
        bool accepted = dialog.ShowDialog() == true;
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<TotpAnswer?>(accepted ? new(input.Text.Trim(), remember.IsChecked == true) : null);
    }

    private Task<bool> ConfirmSessionTakeover(CancellationToken ct) => ConfirmSessionTakeover(ct, "Admission.TakeoverBody");

    private Task<bool> ConfirmSessionTakeover(CancellationToken ct, string body) =>
        ConfirmAdmissionDecision(Strings.Get(body), "Admission.TakeoverTitle", "Admission.TakeoverAction", ct);

    private Task<bool> ConfirmAdmissionDecision(string body, string title, string action, CancellationToken ct) =>
        Task.FromResult(FluentDialog.Confirm(this, body, Strings.Get(title),
            confirmText: Strings.Get(action), cancelText: Strings.Get("Admission.Cancel"),
            tone: FluentDialogTone.Security, defaultConfirm: false, cancellation: ct));

    private void ApplyInvitation()
    {
        if (string.IsNullOrWhiteSpace(invitation.Text)) return;
        var code = ConnectionInvitation.Parse(invitation.Text);
        if (_smoke is not null && (code.Host != _smoke.Host || code.Port != _smoke.Port)) throw new InvalidOperationException("Smoke invitation endpoint mismatch");
        host.Text = code.Host; port.Text = code.Port.ToString(); fingerprint.Text = code.Fingerprint; token.Password = code.Token;
        pinnedConnection.IsChecked = true;
    }
    internal void ShowConnectedView(bool connected)
    {
        if (connected && !_desktopView)
        {
            _connectionBounds = new Rect(Left, Top, Width, Height);
            _connectionWindowState = WindowState;
            MinWidth = 680; MinHeight = 480;
            if (WindowState == WindowState.Normal) { Width = 1100; Height = 750; }
        }
        connectionOverlay.Visibility = connected || _managedSession ? Visibility.Collapsed : Visibility.Visible;
        managedConnectingOverlay.Visibility = !connected && _managedSession ? Visibility.Visible : Visibility.Collapsed;
        windowToolbar.Visibility = connected || _managedSession ? Visibility.Collapsed : Visibility.Visible;
        connectionFooter.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        if (connected)
        {
            FluentMotion.SetStatusPulse(managedHeroHalo, false);
            UpdateConnectionMotion(busy: false, animateStatus: false);
            if (_sessionToolbar is null)
            {
                _sessionToolbar = new SessionToolbar(this, ToggleFullScreen, () => disconnect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)),
                    _session is null ? null : SendShortcut, ReleaseHeldInputs, _connectionBarPreferences);
                _sessionToolbar.SetProtectedFolderCopy(CanStageProtectedFolderCopy, StageProtectedFolderCopy);
            }
            _sessionToolbar.SetSession(SessionEndpoint, _fullScreen);
            _sessionToolbar.SetRemoteShortcuts(_inputAuthorized);
            _sessionToolbar.SetTextInput(_inputAuthorized&&_inputVersion==2?OpenTextInput:null);
            _sessionToolbar.SetSecureAttention(_lockedConsoleInput && _inputAuthorized ? SendSecureAttention : null);
            RefreshMicrophoneMenu();
            RefreshDisplayMenu();RefreshAudioToolbar();RefreshStatisticsToolbar();RefreshVideoSettingsMenu();_sessionToolbar.SetViewport(CurrentViewport,SetViewportZoom);
        }
        else
        {
            _localConnectionKeys.Clear();
            _sessionToolbar?.Dispose(); _sessionToolbar = null;
            if (_fullScreen) ToggleFullScreen();
            if (_desktopView)
            {
                MinWidth = 540; MinHeight = 450;
                WindowState = _connectionWindowState;
                if (WindowState == WindowState.Normal) { Width = _connectionBounds.Width; Height = _connectionBounds.Height; Left = _connectionBounds.Left; Top = _connectionBounds.Top; }
                if (!_managedSession) FluentMotion.PlayEntrance(connectionCard, offsetY: 12, durationMs: 190);
            }
        }
        _desktopView = connected;
        SetPointerPresentation(false);
        if (_sessionToolbar is not null)
        {
            _sessionToolbar.PointerRegionChanged = RefreshPointerPresentation;
            _sessionToolbar.MenuClosed = () => Dispatcher.BeginInvoke(FocusRemoteSurface);
        }
        renderPanel.Background = connected ? Brushes.Black : Background;
        UpdateViewTitle();
        if (connected) { invitation.Clear(); token.Clear(); }
    }

    private void UpdateViewTitle()
    {
        Title = _desktopView ? _previewing ? Strings.Get("Ui.ViewerWindow.Text044") : Strings.Format("Ui.ViewerWindow.Text058", _managedName ?? SessionEndpoint) : _managedName ?? Strings.Get("Viewer.WindowTitle");
        if (_desktopView && !_previewing && _sessionPaths is { } paths)
            Title = paths.Describe() + " · " + Title;
        if (_desktopView && _managedClipboardBusy)
            Title += " · " + Strings.Get("Devices.ClipboardBusy");
        if (_desktopView && !_previewing && _fileClipboardStatus.Length > 0)
            Title += " · " + _fileClipboardStatus;
    }
    internal void StartLocalPreview()
    {
        if (_session is not null) return;
        StopLocalPreview(); _previewing = true; disconnect.IsEnabled = true; ShowConnectedView(true);
        int frame = 0;
        void Draw()
        {
            image.Source = BitmapSource.Create(960, 540, 96, 96, PixelFormats.Bgr32, null, CodecVerification.Pattern(960, 540, frame++ % 200), 960 * 4);
            SetViewportVideoSize(960,540);
            LocalizedText.Bind(status,"Text","Ui.ViewerWindow.Text335");
        }
        Draw(); _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(100) }; _previewTimer.Tick += (_, _) => Draw(); _previewTimer.Start();
    }
    internal void StopLocalPreview()
    {
        if (!_previewing) return;
        _previewTimer?.Stop(); _previewTimer = null; _previewing = false;EndViewport(); image.Source = null; disconnect.IsEnabled = false; ShowConnectedView(false); LocalizedText.Bind(status,"Text","Ui.ViewerWindow.Text506");
    }

    private bool IsLocalPointer(double x, double y) => _sessionToolbar?.BlocksPointer(x, y) == true;
    internal void ToggleFullScreen()
    {
        ReleaseHeldInputs();
        SetFullScreenPresentation(!_fullScreen);
        _sessionToolbar?.SetFullScreen(_fullScreen);
        Dispatcher.BeginInvoke(FocusRemoteSurface);
    }
}
