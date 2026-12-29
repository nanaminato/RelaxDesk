using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using RelaxDesk.Core.Transport;
using Path = RelaxDesk.Core.Transport.PinnedControlCandidates.Path;

namespace RelaxDesk.Tests.Transport;

static partial class LoopbackRelayChecks
{
    private sealed class TrackedStream : MemoryStream
    {
        public int Releases;
        public readonly Path Path;
        public TrackedStream() => Path = new(new SslStream(this), IPAddress.Loopback, 48200, new("127.0.0.1", 48200));
        protected override void Dispose(bool disposing)
        {
            if (disposing) Interlocked.Increment(ref Releases);
            base.Dispose(disposing);
        }
    }

    // Inline completions make time advance only at the test's explicit boundaries.
    private sealed class RaceClock
    {
        private readonly List<(int At, TaskCompletionSource Signal)> _alarms = [];
        public int Now { get; private set; }

        public Task Delay(TimeSpan duration, CancellationToken token)
        {
            var signal = new TaskCompletionSource();
            _alarms.Add((Now + (int)duration.TotalMilliseconds, signal));
            token.Register(() => signal.TrySetCanceled(token));
            return signal.Task;
        }

        public void Advance(int time)
        {
            Now = time;
            foreach (var alarm in _alarms.Where(a => a.At <= time).ToArray())
            {
                _alarms.Remove(alarm);
                alarm.Signal.TrySetResult();
            }
        }
    }

    private static async Task CheckDiscovery(Action<bool, string> check)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        foreach (var (knownMs, success, queryAt, finish) in new[]
                 { (20, true, -1, 20), (0, false, 0, 130), (30, false, 30, 160),
                   (100, false, 100, 230), (900, false, 100, 230) })
        {
            var clock = new RaceClock();
            var verified = new TrackedStream();
            int queries = 0, relays = 0, started = -1;
            bool cancelled = false;
            async Task<Path?> Known(CancellationToken token)
            {
                try { await clock.Delay(TimeSpan.FromMilliseconds(knownMs), token); }
                catch (OperationCanceledException) { cancelled = true; throw; }
                return success ? verified.Path : null;
            }
            async Task<Path?> Live(CancellationToken token)
            {
                queries++;
                started = clock.Now;
                await clock.Delay(TimeSpan.FromMilliseconds(100), token);
                await clock.Delay(TimeSpan.FromMilliseconds(30), token);
                return verified.Path;
            }
            var race = ControlPathRace.Open(t => DirectCandidateRace.Open(knownMs == 0 ? null : Known,
                Live, _ => true, t, ct, clock.Delay), _ => { relays++; throw new IOException(); }, ct, clock.Delay);
            foreach (int time in new[] { 20, 30, 100, 130, 160, 200, 230 }.Where(t => t <= finish)) clock.Advance(time);
            var outcome = await race.WaitAsync(ct);
            check(outcome.Direct == verified.Path && started == queryAt && queries == (success ? 0 : 1) &&
                relays == 0 && verified.Releases == 0 && cancelled == (knownMs == 900),
                $"Schedule failed known={knownMs} query={started} count={queries}");
            outcome.Direct!.Dispose();
            check(verified.Releases == 1, "Lost ownership after direct selection");
        }

        foreach (string mode in new[] { "live-first", "known-first", "denied", "invalidated", "cancelled", "both-ready" })
        {
            var known = new TrackedStream();
            var live = new TrackedStream();
            var first = new TaskCompletionSource<Path?>();
            var second = new TaskCompletionSource<Path?>();
            var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var user = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bool valid = true;
            int queries = 0;
            var race = DirectCandidateRace.Open(token =>
            {
                token.Register(() => closing.TrySetResult());
                return first.Task;
            }, token =>
            {
                queries++;
                token.Register(() => closing.TrySetResult());
                if (mode == "both-ready")
                {
                    first.SetResult(known.Path);
                    second.SetResult(live.Path);
                }
                return second.Task;
            }, _ => valid, user.Token, user.Token, (_, _) => Task.CompletedTask);
            if (mode == "denied") { second.SetResult(null); first.SetResult(known.Path); }
            else if (mode != "both-ready")
            {
                bool liveFirst = mode != "known-first";
                if (liveFirst) second.SetResult(live.Path); else first.SetResult(known.Path);
                await closing.Task.WaitAsync(ct);
                if (mode == "invalidated") valid = false;
                if (mode == "cancelled") await user.CancelAsync();
                if (liveFirst) first.SetResult(known.Path); else second.SetResult(live.Path);
            }
            Path? selected = null;
            bool cancelled = false;
            try { selected = await race.WaitAsync(ct); }
            catch (OperationCanceledException) when (user.IsCancellationRequested && !ct.IsCancellationRequested) { cancelled = true; }
            check(queries == 1 && cancelled == (mode == "cancelled") &&
                (selected is null) == (mode is "cancelled" or "invalidated") &&
                (selected != known.Path || known.Releases == 0) && (selected != live.Path || live.Releases == 0),
                $"Bad handoff {mode}");
            selected?.Dispose();
            if (mode == "denied") live.Path.Dispose(); // never supplied to the race
            check(known.Releases == 1 && live.Releases == 1, $"Leaked duplicate or late path {mode}");
        }

        foreach (string mode in new[] { "trusted", "empty", "rejected", "relay", "hung", "late" })
        {
            var clock = new RaceClock();
            var direct = new TrackedStream();
            var relay = new TrackedStream();
            var cancelledAt = new TaskCompletionSource<int>();
            var release = new TaskCompletionSource();
            bool rejected = false;
            bool auth = mode is not ("hung" or "late");
            async Task<Path?> Live(CancellationToken token)
            {
                if (mode == "trusted") return direct.Path;
                if (mode == "empty") throw new IOException();
                if (mode == "rejected") throw new AuthenticationException();
                using var callback = token.Register(() => cancelledAt.TrySetResult(clock.Now));
                await release.Task;
                if (mode == "late") return direct.Path;
                token.ThrowIfCancellationRequested();
                return null;
            }
            var race = ControlPathRace.Open(t => DirectCandidateRace.Open(
                auth ? _ => Task.FromException<Path?>(new AuthenticationException()) : null,
                Live, _ => true, t, ct, clock.Delay), async token =>
                {
                    await clock.Delay(TimeSpan.FromMilliseconds(50), token);
                    return relay.Path.Stream;
                }, ct, clock.Delay);
            if (mode is "relay" or "hung" or "late")
            {
                clock.Advance(550);
                clock.Advance(600);
                check(!cancelledAt.Task.IsCompleted, "Relay skipped direct preference");
                clock.Advance(640);
                check(await cancelledAt.Task.WaitAsync(ct) == 640 && !race.IsCompleted, "Lost query cleanup");
                release.SetResult();
            }
            try
            {
                var selection = await race.WaitAsync(ct);
                check(mode == "trusted" ? selection.Direct == direct.Path : selection.Relay == relay.Path.Stream, "Wrong winner");
                selection.Direct?.Dispose();
                selection.Relay?.Dispose();
            }
            catch (AuthenticationException) { rejected = true; }
            check(rejected == (auth && mode != "trusted"), $"Lost endpoint authentication failure {mode}");
            if (mode is not ("trusted" or "late")) direct.Path.Dispose();
            if (mode is "trusted" or "empty" or "rejected") relay.Path.Dispose();
            check(relay.Releases == 1 && direct.Releases == 1, $"Leak on Relay cleanup {mode}");
        }

        // All three sockets finish before the same continuation resumes.
        var batchA = new TrackedStream();
        var batchB = new TrackedStream();
        var provisional = new TrackedStream();
        var releaseBoth = new TaskCompletionSource<Path?>();
        var racing = ControlPathRace.Open(t => DirectCandidateRace.Open(
            _ => releaseBoth.Task, async _ => { await releaseBoth.Task; return batchB.Path; },
            _ => true, t, ct, (_, _) => Task.CompletedTask),
            _ => { releaseBoth.SetResult(batchA.Path); return Task.FromResult(provisional.Path.Stream); },
            ct, (_, token) => Task.CompletedTask);
        var chosen = await racing.WaitAsync(ct);
        check(batchA.Releases + batchB.Releases + provisional.Releases == 2, "Triple race lost ownership");
        chosen.Direct?.Dispose();
        chosen.Relay?.Dispose();
        check(batchA.Releases == 1 && batchB.Releases == 1 && provisional.Releases == 1, "Triple race leak");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        long worst = 0;
        for (int i = 0; i < 100; i++)
        {
            using var socket = new TcpClient();
            await socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
            using var peer = await listener.AcceptTcpClientAsync(ct);
            var path = new Path(new SslStream(socket.GetStream()), IPAddress.Loopback, 48200, new("127.0.0.1", 48200));
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var finish = new TaskCompletionSource<Path?>();
            var task = DirectCandidateRace.Open(_ => finish.Task, null, _ => true, cancel.Token, ct);
            long start = Stopwatch.GetTimestamp();
            if (i % 2 == 0) cancel.Cancel();
            finish.SetResult(path);
            try { (await task.WaitAsync(ct))!.Dispose(); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested && !ct.IsCancellationRequested) { }
            if (i % 2 == 0) worst = Math.Max(worst, Stopwatch.GetTimestamp() - start);
            check(!path.Stream.CanRead && await peer.GetStream().ReadAsync(new byte[1], ct) == 0, "Socket remained open");
        }
        Console.WriteLine($"PASS discovery scheduling, ownership and authentication, 100 socket cycles cancel_max_ms={1000d * worst / Stopwatch.Frequency:F3}");
    }
}
