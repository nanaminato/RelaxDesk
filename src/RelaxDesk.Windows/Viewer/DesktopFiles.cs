using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Windows.Viewer;

// Explicit picker operations do not read or publish the viewer's system clipboard.
internal sealed class DesktopFiles : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly FileTransferClient _client;
    private readonly FileTransferQueue _queue;
    private readonly Func<bool> _allowed;
    private readonly object _sync = new();
    private Task _operation = Task.CompletedTask;
    private CancellationTokenSource? _selection;

    internal DesktopFiles(Stream stream, CancellationToken token, Func<bool> allowed, int bitrate)
    {
        _allowed = allowed;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Host clipboard offers are transient and cannot be reopened as resumable files.
        _client = new(stream, _lifetime.Token, supportsClipboardFiles: true);
        SetBitrate(bitrate);
        _queue = new(_client, _lifetime.Token);
    }

    private readonly FileLinkBudget _budget = new();
    internal void SetBitrate(int bitrate) =>
        _client.SetLinkRateCeiling(_budget.Reset(FileTransferClient.LinkRateForVideoBitrate(bitrate)));

    internal void ObserveLink(double rtt, long drops) =>
        _client.SetLinkRateCeiling(_budget.Observe(rtt, drops, _client.UploadedBytes + _client.DownloadedBytes));

    internal FileTransferQueue? QueueForVerification => Enabled ? _queue : null;
    internal TransferQueueStatus Status => _queue.Status();
    internal bool Enabled => !_lifetime.IsCancellationRequested && _allowed() && _client.Active && _queue.Enabled;

    internal void Cancel()
    {
        lock (_sync) _selection?.Cancel();
    }

    internal void Stop() => _lifetime.Cancel();

    private Task<string?> Start(Func<CancellationToken, Task<string?>> work)
    {
        lock (_sync)
        {
            if (!Enabled || !_operation.IsCompleted) throw new InvalidOperationException("File transfer unavailable");
            _selection?.Dispose();
            _selection = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var token = _selection.Token;
            var operation = Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                _queue.ClearFinished();
                return await work(token);
            }, token);
            _operation = operation;
            return operation;
        }
    }

    internal Task<string?> Send(string[] paths) => Start(async token =>
    {
        paths = paths.Select(Path.TrimEndingDirectorySeparator).ToArray();
        if (paths.Length > ClipboardFiles.DefaultMaximumEntries ||
            paths.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
            throw new InvalidDataException("Choose up to 128 distinct top-level names");
        _ = ClipboardFileFormat.Encode(paths);
        var staged = await FileClipboardTransfer.StageUpload(_client, _queue, paths, ClipboardFiles.MaximumEntries,
            token, () => Check(token), ids => Complete(ids, token));
        Check(token);
        await _client.PrepareClipboard(staged.Files, staged.Version, token);
        return null;
    });

    internal Task<string?> Receive(string destination) => Start(async token =>
    {
        var offer = await _client.LatestClipboardOffer(token, waitForChannel: true);
        if (offer is null) return null;
        var entries = await _client.ListClipboardOffer(offer, token);
        Check(token);
        // Never merge into an existing local tree, including on a repeated paste.
        var root = new WindowsFileRoot(destination);
        string name = $"RelaxDesk-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        root.CreateDirectory(name, requireNew: true);
        string folder = Path.Combine(destination, name);
        var ids = await _queue.EnqueueDownloads(entries, folder, token);
        await Complete(ids, token);
        return folder;
    });

    private void Check(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Enabled) throw new IOException("File transfer permission or channel lost");
    }

    private async Task<TransferJobSnapshot[]> Complete(Guid[] ids, CancellationToken token)
    {
        try
        {
            while (true)
            {
                Check(token);
                var status = Status;
                if (status.Failed != 0 || status.Current?.State == TransferJobState.AwaitingOverwrite)
                    throw new IOException("File transfer failed or encountered a collision");
                if (status.Pending == 0)
                {
                    var jobs = _queue.Snapshot();
                    if (jobs.Length != ids.Length || jobs.Any(job => job.State != TransferJobState.Completed))
                        throw new IOException("Incomplete transfer");
                    return jobs;
                }
                await Task.Delay(100, token);
            }
        }
        catch
        {
            _queue.CancelAll();
            while (Enabled && Status.Pending != 0)
                await Task.Delay(50, _lifetime.Token);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        Task pending;
        lock (_sync) pending = _operation;
        await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _selection?.Dispose();
        try { await _queue.DisposeAsync(); }
        finally
        {
            await _client.DisposeAsync();
            _lifetime.Dispose();
        }
    }
}
