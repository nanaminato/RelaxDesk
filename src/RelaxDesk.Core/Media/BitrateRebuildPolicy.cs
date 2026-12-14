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
        // A recovered path's credit limit is transient. Pace the existing
        // encoder instead of blocking capture to replace it twice.
        if (queueOnly) return false;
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
