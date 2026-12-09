using System.Windows.Threading;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Verification;

internal sealed class OfficeMotionClock(Dispatcher dispatcher, Action paint, int framesPerSecond = OfficeMotionClock.DefaultFrameRate) : IDisposable
{
    public const int DefaultFrameRate = 30;
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;

    public void Start() => _worker ??= Task.Factory.StartNew(Run, CancellationToken.None,
        TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public void Stop() => _stop.Cancel();

    private void Run()
    {
        var token = _stop.Token;
        using var timer = new VideoFrameWait(token);
        var pacer = new VideoFramePacer();
        pacer.Started();
        try
        {
            while (!timer.WaitForCancellation(pacer.Delay(framesPerSecond)))
            {
                // Wait for this request before scheduling another so a busy UI cannot accumulate paints.
                dispatcher.InvokeAsync(() =>
                {
                    pacer.Started();
                    paint();
                }, DispatcherPriority.Normal, token).Task.WaitAsync(token).GetAwaiter().GetResult();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        Stop();
        try { _worker?.GetAwaiter().GetResult(); }
        finally { _stop.Dispose(); }
    }
}
