using RelaxDesk.SharedUI;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Hosting;
using RelaxDesk.Core.Localization;
using RelaxDesk.HostShell.Hosting;
using RelaxDesk.HostShell.Services;
using RelaxDesk.HostShell.Settings;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Session.Deployment;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow:Window
{
    internal readonly HostProcess Host=new();
    internal Button SharingAction => start;
    private readonly HostConsentView _consent = new();
    private Button Allow => _consent.Allow;
    private Button AllowAndRemember => _consent.AllowAndRemember;
    private Button Deny => _consent.Deny;
    private TextBlock Peer => _consent.Peer;
    private TextBlock ConsentAccess => _consent.Access;
    private HostPanelWindow? _requestWindow;
    private HostPanelWindow? _diagnosticsWindow;
    private bool _logsDirty;
    private readonly System.Windows.Threading.DispatcherTimer _logFlushTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private EventHandler? _languageChangedHandler;
    private bool _fullControlRequest;
    private bool _stoppingSharing, _sharingRequested;
    private bool _activeInput;
    private readonly TextBox _logs;
    private readonly string _application;
    private bool _closing;
    private string? _desktopNotice;
    private bool _hostTokenDenied;
    private bool _adminDeploymentUnavailable;
    private bool _checkingInputDeployment;
    internal Func<AdminWorkerDeployment>? InputDeploymentForVerification { get; set; }
    private string? _adminStartupNotice;
    private static string AdminDeploymentNotice => Strings.Get("Ui.HostWindow.Text176");
    private static string DesktopUnavailableNotice =>Strings.Get("Ui.HostWindow.Text079");
    private string? _displayedSessionId;
    private bool _compactLayout;

    private void UpdateAdaptiveLayout()
    {
        bool compact = ActualWidth > 0 && ActualWidth < 760;
        if (_compactLayout == compact) return;
        _compactLayout = compact;
        sidebarColumn.Width = new GridLength(compact ? 168 : 228);
        mainContentStack.Margin = compact ? new Thickness(16, 14, 16, 20) : new Thickness(28, 22, 28, 28);
        statusActionsWrap.Margin = compact ? new Thickness(0, 12, 0, 0) : new Thickness(64, 12, 0, 0);
        LocalInputPauseStatus.Margin = compact ? new Thickness(0) : new Thickness(64, 0, 0, 0);
        statusDirectoryDock.Margin = compact ? new Thickness(0, 6, 0, 0) : new Thickness(64, 6, 0, 0);
        transferBodyStack.Margin = compact ? new Thickness(0, 10, 0, 0) : new Thickness(48, 10, 0, 0);
    }

    private static string ResolveDefaultHostApplication()
    {
        string deployed = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Host", "RelaxDesk.Host.exe"));
        if (File.Exists(deployed)) return deployed;
        string? configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name;
        if (configuration is "Debug" or "Release")
        {
            string dev = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "RelaxDesk.Host", "bin", configuration, "net11.0-windows", "RelaxDesk.Host.exe"));
            if (File.Exists(dev)) return dev;
        }
        return deployed;
    }

    public HostWindow(string? hostApplication=null, DeviceTrustStore? trustStore=null, HostVideoPolicyStore? videoPolicyStore=null,
        HostSessionLimitsStore? sessionLimitsStore = null)
    {
        _deviceTrust = trustStore ?? DeviceTrustStore.CurrentUser();
        _application = hostApplication ?? ResolveDefaultHostApplication();
        InitializeComponent();
        DesktopAppearance.ApplyWindowChrome(this);
        SizeChanged += (_, _) => UpdateAdaptiveLayout();
        _logs = (TextBox)Resources["HostLogPanel"];
        _logFlushTimer.Tick += (_, _) =>
        {
            _logFlushTimer.Stop();
            FlushDiagnosticsLogs();
        };
        BuildVersion.Text = BuildIdentity.Display;
        var addresses = Addresses();
        // Addresses() already prefers interfaces with a gateway.
        string? primaryAddress = addresses.FirstOrDefault(address =>
            IPAddress.Parse(address).AddressFamily == AddressFamily.InterNetwork &&
            !address.StartsWith("169.254.", StringComparison.Ordinal));
        ip.Text = HostListenAddress.Automatic;
        foreach (string address in new[] { HostListenAddress.Automatic }.Concat(addresses).Concat(Socket.OSSupportsIPv6
            ? [HostListenAddress.AllIPv4,HostListenAddress.AllIPv6]
            : [HostListenAddress.AllIPv4]))
        {
            var choice = new Button { Content = address,Padding = new(10, 5, 10, 5),FontSize = 12 };
            switch (address)
            {
                case HostListenAddress.Automatic:
                    LocalizedText.Bind(choice,"Content","Host.ListenAutomatic");
                    break;
                case HostListenAddress.AllIPv4:
                    LocalizedText.Bind(choice,"Content","Host.ListenAllIPv4");
                    break;
                case HostListenAddress.AllIPv6:
                    LocalizedText.Bind(choice,"Content","Host.ListenAllIPv6");
                    break;
            }
            choice.Click += (_, _) => { if (ip.IsEnabled && !Host.Running && !RestartPending) ip.Text = address; };
            var choices = address == HostListenAddress.Automatic || address == primaryAddress
                ? addressChoices : additionalAddressChoices;
            choices.Children.Add(choice);
        }

        ConfigureDisplaySettings();
        ConfigureTransferDirectory();
        ConfigureVideoPolicy(videoPolicyStore ?? HostVideoPolicyStore.CurrentUser());
        ConfigureSessionLimits(sessionLimitsStore ?? HostSessionLimitsStore.CurrentUser());
        ConfigureLoginSettings();
        ConfigureSettingsWindow(openLogin, "Host.LoginSettings", _loginSettings);
        ConfigureUnattended();
        ConfigureAccessHistory(hostApplication is null);
        ConfigureServiceSettings();
        ConfigureDeviceTrust();
        ConfigureAuthenticator();
        ConfigureSettingsWindow(openDevices, "Host.TrustedDevices", _trustedDeviceSettings);
        ConfigureSettingsWindow(openLogs, "Host.DiagnosticsAndLogs", CreateDiagnosticsPanel(), window =>
        {
            _diagnosticsWindow = window;
            if (window is not null) FlushDiagnosticsLogs();
        });
        ConfigureLanguageSelector();
        DesktopAppearance.Configure(appearanceSelector);
        ConfigureDirectoryPresence();
        ConfigureStopSharingShortcut();
        ConfigureLocalInputPause();
        ConfigureVirtualDisplaySharing();

        connectionNavigation.Click += (_, _) => ShowPage(false);
        settingsNavigation.Click += (_, _) => ShowPage(true);
        settingsCatAll.Click += (_, _) => SelectSettingsCategory(SettingsCategory.All);
        settingsCatGeneral.Click += (_, _) => SelectSettingsCategory(SettingsCategory.General);
        settingsCatDisplay.Click += (_, _) => SelectSettingsCategory(SettingsCategory.Display);
        settingsCatSecurity.Click += (_, _) => SelectSettingsCategory(SettingsCategory.Security);
        settingsCatAccess.Click += async (_, _) =>
        {
            SelectSettingsCategory(SettingsCategory.Access);
            await InspectServiceInstallation();
        };
        settingsCatSystem.Click += (_, _) => SelectSettingsCategory(SettingsCategory.System);
        loginLink.Click += (_, _) => ShowPage(true, loginSection);
        serviceLink.Click += (_, _) => ShowPage(true, serviceSection);
        ShowPage(false);
        start.Style = (Style)FindResource("PrimaryButton");
        Allow.Style = (Style)FindResource("PrimaryButton");
        Deny.Style = (Style)FindResource("DangerButton");
        var stateTextProperty = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
        EventHandler stateTextChanged = (_, _) => UpdateStatusTone();
        stateTextProperty.AddValueChanged(state, stateTextChanged);
        UpdateStatusTone();
        Closed += async (_, _) =>
        {
            _logFlushTimer.Stop();
            stateTextProperty.RemoveValueChanged(state, stateTextChanged);
            if (_languageChangedHandler is not null)
            {
                LocalizationManager.Current.LanguageChanged -= _languageChangedHandler;
                _languageChangedHandler = null;
            }
            _sendTo?.Dispose();
            CloseRequest();
            CloseUploadConflictDialog();
            CloseUploadProgressWindow();
            await Host.CloseLog();
        };
        start.Click += async (_, _) =>
        {
            if (Host.Running || RestartPending) await StopSharing();
            else await StartSharing();
        };
        AllowAndRemember.Click += async (_, _) => await Decide(true, remember: true);
        Allow.Click += async (_, _) => await Decide(true);
        Deny.Click += async (_, _) => await Decide(false);
        Host.Changed+=change=>Dispatcher.BeginInvoke(()=>Changed(change));
        Host.Diagnostic+=line=>Dispatcher.BeginInvoke(()=>
        {
            _logsDirty = true;
            if (_diagnosticsWindow is { IsVisible: true } && !_logFlushTimer.IsEnabled)
                _logFlushTimer.Start();
            if(!Host.Running)return;
            if(line.StartsWith("producer_error")||line.StartsWith("Session ended:")||line.StartsWith("clipboard_")||line.StartsWith("file_transfer_disabled"))detail.Text=line;
            if(line.StartsWith("audio_disabled")){LocalizedText.Bind(detail,"Text","Ui.AudioSession.Text164");}
        });
        Closing+=async(_,e)=>{if(ServiceSetupBusy||_lockedAccessBusy){e.Cancel=true;LocalizedText.Bind<TextBlock>(ServiceSetupNotice,"Text","Ui.HostWindow.Text353");return;}CancelRecovery();if(!Host.Running&&_serviceAgent is null&&_serviceAttempt is null&&_serviceWatch is null&&_virtualDisplayGuard is null)return;e.Cancel=true;if(_closing)return;_closing=true;await DisconnectService();await StopSharing();Close();};
    }

    private bool _showingSettings;

    private void FlushDiagnosticsLogs()
    {
        if (!_logsDirty) return;
        _logsDirty = false;
        _logs.Text = string.Join(Environment.NewLine, Host.Snapshot());
    }

    // Maps the bound state message to a visual tone; text stays the single source of truth.
    private void UpdateStatusTone()
    {
        string? stateKey = LocalizedText.KeyOf(state, TextBlock.TextProperty);
        var (dotKey, haloKey, pulse) = stateKey switch
        {
            "Ui.HostWindow.Text345" => ("StatusSuccessDot", "StatusSuccessHalo", true),
            "Ui.HostWindow.Text408" => ("StatusInfoDot", "StatusInfoHalo", true),
            "Ui.HostWindow.Text350" or "Ui.HostWindow.Text355" or "Ui.HostWindow.Text360" => ("StatusProgressDot", "StatusProgressHalo", true),
            "Ui.HostWindow.Text402" or "Ui.HostWindow.Text405" => ("StatusWarningDot", "StatusWarningHalo", false),
            "Ui.HostWindow.Text287" or "Ui.HostWindow.Text175" or "Ui.HostWindow.Text311" or "Ui.HostWindow.Text413"
                or "Ui.HostWindow.Text218" or "Admission.HostCleanupFailed" => ("StatusErrorDot", "StatusErrorHalo", false),
            _ => ("StatusNeutralDot", "StatusNeutralHalo", false),
        };
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotKey);
        StatusHalo.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, haloKey);
        FluentMotion.SetStatusPulse(StatusHalo, pulse);
        start.Style = (Style)FindResource(Host.Running || RestartPending ? "DangerButton" : "PrimaryButton");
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
        _languageChangedHandler = (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                UpdateLockedAccessControls();
                LocalizedText.Bind(PageTitle,"Text",_showingSettings ? "Host.PageTitleSettings" : "Host.PageTitleSharing");
                if (!string.Equals(languageSelector.SelectedValue as string, manager.CurrentLanguageCode, StringComparison.OrdinalIgnoreCase))
                    languageSelector.SelectedValue = manager.CurrentLanguageCode;
            });
        };
        manager.LanguageChanged += _languageChangedHandler;
    }

    private enum SettingsCategory { All, General, Display, Security, Access, System }

    private void SelectSettingsCategory(SettingsCategory category)
    {
        if (!_showingSettings) ShowPage(true);
        settingsCatAll.Style = (Style)FindResource(category == SettingsCategory.All ? "SubNavButtonActive" : "SubNavButton");
        settingsCatGeneral.Style = (Style)FindResource(category == SettingsCategory.General ? "SubNavButtonActive" : "SubNavButton");
        settingsCatDisplay.Style = (Style)FindResource(category == SettingsCategory.Display ? "SubNavButtonActive" : "SubNavButton");
        settingsCatSecurity.Style = (Style)FindResource(category == SettingsCategory.Security ? "SubNavButtonActive" : "SubNavButton");
        settingsCatAccess.Style = (Style)FindResource(category == SettingsCategory.Access ? "SubNavButtonActive" : "SubNavButton");
        settingsGroupAccess.Visibility = category is SettingsCategory.All or SettingsCategory.Access ? Visibility.Visible : Visibility.Collapsed;
        settingsCatSystem.Style = (Style)FindResource(category == SettingsCategory.System ? "SubNavButtonActive" : "SubNavButton");
        settingsGroupGeneral.Visibility = category is SettingsCategory.All or SettingsCategory.General ? Visibility.Visible : Visibility.Collapsed;
        settingsGroupDisplay.Visibility = category is SettingsCategory.All or SettingsCategory.Display ? Visibility.Visible : Visibility.Collapsed;
        settingsGroupSecurity.Visibility = category is SettingsCategory.All or SettingsCategory.Security ? Visibility.Visible : Visibility.Collapsed;
        settingsGroupSystem.Visibility = category is SettingsCategory.All or SettingsCategory.System ? Visibility.Visible : Visibility.Collapsed;
        MainScroll.ScrollToTop();
        if (IsLoaded) FluentMotion.PlayEntrance(SettingsContent, offsetY: 12, durationMs: 180);
    }

    internal void ShowPage(bool settings, FrameworkElement? section = null)
    {
        bool pageChanged = _showingSettings != settings;
        _showingSettings = settings;
        LocalizedText.Bind(PageTitle,"Text",settings ? "Host.PageTitleSettings" : "Host.PageTitleSharing");
        (settings ? connectionNavigation : settingsNavigation).Style = (Style)FindResource("NavButton");
        (settings ? settingsNavigation : connectionNavigation).Style = (Style)FindResource("NavButtonActive");
        settingsSubNavigation.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        SharingContent.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        SettingsContent.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        if (settings)
        {
            if (IsLoaded && pageChanged) FluentMotion.PlaySlideIn(settingsSubNavigation, offsetY: -6, durationMs: 160);
            var category = section == serviceSection ? SettingsCategory.System
                : section == loginSection ? SettingsCategory.Security
                : SettingsCategory.All;
            SelectSettingsCategory(category);
        }
        else if (IsLoaded && pageChanged)
        {
            FluentMotion.PlayEntrance(SharingContent, offsetY: 16, durationMs: 200);
        }
        MainScroll.ScrollToTop();
        if (settings && section is not null)
            Dispatcher.InvokeAsync(() =>
            {
                if (section.IsVisible)
                    MainScroll.ScrollToVerticalOffset(MainScroll.VerticalOffset + section.TranslatePoint(new Point(), MainScroll).Y);
            }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private UIElement CreateDiagnosticsPanel()
    {
        var panel = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var copyButton = LocalizedText.Bind(new Button
        {
            VerticalAlignment = VerticalAlignment.Center,Margin = new Thickness(12, 0, 0, 0)
        },"Content","Ui.HostWindow.Text167");
        var copyResetTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        copyResetTimer.Tick += (_, _) =>
        {
            copyResetTimer.Stop();
            LocalizedText.Bind(copyButton, "Content", "Ui.HostWindow.Text167");
        };
        copyButton.Click += (_, _) =>
        {
            try
            {
                FlushDiagnosticsLogs();
                Clipboard.SetText(_logs.Text ?? "");
                LocalizedText.Bind(copyButton,"Content","Ui.HostWindow.Text214");
                copyResetTimer.Stop();
                copyResetTimer.Start();
            }
            catch { }
        };
        DockPanel.SetDock(copyButton, Dock.Right);
        header.Children.Add(copyButton);

        var titles = new StackPanel();
        titles.Children.Add(LocalizedText.Bind(new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold },
            "Text", "Host.DiagnosticsAndLogs"));
        var subtitle = LocalizedText.Bind(new TextBlock
        {
            FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0)
        }, "Text", "Ui.HostWindow.Text178");
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
        titles.Children.Add(subtitle);
        header.Children.Add(titles);
        panel.Children.Add(header);
        var fileLogging = new ComboBox { Margin = new Thickness(0, 4, 0, 12) };
        DiagnosticLogToggle.Bind(fileLogging, DiagnosticLogSetting.Host);
        var loggingLabel = LocalizedText.Bind(new Label
        {
            Target = fileLogging,
            Padding = new Thickness(0),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        }, "Content", "Diagnostics.EnableLogging");
        loggingLabel.SetResourceReference(Label.ForegroundProperty, "ControlTextSecondary");
        panel.Children.Add(loggingLabel);
        panel.Children.Add(fileLogging);
        panel.Children.Add(_logs);
        return panel;
    }

    private void ConfigureSettingsWindow(Button open, string titleKey, UIElement body, Action<HostPanelWindow?>? onWindowChanged = null)
    {
        HostPanelWindow? dialog = null;
        open.Click += (_, _) =>
        {
            if (dialog is not null)
            {
                if (dialog.WindowState == WindowState.Minimized) dialog.WindowState = WindowState.Normal;
                dialog.Activate();
                return;
            }
            var window = new HostPanelWindow(this, Strings.Get(titleKey), body);
            window.Closed += (_, _) => { dialog = null; onWindowChanged?.Invoke(null); };
            dialog = window;
            onWindowChanged?.Invoke(window);
            window.Show();
        };
    }

    private void OpenRequest(string? id)
    {
        if (id is null || _closing) return;
        CloseRequest();
        var window = new HostPanelWindow(this, Strings.Get("Ui.HostWindow.Text048"), _consent)
        {
            Width = 500,
            MinWidth = 420,
            MinHeight = 200,
            SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height * 0.85
        };
        _requestWindow = window;
        window.Closing += (_, args) =>
        {
            if (ReferenceEquals(_requestWindow, window) && !_closing && Host.Pending && !Deny.IsEnabled)
                args.Cancel = true;
        };
        window.Closed += async (_, _) =>
        {
            if (!ReferenceEquals(_requestWindow, window)) return;
            _requestWindow = null;
            if (!_closing && Host.Pending && _displayedSessionId == id) await Decide(false);
        };
        window.Show();
        bool activated = window.Activate();
        Host.RecordLifecycle($"admission_step=approval-window-shown visible={window.IsVisible} activated={activated}");
    }

    private void CloseRequest()
    {
        var window = _requestWindow;
        _requestWindow = null;
        window?.Close();
    }

    private static string[] Addresses()=>NetworkInterface.GetAllNetworkInterfaces()
        .Where(n=>n.OperationalStatus==OperationalStatus.Up&&n.NetworkInterfaceType!=NetworkInterfaceType.Loopback)
        .OrderByDescending(n=>n.GetIPProperties().GatewayAddresses.Count>0)
        .SelectMany(n=>n.GetIPProperties().UnicastAddresses.Select(a=>a.Address))
        .Where(a=>a.AddressFamily==AddressFamily.InterNetwork||Socket.OSSupportsIPv6&&a.AddressFamily==AddressFamily.InterNetworkV6)
        .OrderBy(a=>a.AddressFamily!=AddressFamily.InterNetwork).ThenBy(a=>a.IsIPv6LinkLocal)
        .Select(a=>a.ToString()).Distinct().ToArray();
    internal bool RequestVisible => _requestWindow?.IsVisible == true;
    internal string Status=>state.Text;
    internal string? DesktopStatusNotice=>detail.Text==_desktopNotice?_desktopNotice:null;
    internal bool AdminDeploymentNoticeVisible=>detail.Text==AdminDeploymentNotice;

    private string ListeningDetail => _desktopNotice ?? (_adminDeploymentUnavailable ? AdminDeploymentNotice : _adminStartupNotice ??
                                                                                                               (Host.ListeningEndpoint?.Address.ToString() switch
                                                                                                               {
                                                                                                                   HostListenAddress.AllIPv4 => Strings.Format("Host.AllIPv4ListeningDetail",Host.ListeningEndpoint!.Port),
                                                                                                                   HostListenAddress.AllIPv6 when ip.Text.Trim().Equals(HostListenAddress.Automatic, StringComparison.OrdinalIgnoreCase)
                                                                                                                       => Strings.Format("Host.AutomaticListeningDetail",Host.ListeningEndpoint!.Port),
                                                                                                                   HostListenAddress.AllIPv6 => Strings.Format("Host.AllIPv6ListeningDetail",Host.ListeningEndpoint!.Port),
                                                                                                                   string address => Strings.Format("Ui.HostWindow.Text052",address.Contains(':') ? $"[{address}]" : address,Host.ListeningEndpoint!.Port),
                                                                                                                   null => ""
                                                                                                               }));
    internal async Task StartSharing(string? address=null,int? number=null,string backend="auto",bool recovering=false, bool atLogon=false)
    {
        if(ServiceSetupBusy || _savingLogin || _checkingInputDeployment || Host.Running ||
            _openingVirtualDisplay && _virtualSharingDisplay is null)return;
        if(!recovering){if(RestartPending)return;_desktopNotice=null;_hostTokenDenied=false;}
        if(ServiceRequired&&!ServiceReady){LocalizedText.Bind(state,"Text","Ui.HostWindow.Text311");LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text454");UpdateServiceControls();return;}
        if (InputDeploymentForVerification is not null && !await CheckInputDeployment()) return;
        if (_closing || ServiceSetupBusy || ServiceRequired && !ServiceReady) return;
        try{if(!backend.StartsWith("test-",StringComparison.Ordinal)){
                if(PasswordLoginSettings.Read() is null) throw new IOException(Strings.Get("Ui.HostWindow.Text452"));
            }
            if(_selectedFileRoot is null)EnsureDefaultFileRoot();
            if (_browseScope != null && new RelaxDesk.Windows.Transfers.WindowsFileRoot(_selectedFileRoot!).Scope != _browseScope)
                allowTransferBrowse.IsChecked = false;
            if (!recovering)
            {
                _restartOrigin = ReadRecoveryDesktop();
                _restartOrigin.EnsureAllowed();
                _restartBudget = new();
                _restartBackend = backend;
                _sharingRequested = true;
                SessionRdpAttach.Allow();
                Host.RecordLifecycle($"sharing_intent enabled=true source={(atLogon ? "logon" : "user")}");
            }
            if (_openingVirtualDisplay && (_virtualSharingDisplay is null || _virtualDisplayGuard is not { HasExited: false }))
                throw new IOException(Strings.Get("Host.VirtualDisplayTimeout"));
            if(address is not null)ip.Text=address;if(number.HasValue)port.Text=number.Value.ToString();if(!int.TryParse(port.Text,out int selected))throw new ArgumentException(Strings.Get("Ui.HostWindow.Text398"));ip.IsEnabled=port.IsEnabled=start.IsEnabled=false;SetDisplayConfigurationEnabled(false);SetTransferDirectoryControlsEnabled(false);LocalizedText.Bind(state,"Text","Ui.HostWindow.Text350");await Host.Start(_application,ip.Text.Trim(),selected,backend,_selectedFileRoot,_virtualSharingDisplay ?? SelectedDisplay,_loginVerifierForTests,ServiceRequired,_virtualSharingIdentity,_browseScope);}
        catch(Exception e){if(!recovering)_sharingRequested=false;LocalizedText.Bind(state,"Text","Ui.HostWindow.Text287");detail.Text=e.Message;ip.IsEnabled=port.IsEnabled=start.IsEnabled=true;SetDisplayConfigurationEnabled(true);SetTransferDirectoryControlsEnabled(true);}
        finally{UpdateServiceControls();}
    }

    private async Task<bool> CheckInputDeployment()
    {
        _checkingInputDeployment = true;
        LocalizedText.Bind(state,"Text","Ui.HostWindow.Text360");
        UpdateServiceControls();
        try
        {
            var deployment = await Task.Run(InputDeploymentForVerification ?? InspectInputDeployment);
            if (_closing || !IsLoaded) return false;
            _adminDeploymentUnavailable = deployment != AdminWorkerDeployment.Verified;
            if (!_adminDeploymentUnavailable) return true;
            LocalizedText.Bind(state,"Text","Ui.HostWindow.Text175");
            detail.Text = AdminDeploymentNotice;
            return false;
        }
        finally
        {
            _checkingInputDeployment = false;
            UpdateServiceControls();
        }
    }

    private static AdminWorkerDeployment InspectInputDeployment()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not { } owner) return AdminWorkerDeployment.RepairRequired;
        try
        {
            AdminInputLauncher.CheckScheduledDeployment(owner.Value);
            return AdminWorkerDeployment.Verified;
        }
        catch (UnauthorizedAccessException) { return AdminWorkerDeployment.AccessDenied; }
        catch (Exception error) when (error is IOException or System.Security.SecurityException or System.Runtime.InteropServices.COMException or InvalidDataException)
        { return AdminWorkerDeployment.RepairRequired; }
    }
    internal async Task Decide(bool accepted, bool remember = false)
    {
        string? id = _displayedSessionId;
        if (id is null || !Host.Pending || Host.SessionId != id) return;
        if (accepted && ServiceRequired && !ServiceReady) accepted = false;
        if (accepted && remember && !CanTrustDevice()) return;
        AllowAndRemember.IsEnabled = Allow.IsEnabled = Deny.IsEnabled = false;
        bool passwordLogin = _passwordLoginRequest;
        string? toRemember = accepted && remember ? _activeDeviceFingerprint : null;
        bool newDevice = accepted && passwordLogin && _activeDeviceFingerprint is { } device && !KnownDevice(device);
        await Host.Decide(accepted, id, newDevice, remember: passwordLogin && toRemember is not null);
        if (_displayedSessionId != id) return;
        CloseRequest();
        if (!passwordLogin && toRemember is not null) await SaveDeviceTrust(toRemember);
    }
    internal async Task StopSharing()
    {
        DirectoryListening(null);
        if (_stoppingSharing) return;
        _stoppingSharing = true;
        EndLocalInputPause();
        _sharingRequested = false;
        Host.RecordLifecycle("sharing_intent enabled=false source=stop");
        SessionRdpAttach.Stop(suppress: true);
        CloseRequest();
        CancelRecovery();
        UpdateServiceControls();
        try { await Host.Stop(); }
        catch (Exception error) { detail.Text = error.Message; }
        finally { await EndVirtualDisplay(); _stoppingSharing = false; UpdateServiceControls(); }
    }
    internal Task DisconnectSession()=>_displayedSessionId is {} id?Host.Disconnect(id):Task.CompletedTask;

    private void Changed(HostEvent change)
    {
        if(change.Generation!=0&&change.Generation!=Host.Generation)return;
        string kind=change.Kind;string? value=change.Address;
        ObserveAccess(change);
        UpdateSendTo(change);
        if ((kind is "admin-starting" or "admin-ready" or "admin-deployment-unavailable" or "admin-start-failed" or "admin-worker-lost" or
                "ordinary-input-blocked" or "ordinary-input-restored") &&
            (_displayedSessionId is null || change.SessionId != _displayedSessionId)) return;
        switch(kind){
            case "rdp-direct-request":
                if (change.RequestId is { } attempt) _ = RunDirectRdpAttempt(attempt);
                break;
            case "listening":
                if (Host.ListeningEndpoint is null) break;
                if (_sharingRequested && !_stoppingSharing) DirectoryListening(change.ServerFingerprint);
                CloseRequest();_displayedSessionId=null;LocalizedText.Bind(state,"Text","Ui.HostWindow.Text408");detail.Text=ListeningDetail;if(change.ServerFingerprint is {} serverPin)LoginFingerprint.Text=serverPin;UpdateLockedAccessControls();break;
            case "desktop-unavailable":
                if (change.DesktopReason == "host-input-token-denied") _hostTokenDenied = true;
                detail.Text = _desktopNotice = change.DesktopReason switch
                {
                    "host-input-token-denied" => Strings.Get("Ui.HostWindow.Text450"),
                    "session-locked" => Strings.Get("Ui.HostWindow.Text054"),
                    "console-attach-unsupported" => Strings.Get("Host.ConsoleAttachUnsupported"),
                    "physical-console-session-changed" => Strings.Get("Ui.HostWindow.Text053"),
                    "input-desktop-unavailable" => Strings.Get("Ui.HostWindow.Text033"),
                    "input-desktop-unsupported" or "thread-desktop-unsupported" => Strings.Get("Ui.HostWindow.Text032"),
                    "expected-desktop-transition-expired" => Strings.Get("Ui.HostWindow.Text400"),
                    _ => DesktopUnavailableNotice
                };
                break;
            case "native-approval-request":
                _desktopNotice = null;
                _displayedSessionId = change.SessionId;
                _fullControlRequest = true;
                _passwordLoginRequest = false;
                _activeInput = false;
                LocalizedText.Bind(Peer,"Text","Ui.HostWindow.Text458",value);
                ApplyDeviceTrust(change);
                CloseRequest();
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text402");
                LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text456");
                break;
            case "approval-request":
                _connectionQrWindow?.Close();
                _desktopNotice=null;_displayedSessionId=change.SessionId;_fullControlRequest = change.FullControl;_passwordLoginRequest=change.PasswordLogin; _activeInput = false;
                LocalizedText.Bind(Peer, "Text", "Host.Device.Request", FormatClientPlatform(change.ClientPlatform), FormatClientAddress(change.Address));
                Peer.ToolTip = change.DeviceFingerprint;
                LocalizedText.Bind(ConsentAccess,"Text","Session.AllAccess");
                Allow.IsEnabled=Deny.IsEnabled=true;ApplyDeviceTrust(change);
                if (ServiceRequired && !ServiceReady)
                {
                    CloseRequest();
                    _ = Decide(false);
                    break;
                }
                // Production Host checks the trusted list and machine grants before asking.
                // Only the synthetic password fixture delegates the trust decision to the UI.
                if (_loginVerifierForTests is not null && _passwordLoginRequest &&
                    _activeDeviceFingerprint is { } approvedDevice && KnownDevice(approvedDevice))
                {
                    CloseRequest();
                    _ = Decide(true);
                }
                else if (change.ReconnectOnly)
                {
                    CloseRequest();
                    _ = Decide(false);
                }
                else
                {
                    LocalizedText.Bind(state,"Text","Ui.HostWindow.Text402");LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text474");
                    OpenRequest(_displayedSessionId);
                }
                break;
            case "admission-input-cleanup-failed":
                LocalizedText.Bind(state,"Text","Admission.HostCleanupFailed");
                LocalizedText.Bind(detail,"Text","Admission.HostCleanupAction");
                break;
            case "admin-starting":
                _adminStartupNotice = null;
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text405");
                LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text456");
                break;
            case "admin-ready":_adminDeploymentUnavailable=false;LocalizedText.Bind(state,"Text","Ui.HostWindow.Text345");LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text411");break;
            case "admin-deployment-unavailable":_adminDeploymentUnavailable=true;detail.Text=AdminDeploymentNotice;break;
            case "admin-start-failed":
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text175");
                detail.Text = _adminStartupNotice = Strings.Get("Ui.HostWindow.Text412");
                break;
            case "resolution-restore-failed":
                FluentDialog.ShowMessage(this, Strings.Get("Host.ResolutionRestoreFailed"),
                    Strings.Get("Viewer.HostResolution"), FluentDialogTone.Warning);
                break;
            case "admin-worker-lost":
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text413");
                detail.Text = _adminStartupNotice = Strings.Get("Ui.HostWindow.Text340");
                break;
            case "ordinary-input-blocked" when _activeInput && !_fullControlRequest:
                LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text055");
                break;
            case "ordinary-input-restored" when _activeInput && !_fullControlRequest:
                LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text304");
                break;
            case "locked-console-approved":
                _desktopNotice = null;
                _displayedSessionId = change.SessionId;
                _activeInput = true;
                _fullControlRequest = true;
                _activeDeviceFingerprint = change.DeviceFingerprint;
                SetConnectionDevice(change);
                _ = LoadDeviceTrust(change);
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text355");
                LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text199");
                CloseRequest();
                break;
            case "approved":
                if (change.SessionId is null) break;
                if (_displayedSessionId != change.SessionId || change.Address is not null || change.ClientPlatform is not null)
                    SetConnectionDevice(change);
                if (_displayedSessionId != change.SessionId)
                {
                    _displayedSessionId = change.SessionId;
                    _activeDeviceFingerprint = null;
                    _fullControlRequest = _passwordLoginRequest = false;
                }
                _activeInput = true;
                _activeDeviceFingerprint = change.DeviceFingerprint ?? _activeDeviceFingerprint;
                _ = LoadDeviceTrust(change);
                _desktopNotice = null;
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text355");LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text199");CloseRequest();break;
            case "totp-approved":
            case "totp-new-device":
                if (change.DeviceFingerprint is { } verifiedDevice)
                {
                    _logs.AppendText($"totp_approved device={verifiedDevice}{Environment.NewLine}");
                    if (kind == "totp-new-device")
                        LocalizedText.Bind<TextBlock>(TrustNotice, "Text", "Admission.NewTotpDevice", verifiedDevice);
                }
                break;
            case "denied":CloseRequest();LocalizedText.Bind(state,"Text","Ui.HostWindow.Text218");LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text373");break;
            case "streaming" when _activeInput && _displayedSessionId is not null && _displayedSessionId == change.SessionId:
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text345");
                LocalizedText.Bind(detail,"Text",_fullControlRequest ? "Ui.HostWindow.Text411" : "Ui.HostWindow.Text180");
                break;
            case "virtual-display-frame-sent" when _activeInput && _displayedSessionId is not null && _displayedSessionId == change.SessionId:
                _ = ActivatePrivateDisplay();
                break;
            case "color":
                try
                {
                    using var d=JsonDocument.Parse(value!); var info=d.RootElement;
                    string transform=info.GetProperty("transform").GetString()??"SDR";
                    LocalizedText.Bind(color,"Text",()=>transform=="SDR"&&info.GetProperty("hdr_active").GetBoolean()
                        ? Strings.Get("Ui.HostWindow.Text025")
                        : (transform=="SDR"?Strings.Get("Ui.HostWindow.Text049"):Strings.Get("Ui.HostWindow.Text211")+transform)+Strings.Get("Ui.HostWindow.Text016")+info.GetProperty("sdr_white_nits").GetSingle().ToString("F0")+" nits");
                    if(!info.GetProperty("white_level_known").GetBoolean()) color.Text+=Strings.Get("Ui.HostWindow.Text518");
                }
                catch(JsonException){}break;
            case "file-conflict" when _displayedSessionId == change.SessionId && change.RequestId is { } conflictId && change.FileName is { } conflictFile:
                PromptUploadConflict(change.SessionId!, conflictId, conflictFile);
                break;
            case "file-upload-progress" when _displayedSessionId == change.SessionId:
                UpdateUploadProgress(change);
                break;
            case "file-received" when _displayedSessionId == change.SessionId && change.FileName is { } receivedFile:
                detail.Text = Strings.Format("Host.TransferReceived", receivedFile);
                break;
            case "session-ended" when _displayedSessionId == change.SessionId:CloseRequest();CloseUploadConflictDialog();CloseUploadProgressWindow();_displayedSessionId=null;_activeInput=false;LocalizedText.Bind(state,"Text","Ui.HostWindow.Text089");LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text361");break;
            case "ended":case "stopped":DirectoryListening(null);_displayedSessionId=null;_activeInput=false;_desktopNotice=null;LocalizedText.Bind(state,"Text",kind=="stopped"?"Ui.HostWindow.Text198":"Host.ListenerEnded");CloseRequest();CloseUploadConflictDialog();CloseUploadProgressWindow();ip.IsEnabled=port.IsEnabled=start.IsEnabled=true;SetDisplayConfigurationEnabled(true);SetTransferDirectoryControlsEnabled(true);
                LocalizedText.Bind(detail,"Text","Host.ListenerClosed");
                if(kind=="ended"&&change.ExitCode==WorkerRestartBudget.DllInitializationFailed)
                    LocalizedText.Bind(detail,"Text","Host.DllInitializationFailed");
                break;
        }
        UpdateConnectedDeviceTrust();
        if (_virtualDisplayGuard is not null && (kind is "ended" or "stopped" ||
            kind == "session-ended" && _displayedSessionId is null))
        {
            _ = StopSharing();
            return;
        }
        UpdateServiceControls();
        RecoverWorker(change);
    }
}
