using System.Threading.Channels;
using System.Windows.Threading;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private ClipboardContentSession? _richClipboardSession;
    private Task? _clipboardPullServer;

    private ChannelWriter<Packet> StartRichClipboard(SessionClient connection,System.IO.Stream traffic,TrafficAccountingCounters counters,AccessGate gate,CancellationToken ct, bool localRelayFixture = false)
    {
        if(connection.ClipboardData is null)throw new System.IO.InvalidDataException("Current session requires the clipboard channel");
        if (_fileClipboardVerificationFactory is not null && !localRelayFixture &&
            (!System.Net.IPAddress.TryParse(connection.DirectControlEndpoint?.Address, out var testAddress) ||
             !System.Net.IPAddress.IsLoopback(testAddress)))
            throw new System.IO.InvalidDataException("Clipboard test provider is loopback-only");
        _fileClipboardLifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ready=new TaskCompletionSource<ILocalFileClipboard?>(TaskCreationOptions.RunContinuationsAsynchronously);_localFileClipboard=ready;
        Func<int> maxClipboardFiles = () => _preferences.ClipboardFileLimit;
        var sources = connection.ClipboardPullData is null ? null : new ClipboardFileSources(maxClipboardFiles);
        var pull = sources is null ? null : new ClipboardFilePull(_fileClient!, gate, _fileClipboardLifetime.Token,
            message => ViewerSessionLog.Record(message), pasteStarted: paste => ShowClipboardPaste(paste, false, ct),
            maxEntries: maxClipboardFiles);
        if (sources is not null)
            _clipboardPullServer = ServeClipboardPull(connection.ClipboardPullData!, sources, gate, _fileClipboardLifetime.Token, paste => ShowClipboardPaste(paste, true, ct));
        IContentClipboard Create()
        {
            try
            {
                Action<LocalClipboardFiles> local=files=>QueueClipboardCopy(gate,ct,(flow,token)=>flow.Upload(files,token));
                void Remote(ClipboardFiles files,long version)
                {
                    string root=files.Paths[0].Split('/')[0];
                    QueueClipboardCopy(gate,ct,(flow,token)=>flow.Download(files,ClipboardStagingDirectory(),token,version),
                        ClipboardFiles.IsOfferId(root)?root:null);
                }
                IContentClipboard provider=_fileClipboardVerificationFactory is not null?_fileClipboardVerificationFactory(local,Remote):new WindowsTextClipboard(fileSources: sources, localFilesChanged: sources is null ? local : null,
                    remoteFilesReceived: sources is null ? Remote : null, remoteFilePull: pull, maxClipboardFiles: maxClipboardFiles,
                    clipboardFileLimitExceeded: (count, limit) => ShowClipboardFileLimitNotice(count, limit, ct));
                ready.TrySetResult(provider as ILocalFileClipboard);return provider;
            }
            catch (ClipboardWorkerBusyException) when (_managedComputer)
            {
                ready.TrySetResult(null);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    _managedClipboardBusy = true;
                    UpdateViewTitle();
                });
                throw;
            }
            catch{ready.TrySetResult(null);throw;}
        }
        var offers=Channel.CreateBounded<Packet>(new BoundedChannelOptions(1)
        {
            FullMode=BoundedChannelFullMode.DropOldest,SingleReader=true,SingleWriter=true
        });
        async Task<System.IO.Stream?> Reattach(CancellationToken token)
        {
            var offer=await offers.Reader.ReadAsync(token);
            var stream=await connection.ReattachClipboard(offer,token);
            return new TrafficAccountingStream(stream,sharedCounters:counters);
        }
        var active=new ClipboardContentSession(traffic,Create,gate,ct,message=>ViewerSessionLog.Record(message),
            pollMilliseconds: pull is null ? 250 : 20, reattach:connection.SupportsClipboardRecovery?Reattach:null, delayedImages: connection.SupportsClipboardImagePull,
            textWrites: connection.SupportsClipboardTextWrite ? ClipboardWriteRole.Viewer : ClipboardWriteRole.Disabled);
        _richClipboardSession=active;
        _clipboardOfferPolling=PollClipboardOffers(active,gate,_fileClipboardLifetime.Token);
        _=active.Completion.ContinueWith<DispatcherOperation>(_=>Dispatcher.BeginInvoke(()=>
        {
            if(!ReferenceEquals(_richClipboardSession,active)||ct.IsCancellationRequested)return;
            DisableClipboard();
        }),CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        return offers.Writer;
    }

    private static async Task ServeClipboardPull(System.IO.Stream stream, ClipboardFileSources sources, AccessGate gate, CancellationToken ct, Action<ClipboardPasteProgress> pasteStarted)
    {
        using var close = ct.Register(stream.Dispose);
        try { await new FileTransferServer(null, gate, fileSources: sources, pasteStarted: pasteStarted).Run(stream, ct).ConfigureAwait(false); }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException)
        {
            if (!ct.IsCancellationRequested) ViewerSessionLog.Record("clipboard-pull-server", error);
        }
        finally { sources.Clear(); }
    }

    private async Task EndRichClipboard()
    {
        await EndFileClipboard();
        var previous = _richClipboardSession;
        _richClipboardSession = null;
        if (previous is not null) await previous.DisposeAsync();
        if (_clipboardPullServer is { } worker) await worker;
        _clipboardPullServer = null;
    }
}
