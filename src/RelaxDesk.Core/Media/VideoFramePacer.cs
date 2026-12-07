namespace RelaxDesk.Core;

public sealed class VideoFramePacer(TimeProvider? time=null)
{
    readonly TimeProvider clock=time??TimeProvider.System;long? last;
    public TimeSpan Delay(int framesPerSecond)
    {
        if(framesPerSecond is <5 or >144)throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        if(last is null)return TimeSpan.Zero;
        long intervalTicks = (TimeSpan.TicksPerSecond + framesPerSecond - 1) / framesPerSecond;
        return TimeSpan.FromTicks(Math.Max(0, intervalTicks - clock.GetElapsedTime(last.Value).Ticks));
    }
    public void Started()=>StartedAt(clock.GetTimestamp());
    public void StartedAt(long timestamp)=>last=timestamp;
}
