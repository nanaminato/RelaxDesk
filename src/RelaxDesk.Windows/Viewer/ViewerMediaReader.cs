using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Viewer;

// One pending read per session. Redraws must never start a second read.
// The caller closes video before disposing this worker to unblock the last read.
internal sealed class ViewerMediaReader(SessionClient connection, WaitHandle repaint, CancellationToken cancellation)
    : IDisposable
{
    private readonly AutoResetEvent _ready = new(false);
    private WaitHandle[]? _wake;
    private Task<MediaFrame>? _pending;
    private Task? _notification;
    internal bool Completed => _pending?.IsCompleted == true;

    internal void BeginRead()
    {
        if (_pending is not null) return;
        _pending = connection.Video.Read(cancellation);
        if (_pending.IsCompleted) _ready.Set();
        else _notification = _pending.ContinueWith(static (_, state) => ((AutoResetEvent)state!).Set(),
            _ready, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal bool WaitForRedraw(bool retryBusy, bool pollOutput, bool hdr = false)
    {
        _wake ??= [_ready, repaint, cancellation.WaitHandle];
        int signal = WaitHandle.WaitAny(_wake, retryBusy ? 12 : pollOutput ? 100 : hdr ? 1000 : Timeout.Infinite);
        return signal is 1 or WaitHandle.WaitTimeout;
    }

    internal MediaFrame Take()
    {
        var frame = _pending!.GetAwaiter().GetResult();
        _notification?.GetAwaiter().GetResult();
        _pending = null;
        _notification = null;
        return frame;
    }

    public void Dispose()
    {
        try { _pending?.GetAwaiter().GetResult(); } catch (Exception) { }
        try { _notification?.GetAwaiter().GetResult(); }
        finally { _ready.Dispose(); }
    }
}
