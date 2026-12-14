namespace RelaxDesk.Core.Transport;

// One per active video path. A quiet desktop and a single burst are insufficient
// evidence of an outage. Only sample when a reliable video standby is available.
public sealed class QuicReturnPathWatch(long? recoveredAtMs = null)
{
    private long _start, _last, _frame;
    private ulong _received, _sent, _lastSent;
    private int _sendingIntervals;
    private bool _armed, _requested;
    public bool PrepareKeyFrame { get; private set; }

    public bool Observe(long nowMs, long frame, QuicPathStatistics? sample)
    {
        PrepareKeyFrame = false;
        // Only suppress the speculative detector. Real send failures and
        // explicit fallback requests must still work during recovery.
        if (recoveredAtMs is long start && nowMs - start < 1800) return false;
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
            _requested = false;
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
        if (frame <= _frame || send.SentPackets - _sent < 8) return false;
        // Allow for delayed ACKs on jittery links. Keep the early IDR
        // request independent of the final switch decision.
        long threshold = Math.Clamp((4L * path.RttMicroseconds +
            4L * path.RttVariationMicroseconds + 999) / 1000, 120, 180);
        // Recovered paths can have a short burst of delayed ACKs. Require
        // one more active interval before abandoning a confirmed path.
        if (recoveredAtMs.HasValue) threshold = Math.Max(threshold, 200);
        if (nowMs - _start >= threshold && _sendingIntervals >= (recoveredAtMs.HasValue ? 3 : 2)) return true;
        if (!_requested && nowMs - _start >= 60 && nowMs - _start < 100)
            PrepareKeyFrame = _requested = true;
        return false;
    }
}
