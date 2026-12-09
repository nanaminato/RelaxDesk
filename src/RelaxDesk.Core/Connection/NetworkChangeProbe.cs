namespace RelaxDesk.Core.Connection;

public enum NetworkProbeAction { None, Ping, Reconnect }

public sealed class NetworkChangeProbe(TimeProvider? clock = null)
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ReplyLimit = TimeSpan.FromSeconds(4);
    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private readonly Lock _sync = new();
    private long? _changedAt, _queuedAt;
    private long _sequence;

    public bool ChangePending
    {
        get { lock (_sync) return _changedAt is not null || _queuedAt is not null; }
    }

    public void Notify()
    {
        lock (_sync) _changedAt = _time.GetTimestamp();
    }

    public NetworkProbeAction Poll()
    {
        lock (_sync)
        {
            long now = _time.GetTimestamp();
            if (_queuedAt is { } queued)
                return _time.GetElapsedTime(queued, now) >= ReplyLimit ? NetworkProbeAction.Reconnect : NetworkProbeAction.None;
            if (_changedAt is not { } changed || _time.GetElapsedTime(changed, now) < QuietPeriod)
                return NetworkProbeAction.None;
            _changedAt = null;
            _queuedAt = now;
            return NetworkProbeAction.Ping;
        }
    }

    public void Sent(long wireSequence)
    {
        lock (_sync)
            if (_queuedAt is not null) _sequence = wireSequence;
    }

    public void Acknowledge(long wireSequence)
    {
        lock (_sync)
        {
            if (_sequence <= 0 || _sequence != wireSequence || _queuedAt is not { } queued ||
                _time.GetElapsedTime(queued) >= ReplyLimit) return;
            _queuedAt = null;
            _sequence = 0;
        }
    }
}
