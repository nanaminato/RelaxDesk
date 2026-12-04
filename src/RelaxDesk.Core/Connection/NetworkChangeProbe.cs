namespace RelaxDesk.Core;

public enum NetworkProbeAction { None, Ping, Reconnect }

public sealed class NetworkChangeProbe(TimeProvider? clock = null)
{
    static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(500);
    static readonly TimeSpan ReplyLimit = TimeSpan.FromSeconds(4);
    readonly TimeProvider time = clock ?? TimeProvider.System;
    readonly Lock sync = new();
    long? changedAt, queuedAt;
    long sequence;

    public bool ChangePending
    {
        get { lock (sync) return changedAt is not null || queuedAt is not null; }
    }

    public void Notify()
    {
        lock (sync) changedAt = time.GetTimestamp();
    }

    public NetworkProbeAction Poll()
    {
        lock (sync)
        {
            long now = time.GetTimestamp();
            if (queuedAt is { } queued)
                return time.GetElapsedTime(queued, now) >= ReplyLimit ? NetworkProbeAction.Reconnect : NetworkProbeAction.None;
            if (changedAt is not { } changed || time.GetElapsedTime(changed, now) < QuietPeriod)
                return NetworkProbeAction.None;
            changedAt = null;
            queuedAt = now;
            return NetworkProbeAction.Ping;
        }
    }

    public void Sent(long wireSequence)
    {
        lock (sync)
            if (queuedAt is not null) sequence = wireSequence;
    }

    public void Acknowledge(long wireSequence)
    {
        lock (sync)
        {
            if (sequence <= 0 || sequence != wireSequence || queuedAt is not { } queued ||
                time.GetElapsedTime(queued) >= ReplyLimit) return;
            queuedAt = null;
            sequence = 0;
        }
    }
}
