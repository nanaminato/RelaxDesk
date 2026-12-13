namespace RelaxDesk.Core.Media;

public enum ProducerAction { None, Refresh, Reopen }

// The producer owns the graphics resources. The observer only posts requests.
// A timed-out capture poll is progress even when the desktop is stationary.
public sealed class ProducerWatchdog
{
    private string _stage = "starting";
    private long _revision, _observed, _since;
    private bool _warned, _reopen;
    private int _pending;
    private long? _lastReopen;
    public string Stage => Volatile.Read(ref _stage);

    public void Enter(string stage)
    {
        Volatile.Write(ref _stage, stage);
        Interlocked.Increment(ref _revision);
    }

    public ProducerAction Poll(long now)
    {
        long revision = Interlocked.Read(ref _revision);
        if (_observed != revision || revision == 0)
        {
            _observed = revision;
            _since = now;
            _warned = _reopen = false;
            return ProducerAction.None;
        }
        if (Stage is "desktop-pause" or "video-pause" or "display-wait" or "reopen")
            return ProducerAction.None;
        if (!_warned && now - _since >= 750)
        {
            _warned = true;
            return ProducerAction.Refresh;
        }
        if (!_reopen && now - _since >= 2000 &&
            Stage is "capture-frame" or "encode-submit" &&
            (_lastReopen is null || now - _lastReopen >= 30000))
        {
            _lastReopen = now;
            _reopen = true;
            Interlocked.Exchange(ref _pending, 1);
            return ProducerAction.Reopen;
        }
        return ProducerAction.None;
    }

    public bool TakeReopen() => Interlocked.Exchange(ref _pending, 0) != 0;
}
