using System.Collections.Concurrent;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Input;

// Desktop association belongs to an OS thread. Never move a CLR pool thread
// onto Winlogon and return it to unrelated capture, clipboard or UI work.
internal sealed class InputDesktopThread : IDisposable
{
    private readonly BlockingCollection<(Action Work, TaskCompletionSource Completion)> _commands = new(64);
    private readonly Thread _thread;
    public InputDesktopThread()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "RelaxDesk input desktop" };
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            foreach (var command in _commands.GetConsumingEnumerable())
            {
                try { command.Work(); command.Completion.SetResult(); }
                catch (Exception error) { command.Completion.SetException(error); }
            }
        }
        finally { WindowsDesktopSwitch.ReleaseThreadDesktop(); }
    }
    public void Invoke(Action work)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _commands.Add((work, completion));
        completion.Task.GetAwaiter().GetResult();
    }
    public void Dispose()
    {
        _commands.CompleteAdding();
        _thread.Join();
        _commands.Dispose();
    }
}
