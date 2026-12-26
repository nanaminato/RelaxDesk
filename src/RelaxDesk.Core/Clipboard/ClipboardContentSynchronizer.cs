using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Clipboard;

public readonly record struct ClipboardFormats(bool Text,bool Image,bool Html,bool Files=false)
{
    public bool Any=>Text||Image||Html||Files;
    public ClipboardContent? Select(ClipboardContent? content)=>content is null?null:new(Text?content.Text:null,Image?content.Png:null,Html?content.Html:null,content.Clear&&Any,Files?content.Files:null,Image?content.ImageOffer:null);
    public bool Allows(ClipboardContent content)=>Any&&(content.Text is null||Text)&&((content.Png is null&&content.ImageOffer is null)||Image)&&(content.Html is null||Html)&&(content.Files is null||Files);
    public string Permission(ClipboardContent content)=>content.Text is not null?SessionCapabilities.ClipboardText:(content.Png is not null||content.ImageOffer is not null)?SessionCapabilities.ClipboardImage:content.Html is not null?SessionCapabilities.ClipboardHtml:content.Files is not null?SessionCapabilities.ClipboardFiles:Text?SessionCapabilities.ClipboardText:Image?SessionCapabilities.ClipboardImage:Html?SessionCapabilities.ClipboardHtml:SessionCapabilities.ClipboardFiles;
    public static ClipboardFormats Granted(AccessGate gate)=>new(gate.Allows(SessionCapabilities.ClipboardText),gate.Allows(SessionCapabilities.ClipboardImage),gate.Allows(SessionCapabilities.ClipboardHtml),gate.Allows(SessionCapabilities.ClipboardFiles)&&gate.Allows(SessionCapabilities.FileTransfer));
}
public sealed record ClipboardContentSnapshot(long Version,ClipboardContent? Content, bool LocalFileSelection = false, bool Echo = false)
{
    public override string ToString()=>$"ClipboardContentSnapshot version={Version} echo={Echo} (all content redacted)";
}
public interface IContentClipboard:IDisposable
{
    bool TryRead(ClipboardFormats formats,out ClipboardContentSnapshot snapshot);
    void ConfigureImagePull(Func<Guid, Task<byte[]?>> pull) => throw new NotSupportedException("Delayed clipboard images are unavailable");
    bool IsCurrentImageSource(long version) => false;
    bool TryWrite(ClipboardContent content,long expectedVersion,out long writtenVersion);
    // Snapshot markers let an adapter recognize its own clipboard write after
    // Windows finalizes the sequence number, so a remote update is never
    // mistaken for a fresh local user copy.
    bool TryWrite(ClipboardContent content,long expectedVersion,out long writtenVersion,string? snapshot)
        => TryWrite(content,expectedVersion,out writtenVersion);
}

public sealed class ClipboardContentSynchronizer:IAsyncDisposable
{
    private readonly AccessGate _gate;
    private readonly object _sync=new();
    private readonly CancellationTokenSource _stop;
    private readonly Task _worker;
    private readonly Action<string> _diagnostic;
    private ClipboardContentUpdate? _pending;
    private sealed record TextWrite(ClipboardContentUpdate Request, CancellationToken Token,
        TaskCompletionSource<bool> Completion);
    private TextWrite? _write;

    internal async Task<bool> WriteOnce(ClipboardContentUpdate request, CancellationToken token)
    {
        var write = new TextWrite(request, token, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_gate.Allows(SessionCapabilities.ClipboardText) ||
            Interlocked.CompareExchange(ref _write, write, null) != null) return false;
        try { return await write.Completion.Task.WaitAsync(token); }
        finally { Interlocked.CompareExchange(ref _write, null, write); }
    }
    private long _receivedRevision;
    private string _receivedOrigin="";
    private int _disposed;
    public Task Completion=>_worker;
    public ClipboardContentSynchronizer(Func<IContentClipboard> create,AccessGate gate,Action<ClipboardContentUpdate> send,CancellationToken ct,Action<string>? diagnostic=null,int pollMilliseconds=250,Action? discardOutgoing=null, Func<ClipboardContentUpdate,long,ClipboardContentUpdate>? prepareOutgoing=null)
    {
        if(pollMilliseconds is <10 or >1000)throw new ArgumentOutOfRangeException(nameof(pollMilliseconds));
        _gate=gate;_diagnostic=diagnostic??(_=>{});_stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (OperatingSystem.IsWindows())
        {
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { Run(create, send, pollMilliseconds, discardOutgoing, prepareOutgoing); }
                finally { finished.TrySetResult(); }
            }) { IsBackground = true, Name = "RelaxDesk clipboard" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            _worker = finished.Task;
        }
        else
            _worker=Task.Factory.StartNew(()=>Run(create,send,pollMilliseconds,discardOutgoing,prepareOutgoing),CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
    }
    public bool Receive(ClipboardContentUpdate update)
    {
        if(Volatile.Read(ref _disposed)!=0||_stop.IsCancellationRequested)return false;
        if(update.TextOperation != ClipboardTextOperation.None || !ClipboardContentRules.Valid(update))throw new InvalidDataException("Invalid rich clipboard update");
        if(!ClipboardFormats.Granted(_gate).Allows(update.Content))return false;
        var owned=update with{Content=update.Content.Own()};
        return ReceivePrepared(owned);
    }
    // Called only after validation and payload ownership have been established
    // outside the access lock. The protected action only updates pending state.
    internal bool ReceivePrepared(ClipboardContentUpdate owned)
    {
        if(Volatile.Read(ref _disposed)!=0||_stop.IsCancellationRequested)return false;
        var update=owned;
        string permission=ClipboardFormats.Granted(_gate).Permission(update.Content);
        return _gate.TryExecuteFeature(permission,()=>
        {
            if(_stop.IsCancellationRequested||!ClipboardFormats.Granted(_gate).Allows(update.Content))return;
            lock(_sync)if(update.Revision>_receivedRevision||update.Revision==_receivedRevision&&string.CompareOrdinal(update.Origin,_receivedOrigin)>0)
            {_pending=owned;_receivedRevision=update.Revision;_receivedOrigin=update.Origin;}
        });
    }

    private void Run(Func<IContentClipboard> create,Action<ClipboardContentUpdate> send,int interval,Action? discardOutgoing, Func<ClipboardContentUpdate,long,ClipboardContentUpdate>? prepareOutgoing)
    {
        IContentClipboard? clipboard=null;
        try
        {
            if(_stop.IsCancellationRequested||!ClipboardFormats.Granted(_gate).Any)return;
            clipboard=create();var state=new ClipboardContentState();long version=-1;ClipboardFormats previous=ClipboardFormats.Granted(_gate);ClipboardContentUpdate? retry=null;int attempts=0;
            bool textFromBaseline = false;
            while(!_stop.IsCancellationRequested)
            {
                var formats=ClipboardFormats.Granted(_gate);if(!formats.Any)break;
                if(formats!=previous){previous=formats;version=-1;retry=null;lock(_sync)_pending=null;}
                if(clipboard.TryRead(formats,out var snapshot))
                {
                    lock(_sync)if(_pending is not null){retry=_pending;_pending=null;attempts=0;}
                    // A copy observed in this poll must advance beyond any remote
                    // revision already received, even when that write is still pending.
                    if(retry is not null)state.ObserveRevision(retry.Revision);
                    var content=formats.Select(snapshot.Content);
                    if (version == -1)
                    {
                        if (ClipboardContentRules.Valid(content)) state.Baseline(content!);
                        textFromBaseline = content?.Text is not null && !snapshot.Echo;
                        version = snapshot.Version;
                    }
                    else if(version!=snapshot.Version)
                    {
                        version=snapshot.Version;
                        if(snapshot.Echo)
                        {
                            // This is a write this session just performed. Windows
                            // may finalize derived formats or a clipboard manager
                            // may re-publish it; never send it back as a local copy.
                            _diagnostic($"clipboard_rich_echo version={version}");
                            if(content is not null)state.ObserveEcho(content);
                        }
                        else
                        {
                            // Only establish the initial snapshot locally. A later
                            // copy can republish that text with a new Windows sequence.
                            var update = content is null ? null : state.ObserveLocal(content,
                                repeatImage: prepareOutgoing is not null,
                                repeatText: textFromBaseline && !snapshot.LocalFileSelection);
                            if (update is not null || snapshot.LocalFileSelection) textFromBaseline = false;
                            if(retry is not null&&(snapshot.LocalFileSelection||update is not null))
                                _diagnostic($"clipboard_rich_collision local_version={version} queued_remote_revision={retry.Revision}");
                            if(update is not null&&!_stop.IsCancellationRequested&&ClipboardFormats.Granted(_gate)==formats)
                            {
                                string permission=formats.Permission(update.Content);
                                _gate.TryExecuteFeature(permission,()=>{if(!_stop.IsCancellationRequested&&ClipboardFormats.Granted(_gate)==formats)send(prepareOutgoing?.Invoke(update, version) ?? update);});
                            }
                            if(snapshot.LocalFileSelection)
                            {
                                // Reject the queued update without inventing a revision
                                // the peer cannot observe on the separate file channel.
                                if(update is null)discardOutgoing?.Invoke();
                                state.ObserveLocalFileSelection();
                                retry=null;
                            }
                        }
                    }

                    // Explicit writes are one-shot, never coalesced into the normal
                    // sync queue. Only the STA owning the clipboard can confirm them.
                    if (Interlocked.Exchange(ref _write, null) is { } write)
                    {
                        bool success = false;
                        var request = write.Request;
                        long writtenVersion = version;
                        _gate.TryExecuteFeature(SessionCapabilities.ClipboardText, () =>
                        {
                            if (!_stop.IsCancellationRequested && !write.Token.IsCancellationRequested &&
                                Input.InputProtocol.TextValid(request.Content.Text))
                                success = clipboard.TryWrite(request.Content, version, out writtenVersion,
                                    $"explicit:{request.Origin}:{request.Revision}");
                        });
                        if (success)
                        {
                            retry = null;
                            discardOutgoing?.Invoke();
                            state.ObserveEcho(request.Content);
                            version = writtenVersion;
                            textFromBaseline = false;
                        }
                        write.Completion.TrySetResult(success);
                    }

                    if(retry is not null)
                    {
                        if(!formats.Allows(retry.Content)||!state.ShouldApply(retry))retry=null;
                        else
                        {
                            bool written=false;long writtenVersion=version;
                            // One marker per remote update; stored alongside the
                            // data so the next poll can identify our own write.
                            string marker=$"{retry.Origin}:{retry.Revision}:{Guid.NewGuid():N}";
                            if(!_stop.IsCancellationRequested&&ClipboardFormats.Granted(_gate)==formats)
                                written=content is not null&&ClipboardContentRules.Valid(content)&&ClipboardContentRules.Digest(content)==ClipboardContentRules.Digest(retry.Content)||clipboard.TryWrite(retry.Content,version,out writtenVersion,marker);
                            if(written){discardOutgoing?.Invoke();state.Applied(retry);version=writtenVersion;retry=null;textFromBaseline=false;}
                            else if(++attempts>=8){retry=null;_diagnostic("clipboard_rich_write_unavailable attempts=8 update_discarded=True");}
                        }
                    }

                }
                else Interlocked.Exchange(ref _write, null)?.Completion.TrySetResult(false);
                if(_stop.Token.WaitHandle.WaitOne(interval))break;
            }
        }
        catch(Exception error)
        {
            SessionCapabilities.RevokeClipboard(_gate);
            _diagnostic($"clipboard_rich_disabled stage=worker error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
        }
        finally
        {
            try{clipboard?.Dispose();}catch(Exception error){_diagnostic($"clipboard_rich_cleanup_error error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");}
            lock(_sync)_pending=null;
        }
    }
    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref _disposed,1)!=0)return;_stop.Cancel();lock(_sync)_pending=null;
        try{await _worker.WaitAsync(TimeSpan.FromSeconds(2));_stop.Dispose();}catch(TimeoutException){_diagnostic("clipboard_rich_worker_stop_timeout pending_native_call=True");}
    }
}
