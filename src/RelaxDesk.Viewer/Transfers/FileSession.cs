using RelaxDesk.Core;
using RelaxDesk.Windows;
namespace RelaxDesk.Viewer;
public sealed partial class ViewerWindow
{
    FileTransferClient? fileClient;
    FileTransferQueue? fileQueue;
    (string Pin, string Scope, TransferQueueRecovery Queue)? interruptedFiles;
    string[] RequestedFeatures()=>SessionCapabilities.All;
    internal void SelectFileRateForVerification(int index)=>fileRateLimit.SelectedIndex=index;
    void RefreshFileLinkRateCeiling()
    {
        long ceiling = preferences.AutomaticVideoQuality && videoSettingsSession is { } settings
            ? FileTransferClient.LinkRateForVideoBitrate(settings.Current.Bitrate) : 0;
        fileClient?.SetLinkRateCeiling(ceiling);
    }
    async Task StartFileSession(SessionClient connection, System.IO.Stream traffic, CancellationToken ct,
        Action<System.IO.IOException> requestRecovery)
    {
        if(connection.Data is null)throw new System.IO.InvalidDataException("Current session requires the clipboard file channel");
        int rateKiB=fileRateLimit.SelectedIndex switch{1=>4096,2=>1024,3=>256,4=>50*1024,5=>100*1024,6=>250*1024,7=>0,_=>20*1024};
        fileClient=new(traffic,ct,maximumBytesPerSecond:rateKiB*1024,supportsResume:connection.SupportsFileResume,supportsClipboardFiles:true);
        RefreshFileLinkRateCeiling();
        fileQueue=new(fileClient,ct);
        if (connection.SupportsFileRecovery || connection.FileUsesDirectTcp && connection.SupportsFileResume)
            fileClient.TransportInterrupted += requestRecovery;
        if (interruptedFiles is not { } interrupted) return;
        interruptedFiles = null;
        await using var saved = interrupted.Queue;
        if (!connection.SupportsFileResume || connection.VerifiedFingerprint != interrupted.Pin ||
            connection.FileScope != interrupted.Scope || saved.Count == 0) return;
        try { await fileQueue.Restore(saved, ct); }
        catch (Exception error) when (error is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException)
        { ViewerSessionLog.Record("file-queue-restore-failed", error); }
    }
    async Task EndFileSession(SessionClient? recover = null)
    {
        var queue = fileQueue;
        var client = fileClient;
        fileQueue = null;
        fileClient = null;
        try
        {
            if (queue is null) return;
            if (recover is { SupportsFileResume: true, FileScope: { } scope })
            {
                await DiscardInterruptedFiles();
                try
                {
                    var saved = await queue.DetachForRecovery();
                    if (saved.Count > 0) interruptedFiles = (recover.VerifiedFingerprint, scope, saved);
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

    async Task DiscardInterruptedFiles()
    {
        if (interruptedFiles is not { } interrupted) return;
        interruptedFiles = null;
        await interrupted.Queue.DisposeAsync();
    }
}
