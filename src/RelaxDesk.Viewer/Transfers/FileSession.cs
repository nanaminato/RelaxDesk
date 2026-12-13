using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Viewer.Connection;
public sealed partial class ViewerWindow
{
    private FileTransferClient? _fileClient;
    private readonly FileLinkBudget _fileBudget = new();
    private FileTransferQueue? _fileQueue;
    private (string Pin, string Scope, TransferQueueRecovery Queue)? _interruptedFiles;
    private string[] RequestedFeatures()=>SessionCapabilities.All;
    internal void SelectFileRateForVerification(int index)=>fileRateLimit.SelectedIndex=index;

    private void RefreshFileLinkRateCeiling()
    {
        long ceiling = _preferences.AutomaticVideoQuality && _videoSettingsSession is { } settings
            ? FileTransferClient.LinkRateForVideoBitrate(settings.Current.Bitrate) : 0;
        _fileClient?.SetLinkRateCeiling(_fileBudget.Reset(ceiling));
    }

    private async Task StartFileSession(SessionClient connection, System.IO.Stream traffic, CancellationToken ct,
        Action<System.IO.IOException> requestRecovery)
    {
        if(connection.Data is null)throw new System.IO.InvalidDataException("Current session requires the clipboard file channel");
        int rateKiB=fileRateLimit.SelectedIndex switch{1=>4096,2=>1024,3=>256,4=>50*1024,5=>100*1024,6=>250*1024,7=>0,_=>20*1024};
        _fileClient=new(traffic,ct,maximumBytesPerSecond:rateKiB*1024,supportsResume:connection.SupportsFileResume,supportsClipboardFiles:true);
        RefreshFileLinkRateCeiling();
        _fileQueue=new(_fileClient,ct);
        if (connection.SupportsFileRecovery || connection.FileUsesDirectTcp && connection.SupportsFileResume)
            _fileClient.TransportInterrupted += requestRecovery;
        if (_interruptedFiles is not { } interrupted) return;
        _interruptedFiles = null;
        await using var saved = interrupted.Queue;
        if (!connection.SupportsFileResume || connection.VerifiedFingerprint != interrupted.Pin ||
            connection.FileScope != interrupted.Scope || saved.Count == 0) return;
        try { await _fileQueue.Restore(saved, ct); }
        catch (Exception error) when (error is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException)
        { ViewerSessionLog.Record("file-queue-restore-failed", error); }
    }

    private async Task EndFileSession(SessionClient? recover = null)
    {
        var queue = _fileQueue;
        var client = _fileClient;
        _fileQueue = null;
        _fileClient = null;
        try
        {
            if (queue is null) return;
            if (recover is { SupportsFileResume: true, FileScope: { } scope })
            {
                await DiscardInterruptedFiles();
                try
                {
                    var saved = await queue.DetachForRecovery();
                    if (saved.Count > 0) _interruptedFiles = (recover.VerifiedFingerprint, scope, saved);
                    else await saved.DisposeAsync();
                }
                catch (Exception error) when (error is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException)
                { ViewerSessionLog.Record("file-queue-detach-failed", error); }
            }
            else await queue.DisposeAsync();
        }
        finally
        {
            if (client is not null) await client.DisposeAsync();
        }
    }

    private async Task DiscardInterruptedFiles()
    {
        if (_interruptedFiles is not { } interrupted) return;
        _interruptedFiles = null;
        await interrupted.Queue.DisposeAsync();
    }
}
