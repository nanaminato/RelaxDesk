using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Clipboard;

public sealed record ClipboardSnapshot(long Version, string? Text);

// Implementations run only on the synchronizer's dedicated worker. Unsupported
// formats have Text=null. Busy reads/writes return false, never wait/retry on UI.
public interface ITextClipboard : IDisposable
{
    bool TryRead(out ClipboardSnapshot snapshot);
    bool TryWrite(string text, long expectedVersion, out long writtenVersion);
}

public sealed class ClipboardSynchronizer : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly AccessGate _gate;
    private readonly CancellationTokenSource _stop;
    private readonly Task _worker;
    private readonly Action<string> _diagnostic;
    private ClipboardTextUpdate? _pending;
    private long _receivedRevision;
    private string _receivedOrigin = "";
    private int _disposed;
    public Task Completion => _worker;
    public ClipboardSynchronizer(Func<ITextClipboard> create, AccessGate gate, Action<ClipboardTextUpdate> send,
        CancellationToken ct, Action<string>? diagnostic = null, int pollMilliseconds = 250)
    {
        if (pollMilliseconds is < 10 or > 1000) throw new ArgumentOutOfRangeException(nameof(pollMilliseconds));
        this._gate = gate; this._diagnostic = diagnostic ?? (_ => { });
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _worker = Task.Factory.StartNew(() => Run(create, send, pollMilliseconds), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
    public bool Receive(ClipboardTextUpdate update)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        _ = ClipboardTextProtocol.Encode(update, 1);
        return _gate.TryExecuteFeature(SessionCapabilities.ClipboardText, () =>
        {
            if (_stop.IsCancellationRequested) return;
            lock (_sync)
            {
                if (update.Revision > _receivedRevision || update.Revision == _receivedRevision && string.CompareOrdinal(update.Origin, _receivedOrigin) > 0)
                { _pending = update; _receivedRevision = update.Revision; _receivedOrigin = update.Origin; }
            }
        });
    }

    private void Run(Func<ITextClipboard> create, Action<ClipboardTextUpdate> send, int interval)
    {
        ITextClipboard? clipboard = null;
        try
        {
            // Do not even construct the Windows adapter without consent.
            if (_stop.IsCancellationRequested || !_gate.Allows(SessionCapabilities.ClipboardText)) return;
            clipboard = create();
            var state = new ClipboardSyncState(); long version = -1;
            ClipboardTextUpdate? retry = null; int attempts = 0;
            while (!_stop.IsCancellationRequested && _gate.Allows(SessionCapabilities.ClipboardText))
            {
                ClipboardSnapshot? current = null;
                if (_gate.Allows(SessionCapabilities.ClipboardText) && clipboard.TryRead(out var snapshot)) current = snapshot;
                if (current is not null)
                {
                    if (version == -1) { if (current.Text is {} initial && ClipboardTextProtocol.ValidText(initial)) state.Baseline(initial); version = current.Version; }
                    else if (current.Version != version)
                    {
                        version = current.Version;
                        if (current.Text is {} text && state.ObserveLocal(text) is {} update && !_stop.IsCancellationRequested)
                            _gate.TryExecuteFeature(SessionCapabilities.ClipboardText, () => send(update));
                    }
                    lock (_sync) { if (_pending is not null) { retry = _pending; _pending = null; attempts = 0; } }
                    if (retry is not null)
                    {
                        if (!state.ShouldApply(retry)) retry = null;
                        else
                        {
                            bool written = false; long writtenVersion = version;
                            if (!_stop.IsCancellationRequested && _gate.Allows(SessionCapabilities.ClipboardText))
                                written = current.Text == retry.Text || clipboard.TryWrite(retry.Text, version, out writtenVersion);
                            if (written) { state.Applied(retry); version = writtenVersion; retry = null; }
                            else if (++attempts >= 8) { retry = null; _diagnostic("clipboard_write_unavailable attempts=8 update_discarded=True"); }
                        }
                    }
                }
                if (_stop.Token.WaitHandle.WaitOne(interval)) break;
            }
        }
        catch (Exception error)
        {
            _gate.RevokeFeature(SessionCapabilities.ClipboardText);
            _diagnostic($"clipboard_disabled stage=worker error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
        }
        finally
        {
            try { clipboard?.Dispose(); }
            catch (Exception error) { _diagnostic($"clipboard_cleanup_error error_type={error.GetType().Name} hresult=0x{error.HResult:X8}"); }
            lock (_sync) _pending = null;
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel(); lock (_sync) _pending = null;
        try { await _worker.WaitAsync(TimeSpan.FromSeconds(2)); _stop.Dispose(); }
        catch (TimeoutException) { _diagnostic("clipboard_worker_stop_timeout pending_native_call=True"); }
    }
}
