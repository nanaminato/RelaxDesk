namespace RelaxDesk.Core.Transport;

public sealed class ControlRoundTrip(TimeProvider? time=null)
{
    private readonly TimeProvider _clock=time??TimeProvider.System;
    private readonly object _sync=new();
    private readonly Dictionary<long,long> _sent=new();
    private long _newest;
    public const int Capacity=4;
    public void Sent(long sequence)
    {
        if(sequence<=0)throw new ArgumentOutOfRangeException(nameof(sequence));
        lock(_sync)
        {
            if(sequence<=_newest)throw new InvalidDataException("RTT sequence regressed");_newest=sequence;
            if(_sent.Count==Capacity)_sent.Remove(_sent.Keys.Min());_sent.Add(sequence,_clock.GetTimestamp());
        }
    }
    public double? Reply(long sequence)
    {lock(_sync){if(!_sent.Remove(sequence,out long start))return null;return Math.Max(0,_clock.GetElapsedTime(start).TotalMilliseconds);}}
}
