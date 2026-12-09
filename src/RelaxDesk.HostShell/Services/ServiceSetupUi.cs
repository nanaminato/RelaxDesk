using RelaxDesk.SharedUI;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Session.Deployment;
using RelaxDesk.HostShell.Services;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private Button EnableService => serviceSettings.EnableService;
    private Button InstallService => serviceSettings.InstallService;
    private Button UninstallService => serviceSettings.UninstallService;
    private Button RefreshService => serviceSettings.RefreshService;
    private ComboBox ServiceStartup => serviceSettings.Startup;
    private TextBlock ServiceInstallation => serviceSettings.Installation;
    private TextBlock ServiceSetupNotice => serviceSettings.Progress;
    private MachineServiceStatus? _serviceSnapshot;
    private bool _serviceStatusUnavailable;
    internal IServiceSetupBackend SetupBackend{get;set;}=new ServiceSetupBackend();
    internal Func<ServiceSetupPlan,bool>? SetupConfirmation{get;set;}
    internal bool ServiceSetupBusy{get;private set;}
    internal string SetupNotice=>ServiceSetupNotice.Text;
    internal string InstallationStatus=>ServiceInstallation.Text;
    internal bool SetupAllowsSharing=>!Host.Running&&!RestartPending&&start.IsEnabled;
    internal Button InstallServiceButton=>InstallService;
    internal Button EnableServiceButton=>EnableService;
    internal Button UninstallServiceButton=>UninstallService;
    internal ComboBox ServiceStartupChoice=>ServiceStartup;
    private bool _serviceInspecting,_serviceSetupClosed,_serviceInspectAgain,_lockedAccessBusy;
    private int _serviceSetupGeneration;

    private void ConfigureServiceSetup()
    {
        EnableService.Click += async (_, _) => await EnableSystemService();
        InstallService.Click+=async(_,_)=>await RunServiceSetup(false);
        UninstallService.Click+=async(_,_)=>await RunServiceSetup(true);
        serviceSettings.InstallMicrophone.Click += async (_, _) => await RunMicrophoneMaintenance(uninstall: false);
        serviceSettings.RemoveMicrophone.Click += async (_, _) => await RunMicrophoneMaintenance(uninstall: true);
        RefreshService.Click+=async(_,_)=>await InspectServiceInstallation();
        serviceSettings.LockedAccessDevice.SelectionChanged += (_, _) => UpdateLockedAccessControls();
        serviceSettings.EnableLockedAccess.Click += async (_, _) => await ChangeLockedAccess(true);
        serviceSettings.DisableLockedAccess.Click += async (_, _) => await ChangeLockedAccess(false);
        Loaded+=async(_,_)=>await InspectServiceInstallation();
        Closed+=(_,_)=>_serviceSetupClosed=true;
    }

    private void UpdateServiceSetupControls()
    {
        bool idle=!Host.Running&&!_checkingInputDeployment&&!RestartPending&&!_serviceConnecting&&!_serviceCleaning&&!_closing&&!ServiceSetupBusy&&!_lockedAccessBusy;
        EnableService.IsEnabled=idle&&!ServiceReady;LocalizedText.Bind(EnableService,"Content",ServiceReady?"Ui.ServiceSetupUi.Text419":ServiceSetupBusy?"Ui.ServiceSetupUi.Text352":"Ui.ServiceSetupUi.Text156");
        InstallService.IsEnabled=UninstallService.IsEnabled=ServiceStartup.IsEnabled=idle;
        serviceSettings.InstallMicrophone.IsEnabled = serviceSettings.RemoveMicrophone.IsEnabled = idle;
        RefreshService.IsEnabled=!ServiceSetupBusy&&!_lockedAccessBusy&&!_serviceInspecting&&!_closing;
        string overviewKey = ServiceSetupBusy || _serviceConnecting ? "Ui.ServiceSetupUi.Text363" :
            ServiceReady ? "Ui.ServiceSetupUi.Text212" :
            _serviceCleaning ? "Ui.ServiceSetupUi.Text325" :
            _serviceStatusUnavailable ? "Ui.ServiceSetupUi.Text292" :
            _serviceSnapshot switch
            {
                null => "Host.CheckingSystemService",
                { PendingDelete: true } => "Ui.ServiceSetupUi.Text403",
                { Installed: false } => "Ui.ServiceSetupUi.Text326",
                { State: 4 } => "Ui.ServiceSetupUi.Text365",
                { State: 1 } => "Ui.ServiceSetupUi.Text217",
                _ => "Ui.ServiceSetupUi.Text351"
            };
        LocalizedText.Bind<TextBlock>(serviceOverview,"Text",overviewKey);
        UpdateLockedAccessControls();
    }

    private void UpdateLockedAccessDevices()
    {
        var selected = serviceSettings.LockedAccessDevice.SelectedValue as string;
        serviceSettings.LockedAccessDevice.ItemsSource = Enumerable.Select<string, TrustedDeviceChoice>(_trusted, fingerprint => new TrustedDeviceChoice(fingerprint, TrustedDeviceLabel(fingerprint))).ToArray();
        serviceSettings.LockedAccessDevice.SelectedValue =
            new[] { selected, _serviceSnapshot?.LockedConsoleDevice, _activeDeviceFingerprint }
                .FirstOrDefault(device => device is not null && MemoryExtensions.Contains(_trusted, device)) ??
            (_trusted.Length == 1 ? _trusted[0] : null);
        UpdateLockedAccessControls();
    }

    private void UpdateLockedAccessControls()
    {
        var device = serviceSettings.LockedAccessDevice.SelectedValue as string;
        bool available = !_lockedAccessBusy && !ServiceSetupBusy && !_serviceStatusUnavailable && !_closing;
        bool canAuthorize = available &&
            _serviceSnapshot is { Installed: true, PendingDelete: false, WorkerDeployment: AdminWorkerDeployment.Verified } &&
            DeviceTrustStore.IsFingerprint(LoginFingerprint.Text);
        serviceSettings.LockedAccessDevice.IsEnabled = available && _trusted.Length > 0;
        serviceSettings.EnableLockedAccess.IsEnabled = canAuthorize && device is not null && MemoryExtensions.Contains(_trusted, device);
        serviceSettings.DisableLockedAccess.IsEnabled = available && _serviceSnapshot is { LockedConsoleEnabled: true };
        LocalizedText.Bind<TextBlock>(serviceSettings.LockedAccessStatus, "Text",
            _lockedAccessBusy ? "Host.LockedAccess.Applying" :
            _serviceSnapshot is { LockedConsoleEnabled: true, LockedConsoleDevice: { } authorized } && MemoryExtensions.Contains(_trusted, authorized)
                ? "Host.LockedAccess.On" : "Host.LockedAccess.Setup");
    }

    private async Task ChangeLockedAccess(bool enable)
    {
        if (!(enable ? serviceSettings.EnableLockedAccess : serviceSettings.DisableLockedAccess).IsEnabled) return;
        string? device = enable ? serviceSettings.LockedAccessDevice.SelectedValue as string : null;
        string? pin = enable ? LoginFingerprint.Text : null;
        if (enable && (device is null || !DeviceTrustStore.IsFingerprint(pin))) return;
        _lockedAccessBusy = true;
        ++_serviceSetupGeneration;
        UpdateServiceSetupControls();
        try
        {
            int code = await SetupBackend.SetLockedConsoleAccess(_application, device, pin);
            if (code == 0 && !enable) SessionRdpAttach.Revoke();
            LocalizedText.Bind(ServiceSetupNotice, "Text", code == 0 ?
                (enable ? "Host.LockedAccess.On" : "Host.LockedAccess.Off") : "Host.LockedAccess.Failed");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        { LocalizedText.Bind(ServiceSetupNotice, "Text", "Ui.ServiceSetupUi.Text207"); }
        catch (Exception error)
        {
            LocalizedText.Bind(ServiceSetupNotice, "Text", "Host.LockedAccess.Failed");
            _logs.AppendText($"locked_console_setup_failed type={error.GetType().Name} hresult=0x{error.HResult:X8}\n");
        }
        finally
        {
            _lockedAccessBusy = false;
            await InspectServiceInstallation();
        }
    }
    internal async Task VerifyLockedAccessSettings(string device, string pin, Action<bool> check, Action<string?, string?> checkApplied)
    {
        var previousTrust = _trusted;
        var previousPin = LoginFingerprint.Text;
        try
        {
            SetTrusted([device]);
            LoginFingerprint.Text = "";
            UpdateLockedAccessControls();
            check(!serviceSettings.EnableLockedAccess.IsEnabled);
            LoginFingerprint.Text = pin;
            UpdateLockedAccessControls();
            check(serviceSettings.EnableLockedAccess.IsEnabled && !serviceSettings.DisableLockedAccess.IsEnabled);
            await ChangeLockedAccess(true);
            checkApplied(device, pin);
            check(serviceSettings.DisableLockedAccess.IsEnabled);
            await ChangeLockedAccess(false);
            checkApplied(null, null);
            check(!serviceSettings.DisableLockedAccess.IsEnabled);
        }
        finally
        {
            LoginFingerprint.Text = previousPin;
            SetTrusted(previousTrust);
        }
    }
    internal Task EnableSystemService()=>RunServiceSetup(false,true);

    private async Task CompleteServiceEnable()
    {
        ServiceRequired=true;LocalizedText.Bind(ServiceSetupNotice,"Text","Ui.ServiceSetupUi.Text366");
        _serviceConnectingOperation=ConnectServiceCore(SetupBackend.Connect,true);await _serviceConnectingOperation;
        if(ServiceReady){LocalizedText.Bind(ServiceStatusText,"Text","Ui.ServiceSetupUi.Text420");LocalizedText.Bind(ServiceSetupNotice,"Text","Ui.ServiceSetupUi.Text213");}
        else LocalizedText.Bind(ServiceSetupNotice,"Text","Ui.ServiceSetupUi.Text324");
    }
    internal async Task InspectServiceInstallation()
    {
        if(_serviceSetupClosed||ServiceSetupBusy||_lockedAccessBusy)return;
        if(_serviceInspecting){_serviceInspectAgain=true;return;}
        int generation=_serviceSetupGeneration;
        _serviceInspectAgain=false;
        _serviceInspecting=true;UpdateServiceSetupControls();
        try
        {
            var status=await SetupBackend.Inspect();if(_serviceSetupClosed)return;
            if(generation!=_serviceSetupGeneration){_serviceInspectAgain=true;return;}
            _serviceSnapshot = status;
            _serviceStatusUnavailable = false;
            UpdateLockedAccessDevices();
            if (status.WorkerDeployment is { } workerDeployment)
            {
                _adminDeploymentUnavailable = workerDeployment != AdminWorkerDeployment.Verified;
                if (state.Text == Strings.Get("Ui.HostWindow.Text408")) detail.Text = ListeningDetail;
            }
            LocalizedText.Bind(ServiceInstallation,"Text",()=>!status.Installed?Strings.Get("Ui.ServiceSetupUi.Text421"):status.PendingDelete?Strings.Get("Ui.ServiceSetupUi.Text320"):Strings.Format("Ui.ServiceSetupUi.Text314",(status.State==4?Strings.Get("Ui.ServiceSetupUi.Text471"):status.State==1?Strings.Get("Ui.ServiceSetupUi.Text197"):Strings.Get("Ui.ServiceSetupUi.Text382")),(status.Startup==2?Strings.Get("Ui.ServiceSetupUi.Text231"):Strings.Get("Ui.ServiceSetupUi.Text234"))));
            ServiceInstallation.Text += status.WorkerDeployment switch
            {
                AdminWorkerDeployment.Verified => Strings.Get("Ui.ServiceSetupUi.Text014"),
                AdminWorkerDeployment.AccessDenied => Strings.Get("Ui.ServiceSetupUi.Text011"),
                AdminWorkerDeployment.RepairRequired => Strings.Get("Ui.ServiceSetupUi.Text015"),
                _ => ""
            };
        }
        catch(Exception error)
        {
            if (!_serviceSetupClosed && generation == _serviceSetupGeneration)
            {
                _serviceStatusUnavailable = true;
                LocalizedText.Bind(ServiceInstallation,"Text",()=>Strings.Get("Ui.ServiceSetupUi.Text297") + error.GetType().Name);
            }
        }
        finally{_serviceInspecting=false;if(!_serviceSetupClosed){UpdateServiceSetupControls();if(_serviceInspectAgain&&!ServiceSetupBusy){_serviceInspectAgain=false;await InspectServiceInstallation();}}}
    }
    internal async Task RunServiceSetup(bool uninstall,bool simpleEnable=false)
    {
        if(ServiceSetupBusy||_lockedAccessBusy||Host.Running||RestartPending||_serviceConnecting||_serviceCleaning||_closing||_serviceSetupClosed)return;
        if(simpleEnable&&ServiceReady)return;
        ServiceSetupBusy=true;++_serviceSetupGeneration;UpdateServiceControls();
        string step = Strings.Get("Ui.ServiceSetupUi.Text343");
        LocalizedText.Bind(ServiceSetupNotice,"Text","Ui.ServiceSetupUi.Text359");
        try
        {
            if(simpleEnable)
            {
                step = Strings.Get("Ui.ServiceSetupUi.Text467");
                LocalizedText.Bind(ServiceSetupNotice,"Text","Host.CheckingSystemService");var current=await SetupBackend.Inspect();
                if(current.PendingDelete){LocalizedText.Bind(ServiceSetupNotice,"Text","Ui.ServiceSetupUi.Text319");return;}
                switch (current.Installed)
                {
                    case true when current.State==4:
                        await CompleteServiceEnable();return;
                    case true when current.State!=1:
                        LocalizedText.Bind(ServiceSetupNotice,"Text","Ui.ServiceSetupUi.Text317");return;
                    default:
                        LocalizedText.Bind(ServiceSetupNotice,"Text","Ui.ServiceSetupUi.Text348");
                        break;
                }
            }
            step = Strings.Get("Ui.ServiceSetupUi.Text343");
            bool? automatic=ServiceStartup.SelectedIndex==0?null:ServiceStartup.SelectedIndex==2;
            // The simple action preserves installed startup policy. Advanced
            // choices are applied only by the explicit repair/update action.
            var plan=await SetupBackend.Prepare(_application,uninstall,simpleEnable?null:automatic);
            if(simpleEnable)plan=plan with{OnlyIssues=true};
            string action=uninstall?Strings.Get("Ui.ServiceSetupUi.Text142"):Strings.Format("Ui.ServiceSetupUi.Text172",(automatic is null?Strings.Get("Ui.ServiceSetupUi.Text102"):automatic.Value?Strings.Get("Ui.ServiceSetupUi.Text231"):Strings.Get("Ui.ServiceSetupUi.Text234")));
            bool accepted=simpleEnable||(SetupConfirmation?.Invoke(plan)??MessageBox.Show((Window)this,Strings.Format("Ui.ServiceSetupUi.Text056",action,plan.Owner,plan.Version), Strings.Get("Ui.ServiceSetupUi.Text045"),MessageBoxButton.OKCancel,MessageBoxImage.Warning)==MessageBoxResult.OK);
            if(!accepted){LocalizedText.Bind(ServiceSetupNotice,"Text","Ui.ServiceSetupUi.Text209");return;}
            await DisconnectService();
            step = Strings.Get("Ui.ServiceSetupUi.Text155");
            LocalizedText.Bind(ServiceSetupNotice,"Text","Ui.ServiceSetupUi.Text362");
            int code=await SetupBackend.Run(plan);
            if(simpleEnable&&code==0){await CompleteServiceEnable();return;}
            if(uninstall&&code==0)ServiceRequired=false;
            LocalizedText.Bind(ServiceSetupNotice,"Text",()=>code==0?(uninstall?Strings.Get("Ui.ServiceSetupUi.Text140"):Strings.Get("Ui.ServiceSetupUi.Text315")):
                code==2?Strings.Get("Ui.ServiceSetupUi.Text321"):Strings.Format("Ui.ServiceSetupUi.Text323",code));
        }
        catch(Win32Exception error)when(error.NativeErrorCode==1223){LocalizedText.Bind(ServiceSetupNotice,"Text","Ui.ServiceSetupUi.Text207");}
        catch(Exception error)
        {
            LocalizedText.Bind(ServiceSetupNotice,"Text","Ui.ServiceSetupUi.Text061",step,error.GetType().Name,error.HResult);
            _logs.AppendText($"service_setup_failed step={step} type={error.GetType().Name} hresult=0x{error.HResult:X8}\n");
        }
        finally{ServiceSetupBusy=false;UpdateServiceControls();await InspectServiceInstallation();}
    }
}
