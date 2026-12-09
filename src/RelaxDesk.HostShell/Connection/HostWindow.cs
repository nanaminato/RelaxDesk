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
using RelaxDesk.Core.Localization;
using RelaxDesk.Session;
using RelaxDesk.Windows;
namespace RelaxDesk.HostShell;

internal sealed partial class HostWindow:Window
{
    internal readonly HostProcess Host=new();
    internal Button SharingAction => start;
    readonly HostConsentView consent = new();
    Button allow => consent.Allow;
    Button deny => consent.Deny;
    TextBlock peer => consent.Peer;
    TextBlock consentAccess => consent.Access;
    HostPanelWindow? requestWindow;
    bool fullControlRequest;
    bool nativeApproval, stoppingSharing, sharingRequested;
    bool activeInput;
    readonly TextBox logs;
    readonly string application;
    bool closing;
    string? desktopNotice;
    bool hostTokenDenied;
    bool adminDeploymentUnavailable;
    bool checkingInputDeployment;
    internal Func<AdminWorkerDeployment>? InputDeploymentForVerification { get; set; }
    string? adminStartupNotice;
    static string AdminDeploymentNotice => Strings.Get("Ui.HostWindow.Text176");
    static string DesktopUnavailableNotice =>Strings.Get("Ui.HostWindow.Text079");
    string? displayedSessionId;
    public HostWindow(string? hostApplication=null, DeviceTrustStore? trustStore=null, HostVideoPolicyStore? videoPolicyStore=null,
        HostSessionLimitsStore? sessionLimitsStore = null)
    {
        deviceTrust = trustStore ?? DeviceTrustStore.CurrentUser();
        application=hostApplication??Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","Host","RelaxDesk.Host.exe"));
        InitializeComponent();
        logs = (TextBox)Resources["HostLogPanel"];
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
            if (address == HostListenAddress.Automatic)
                LocalizedText.Bind(choice,"Content","Host.ListenAutomatic");
            else if (address == HostListenAddress.AllIPv4)
                LocalizedText.Bind(choice,"Content","Host.ListenAllIPv4");
            else if (address == HostListenAddress.AllIPv6)
                LocalizedText.Bind(choice,"Content","Host.ListenAllIPv6");
            choice.Click += (_, _) => { if (ip.IsEnabled && !Host.Running && !RestartPending) ip.Text = address; };
            var choices = address == HostListenAddress.Automatic || address == primaryAddress
                ? addressChoices : additionalAddressChoices;
            choices.Children.Add(choice);
        }

        ConfigureDisplaySettings();
        ConfigureVideoPolicy(videoPolicyStore ?? HostVideoPolicyStore.CurrentUser());
        ConfigureSessionLimits(sessionLimitsStore ?? HostSessionLimitsStore.CurrentUser());
        ConfigureLoginSettings();
        ConfigureSettingsWindow(openLogin, "Host.LoginSettings", loginSettings);
        ConfigureServiceSettings();
        ConfigureDeviceTrust();
        ConfigureAuthenticator();
        ConfigureSettingsWindow(openDevices, "Host.TrustedDevices", trustedDeviceSettings);
        ConfigureSettingsWindow(openLogs, "Host.DiagnosticsAndLogs", CreateDiagnosticsPanel());
        ConfigureLanguageSelector();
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
        settingsCatSystem.Click += (_, _) => SelectSettingsCategory(SettingsCategory.System);
        loginLink.Click += (_, _) => ShowPage(true, loginSection);
        serviceLink.Click += (_, _) => ShowPage(true, serviceSection);
        ShowPage(false);
        start.Style = (Style)FindResource("PrimaryButton");
        allow.Style = (Style)FindResource("PrimaryButton");
        deny.Style = (Style)FindResource("DangerButton");
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))
            .AddValueChanged(state, (_, _) => UpdateStatusTone());
        UpdateStatusTone();
        Closed += async (_, _) => { CloseRequest(); await Host.CloseLog(); };
        start.Click += async (_, _) =>
        {
            if (Host.Running || RestartPending) await StopSharing();
            else await StartSharing();
        };
        allow.Click+=async(_,_)=>await Decide(true);deny.Click+=async(_,_)=>await Decide(false);
        Host.Changed+=change=>Dispatcher.BeginInvoke(()=>Changed(change));Host.Diagnostic+=line=>Dispatcher.BeginInvoke(()=>{logs.Text=string.Join(Environment.NewLine,Host.Snapshot());if(!Host.Running)return;if(line.StartsWith("producer_error")||line.StartsWith("Session ended:")||line.StartsWith("clipboard_")||line.StartsWith("file_transfer_disabled"))detail.Text=line;if(line.StartsWith("audio_disabled")){LocalizedText.Bind(detail,"Text","Ui.AudioSession.Text164");}});
        Closing+=async(_,e)=>{if(ServiceSetupBusy||lockedAccessBusy){e.Cancel=true;LocalizedText.Bind(serviceSetupNotice,"Text","Ui.HostWindow.Text353");return;}CancelRecovery();if(!Host.Running&&serviceAgent is null&&serviceAttempt is null&&serviceWatch is null&&virtualDisplayGuard is null)return;e.Cancel=true;if(closing)return;closing=true;await DisconnectService();await StopSharing();Close();};
    }
    bool showingSettings;

    // Maps the bound state message to a visual tone; text stays the single source of truth.
    void UpdateStatusTone()
    {
        var (dot, halo) = LocalizedText.KeyOf(state, TextBlock.TextProperty) switch
        {
            "Ui.HostWindow.Text345" => ("#16A34A", "#DCFCE7"),
            "Ui.HostWindow.Text408" => ("#2563EB", "#DBEAFE"),
            "Ui.HostWindow.Text350" or "Ui.HostWindow.Text355" or "Ui.HostWindow.Text360" => ("#0EA5E9", "#E0F2FE"),
            "Ui.HostWindow.Text402" or "Ui.HostWindow.Text405" => ("#D97706", "#FEF3C7"),
            "Ui.HostWindow.Text287" or "Ui.HostWindow.Text175" or "Ui.HostWindow.Text311" or "Ui.HostWindow.Text413"
                or "Ui.HostWindow.Text218" or "Admission.HostCleanupFailed" => ("#DC2626", "#FEE2E2"),
            _ => ("#94A3B8", "#F1F5F9"),
        };
        StatusDot.Fill = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(dot)!;
        StatusHalo.Fill = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(halo)!;
        start.Style = (Style)FindResource(Host.Running || RestartPending ? "DangerButton" : "PrimaryButton");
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
        manager.LanguageChanged += (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                LocalizedText.Bind(PageTitle,"Text",showingSettings ? "Host.PageTitleSettings" : "Host.PageTitleSharing");
                if (!string.Equals(languageSelector.SelectedValue as string, manager.CurrentLanguageCode, StringComparison.OrdinalIgnoreCase))
                    languageSelector.SelectedValue = manager.CurrentLanguageCode;
            });
        };
    }

    enum SettingsCategory { All, General, Display, Security, System }

    void SelectSettingsCategory(SettingsCategory category)
    {
        if (!showingSettings) ShowPage(true);
        settingsCatAll.Style = (Style)FindResource(category == SettingsCategory.All ? "SubNavButtonActive" : "SubNavButton");
        settingsCatGeneral.Style = (Style)FindResource(category == SettingsCategory.General ? "SubNavButtonActive" : "SubNavButton");
        settingsCatDisplay.Style = (Style)FindResource(category == SettingsCategory.Display ? "SubNavButtonActive" : "SubNavButton");
        settingsCatSecurity.Style = (Style)FindResource(category == SettingsCategory.Security ? "SubNavButtonActive" : "SubNavButton");
        settingsCatSystem.Style = (Style)FindResource(category == SettingsCategory.System ? "SubNavButtonActive" : "SubNavButton");
        settingsGroupGeneral.Visibility = category is SettingsCategory.All or SettingsCategory.General ? Visibility.Visible : Visibility.Collapsed;
        settingsGroupDisplay.Visibility = category is SettingsCategory.All or SettingsCategory.Display ? Visibility.Visible : Visibility.Collapsed;
        settingsGroupSecurity.Visibility = category is SettingsCategory.All or SettingsCategory.Security ? Visibility.Visible : Visibility.Collapsed;
        settingsGroupSystem.Visibility = category is SettingsCategory.All or SettingsCategory.System ? Visibility.Visible : Visibility.Collapsed;
        MainScroll.ScrollToTop();
    }

    internal void ShowPage(bool settings, FrameworkElement? section = null)
    {
        showingSettings = settings;
        LocalizedText.Bind(PageTitle,"Text",settings ? "Host.PageTitleSettings" : "Host.PageTitleSharing");
        (settings ? connectionNavigation : settingsNavigation).Style = (Style)FindResource("NavButton");
        (settings ? settingsNavigation : connectionNavigation).Style = (Style)FindResource("NavButtonActive");
        settingsSubNavigation.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        SharingContent.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        SettingsContent.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        if (settings)
        {
            var category = section == serviceSection ? SettingsCategory.System
                : section == loginSection ? SettingsCategory.Security
                : SettingsCategory.All;
            SelectSettingsCategory(category);
        }
        MainScroll.ScrollToTop();
        if (settings && section is not null)
            Dispatcher.InvokeAsync(() =>
            {
                if (section.IsVisible)
                    MainScroll.ScrollToVerticalOffset(MainScroll.VerticalOffset + section.TranslatePoint(new Point(), MainScroll).Y);
            }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    UIElement CreateDiagnosticsPanel()
    {
        var panel = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var copyButton = LocalizedText.Bind(new Button
        {
            VerticalAlignment = VerticalAlignment.Center,Margin = new Thickness(12, 0, 0, 0)
        },"Content","Ui.HostWindow.Text167");
        copyButton.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(logs.Text ?? "");
                LocalizedText.Bind(copyButton,"Content","Ui.HostWindow.Text214");
            }
            catch { }
        };
        DockPanel.SetDock(copyButton, Dock.Right);
        header.Children.Add(copyButton);

        var titles = new StackPanel();
        titles.Children.Add(LocalizedText.Bind(new TextBlock
        {
            FontSize = 20,FontWeight = FontWeights.Bold,Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(15, 23, 42))
        },"Text","Host.DiagnosticsAndLogs"));
        titles.Children.Add(LocalizedText.Bind(new TextBlock
        {
            FontSize = 13,TextWrapping = TextWrapping.Wrap,Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 116, 139)),Margin = new Thickness(0, 4, 0, 0)
        },"Text","Ui.HostWindow.Text178"));
        header.Children.Add(titles);
        panel.Children.Add(header);
        var fileLogging = new ComboBox { Margin = new Thickness(0, 0, 0, 12) };
        DiagnosticLogToggle.Bind(fileLogging, DiagnosticLogSetting.Host);
        panel.Children.Add(fileLogging);
        panel.Children.Add(logs);
        return panel;
    }

    void ConfigureSettingsWindow(Button open, string titleKey, UIElement body)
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
            window.Closed += (_, _) => dialog = null;
            dialog = window;
            window.Show();
        };
    }

    void OpenRequest(string? id)
    {
        if (id is null || closing) return;
        CloseRequest();
        var window = new HostPanelWindow(this, Strings.Get("Ui.HostWindow.Text048"), consent)
        {
            SizeToContent = SizeToContent.Height,            MaxHeight = SystemParameters.WorkArea.Height * 0.85
        };
        requestWindow = window;
        window.Closing += (_, args) =>
        {
            if (ReferenceEquals(requestWindow, window) && !closing && Host.Pending && !deny.IsEnabled)
                args.Cancel = true;
        };
        window.Closed += async (_, _) =>
        {
            if (!ReferenceEquals(requestWindow, window)) return;
            requestWindow = null;
            if (!closing && Host.Pending && displayedSessionId == id) await Decide(false);
        };
        window.Show();
        bool activated = window.Activate();
        Host.RecordLifecycle($"admission_step=approval-window-shown visible={window.IsVisible} activated={activated}");
    }

    void CloseRequest()
    {
        var window = requestWindow;
        requestWindow = null;
        window?.Close();
    }
    static string[] Addresses()=>NetworkInterface.GetAllNetworkInterfaces()
        .Where(n=>n.OperationalStatus==OperationalStatus.Up&&n.NetworkInterfaceType!=NetworkInterfaceType.Loopback)
        .OrderByDescending(n=>n.GetIPProperties().GatewayAddresses.Count>0)
        .SelectMany(n=>n.GetIPProperties().UnicastAddresses.Select(a=>a.Address))
        .Where(a=>a.AddressFamily==AddressFamily.InterNetwork||Socket.OSSupportsIPv6&&a.AddressFamily==AddressFamily.InterNetworkV6)
        .OrderBy(a=>a.AddressFamily!=AddressFamily.InterNetwork).ThenBy(a=>a.IsIPv6LinkLocal)
        .Select(a=>a.ToString()).Distinct().ToArray();
    internal bool RequestVisible => requestWindow?.IsVisible == true;
    internal string Status=>state.Text;
    internal string? DesktopStatusNotice=>detail.Text==desktopNotice?desktopNotice:null;
    internal bool AdminDeploymentNoticeVisible=>detail.Text==AdminDeploymentNotice;
    string ListeningDetail => desktopNotice ?? (adminDeploymentUnavailable ? AdminDeploymentNotice : adminStartupNotice ??
        (Host.ListeningEndpoint?.Address.ToString() switch
        {
            HostListenAddress.AllIPv4 => Strings.Format("Host.AllIPv4ListeningDetail",Host.ListeningEndpoint!.Port),
            HostListenAddress.AllIPv6 when ip.Text.Trim().Equals(HostListenAddress.Automatic, StringComparison.OrdinalIgnoreCase)
                => Strings.Format("Host.AutomaticListeningDetail",Host.ListeningEndpoint!.Port),
            HostListenAddress.AllIPv6 => Strings.Format("Host.AllIPv6ListeningDetail",Host.ListeningEndpoint!.Port),
            string address => Strings.Format("Ui.HostWindow.Text052",address.Contains(':') ? $"[{address}]" : address,Host.ListeningEndpoint!.Port),
            null => ""
        }));
    internal async Task StartSharing(string? address=null,int? number=null,string backend="auto",bool recovering=false)
    {
        if(ServiceSetupBusy || savingLogin || checkingInputDeployment || Host.Running ||
            openingVirtualDisplay && virtualSharingDisplay is null)return;
        if(!recovering){if(RestartPending)return;desktopNotice=null;hostTokenDenied=false;}
        if(ServiceRequired&&!ServiceReady){LocalizedText.Bind(state,"Text","Ui.HostWindow.Text311");LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text454");UpdateServiceControls();return;}
        if (InputDeploymentForVerification is not null && !await CheckInputDeployment()) return;
        if (closing || ServiceSetupBusy || ServiceRequired && !ServiceReady) return;
        try{if(!backend.StartsWith("test-",StringComparison.Ordinal)){
                if(PasswordLoginSettings.Read() is null) throw new IOException(Strings.Get("Ui.HostWindow.Text452"));
            }
            if(selectedFileRoot is null)EnsureDefaultFileRoot();
            if (!recovering)
            {
                restartOrigin = ReadRecoveryDesktop();
                restartOrigin.EnsureAllowed();
                restartBudget = new();
                restartBackend = backend;
                sharingRequested = true;
                SessionRdpAttach.Allow();
                Host.RecordLifecycle("sharing_intent enabled=true source=user");
            }
            if (openingVirtualDisplay && (virtualSharingDisplay is null || virtualDisplayGuard is not { HasExited: false }))
                throw new IOException(Strings.Get("Host.VirtualDisplayTimeout"));
            if(address is not null)ip.Text=address;if(number.HasValue)port.Text=number.Value.ToString();if(!int.TryParse(port.Text,out int selected))throw new ArgumentException(Strings.Get("Ui.HostWindow.Text398"));ip.IsEnabled=port.IsEnabled=start.IsEnabled=false;SetDisplayConfigurationEnabled(false);LocalizedText.Bind(state,"Text","Ui.HostWindow.Text350");await Host.Start(application,ip.Text.Trim(),selected,backend,selectedFileRoot,virtualSharingDisplay ?? SelectedDisplay,loginVerifierForTests,ServiceRequired,virtualSharingIdentity);}
        catch(Exception e){if(!recovering)sharingRequested=false;LocalizedText.Bind(state,"Text","Ui.HostWindow.Text287");detail.Text=e.Message;ip.IsEnabled=port.IsEnabled=start.IsEnabled=true;SetDisplayConfigurationEnabled(true);}
        finally{UpdateServiceControls();}
    }

    async Task<bool> CheckInputDeployment()
    {
        checkingInputDeployment = true;
        LocalizedText.Bind(state,"Text","Ui.HostWindow.Text360");
        UpdateServiceControls();
        try
        {
            var deployment = await Task.Run(InputDeploymentForVerification ?? InspectInputDeployment);
            if (closing || !IsLoaded) return false;
            adminDeploymentUnavailable = deployment != AdminWorkerDeployment.Verified;
            if (!adminDeploymentUnavailable) return true;
            LocalizedText.Bind(state,"Text","Ui.HostWindow.Text175");
            detail.Text = AdminDeploymentNotice;
            return false;
        }
        finally
        {
            checkingInputDeployment = false;
            UpdateServiceControls();
        }
    }

    static AdminWorkerDeployment InspectInputDeployment()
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
    internal async Task Decide(bool accepted)
    {
        string? id = displayedSessionId;
        if (id is null) return;
        if (accepted && ServiceRequired && !ServiceReady) accepted = false;
        allow.IsEnabled = deny.IsEnabled = false;
        bool newDevice = accepted && passwordLoginRequest && activeDeviceFingerprint is { } device && !KnownDevice(device);
        await Host.Decide(accepted,id,newDevice,remember: passwordLoginRequest && CaptureDeviceTrust(accepted) is not null);
        if (displayedSessionId != id) return;
        CloseRequest();
        if (!passwordLoginRequest && CaptureDeviceTrust(accepted) is { } remember) await SaveDeviceTrust(remember);
    }
    internal async Task StopSharing()
    {
        DirectoryListening(null);
        if (stoppingSharing) return;
        stoppingSharing = true;
        EndLocalInputPause();
        sharingRequested = false;
        Host.RecordLifecycle("sharing_intent enabled=false source=stop");
        SessionRdpAttach.Stop(suppress: true);
        CloseRequest();
        CancelRecovery();
        UpdateServiceControls();
        try { await Host.Stop(); }
        catch (Exception error) { detail.Text = error.Message; }
        finally { await EndVirtualDisplay(); stoppingSharing = false; UpdateServiceControls(); }
    }
    internal Task DisconnectSession()=>displayedSessionId is {} id?Host.Disconnect(id):Task.CompletedTask;
    void Changed(HostEvent change)
    {
        if(change.Generation!=0&&change.Generation!=Host.Generation)return;
        string kind=change.Kind;string? value=change.Address;
        if ((kind is "admin-starting" or "admin-ready" or "admin-deployment-unavailable" or "admin-start-failed" or "admin-worker-lost" or
                "ordinary-input-blocked" or "ordinary-input-restored") &&
            (displayedSessionId is null || change.SessionId != displayedSessionId)) return;
        switch(kind){
            case "rdp-direct-request":
                if (change.RequestId is { } attempt) _ = RunDirectRdpAttempt(attempt);
                break;
            case "listening":
                if (Host.ListeningEndpoint is null) break;
                if (sharingRequested && !stoppingSharing) DirectoryListening(change.ServerFingerprint);
                CloseRequest();displayedSessionId=null;LocalizedText.Bind(state,"Text","Ui.HostWindow.Text408");detail.Text=ListeningDetail;if(change.ServerFingerprint is {} serverPin)loginFingerprint.Text=serverPin;UpdateLockedAccessControls();break;
            case "desktop-unavailable":
                if (change.DesktopReason == "host-input-token-denied") hostTokenDenied = true;
                detail.Text = desktopNotice = change.DesktopReason switch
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
                desktopNotice = null;
                displayedSessionId = change.SessionId;
                nativeApproval = fullControlRequest = true;
                activeInput = false;
                LocalizedText.Bind(peer,"Text","Ui.HostWindow.Text458",value);
                ApplyDeviceTrust(change);
                CloseRequest();
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text402");
                LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text456");
                break;
            case "approval-request":desktopNotice=null;displayedSessionId=change.SessionId;fullControlRequest = change.FullControl;passwordLoginRequest=change.PasswordLogin; activeInput = nativeApproval = false;
                LocalizedText.Bind(peer, "Text", "Host.Device.Request", FormatClientPlatform(change.ClientPlatform), FormatClientAddress(change.Address));
                peer.ToolTip = change.DeviceFingerprint;
                LocalizedText.Bind(consentAccess,"Text","Session.AllAccess");
                allow.IsEnabled=deny.IsEnabled=true;ApplyDeviceTrust(change);
                if (ServiceRequired && !ServiceReady)
                {
                    CloseRequest();
                    _ = Decide(false);
                    break;
                }
                if (passwordLoginRequest && activeDeviceFingerprint is { } approvedDevice && KnownDevice(approvedDevice))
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
                    OpenRequest(displayedSessionId);
                }
                break;
            case "admission-input-cleanup-failed":
                LocalizedText.Bind(state,"Text","Admission.HostCleanupFailed");
                LocalizedText.Bind(detail,"Text","Admission.HostCleanupAction");
                break;
            case "admin-starting":
                adminStartupNotice = null;
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text405");
                LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text456");
                break;
            case "admin-ready":adminDeploymentUnavailable=false;LocalizedText.Bind(state,"Text","Ui.HostWindow.Text345");LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text411");break;
            case "admin-deployment-unavailable":adminDeploymentUnavailable=true;detail.Text=AdminDeploymentNotice;break;
            case "admin-start-failed":
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text175");
                detail.Text = adminStartupNotice = Strings.Get("Ui.HostWindow.Text412");
                break;
            case "admin-worker-lost":
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text413");
                detail.Text = adminStartupNotice = Strings.Get("Ui.HostWindow.Text340");
                break;
            case "ordinary-input-blocked" when activeInput && !fullControlRequest:
                LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text055");
                break;
            case "ordinary-input-restored" when activeInput && !fullControlRequest:
                LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text304");
                break;
            case "locked-console-approved":
                desktopNotice = null;
                displayedSessionId = change.SessionId;
                activeInput = true;
                fullControlRequest = true;
                activeDeviceFingerprint = change.DeviceFingerprint;
                SetConnectionDevice(change);
                _ = LoadDeviceTrust(change);
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text355");
                LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text199");
                CloseRequest();
                break;
            case "approved":
                if (change.SessionId is null) break;
                if (displayedSessionId != change.SessionId || change.Address is not null || change.ClientPlatform is not null)
                    SetConnectionDevice(change);
                if (displayedSessionId != change.SessionId)
                {
                    displayedSessionId = change.SessionId;
                    fullControlRequest = nativeApproval = false;
                }
                activeInput = true;
                activeDeviceFingerprint = change.DeviceFingerprint ?? activeDeviceFingerprint;
                _ = LoadDeviceTrust(change);
                desktopNotice = null;
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text355");LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text199");CloseRequest();break;
            case "totp-approved":
            case "totp-new-device":
                if (change.DeviceFingerprint is { } verifiedDevice)
                {
                    logs.AppendText($"totp_approved device={verifiedDevice}{Environment.NewLine}");
                    if (kind == "totp-new-device")
                        LocalizedText.Bind(trustNotice, "Text", "Admission.NewTotpDevice", verifiedDevice);
                }
                break;
            case "denied":CloseRequest();LocalizedText.Bind(state,"Text","Ui.HostWindow.Text218");LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text373");break;
            case "streaming" when activeInput && displayedSessionId is not null && displayedSessionId == change.SessionId:
                LocalizedText.Bind(state,"Text","Ui.HostWindow.Text345");
                LocalizedText.Bind(detail,"Text",fullControlRequest ? "Ui.HostWindow.Text411" : "Ui.HostWindow.Text180");
                break;
            case "virtual-display-frame-sent" when activeInput && displayedSessionId is not null && displayedSessionId == change.SessionId:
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
            case "session-ended" when displayedSessionId == change.SessionId:CloseRequest();displayedSessionId=null;activeInput=false;LocalizedText.Bind(state,"Text","Ui.HostWindow.Text089");LocalizedText.Bind(detail,"Text","Ui.HostWindow.Text361");break;
            case "ended":case "stopped":DirectoryListening(null);displayedSessionId=null;activeInput=false;desktopNotice=null;LocalizedText.Bind(state,"Text",kind=="stopped"?"Ui.HostWindow.Text198":"Host.ListenerEnded");CloseRequest();ip.IsEnabled=port.IsEnabled=start.IsEnabled=true;SetDisplayConfigurationEnabled(true);
                LocalizedText.Bind(detail,"Text","Host.ListenerClosed");
                if(kind=="ended"&&change.ExitCode==WorkerRestartBudget.DllInitializationFailed)
                    LocalizedText.Bind(detail,"Text","Host.DllInitializationFailed");
                break;
        }
        if (virtualDisplayGuard is not null && (kind is "ended" or "stopped" ||
            kind == "session-ended" && displayedSessionId is null))
        {
            _ = StopSharing();
            return;
        }
        UpdateConnectedDeviceTrust();
        UpdateServiceControls();
        RecoverWorker(change);
    }
}
