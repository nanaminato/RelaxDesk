using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Input;

// Desktop association belongs to an OS thread. Never move a CLR pool thread
// onto Winlogon and return it to unrelated capture, clipboard or UI work.
internal sealed class InputDesktopThread : IDisposable
{
    private sealed class WorkItem(Action work, TaskCompletionSource? completion, bool coalescable, long coalesceKey)
    {
        public Action Work = work;
        public readonly TaskCompletionSource? Completion = completion;
        public readonly bool Coalescable = coalescable;
        public readonly long CoalesceKey = coalesceKey;
    }

    private readonly object _sync = new();
    private readonly Queue<WorkItem> _queue = new();
    private WorkItem? _tail;
    private bool _completed;
    private readonly Thread _thread;

    public InputDesktopThread(string name = "RelaxDesk input desktop")
    {
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                WorkItem item;
                lock (_sync)
                {
                    while (_queue.Count == 0 && !_completed)
                        Monitor.Wait(_sync);
                    if (_queue.Count == 0 && _completed)
                        break;
                    item = _queue.Dequeue();
                    if (ReferenceEquals(_tail, item))
                        _tail = null;
                }

                try
                {
                    item.Work();
                    item.Completion?.SetResult();
                }
                catch (Exception error)
                {
                    item.Completion?.SetException(error);
                }
            }
        }
        finally { WindowsDesktopSwitch.ReleaseThreadDesktop(); }
    }

    public void Invoke(Action work)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            if (_completed) throw new ObjectDisposedException(nameof(InputDesktopThread));
            var item = new WorkItem(work, completion, coalescable: false, coalesceKey: 0);
            _queue.Enqueue(item);
            _tail = item;
            Monitor.Pulse(_sync);
        }
        completion.Task.GetAwaiter().GetResult();
    }

    // Fire-and-forget enqueue with optional tail coalescing (for pointer move bursts).
    // Non-coalescable items (button/key/wheel/release) always preserve strict ordering.
    public void Post(Action work, bool coalescable = false, long coalesceKey = 0)
    {
        lock (_sync)
        {
            if (_completed) return;
            if (coalescable && _tail is { Coalescable: true } tail && tail.CoalesceKey == coalesceKey)
            {
                tail.Work = work;
                return;
            }
            var item = new WorkItem(work, completion: null, coalescable, coalesceKey);
            _queue.Enqueue(item);
            _tail = item;
            Monitor.Pulse(_sync);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_completed) return;
            _completed = true;
            Monitor.PulseAll(_sync);
        }
        _thread.Join();
    }
}
