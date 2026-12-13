namespace RelaxDesk.Core.Media;

// For encoders which rejected an in-place rate change. Never rebuild a
// working encoder for each small step in the automatic recovery ramp.
public sealed class BitrateRebuildPolicy
{
    private long _since;
    private int _target;
    public bool ShouldRebuild(int configured, int target, int ceiling, bool userChange,
        long nowMs, long sinceLastRebuildMs)
    {
        if (_target != target)
        {
            _target = target;
            _since = nowMs;
        }
        if (target == configured) return false;
        if (userChange) return true;
        if (target < configured) return sinceLastRebuildMs >= 5000;
        return (target == ceiling || (long)target * 4 >= (long)configured * 5) &&
            nowMs - _since >= 12000 && sinceLastRebuildMs >= 12000;
    }
}
