namespace RelaxDesk.Core.Hosting;

// One budget per explicit manual Start. Healthy frames/listening do not replenish it.
public sealed class WorkerRestartBudget
{
    public const int MaximumAttempts=3;
    public const int DllInitializationFailed=unchecked((int)0xC0000142);
    public int Attempts{get;private set;}
    private bool _cancelled;
    public TimeSpan? Next(int? exitCode,bool contextAllowed)
    {
        if(_cancelled||exitCode is null or 0 or DllInitializationFailed||!contextAllowed||Attempts>=MaximumAttempts)return null;
        return TimeSpan.FromSeconds(1<<Attempts++);
    }
    public void Cancel()=>_cancelled=true;
}
