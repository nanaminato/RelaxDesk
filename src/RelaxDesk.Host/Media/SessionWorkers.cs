using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Host.Media;

internal sealed class SessionWorkers(FirstSessionFailure failures, CancellationToken cancellation)
{
    private readonly List<(string Name, Task Completion)> _workers = [];

    public void Add(string name, Task worker) => _workers.Add((name, Observe(worker, name)));

    private async Task Observe(Task worker, string name)
    {
        try { await worker.ConfigureAwait(false); }
        catch (Exception error)
        {
            if (!cancellation.IsCancellationRequested) failures.Record(name, name, 0, error);
            throw;
        }
    }

    public async Task<(string Name, Task Completion)> FirstCompleted()
    {
        var first = await Task.WhenAny(_workers.Select(item => item.Completion)).ConfigureAwait(false);
        return _workers.First(item => item.Completion == first);
    }

    public async Task Join()
    {
        try { await Task.WhenAll(_workers.Select(item => item.Completion)).ConfigureAwait(false); }
        catch (Exception) { /* Observe recorded the causal failure before shutdown. */ }
    }
}
