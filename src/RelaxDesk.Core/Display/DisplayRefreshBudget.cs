namespace RelaxDesk.Core.Display;

public sealed class DisplayRefreshBudget
{
    private readonly Queue<TimeSpan> _transitions=[];
    private TimeSpan _last;
    public bool TryBegin(TimeSpan elapsed)
    {
        if(elapsed<_last||elapsed<TimeSpan.Zero)throw new InvalidDataException("Topology clock moved backwards");_last=elapsed;
        while(_transitions.TryPeek(out var prior)&&elapsed-prior>TimeSpan.FromSeconds(10))_transitions.Dequeue();
        if(_transitions.Count>=12)return false;_transitions.Enqueue(elapsed);return true;
    }
}
