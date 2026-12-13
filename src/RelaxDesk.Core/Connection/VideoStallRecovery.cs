namespace RelaxDesk.Core.Connection;

internal sealed class VideoStallException() : IOException("Video and control probe stalled");

public enum VideoStallAction { None, Probe, Healthy, Refresh, SlowReply, Resumed, Unresolved, Rebind, Reconnect }

// One instance per connection. The UI samples cumulative counters; the control reader
// acknowledges only the dedicated probe. All times use the same monotonic millisecond clock.
public sealed class VideoStallRecovery
{
    private readonly Lock _sync = new();
    private long _received, _presented, _inputs, _lastOutput, _lastReceive, _nextProbe;
    private long _sequence, _started;
    private bool _enabled, _moving, _armed, _refresh, _queued, _slowReported, _behind;
    private long? _reply;
    private int _motionSamples;
    private bool _verifyStoppedMotion;
    public long GapMilliseconds { get; private set; }

    public long? ProbeRttMilliseconds
    {
        get { lock (_sync) return _reply - _started; }
    }

    public string Report(long received, long presented) =>
        $"gap_ms={GapMilliseconds} probe_rtt_ms={ProbeRttMilliseconds ?? -1} received={received} presented={presented}";

    public void CancelProbe()
    {
        lock (_sync) _sequence = 0;
    }

    public bool Acknowledge(long sequence, long now, bool queued, bool behind = false)
    {
        lock (_sync)
        {
            if (_sequence == 0 || sequence != _sequence || _reply.HasValue) return false;
            _reply = now;
            _queued = queued;
            _behind = behind;
            return true;
        }
    }

    public VideoStallAction Poll(long now, bool enabled, long received, long presented, long inputs, long nextSequence)
    {
        lock (_sync)
        {
            long newFrames = presented - _presented;
            bool output = presented != _presented;
            bool incoming = received != _received;
            bool input = inputs != _inputs;
            (_received, _presented, _inputs) = (received, presented, inputs);
            if (!enabled || !_enabled || presented == 0)
            {
                _enabled = enabled && presented > 0;
                _lastOutput = _lastReceive = _nextProbe = now;
                _moving = _armed = _verifyStoppedMotion = false;
                _motionSamples = 0;
                _sequence = 0;
                return VideoStallAction.None;
            }

            GapMilliseconds = now - _lastOutput;
            if (incoming) _lastReceive = now;
            if (output)
            {
                // A single refresh frame must not rearm the idle check.
                _motionSamples = newFrames >= 3 && GapMilliseconds <= 500
                    ? Math.Min(2, _motionSamples + 1) : 0;
                _verifyStoppedMotion = false;
                bool resumed = _sequence != 0;
                _lastOutput = now;
                _armed = _moving;
                _moving = true;
                _sequence = 0;
                return resumed ? VideoStallAction.Resumed : VideoStallAction.None;
            }

            _moving = false;
            if (_sequence == 0)
            {
                _armed |= input || incoming;
                if (!_armed || GapMilliseconds < 500 || now < _nextProbe) return VideoStallAction.None;
                _verifyStoppedMotion = _motionSamples >= 2 && _lastReceive <= _lastOutput;
                _motionSamples = 0;
                _armed = _refresh = _queued = _slowReported = _behind = false;
                _reply = null;
                _sequence = nextSequence;
                _started = now;
                _nextProbe = now + 5000;
                return VideoStallAction.Probe;
            }

            long elapsed = now - _started;
            if (_reply is null && elapsed >= 5000 && _lastReceive <= _started)
            {
                _sequence = 0;
                return VideoStallAction.Reconnect;
            }
            if (_behind && _refresh && elapsed >= 2000 && _lastReceive <= _started)
            {
                _sequence = 0;
                return VideoStallAction.Rebind;
            }
            if (!_refresh && (_behind || (_reply ?? now) - _started >= 750 || _queued || _lastReceive > _lastOutput))
            {
                _refresh = true;
                return VideoStallAction.Refresh;
            }
            if (_refresh && !_slowReported && _reply is long reply && reply - _started >= 750 &&
                _lastReceive <= _started && elapsed < 5000)
            {
                _slowReported = true;
                return VideoStallAction.SlowReply;
            }
            // A quick pong verifies control, not video. Give a previously moving
            // surface one independent refresh, then leave a quiet desktop alone.
            if (_verifyStoppedMotion && !_refresh && _reply.HasValue && _lastReceive <= _lastOutput)
            {
                if (GapMilliseconds < 1250) return VideoStallAction.None;
                _verifyStoppedMotion = false;
                _refresh = true;
                return VideoStallAction.Refresh;
            }
            if ((!_refresh && _reply.HasValue) || elapsed >= 5000)
            {
                _sequence = 0;
                return _refresh ? VideoStallAction.Unresolved : VideoStallAction.Healthy;
            }
            return VideoStallAction.None;
        }
    }
}
