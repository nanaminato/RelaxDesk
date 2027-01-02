using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Windows.Viewer;

// Explicit picker operations do not read or publish the viewer's system clipboard.
internal sealed class DesktopFiles : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private sealed record Channel(FileTransferClient Client, FileTransferQueue Queue);
    private volatile Channel _channel;
    private FileTransferClient _client => _channel.Client;
    private FileTransferQueue _queue => _channel.Queue;
    private readonly TaskCompletionSource<bool> _rebound = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _recoverable;
    private readonly long _maximumRate;
    private readonly int _clipboardLimit;
    private long _ceiling;
    private TransferJobSnapshot[] _finished = [];
    private bool _upload;
    private TransferResumeState? _cancelledUpload;
    private readonly Func<bool> _allowed;
    private readonly object _sync = new();
    private Task _operation = Task.CompletedTask;
    private CancellationTokenSource? _selection;

    internal DesktopFiles(Stream stream, CancellationToken token, Func<bool> allowed, int bitrate, bool recoverable = false, int fileRate = 0,
        int clipboardLimit = ClipboardFiles.DefaultMaximumEntries)
    {
        _maximumRate = 1024L * (fileRate switch
        {
            1 => 4096, 2 => 1024, 3 => 256, 4 => 50 * 1024, 5 => 100 * 1024, 6 => 250 * 1024, 7 => 0, _ => 20 * 1024
        });
        _clipboardLimit = ClipboardFiles.NormalizeMaximumEntries(clipboardLimit);
        _allowed = allowed;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _recoverable = recoverable;
        _channel = Open(stream);
        SetBitrate(bitrate);
    }

    internal ClipboardFilePull CreatePull(RelaxDesk.Core.Protocol.AccessGate gate, Action<string> diagnostic, string? staging = null,
        Action<ClipboardPasteProgress>? pasteStarted = null) =>
        new(_client, gate, _lifetime.Token, diagnostic, staging, pasteStarted, maxEntries: () => _clipboardLimit);

    internal static async Task ServePull(Stream stream, ClipboardFileSources sources,
        RelaxDesk.Core.Protocol.AccessGate gate, CancellationToken token, Task clipboardCompletion,
        Action<ClipboardPasteProgress>? pasteStarted = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var close = lifetime.Token.Register(stream.Dispose);
        try
        {
            // No writable root. Only the scoped selections can be listed and read.
            var serving = new FileTransferServer(null, gate, fileSources: sources, pasteStarted: pasteStarted).Run(stream, lifetime.Token);
            if (await Task.WhenAny(serving, clipboardCompletion) == clipboardCompletion)
                lifetime.Cancel();
            await serving;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or OperationCanceledException or ObjectDisposedException) { }
        finally { sources.Clear(); }
    }

    private Channel Open(Stream stream)
    {
        var client = new FileTransferClient(stream, _lifetime.Token, _maximumRate, supportsResume: _recoverable, supportsClipboardFiles: true);
        return new(client, new(client, _lifetime.Token));
    }

    // Only the original session can supply a replacement, once. Keep completed
    // directory entries for the original selection, never replay clipboard offers.
    internal async Task Rebind(Stream stream)
    {
        var old = _channel;
        old.Client.RetireTransportForRecovery();
        await using var saved = await old.Queue.DetachForRecovery();
        await old.Client.DisposeAsync();
        _lifetime.Token.ThrowIfCancellationRequested();
        if (!_allowed()) throw new IOException("File permission revoked");
        CancellationToken selection;
        bool restore;
        TransferResumeState? cleanup;
        lock (_sync)
        {
            cleanup = _cancelledUpload;
            _cancelledUpload = null;
            selection = _selection?.Token ?? _lifetime.Token;
            restore = _upload && !_operation.IsCompleted && !selection.IsCancellationRequested;
            if (restore) _finished = old.Queue.Snapshot().Where(job => job.State == TransferJobState.Completed).ToArray();
        }
        var next = Open(stream);
        try
        {
            lock (_budget) next.Client.SetLinkRateCeiling(_ceiling);
            if (cleanup is not null)
                await next.Client.Forget(cleanup, _lifetime.Token);
            else if (!restore && saved.Count > 0)
                await saved.ForgetRemote(next.Client, _lifetime.Token);
            if (restore && saved.Count > 0)
            {
                try { await next.Queue.Restore(saved, selection); }
                catch (OperationCanceledException) when (selection.IsCancellationRequested) { next.Queue.CancelAll(); }
            }
            _lifetime.Token.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (restore && (selection.IsCancellationRequested || _operation.IsCompleted)) next.Queue.CancelAll();
                lock (_budget)
                {
                    next.Client.SetLinkRateCeiling(_ceiling);
                    _channel = next;
                }
            }
            _rebound.TrySetResult(true);
        }
        catch
        {
            await next.Queue.DisposeAsync();
            await next.Client.DisposeAsync();
            throw;
        }
    }

    internal void RecoveryFailed() => _rebound.TrySetResult(false);

    private readonly FileLinkBudget _budget = new();
    internal void SetBitrate(int bitrate)
    {
        lock (_budget)
            _client.SetLinkRateCeiling(_ceiling = _budget.Reset(FileTransferClient.LinkRateForVideoBitrate(bitrate)));
    }

    internal void ObserveLink(double rtt, long drops)
    {
        lock (_budget)
            _client.SetLinkRateCeiling(_ceiling = _budget.Observe(rtt, drops, _client.UploadedBytes + _client.DownloadedBytes));
    }

    internal Task<long> ClipboardVersionForVerification(CancellationToken token) => _client.ClipboardVersion(token);
    internal FileTransferQueue? QueueForVerification => Enabled ? _queue : null;
    internal TransferQueueStatus Status => _queue.Status();
    internal bool Enabled => !_lifetime.IsCancellationRequested && _allowed() && _client.Active && _queue.Enabled;

    internal void Cancel()
    {
        lock (_sync)
        {
            if (_upload && _recoverable && !_operation.IsCompleted && !_rebound.Task.IsCompleted)
                _cancelledUpload ??= _queue.PendingUploadCleanup();
            _selection?.Cancel();
        }
    }

    internal void Stop() => _lifetime.Cancel();

    private Task<string?> Start(Func<CancellationToken, Task<string?>> work, bool upload = false)
    {
        lock (_sync)
        {
            if (!Enabled || !_operation.IsCompleted) throw new InvalidOperationException("File transfer unavailable");
            _cancelledUpload = null;
            _finished = [];
            _upload = upload;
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
        if (paths.Length > _clipboardLimit ||
            paths.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
            throw new InvalidDataException($"Choose up to {_clipboardLimit} distinct top-level names");
        _ = ClipboardFileFormat.Encode(paths, _clipboardLimit);
        var staged = await FileClipboardTransfer.StageUpload(_client, _queue, paths, _clipboardLimit,
            token, () => Check(token), ids => Complete(ids, token));
        Check(token);
        await _client.PrepareClipboard(staged.Files, staged.Version, token);
        return null;
    }, upload: true);

    internal Task<string?> Receive(string destination, ILocalFileClipboard? publishTo = null) => Start(async token =>
    {
        Check(token);
        long prior = publishTo is null ? 0 : await publishTo.ClipboardVersion(token);
        ClipboardFiles? selection = null;
        if (publishTo is WindowsTextClipboard { UsesVirtualFiles: true } clipboard)
        {
            if (await clipboard.ReadVirtualFileSelection(token) is not { } current ||
                !ClipboardFilePull.ValidOffer(current.Files, _clipboardLimit)) return null;
            (selection, prior) = current;
        }
        var offer = selection is null ? await _client.LatestClipboardOffer(token, waitForChannel: true)
            : selection.Paths[0].Split('/')[0];
        if (offer is null) return null;
        var entries = await _client.ListClipboardOffer(offer, token);
        Check(token);
        if (selection is not null && !selection.Paths.ToHashSet(StringComparer.Ordinal).SetEquals(entries.Select(e => e.Path)))
            throw new TransferRejectedException("clipboard-changed");
        if (entries.Length > _clipboardLimit) throw new InvalidDataException("Clipboard file limit exceeded");
        // Never merge into an existing local tree, including on a repeated paste.
        var root = new WindowsFileRoot(destination);
        string name = $"RelaxDesk-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        root.CreateDirectory(name, requireNew: true);
        string folder = Path.Combine(destination, name);
        var ids = await _queue.EnqueueDownloads(entries, folder, token, _clipboardLimit);
        var completed = await Complete(ids, token);
        if (publishTo is not null)
        {
            var tops = entries.Select(entry => entry.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var paths = completed.Where(job => tops.Contains(job.RemotePath))
                .Select(job => Path.Combine(folder, job.LocalRelativePath!.Replace('/', Path.DirectorySeparatorChar)))
                .ToArray();
            if (paths.Length != entries.Length || tops.Count != entries.Length)
                throw new InvalidDataException("Incomplete clipboard selection");
            _ = new WindowsFileRoot(folder).DescribeClipboard(paths);
            Check(token);
            if (!await publishTo.PublishFiles(paths, prior, token))
                throw new TransferRejectedException("local-clipboard-changed");
        }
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
                token.ThrowIfCancellationRequested();
                var current = _channel;
                var status = current.Queue.Status();
                if (!current.Client.Active || !current.Queue.Enabled)
                {
                    if (!_recoverable || !_upload || !_allowed())
                        throw new IOException("File channel unavailable");
                    bool recovered = await _rebound.Task.WaitAsync(FileRecoveryProtocol.AttachTimeout + TimeSpan.FromSeconds(4), token);
                    if (!recovered || current == _channel) throw new IOException("File recovery unavailable");
                    continue;
                }
                if (!_allowed()) throw new IOException("File permission revoked");
                if (status.Failed != 0 || status.Current?.State == TransferJobState.AwaitingOverwrite)
                    throw new IOException("File transfer failed or encountered a collision");
                if (status.Pending == 0)
                {
                    var jobs = _finished.Concat(current.Queue.Snapshot()).ToArray();
                    if (!current.Client.Active || current != _channel) continue;
                    if (jobs.Length != ids.Length || !ids.ToHashSet().SetEquals(jobs.Select(job => job.Id)) ||
                        jobs.Any(job => job.State != TransferJobState.Completed))
                        throw new IOException("Incomplete transfer");
                    return jobs;
                }
                await Task.Delay(100, token);
            }
        }
        catch
        {
            lock (_sync)
            {
                // Leave interrupted checkpoints owned by DetachForRecovery so
                // the replacement can explicitly forget cancelled uploads.
                if (_client.Active || !_recoverable || _rebound.Task.IsCompleted) _queue.CancelAll();
            }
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
