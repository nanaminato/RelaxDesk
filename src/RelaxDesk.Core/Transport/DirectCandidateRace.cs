using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using Path = RelaxDesk.Core.Transport.PinnedControlCandidates.Path;

namespace RelaxDesk.Core.Transport;

// Both batches form one contender for ControlPathRace. A batch owns its dials
// until it returns a verified path. We own that path until the final handoff.
internal static class DirectCandidateRace
{
    internal static async Task<Path?> Open(
        Func<CancellationToken, Task<Path?>>? known,
        Func<CancellationToken, Task<Path?>>? discover,
        Func<Path, bool> eligible,
        CancellationToken race, CancellationToken session,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(race, session);
        var pending = new List<Task<Path?>>(2);
        Task? timer = null;
        Path? winner = null;
        ExceptionDispatchInfo? rejection = null;
        try
        {
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                if (known is not null)
                {
                    pending.Add(known(stop.Token));
                    if (discover is not null && !pending[0].IsCompleted)
                    {
                        delay ??= Task.Delay;
                        timer = delay(TimeSpan.FromMilliseconds(100), stop.Token);
                        await Task.WhenAny(pending[0], timer);
                    }
                }

                while (true)
                {
                    // A timer wake-up can coincide with a verified connection.
                    // Observe completed work before starting discovery.
                    int index = pending.FindIndex(task => task.IsCompleted);
                    if (index >= 0)
                    {
                        var completed = pending[index];
                        pending.RemoveAt(index);
                        winner = await Observe(completed);
                        if (winner is null) continue;
                        if (eligible(winner)) break;
                        winner.Dispose();
                        winner = null;
                        continue;
                    }
                    if (stop.IsCancellationRequested) break;
                    if (discover is not null)
                    {
                        pending.Add(discover(stop.Token));
                        discover = null;
                    }
                    if (pending.Count == 0) break;
                    await Task.WhenAny(pending);
                }
            }
            finally
            {
                await stop.CancelAsync();
                if (timer is not null) await timer.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                // Even a cancelled dial may finish successfully during cleanup.
                foreach (var task in pending)
                {
                    await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (task.IsCompletedSuccessfully) task.Result?.Dispose();
                    else if (task.Exception?.InnerException is AuthenticationException error)
                        rejection ??= ExceptionDispatchInfo.Capture(error);
                }
            }

            session.ThrowIfCancellationRequested();
            if (winner is null || !eligible(winner))
            {
                rejection?.Throw();
                race.ThrowIfCancellationRequested();
                return null;
            }
            race.ThrowIfCancellationRequested();
            var result = winner;
            winner = null;
            return result;
        }
        finally { winner?.Dispose(); }

        async Task<Path?> Observe(Task<Path?> task)
        {
            try { return await task; }
            catch (AuthenticationException error) { rejection ??= ExceptionDispatchInfo.Capture(error); }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
            return null;
        }
    }
}
