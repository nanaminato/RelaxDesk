namespace RelaxDesk.Core.Media;

/// <summary>One recovery episode per decoder stream. Safe for receiver and timer callbacks.</summary>
public sealed class KeyFrameRecovery(TimeProvider? time = null)
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly object sync = new();
    int attempts;
    long last;

    public bool Pending { get { lock (sync) return attempts != 0; } }

    public void Reset()
    {
        lock (sync) attempts = 0;
    }

    public bool IsStalled(TimeSpan sincePresentation)
    {
        lock (sync) return attempts >= 3 && sincePresentation >= TimeSpan.FromMilliseconds(1500);
    }

    // Timer ticks cannot start a recovery or retry forever on an idle desktop.
    public bool TryRequest(bool timer = false)
    {
        lock (sync)
        {
            if (timer && attempts is 0 or >= 4) return false;
            long now = clock.GetTimestamp();
            int delay = attempts switch { 1 => 250, 2 => 400, 3 => 650, _ => 1000 };
            if (attempts != 0 && clock.GetElapsedTime(last, now) < TimeSpan.FromMilliseconds(delay)) return false;
            attempts = Math.Min(4, attempts + 1);
            last = now;
            return true;
        }
    }
}
