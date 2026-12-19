using System.IO;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private TaskCompletionSource<ILocalFileClipboard?>? _localFileClipboard;
    private CancellationTokenSource? _fileClipboardLifetime;
    private FileClipboardTransfer? _fileClipboardTransfer;
    private Func<Action<LocalClipboardFiles>,Action<ClipboardFiles,long>,IContentClipboard>? _fileClipboardVerificationFactory=null;
    private Task? _automaticClipboardCopy;
    private Task? _clipboardOfferPolling;
    private string? _lastClipboardOffer;
    private CancellationTokenSource? _activeClipboardCopy;
    private Func<FileClipboardTransfer,CancellationToken,Task>? _pendingClipboardCopy;
    private string _fileClipboardStatus = "";

    private void SetFileClipboardStatus(string value)
    {
        _fileClipboardStatus = value;
        UpdateViewTitle();
    }

    private static string ClipboardStagingDirectory()
    {
        string folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"RelaxDesk","Clipboard");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private bool CanStageProtectedFolderCopy() => FileClipboardAllowed &&
                                                  _fileClipboardLifetime is { IsCancellationRequested: false } &&
                                                  _localFileClipboard?.Task is { IsCompletedSuccessfully: true, Result: WindowsTextClipboard { UsesVirtualFiles: true } } &&
                                                  _automaticClipboardCopy is not { IsCompleted: false };

    private void StageProtectedFolderCopy()
    {
        if (!CanStageProtectedFolderCopy() || _sessionPermissions is not { } gate ||
            _fileClipboardLifetime is not { } lifetime) return;

        EnqueueClipboardCopy(gate, lifetime.Token, async (flow, ct) =>
        {
            if (await LocalFileClipboard(ct) is not WindowsTextClipboard clipboard ||
                await clipboard.ReadVirtualFileSelection(ct) is not { } selection)
                throw new IOException("No current remote file selection on the Viewer clipboard");

            await flow.Download(selection.Files, ClipboardStagingDirectory(), ct, selection.Version);
        }, offerId: null);
    }

    private void QueueClipboardCopy(AccessGate gate,CancellationToken sessionToken,Func<FileClipboardTransfer,CancellationToken,Task> copy,string? offerId=null)
        => Dispatcher.BeginInvoke(()=>EnqueueClipboardCopy(gate,sessionToken,copy,offerId));

    private void EnqueueClipboardCopy(AccessGate gate,CancellationToken sessionToken,Func<FileClipboardTransfer,CancellationToken,Task> copy,string? offerId)
    {
        if(!ReferenceEquals(_sessionPermissions,gate)||sessionToken.IsCancellationRequested||
            !FileClipboardAllowed||_fileClipboardLifetime is not {IsCancellationRequested:false} lifetime)return;
        if(offerId is not null)
        {
            if(offerId==_lastClipboardOffer)return;
            _lastClipboardOffer=offerId;
        }
        _pendingClipboardCopy=copy;
        _activeClipboardCopy?.Cancel();
        if(_automaticClipboardCopy is not {IsCompleted:false})
            _automaticClipboardCopy=CopyClipboardFiles(lifetime.Token);
    }

    private async Task PollClipboardOffers(ClipboardContentSession clipboard,AccessGate gate,CancellationToken ct)
    {
        try
        {
            if(!await clipboard.FileFallback.WaitAsync(ct))return;
            var client=_fileClient;
            while(FileClipboardAllowed&&client is {Active:true})
            {
                await Task.Delay(500,ct);
                if(!clipboard.FileFallbackActive||!FileClipboardAllowed||_automaticClipboardCopy is {IsCompleted:false})continue;
                string? offerId;
                try{offerId=await client.LatestClipboardOffer(ct);}
                catch(TransferRejectedException error)when(error.Code is "access-denied" or "file-io" or "invalid-data")
                {
                    // Older hosts do not recognize the virtual offer list.
                    ViewerSessionLog.Record("file-clipboard-offer-query",error);
                    return;
                }
                if(offerId is null||offerId==_lastClipboardOffer||_automaticClipboardCopy is {IsCompleted:false})continue;
                try
                {
                    var local=await LocalFileClipboard(ct);
                    long baseline=await local.ClipboardVersion(ct);
                    var files=await client.ReadClipboardOffer(offerId,ct);
                    if(_automaticClipboardCopy is {IsCompleted:false})continue;
                    if (local is WindowsTextClipboard { UsesVirtualFiles: true } virtualClipboard)
                    {
                        if (await virtualClipboard.PrepareVirtualFiles(files, baseline, ct)) _lastClipboardOffer = offerId;
                    }
                    else EnqueueClipboardCopy(gate,ct,(flow,token)=>flow.Download(files,ClipboardStagingDirectory(),token,baseline),offerId);
                }
                catch(IOException error)when(client.Active&&!ct.IsCancellationRequested)
                {
                    // A newer Host copy may have displaced this selection, or
                    // Explorer may briefly hold the clipboard open.
                    ViewerSessionLog.Record("file-clipboard-offer-read",error);
                }
            }
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception error)when(error is IOException or InvalidDataException or ObjectDisposedException)
        {
            ViewerSessionLog.Record("file-clipboard-offer-poll",error);
        }
    }

    private async Task CopyClipboardFiles(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested&&_pendingClipboardCopy is {} copy)
        {
            _pendingClipboardCopy=null;
            using var current=CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activeClipboardCopy=current;
            try
            {
                SetFileClipboardStatus(Strings.Get("Ui.FileClipboardInput.Text347"));
                var flow=await FileClipboardFlow(current.Token);
                _fileQueue!.ClearFinished();
                await copy(flow,current.Token);
                if(!current.IsCancellationRequested)SetFileClipboardStatus(Strings.Get("Ui.FileClipboardInput.Text266"));
            }
            catch(OperationCanceledException) when(current.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException or ObjectDisposedException or OperationCanceledException)
            {
                if(!current.IsCancellationRequested)SetFileClipboardStatus(Strings.Get("Ui.FileClipboardInput.Text263"));
                string operation = error is TransferRejectedException rejected
                    ? $"file-clipboard-copy rejection={rejected.Code}"
                    : "file-clipboard-copy";
                ViewerSessionLog.Record(operation,error);
            }
            finally{_activeClipboardCopy=null;}
        }
    }

    private bool FileClipboardAllowed=>_sessionPermissions is{} gate&&ClipboardFormats.Granted(gate).Files&&_fileQueue?.Enabled==true&&_fileClient?.SupportsClipboardFiles==true&&_richClipboardSession is not null;

    private async Task<ILocalFileClipboard> LocalFileClipboard(CancellationToken ct)
    {if(!FileClipboardAllowed||_localFileClipboard is null)throw new IOException(Strings.Get("Ui.FileClipboardInput.Text259"));return await _localFileClipboard.Task.WaitAsync(ct)??throw new IOException(Strings.Get("Ui.FileClipboardInput.Text257"));}

    private async Task<FileClipboardTransfer> FileClipboardFlow(CancellationToken ct)
    {if(_fileClipboardTransfer is not null)return _fileClipboardTransfer;var local=await LocalFileClipboard(ct);return _fileClipboardTransfer??=new(_fileClient!,_fileQueue!,local,()=>FileClipboardAllowed,()=>_preferences.ClipboardFileLimit);}

    private void StopFileClipboard()
    {_fileClipboardLifetime?.Cancel();SetFileClipboardStatus("");}

    private async Task EndFileClipboard()
    {
        StopFileClipboard();_localFileClipboard?.TrySetResult(null);_localFileClipboard=null;
        _pendingClipboardCopy=null;
        if(_clipboardOfferPolling is {} polling){await polling;_clipboardOfferPolling=null;}
        if(_automaticClipboardCopy is {} copy){await copy;_automaticClipboardCopy=null;}
        _fileClipboardTransfer=null;_lastClipboardOffer=null;
        _fileClipboardLifetime?.Dispose();_fileClipboardLifetime=null;
    }
}
