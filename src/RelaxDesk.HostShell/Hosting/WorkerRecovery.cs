using RelaxDesk.SharedUI;
using System.Windows.Controls;
using RelaxDesk.Core.Hosting;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Session;
using RelaxDesk.HostShell.Hosting;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private CancellationTokenSource? _restartWait;
    private WorkerRestartBudget? _restartBudget;
    private WindowsSessionSnapshot? _restartOrigin;
    private string _restartBackend="auto";
    private HostEvent? _deferredExit;
    internal Func<WindowsSessionSnapshot> ReadRecoveryDesktop { get; set; } = WindowsSessionAccess.Read;
    internal bool RestartPending=>_restartWait is not null;

    private void CancelRecovery()
    {
        _restartBudget?.Cancel();_restartBudget=null;_restartOrigin=null;_restartWait?.Cancel();
    }

    private void UpdateRecoveryControls()
    {
        if(!RestartPending)return;
        ip.IsEnabled=port.IsEnabled=UseService.IsEnabled=ConnectServiceButton.IsEnabled=false;
        SetDisplayConfigurationEnabled(false);
    }

    private async void RecoverWorker(HostEvent change)
    {
        if(change.Kind!="ended"||!_sharingRequested||_closing||_hostTokenDenied||_restartBudget is null||_restartOrigin is not {} original)return;
        if(RestartPending){_deferredExit=change;return;}
        bool allowed=!ServiceSetupBusy&&(!ServiceRequired||ServiceReady);
        try{ReadRecoveryDesktop().EnsureBrokerLeaseAllowedFrom(original);}catch{allowed=false;}
        var delay=_restartBudget.Next(change.ExitCode,allowed);
        if(delay is null)return;
        using var wait=new CancellationTokenSource();_restartWait=wait;UpdateServiceControls();
        LocalizedText.Bind<TextBlock>(state,"Text","Ui.WorkerRecovery.Text357");LocalizedText.Bind<TextBlock>(detail,"Text","Ui.WorkerRecovery.Text123");
        try
        {
            await Task.Delay(delay.Value,wait.Token);
            while (true)
            {
                wait.Token.ThrowIfCancellationRequested();
                if(_closing||Host.Running||ServiceSetupBusy||(ServiceRequired&&!ServiceReady))return;
                var current = ReadRecoveryDesktop();
                current.EnsureBrokerLeaseAllowedFrom(original);
                if (!current.TemporaryInputDesktopUnavailable) break;
                LocalizedText.Bind<TextBlock>(detail,"Text","Ui.WorkerRecovery.Text472");
                await Task.Delay(250,wait.Token);
            }
            await StartSharing(backend:_restartBackend,recovering:true);
        }
        catch(OperationCanceledException){}
        catch(Exception e){LocalizedText.Bind<TextBlock>(detail,"Text",()=>Strings.Get("Ui.WorkerRecovery.Text432")+e.Message);_restartBudget?.Cancel();}
        finally
        {
            _restartWait=null;
            if(!Host.Running){ip.IsEnabled=port.IsEnabled=true;SetDisplayConfigurationEnabled(true);if(wait.IsCancellationRequested){LocalizedText.Bind<TextBlock>(state,"Text","Ui.HostWindow.Text198");LocalizedText.Bind<TextBlock>(detail,"Text","Ui.WorkerRecovery.Text208");}}
            UpdateServiceControls();
            var ended=_deferredExit;_deferredExit=null;if(ended is not null)RecoverWorker(ended);
        }
    }
}
