namespace RelaxDesk.Core.Transport;

// Per receive channel, owned by its single reader. Observe the cost only when
// exactly one fragment of the immediate predecessor is missing.
internal sealed class AdaptiveReorderWindow
{
    private int misses;
    private double estimate = 5;
    private long resumeAt;
    private long expiredSequence;
    private int expiredIndex;
    private long started;

    public int Budget(long nowMs, int ceiling)
    {
        if (nowMs < resumeAt || ceiling <= 0) return 0;
        int target = Math.Clamp((int)Math.Ceiling(estimate) + 2, 2, 10);
        return Math.Min(ceiling, misses >= 2 ? 2 : target);
    }

    public void Observe(long sequence, int index, long nowMs, double waitMs, bool filled)
    {
        expiredSequence = 0;
        if (filled)
        {
            estimate = .75 * estimate + .25 * Math.Clamp(waitMs, 0, 10);
            misses = 0;
            return;
        }
        started = nowMs - (long)Math.Round(waitMs);
        expiredSequence = sequence;
        expiredIndex = index;
        if (++misses >= 4)
        {
            resumeAt = nowMs + 1000;
            misses = 0;
            estimate = 2;
        }
    }

    public void Late(long sequence, int index, long nowMs)
    {
        if (expiredSequence == 0 || sequence != expiredSequence || index != expiredIndex) return;
        expiredSequence = 0;
        // A timeout alone cannot distinguish a late packet from loss. Only a
        // matching late data fragment within the hard limit can widen the window.
        long age = nowMs - started;
        if (age is < 0 or > 10) return;
        estimate = Math.Max(estimate, age);
        resumeAt = 0;
        misses = 0;
    }
}
