namespace RelaxDesk.Core.Transport;

// One per active video path. A quiet desktop and a single burst are insufficient
// evidence of an outage. Only sample when a reliable video standby is available.
public sealed class QuicReturnPathWatch
{
    private long _start, _last, _frame;
    private ulong _received, _sent, _lastSent;
    private int _sendingIntervals;
    private bool _armed;

    public bool Observe(long nowMs, long frame, QuicPathStatistics? sample)
    {
        if (sample is not { Send: { } send, ReceivedPackets: > 0,
                RttMicroseconds: > 0 and <= 30000, RttVariationMicroseconds: <= 15000 } path || frame <= 0)
        {
            _armed = false;
            return false;
        }
        if (!_armed || nowMs < _last || nowMs - _last > 100 ||
            path.ReceivedPackets != _received || send.SentPackets < _lastSent)
        {
            _armed = true;
            _start = nowMs;
            _frame = frame;
            _received = path.ReceivedPackets;
            _sent = _lastSent = send.SentPackets;
            _sendingIntervals = 0;
        }
        _last = nowMs;
        if (send.SentPackets != _lastSent) _sendingIntervals++;
        _lastSent = send.SentPackets;
        // Do not let a long idle period count towards the next active window.
        if (_sendingIntervals == 0) _start = nowMs;
        if (nowMs - _start > 240)
        {
            _armed = false;
            return false;
        }
        return nowMs - _start >= 120 && _sendingIntervals >= 2 &&
            frame > _frame && send.SentPackets - _sent >= 8;
    }
}
