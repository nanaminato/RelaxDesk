using RelaxDesk.SharedUI;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaxDesk.Windows;
using RelaxDesk.Core;
using RelaxDesk.Core.Localization;
namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    DeviceRelayTarget? relayTarget;
    string SessionEndpoint => relayTarget is { } route ? $"{Strings.Get("Directory.DeviceId")} {route.DeviceId}" : host.Text;

    bool optionsExpanded, desktopView, managedClipboardBusy;
    Rect connectionBounds;
    WindowState connectionWindowState;
    readonly ConnectionBarPreferences connectionBarPreferences = new();

    void ConfigureInterface()
    {
        InitializeComponent();
        openDirectory.Click += (_, _) =>
        {
            if (managedComputer || connectionRun is not null) return;
            var preferences = new DirectoryPreferences(host: false);
            new DeviceDirectoryWindow(this, preferences.Write, preferences.Read(), viewer: true, selected: SetRelayTarget).ShowDialog();
        };
        clearRelayTarget.Click += (_, _) => SetRelayTarget(null);
        optionsButton.Click += (_, _) => SetOptionsExpanded(!optionsExpanded);
        cancelConnection.Click += (_, _) =>
        {
            if (connectionRun is not null) StopConnection();
            else Close();
        };
        disconnect.IsEnabledChanged += (_, _) => disconnect.Visibility =
            disconnect.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        ConfigureErrorDetails();
        ConfigureViewport();
        ConfigurePointerPresentation();
        if (!managedComputer) ConfigureConnectionHistory();
        resetPin.Click += (_, _) =>
        {
            if (CurrentCredentialEndpoint() is not { } endpoint) return;
            if (MessageBox.Show(this, Strings.Get("Ui.ViewerWindow.Text376"), Strings.Get("Ui.ViewerWindow.Text378"), MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            if (managedComputer)
            {
                pendingTrustReset = endpoint;
                resetPin.IsEnabled = false;
                LocalizedText.Bind(status, "Text", "Devices.PendingTrustReset");
                return;
            }
            try
            {
                if (relayTarget is null) PasswordLoginSettings.ClearServerTrust(endpoint);
                else PasswordLoginSettings.SaveServerPin(endpoint, null);
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException) { LocalizedText.Bind(status,"Text","Ui.ViewerWindow.Text289"); }
        };
        if (!managedComputer) ConfigureSavedCredentials();
        ConfigurePreferences();
        ConfigureLanguageSelector();
    }

    void SetRelayTarget(DeviceRelayTarget? target)
    {
        relayTarget = target;
        directEndpointRow.Visibility = target is null ? Visibility.Visible : Visibility.Collapsed;
        relayEndpointRow.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
        connectionHistoryPanel.IsEnabled = target is null;
        if (managedComputer) EditorEndpointChanged?.Invoke();
        else LoadSavedCredential(endpointChanged: true);
        if (target is not null)
        {
            LocalizedText.Bind(relayEndpointLabel, "Text", "Directory.RelaySelected", target.DeviceId);
            loginName.Focus();
        }
    }

    void ConfigureLanguageSelector()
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
                LocalizedText.Bind(optionsButton,"Content",optionsExpanded ? "Viewer.HideOptions" : "Viewer.ShowOptions");
                if (!string.Equals(languageSelector.SelectedValue as string, manager.CurrentLanguageCode, StringComparison.OrdinalIgnoreCase))
                    languageSelector.SelectedValue = manager.CurrentLanguageCode;
                videoMenuState=null;RefreshVideoSettingsMenu();RefreshDisplayMenu();
                UpdateViewTitle();
            });
        };
        manager.LanguageChanged += changed;
        Closed += (_, _) => manager.LanguageChanged -= changed;
    }

    internal void SetOptionsExpanded(bool expanded)
    {
        if (expanded == optionsExpanded) return;
        if (expanded) { basicConnection.Child = null; generalTab.Content = signInForm; }
        else { generalTab.Content = null; basicConnection.Child = signInForm; }
        optionsExpanded = expanded;
        connectionOptions.SelectedIndex = 0;
        connectionOptions.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        basicConnection.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        LocalizedText.Bind(optionsButton,"Content",expanded ? "Viewer.HideOptions" : "Viewer.ShowOptions");
        Height = Math.Min(expanded ? 610 : 480, SystemParameters.WorkArea.Height);
    }
    SessionToolbar? sessionToolbar;
    internal SessionToolbar? Toolbar => sessionToolbar;
    internal bool DesktopFillsClient => windowToolbar.Visibility == Visibility.Collapsed && connectionFooter.Visibility == Visibility.Collapsed;
    internal void AddToolbarTestSurface(NativeVideoHost surface) => renderPanel.Children.Add(surface);
    internal bool ConnectionPanelVisible => connectionOverlay.Visibility == Visibility.Visible;
    internal bool BasicConnectionReady => host.IsVisible && port.IsVisible && pinnedConnection.IsChecked != true;
    internal void SetConnectionText(string text) => invitation.Text = text;
    Task<bool> ConfirmPasswordServer(string pin, CancellationToken cancellation) =>
        ConfirmAdmissionDecision(Strings.Format("Ui.ViewerWindow.Text457", pin),
            "Ui.ViewerWindow.Text344", "Admission.Continue", cancellation);

    Task<TotpAnswer?> RequestTotpCode(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var panel = new StackPanel { Width = 400, Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = Strings.Get("Admission.EnterTotp"), TextWrapping = TextWrapping.Wrap });
        var input = new TextBox { MaxLength = 6, Margin = new Thickness(0, 10, 0, 8) };
        panel.Children.Add(input);
        var remember = new CheckBox { Content = Strings.Get("Admission.RememberDevice") };
        panel.Children.Add(remember);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var proceed = new Button { Content = Strings.Get("Admission.Continue"), IsDefault = true, Margin = new Thickness(0, 8, 8, 0) };
        buttons.Children.Add(proceed);
        buttons.Children.Add(new Button { Content = Strings.Get("Admission.Cancel"), IsCancel = true, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(buttons);
        var dialog = new Window { Owner = this, Title = Strings.Get("Admission.Authentication"), Content = panel,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        proceed.Click += (_, _) =>
        {
            if (TotpExchange.IsCode(input.Text)) dialog.DialogResult = true;
        };
        dialog.Loaded += (_, _) => input.Focus();
        using var registration = ct.Register(() => _ = Dispatcher.BeginInvoke(() => { if (dialog.IsVisible) dialog.Close(); }));
        bool accepted = dialog.ShowDialog() == true;
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<TotpAnswer?>(accepted ? new(input.Text.Trim(), remember.IsChecked == true) : null);
    }
    Task<bool> ConfirmSessionTakeover(CancellationToken ct) => ConfirmSessionTakeover(ct, "Admission.TakeoverBody");

    Task<bool> ConfirmSessionTakeover(CancellationToken ct, string body) =>
        ConfirmAdmissionDecision(Strings.Get(body), "Admission.TakeoverTitle", "Admission.TakeoverAction", ct);

    Task<bool> ConfirmAdmissionDecision(string body, string title, string action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var proceed = new Button { Content = Strings.Get(action), Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 5, 12, 5) };
        var cancel = new Button { Content = Strings.Get("Admission.Cancel"), IsCancel = true, IsDefault = true, Padding = new Thickness(12, 5, 12, 5) };
        actions.Children.Add(proceed); actions.Children.Add(cancel); panel.Children.Add(actions);
        var dialog = new Window { Owner = this, Title = Strings.Get(title), Content = panel,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        proceed.Click += (_, _) => dialog.DialogResult = true;
        using var registration = ct.Register(() => _ = Dispatcher.BeginInvoke(() => { if (dialog.IsVisible) dialog.Close(); }));
        bool result = dialog.ShowDialog() == true;
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(result);
    }

    void ApplyInvitation()
    {
        if (string.IsNullOrWhiteSpace(invitation.Text)) return;
        var code = RelaxDesk.Core.ConnectionInvitation.Parse(invitation.Text);
        if (smoke is not null && (code.Host != smoke.Host || code.Port != smoke.Port)) throw new InvalidOperationException("Smoke invitation endpoint mismatch");
        host.Text = code.Host; port.Text = code.Port.ToString(); fingerprint.Text = code.Fingerprint; token.Password = code.Token;
        pinnedConnection.IsChecked = true;
    }
    internal void ShowConnectedView(bool connected)
    {
        if (connected && !desktopView)
        {
            connectionBounds = new Rect(Left, Top, Width, Height);
            connectionWindowState = WindowState;
            MinWidth = 680; MinHeight = 480;
            if (WindowState == WindowState.Normal) { Width = 1100; Height = 750; }
        }
        connectionOverlay.Visibility = connected || managedSession ? Visibility.Collapsed : Visibility.Visible;
        windowToolbar.Visibility = connected || managedSession ? Visibility.Collapsed : Visibility.Visible;
        connectionFooter.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        if (connected)
        {
            if (sessionToolbar is null)
            {
                sessionToolbar = new SessionToolbar(this, ToggleFullScreen, () => disconnect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)),
                    session is null ? null : SendShortcut, ReleaseHeldInputs, connectionBarPreferences);
                sessionToolbar.SetProtectedFolderCopy(CanStageProtectedFolderCopy, StageProtectedFolderCopy);
            }
            sessionToolbar.SetSession(SessionEndpoint, fullScreen);
            sessionToolbar.SetRemoteShortcuts(inputAuthorized);
            sessionToolbar.SetTextInput(inputAuthorized&&inputVersion==2?OpenTextInput:null);
            sessionToolbar.SetSecureAttention(lockedConsoleInput && inputAuthorized ? SendSecureAttention : null);
            RefreshMicrophoneMenu();
            RefreshDisplayMenu();RefreshAudioToolbar();RefreshStatisticsToolbar();RefreshVideoSettingsMenu();sessionToolbar.SetViewport(CurrentViewport,SetViewportZoom);
        }
        else
        {
            localConnectionKeys.Clear();
            sessionToolbar?.Dispose(); sessionToolbar = null;
            if (fullScreen) ToggleFullScreen();
            if (desktopView)
            {
                MinWidth = 540; MinHeight = 450;
                WindowState = connectionWindowState;
                if (WindowState == WindowState.Normal) { Width = connectionBounds.Width; Height = connectionBounds.Height; Left = connectionBounds.Left; Top = connectionBounds.Top; }
            }
        }
        desktopView = connected;
        SetPointerPresentation(false);
        if (sessionToolbar is not null)
        {
            sessionToolbar.PointerRegionChanged = RefreshPointerPresentation;
            sessionToolbar.MenuClosed = () => Dispatcher.BeginInvoke(FocusRemoteSurface);
        }
        renderPanel.Background = connected ? Brushes.Black : Background;
        UpdateViewTitle();
        if (connected) { invitation.Clear(); token.Clear(); }
    }
    void UpdateViewTitle()
    {
        Title = desktopView ? previewing ? Strings.Get("Ui.ViewerWindow.Text044") : Strings.Format("Ui.ViewerWindow.Text058", managedName ?? SessionEndpoint) : managedName ?? Strings.Get("Viewer.WindowTitle");
        if (desktopView && !previewing && sessionPaths is { } paths)
            Title = paths.Describe() + " · " + Title;
        if (desktopView && managedClipboardBusy)
            Title += " · " + Strings.Get("Devices.ClipboardBusy");
        if (desktopView && !previewing && fileClipboardStatus.Length > 0)
            Title += " · " + fileClipboardStatus;
    }
    internal void StartLocalPreview()
    {
        if (session is not null) return;
        StopLocalPreview(); previewing = true; disconnect.IsEnabled = true; ShowConnectedView(true);
        int frame = 0;
        void Draw()
        {
            image.Source = BitmapSource.Create(960, 540, 96, 96, PixelFormats.Bgr32, null, CodecVerification.Pattern(960, 540, frame++ % 200), 960 * 4);
            SetViewportVideoSize(960,540);
            LocalizedText.Bind(status,"Text","Ui.ViewerWindow.Text335");
        }
        Draw(); previewTimer = new() { Interval = TimeSpan.FromMilliseconds(100) }; previewTimer.Tick += (_, _) => Draw(); previewTimer.Start();
    }
    internal void StopLocalPreview()
    {
        if (!previewing) return;
        previewTimer?.Stop(); previewTimer = null; previewing = false;EndViewport(); image.Source = null; disconnect.IsEnabled = false; ShowConnectedView(false); LocalizedText.Bind(status,"Text","Ui.ViewerWindow.Text506");
    }
    bool IsLocalPointer(double x, double y) => sessionToolbar?.BlocksPointer(x, y) == true;
    internal void ToggleFullScreen()
    {
        ReleaseHeldInputs();
        SetFullScreenPresentation(!fullScreen);
        sessionToolbar?.SetFullScreen(fullScreen);
        Dispatcher.BeginInvoke(FocusRemoteSurface);
    }
}
