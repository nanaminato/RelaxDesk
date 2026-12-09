namespace RelaxDesk.Core.Display;

// A failed query is not evidence that no screen exists. It may pause output
// briefly; persistent failure must end the attempt rather than fabricate data.
public sealed class DisplayMetadataRecovery
{
    private TimeSpan? _firstFailure;
    public bool Failure(TimeSpan elapsed)
    {_firstFailure??=elapsed;if(elapsed<_firstFailure.Value)throw new InvalidDataException("Metadata clock moved backwards");return elapsed-_firstFailure.Value<=TimeSpan.FromSeconds(3);}
    public void Success()=>_firstFailure=null;
}
