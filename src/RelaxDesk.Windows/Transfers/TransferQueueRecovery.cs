using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Windows.Transfers;

// A bounded, in-memory manifest with ownership of its one interrupted file.
// It has no network authority and expires even while the UI is hidden.
public sealed class TransferQueueRecovery : IAsyncDisposable
{
    private readonly object _sync = new();
    private FileTransferQueue.Job[]? _jobs;
    private readonly CancellationTokenSource _expiry = new();
    private readonly Task _timer;
    private int _disposed;
    private readonly DateTimeOffset _expires = DateTimeOffset.UtcNow + FileTransferResumeStore.Retention;
    public bool CleanupFailed { get; private set; }
    internal TransferQueueRecovery(FileTransferQueue.Job[] jobs)
    {
        this._jobs = jobs;
        _timer = Task.Run(async () =>
        {
            try { await Task.Delay(FileTransferResumeStore.Retention, _expiry.Token); await Release(); }
            catch (OperationCanceledException) when (_expiry.IsCancellationRequested) { }
        });
    }
    public int Count { get { lock (_sync) return DateTimeOffset.UtcNow < _expires ? _jobs?.Length ?? 0 : 0; } }
    internal FileTransferQueue.Job[] Take()
    {
        lock (_sync)
        {
            if (_jobs is null || DateTimeOffset.UtcNow >= _expires) throw new InvalidOperationException(Strings.Get("Ui.TransferQueueRecovery.Text427"));
            var result = _jobs; _jobs = null; _expiry.Cancel(); return result;
        }
    }
    public async Task ForgetRemote(FileTransferClient client, CancellationToken ct)
    {
        TransferResumeState[] states; lock (_sync) states = (_jobs ?? []).Select(job => job.Resume).OfType<TransferResumeState>().ToArray();
        foreach (var state in states) if (!ct.IsCancellationRequested) await client.Forget(state, ct);
    }

    private async Task Release()
    {
        FileTransferQueue.Job[] remaining; lock (_sync) { remaining = _jobs ?? []; _jobs = null; }
        foreach (var job in remaining) try { await FileTransferQueue.ReleaseResources(job); } catch (Exception) { CleanupFailed = true; }
    }
    public async ValueTask DisposeAsync() { if (Interlocked.Exchange(ref _disposed, 1) != 0) return; _expiry.Cancel(); await _timer; await Release(); _expiry.Dispose(); }
    public override string ToString() => $"TransferQueueRecovery count={Count} [paths/tickets redacted]";
}
