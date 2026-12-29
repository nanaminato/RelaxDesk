namespace RelaxDesk.Core.Media;

// For encoders which rejected an in-place rate change. Never rebuild a
// working encoder for each small step in the automatic recovery ramp.
public sealed class BitrateRebuildPolicy
{
    private long _since;
    private int _target;
    public bool ShouldRebuild(int configured, int target, int ceiling, bool userChange,
        long nowMs, long sinceLastRebuildMs, bool queueOnly = false)
    {
        if (_target != target)
        {
            _target = target;
            _since = nowMs;
        }
        if (target == configured) return false;
        if (userChange) return true;
        // Pace through short credit dips. With sustained severe pressure a
        // rejected rate change leaves each IDR at the old burst size even
        // when we skip captures. Allow one stable, substantial reduction.
        if (queueOnly)
            return (long)target * 5 <= (long)configured * 3 &&
                nowMs - _since >= 6000 && sinceLastRebuildMs >= 12000;
        if (target < configured) return sinceLastRebuildMs >= 5000;
        return (target == ceiling || (long)target * 4 >= (long)configured * 5) &&
            nowMs - _since >= 12000 && sinceLastRebuildMs >= 12000;
    }

    public static int Pace(int fps, int configured, int target, bool queueOnly)
    {
        if (!queueOnly || configured <= target || target <= 0) return fps;
        return Math.Min(fps, Math.Max(5, (int)((long)fps * target / configured)));
    }
}
