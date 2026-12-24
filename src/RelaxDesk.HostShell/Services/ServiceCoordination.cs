using RelaxDesk.SharedUI;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Session.Broker;
using RelaxDesk.Windows.Session;
using RelaxDesk.HostShell.Services;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private CheckBox UseService => serviceSettings.UseService;
    private Button ConnectServiceButton => serviceSettings.ConnectService;
    private TextBlock ServiceStatusText => serviceSettings.CoordinationStatus;
    private SessionAgentClient? _serviceAgent;
    private CancellationTokenSource? _serviceAttempt,_serviceWatch;
    private Task? _serviceConnectingOperation,_serviceObserver;
    private int _serviceGeneration;
    private bool _serviceConnecting,_serviceCleaning;
    private bool _directTransition;

    private async Task RunDirectRdpAttempt(string attempt)
    {
        if (_directTransition || !ServiceReady || !Host.Running || _serviceWatch is not { } watch ||
            !SessionAgentProtocol.Identifier(attempt)) return;
        bool prepared = false, accepted = false;
        _directTransition = true;
        try
        {
            accepted = await SessionAgentClient.ConsumeDirectRdp(attempt, async ct =>
            {
                prepared = await SessionRdpAttach.EnsureAsync(ct, direct: true);
                return prepared;
            }, watch.Token);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException or
            InvalidDataException or System.Security.SecurityException)
        {
            Host.RecordLifecycle($"rdp_direct_shell_failed attempt={attempt} type={error.GetType().Name}");
        }
        finally
        {
            if (prepared && !accepted) SessionRdpAttach.Stop(suppress: false);
            _directTransition = false;
        }
    }
    internal bool ServiceRequired{get=>UseService.IsChecked==true;set=>UseService.IsChecked=value;}
    internal bool ServiceReady=>_serviceAgent?.Healthy==true&&!_serviceConnecting&&!_serviceCleaning;
    internal string ServiceStatus=>ServiceStatusText.Text;

    private void ConfigureServiceSettings()
    {
        ConfigureServiceSetup();
        SessionRdpAttach.Log = message => Host.RecordLifecycle("shell_" + message);
        ConnectServiceButton.Click+=async(_,_)=>await ConnectService();
        UseService.Checked+=(_,_)=>{if(!ServiceReady)LocalizedText.Bind(ServiceStatusText,"Text","Ui.ServiceCoordination.Text316");UpdateServiceControls();};
        UseService.Unchecked+=async(_,_)=>{if(Host.Running){UseService.IsChecked=true;return;}await DisconnectService();LocalizedText.Bind(ServiceStatusText,"Text","Ui.ServiceCoordination.Text222");UpdateServiceControls();};
    }

    private void UpdateServiceControls()
    {
        UseService.IsEnabled=!_lockedAccessBusy && _serviceSnapshot?.Boot is null && !Host.Running&&!_serviceConnecting&&!_serviceCleaning&&!_closing&&!ServiceSetupBusy&&_virtualDisplayGuard is null&&!_openingVirtualDisplay;
        ConnectServiceButton.IsEnabled=!_lockedAccessBusy && ServiceRequired&&!Host.Running&&!_serviceConnecting&&!_serviceCleaning&&!ServiceReady&&!_closing&&!ServiceSetupBusy;
        bool sharing = Host.Running || RestartPending;
        UpdateStopSharingShortcut();
        UpdateLocalInputPause();
        LocalizedText.Bind<Button>(start,"Content",()=>sharing ? Strings.Get("Host.StopSharing") : Strings.Get("Host.StartSharing"));
        start.Style = (Style)FindResource(sharing ? "DangerButton" : "PrimaryButton");
        start.IsEnabled = !_lockedAccessBusy && !_closing && !_stoppingSharing && (sharing ||
            !_openingVirtualDisplay && !_savingLogin && !_checkingInputDeployment && !_serviceConnecting && !_serviceCleaning && !ServiceSetupBusy && (!ServiceRequired || ServiceReady));
        UpdateVirtualDisplaySharing();
        SaveLogin.IsEnabled=!_lockedAccessBusy && !Host.Running&&!_savingLogin&&!RestartPending&&!_closing;
        UpdateServiceSetupControls();
        UpdateRecoveryControls();
    }
    internal Task ConnectService(Func<CancellationToken,Task<SessionAgentClient>>? connect=null)
    {
        if(_serviceConnectingOperation is {IsCompleted:false})return _serviceConnectingOperation;
        return _serviceConnectingOperation=ConnectServiceCore(connect??SessionAgentClient.Connect);
    }

    private async Task ConnectServiceCore(Func<CancellationToken,Task<SessionAgentClient>> connect,bool setupCompletion=false)
    {
        if(!ServiceRequired||Host.Running||_serviceCleaning||ServiceReady||_closing||ServiceSetupBusy&&!setupCompletion)return;
        int generation=++_serviceGeneration;_serviceConnecting=true;_serviceAttempt=new();UpdateServiceControls();
        LocalizedText.Bind(ServiceStatusText,"Text","Ui.ServiceCoordination.Text370");
        SessionAgentClient? candidate=null;
        try
        {
            var original = ReadServiceDesktop();
            if (original.Denial == "session-not-active" && await SessionRdpAttach.EnsureAsync(_serviceAttempt.Token))
                original = ReadServiceDesktop();
            original.EnsureAllowed();
            candidate=await connect(_serviceAttempt.Token);
            var current = ReadServiceDesktop();
            current.EnsureBrokerLeaseAllowedFrom(original);
            current.EnsureAllowed();
            if(generation!=_serviceGeneration||_closing||!ServiceRequired)throw new OperationCanceledException();
            _serviceAgent=candidate;candidate=null;_serviceWatch?.Dispose();_serviceWatch=new();_serviceObserver=ObserveService(_serviceAgent,generation,original,connect,_serviceWatch.Token);
            if(_serviceAgent?.Healthy==true)LocalizedText.Bind(ServiceStatusText,"Text","Ui.ServiceCoordination.Text418");
        }
        catch(Exception error)
        {LocalizedText.Bind(ServiceStatusText,"Text","Ui.ServiceCoordination.Text295");_logs.AppendText($"service_connect_failed error_type={error.GetType().Name}\n");}
        finally
        {if(candidate is not null)await candidate.DisposeAsync();_serviceAttempt.Dispose();_serviceAttempt=null;_serviceConnecting=false;UpdateServiceControls();}
    }

    private async Task ObserveService(SessionAgentClient agent,int generation,WindowsSessionSnapshot original,
        Func<CancellationToken,Task<SessionAgentClient>> connect,CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && generation == _serviceGeneration)
        {
            string reason = "broker-lease-ended";
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (SessionRdpAttach.Maintain())
                        throw new WindowsSessionUnavailableException("session-taken-over");
                    var current = ReadServiceDesktop();
                    // Recovery below must dispose the old lease before it can start a new attachment.
                    if (_directTransition && current.SessionChangeFrom(original) is null &&
                        current.Denial is ("session-not-active" or "session-locked") && !agent.Completion.IsCompleted)
                    {
                        await Task.Delay(250, ct);
                        continue;
                    }
                    if (current.Denial is null) SessionRdpAttach.RecordDisplaySize();
                    current.EnsureBrokerLeaseAllowedFrom(original);
                    if (agent.Completion.IsCompleted) { await agent.Completion; throw new IOException("Agent lease completed"); }
                    await Task.Delay(250, ct);
                }
            }
            catch (Exception error)
            {
                if (ct.IsCancellationRequested || generation != _serviceGeneration) return;
                reason = error is WindowsSessionUnavailableException desktop ? desktop.Reason : "broker-lease-ended";
                Host.RecordLifecycle($"service_lease_ended source={reason} error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
            }

            _serviceCleaning = true;
            _serviceAgent = null;
            LocalizedText.Bind(ServiceStatusText,"Text","Ui.ServiceCoordination.Text422");
            UpdateServiceControls();
            try
            {
                CloseRequest();
                var currentDesktop = ReadServiceDesktop();
                // The attach can complete before this cleanup runs. In that case
                // the session is active again, but the Viewer still needs the
                // Windows-disconnected reason so it can enter its bounded retry
                // instead of treating the lease loss as a generic host stop.
                // A physical console change is never recoverable this way.
                bool windowsTransition = currentDesktop.SessionChangeFrom(original) is null &&
                    (reason is "session-not-active" or "session-locked" or "session-disconnected" ||
                     currentDesktop.ConnectionState == 4 || currentDesktop.Locked == true || SessionRdpAttach.IsAttached);
                if (reason == "session-taken-over")
                    await Host.DisconnectForExternalRdpTakeover();
                else if (windowsTransition)
                    await Host.DisconnectForWindowsSessionChange();
                else
                    await Host.Disconnect();
                await agent.DisposeAsync();
                // The protected input lease is acquired separately by the Host
                // for each approved Viewer. Keep TCP/TLS bound while it is unavailable.
                while (Host.Running && !_closing)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    SessionRdpAttach.Maintain();
                    var current = ReadServiceDesktop();
                    if (current.SessionChangeFrom(original) is "physical-console-session-changed") return;
                    if (current.Denial == "session-not-active" && await SessionRdpAttach.EnsureAsync(ct))
                        current = ReadServiceDesktop();
                    if (current.Denial is not null || !Host.Running) continue;
                    SessionAgentClient? candidate = null;
                    try
                    {
                        candidate = await connect(ct);
                        current = ReadServiceDesktop();
                        current.EnsureBrokerLeaseAllowedFrom(original);
                        current.EnsureAllowed();
                        ct.ThrowIfCancellationRequested();
                        if (generation != _serviceGeneration || _closing || !Host.Running) return;
                        agent = _serviceAgent = candidate;
                        candidate = null;
                        Host.RecordLifecycle("service_lease_recovered");
                        LocalizedText.Bind(ServiceStatusText,"Text","Ui.ServiceCoordination.Text418");
                        break;
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested)
                    {
                        Host.RecordLifecycle($"service_lease_retry_failed error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
                    }
                    finally { if (candidate is not null) await candidate.DisposeAsync(); }
                }
                if (_serviceAgent is null) return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            finally
            {
                _serviceCleaning = false;
                UpdateServiceControls();
            }
        }
    }
    internal Func<WindowsSessionSnapshot> ReadServiceDesktop { get; set; } = WindowsSessionAccess.Read;
    internal async Task DisconnectService()
    {
        ++_serviceGeneration;_serviceAttempt?.Cancel();_serviceWatch?.Cancel();
        if(_serviceConnectingOperation is {} connecting)try{await connecting;}catch(Exception){}
        if(_serviceObserver is {} observing)try{await observing;}catch(Exception){}
        var agent=_serviceAgent;_serviceAgent=null;if(agent is not null)await agent.DisposeAsync();
        SessionRdpAttach.Stop(suppress: false);
        _serviceWatch?.Dispose();_serviceWatch=null;_serviceObserver=null;UpdateServiceControls();
    }
}
