namespace RelaxDesk.Core;

public sealed class VideoFramePacer(TimeProvider? time=null)
{
    readonly TimeProvider _clock=time??TimeProvider.System;long? _last;
    public TimeSpan Delay(int framesPerSecond)
    {
        if(framesPerSecond is <5 or >144)throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        if(_last is null)return TimeSpan.Zero;
        long intervalTicks = (TimeSpan.TicksPerSecond + framesPerSecond - 1) / framesPerSecond;
        return TimeSpan.FromTicks(Math.Max(0, intervalTicks - _clock.GetElapsedTime(_last.Value).Ticks));
    }
    public void Started()=>StartedAt(_clock.GetTimestamp());
    public void StartedAt(long timestamp)=>_last=timestamp;
}
