using RelaxDesk.SharedUI;
using System.IO;
using RelaxDesk.Core.Connection;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private ConnectionHistoryStore? _historyStore;
    private readonly CancellationTokenSource _historyLifetime=new();
    private int _historyGeneration;
    internal Task HistoryOperation{get;private set;}=Task.CompletedTask;

    private void ConfigureConnectionHistory()
    {
        recentConnections.SelectionChanged+=(_,_)=>
        {
            if(_connectionRun is not null||recentConnections.SelectedItem is not ConnectionEndpoint endpoint)return;
            host.Text=endpoint.Address;port.Text=endpoint.Port.ToString();token.Clear();fingerprint.Clear();invitation.Clear();
            historyNotice.Text = "";
        };
        Loaded+=(_,_)=>HistoryOperation=LoadConnectionHistory();
        clearConnections.Click+=(_,_)=>HistoryOperation=ClearConnectionHistory();
        Closed+=(_,_)=>{_historyLifetime.Cancel();_=HistoryOperation.ContinueWith(_=>_historyLifetime.Dispose(),TaskScheduler.Default);};
    }

    private void SetHistory(ConnectionEndpoint[] entries){recentConnections.ItemsSource=entries;recentConnections.SelectedIndex=-1;recentConnections.IsEnabled=entries.Length>0;LocalizedText.Bind(connectionHistoryPanel,"Header","Ui.ConnectionHistoryUi.Text307",entries.Length);}

    private async Task LoadConnectionHistory()
    {
        if(_historyStore is null&&!App.VerificationMode)_historyStore=new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"RelaxDesk","preferences","connections.json"));
        if(_historyStore is null){rememberConnections.IsChecked=false;clearConnections.IsEnabled=false;return;}
        int generation=_historyGeneration;
        string initialHost=host.Text,initialPort=port.Text;
        try
        {
            var entries=await _historyStore.Load(_historyLifetime.Token);
            if(generation!=_historyGeneration)return;
            SetHistory(entries);
            if(entries.Length>0&&_connectionRun is null&&_smoke is null&&rememberConnections.IsChecked==true&&host.Text==initialHost&&port.Text==initialPort)
                recentConnections.SelectedIndex=0;
        }
        catch(OperationCanceledException){}
        catch(Exception e){HistoryError(e);}
    }

    private void QueueConnectionHistory(string address,int number)
    {
        if(_historyStore is null||rememberConnections.IsChecked!=true)return;
        HistoryOperation=RememberConnection(address,number);
    }

    private async Task RememberConnection(string address,int number)
    {
        int generation=_historyGeneration;
        try{var entries=await _historyStore!.Remember(address,number,_historyLifetime.Token);if(generation==_historyGeneration)SetHistory(entries);}
        catch(OperationCanceledException){}
        catch(Exception e){HistoryError(e);}
    }

    private async Task ClearConnectionHistory()
    {
        if(_historyStore is null)return;++_historyGeneration;clearConnections.IsEnabled=false;
        try{await _historyStore.Clear(_historyLifetime.Token);SetHistory([]);LocalizedText.Bind(historyNotice,"Text","Ui.ConnectionHistoryUi.Text483");}
        catch(OperationCanceledException){}
        catch(Exception e){HistoryError(e);}
        finally{clearConnections.IsEnabled=true;}
    }

    private void HistoryError(Exception error){LocalizedText.Bind(historyNotice,"Text","Ui.ConnectionHistoryUi.Text290");_=Task.Run(()=>ViewerSessionLog.Record("connection-history-unavailable",error));}
}
