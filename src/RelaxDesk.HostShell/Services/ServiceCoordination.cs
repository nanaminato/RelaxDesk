using RelaxDesk.SharedUI;
using RelaxDesk.Core.Localization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Session;
using RelaxDesk.Windows;

namespace RelaxDesk.HostShell;

internal sealed partial class HostWindow
{
    CheckBox useService => serviceSettings.UseService;
    Button connectService => serviceSettings.ConnectService;
    TextBlock serviceStatus => serviceSettings.CoordinationStatus;
    SessionAgentClient? serviceAgent;
    CancellationTokenSource? serviceAttempt,serviceWatch;
    Task? serviceConnectingOperation,serviceObserver;
    int serviceGeneration;
    bool serviceConnecting,serviceCleaning;
    bool directTransition;

    async Task RunDirectRdpAttempt(string attempt)
    {
        if (directTransition || !ServiceReady || !Host.Running || serviceWatch is not { } watch ||
            !RelaxDesk.Core.SessionAgentProtocol.Identifier(attempt)) return;
        bool prepared = false, accepted = false;
        directTransition = true;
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
            directTransition = false;
        }
    }
    internal bool ServiceRequired{get=>useService.IsChecked==true;set=>useService.IsChecked=value;}
    internal bool ServiceReady=>serviceAgent?.Healthy==true&&!serviceConnecting&&!serviceCleaning;
    internal string ServiceStatus=>serviceStatus.Text;
    void ConfigureServiceSettings()
    {
        ConfigureServiceSetup();
        SessionRdpAttach.Log = message => Host.RecordLifecycle("shell_" + message);
        connectService.Click+=async(_,_)=>await ConnectService();
        useService.Checked+=(_,_)=>{if(!ServiceReady)LocalizedText.Bind(serviceStatus,"Text","Ui.ServiceCoordination.Text316");UpdateServiceControls();};
        useService.Unchecked+=async(_,_)=>{if(Host.Running){useService.IsChecked=true;return;}await DisconnectService();LocalizedText.Bind(serviceStatus,"Text","Ui.ServiceCoordination.Text222");UpdateServiceControls();};
    }
    void UpdateServiceControls()
    {
        useService.IsEnabled=!Host.Running&&!serviceConnecting&&!serviceCleaning&&!closing&&!ServiceSetupBusy&&virtualDisplayGuard is null&&!openingVirtualDisplay;
        connectService.IsEnabled=ServiceRequired&&!Host.Running&&!serviceConnecting&&!serviceCleaning&&!ServiceReady&&!closing&&!ServiceSetupBusy;
        bool sharing = Host.Running || RestartPending;
        UpdateStopSharingShortcut();
        UpdateLocalInputPause();
        LocalizedText.Bind(start,"Content",()=>sharing ? Strings.Get("Host.StopSharing") : Strings.Get("Host.StartSharing"));
        start.Style = (Style)FindResource(sharing ? "DangerButton" : "PrimaryButton");
        start.IsEnabled = !closing && !stoppingSharing && (sharing ||
            !openingVirtualDisplay && !savingLogin && !checkingInputDeployment && !serviceConnecting && !serviceCleaning && !ServiceSetupBusy && (!ServiceRequired || ServiceReady));
        UpdateVirtualDisplaySharing();
        saveLogin.IsEnabled=!Host.Running&&!savingLogin&&!RestartPending&&!closing;
        UpdateServiceSetupControls();
        UpdateRecoveryControls();
    }
    internal Task ConnectService(Func<CancellationToken,Task<SessionAgentClient>>? connect=null)
    {
        if(serviceConnectingOperation is {IsCompleted:false})return serviceConnectingOperation;
        return serviceConnectingOperation=ConnectServiceCore(connect??SessionAgentClient.Connect);
    }
    async Task ConnectServiceCore(Func<CancellationToken,Task<SessionAgentClient>> connect,bool setupCompletion=false)
    {
        if(!ServiceRequired||Host.Running||serviceCleaning||ServiceReady||closing||ServiceSetupBusy&&!setupCompletion)return;
        int generation=++serviceGeneration;serviceConnecting=true;serviceAttempt=new();UpdateServiceControls();
        LocalizedText.Bind(serviceStatus,"Text","Ui.ServiceCoordination.Text370");
        SessionAgentClient? candidate=null;
        try
        {
            var original = ReadServiceDesktop();
            if (original.Denial == "session-not-active" && await SessionRdpAttach.EnsureAsync(serviceAttempt.Token))
                original = ReadServiceDesktop();
            original.EnsureAllowed();
            candidate=await connect(serviceAttempt.Token);
            var current = ReadServiceDesktop();
            current.EnsureBrokerLeaseAllowedFrom(original);
            current.EnsureAllowed();
            if(generation!=serviceGeneration||closing||!ServiceRequired)throw new OperationCanceledException();
            serviceAgent=candidate;candidate=null;serviceWatch?.Dispose();serviceWatch=new();serviceObserver=ObserveService(serviceAgent,generation,original,connect,serviceWatch.Token);
            if(serviceAgent?.Healthy==true)LocalizedText.Bind(serviceStatus,"Text","Ui.ServiceCoordination.Text418");
        }
        catch(Exception error)
        {LocalizedText.Bind(serviceStatus,"Text","Ui.ServiceCoordination.Text295");logs.AppendText($"service_connect_failed error_type={error.GetType().Name}\n");}
        finally
        {if(candidate is not null)await candidate.DisposeAsync();serviceAttempt.Dispose();serviceAttempt=null;serviceConnecting=false;UpdateServiceControls();}
    }
    async Task ObserveService(SessionAgentClient agent,int generation,WindowsSessionSnapshot original,
        Func<CancellationToken,Task<SessionAgentClient>> connect,CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && generation == serviceGeneration)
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
                    if (directTransition && current.SessionChangeFrom(original) is null &&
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
                if (ct.IsCancellationRequested || generation != serviceGeneration) return;
                reason = error is WindowsSessionUnavailableException desktop ? desktop.Reason : "broker-lease-ended";
                Host.RecordLifecycle($"service_lease_ended source={reason} error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
            }

            serviceCleaning = true;
            serviceAgent = null;
            LocalizedText.Bind(serviceStatus,"Text","Ui.ServiceCoordination.Text422");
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
                while (Host.Running && !closing)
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
                        if (generation != serviceGeneration || closing || !Host.Running) return;
                        agent = serviceAgent = candidate;
                        candidate = null;
                        Host.RecordLifecycle("service_lease_recovered");
                        LocalizedText.Bind(serviceStatus,"Text","Ui.ServiceCoordination.Text418");
                        break;
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested)
                    {
                        Host.RecordLifecycle($"service_lease_retry_failed error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
                    }
                    finally { if (candidate is not null) await candidate.DisposeAsync(); }
                }
                if (serviceAgent is null) return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            finally
            {
                serviceCleaning = false;
                UpdateServiceControls();
            }
        }
    }
    internal Func<WindowsSessionSnapshot> ReadServiceDesktop { get; set; } = WindowsSessionAccess.Read;
    internal async Task DisconnectService()
    {
        ++serviceGeneration;serviceAttempt?.Cancel();serviceWatch?.Cancel();
        if(serviceConnectingOperation is {} connecting)try{await connecting;}catch(Exception){}
        if(serviceObserver is {} observing)try{await observing;}catch(Exception){}
        var agent=serviceAgent;serviceAgent=null;if(agent is not null)await agent.DisposeAsync();
        SessionRdpAttach.Stop(suppress: false);
        serviceWatch?.Dispose();serviceWatch=null;serviceObserver=null;UpdateServiceControls();
    }
}
