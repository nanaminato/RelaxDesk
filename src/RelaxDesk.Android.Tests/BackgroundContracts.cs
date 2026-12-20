using RelaxDesk.Core.Transport;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Mobile.Media;

internal static class BackgroundContracts
{
    sealed class Sources : IUploadSources
    {
        public Task<UploadSource> Open(TransferJob job, CancellationToken token) =>
            Task.FromResult(new UploadSource(new MemoryStream([1, 2, 3])));
        public void Release(TransferJob job, bool releaseGrant) { }
    }

    public static async Task Run()
    {
        int count = 0;
        void Check(bool condition)
        {
            if (!condition) throw new InvalidOperationException($"Background contract {count + 1}");
            count++;
        }
        var slot = new SessionSlot<SessionLifetime>();
        int created = 0;
        var sessions = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() =>
            slot.Acquire(() => { Interlocked.Increment(ref created); return new(); }))));
        using var owner = sessions.First();
        Check(created == 1 && sessions.All(s => s.SessionId == owner.SessionId));
        long generation = owner.Advance();
        using var attempt = owner.Attempt();
        attempt.Cancel();
        Check(!owner.Token.IsCancellationRequested);
        using var next = owner.Attempt();
        Check(owner.Current(owner.Advance()) && !owner.Current(generation) && !next.IsCancellationRequested);
        owner.Stop();
        Check(next.IsCancellationRequested && slot.Release(owner));
        using var replacement = slot.Acquire(() => new());
        Check(!slot.Release(owner) && replacement == slot.Current);

        string dir = Directory.CreateTempSubdirectory("rd-upload-").FullName;
        try
        {
            var sources = new Sources();
            var jobs = new FileTransferManager(dir, sources);
            var a = jobs.Enqueue("host A", "content://fixture/1", "a.bin");
            var b = jobs.Enqueue("host B", "content://fixture/2", "b.bin");
            var c = jobs.Enqueue("host A", "content://fixture/3", "c.bin");
            jobs.Pause(a);
            jobs.Cancel(b);
            jobs.Cancel(b);
            var restored = new FileTransferManager(dir, sources);
            Check(restored.Snapshot().Single(j => j.Id == a) is { State: TransferState.Paused, Reason: "user" });
            Check(restored.Snapshot().Single(j => j.Id == b).State == TransferState.Cancelled);
            Check(restored.Snapshot().Single(j => j.Id == c).Reason == "restart");
            restored.Resume(b);
            Check(restored.Snapshot().Single(j => j.Id == b).State == TransferState.Cancelled);
            restored.Resume(c);
            using var session = new CancellationTokenSource();
            await using var files = new FileTransferClient(new MemoryStream(), session.Token);
            restored.Attach("host B", files);
            await Task.Delay(20);
            Check(restored.Snapshot().Single(j => j.Id == c).State == TransferState.Queued);
            Check(restored.Snapshot().Single(j => j.Id == a).State == TransferState.Paused);
            try { await files.QueryUpload(a, "", session.Token); Check(false); }
            catch (TransferRejectedException e) { Check(e.Code == "resume-unavailable"); }
        }
        finally { Directory.Delete(dir, true); }

        var qos = new BandwidthCoordinator(65536);
        List<int> order = [];
        Task Mark(int number) { lock (order) order.Add(number); return Task.CompletedTask; }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var first = qos.Send(SendPriority.File, 8192, () => Mark(3), timeout.Token);
        using var cancel = new CancellationTokenSource();
        var cancelled = qos.Send(SendPriority.File, 8192, () => Mark(-1), cancel.Token);
        var last = qos.Send(SendPriority.File, 8192, () => Mark(4), timeout.Token);
        cancel.Cancel();
        try { await cancelled; Check(false); } catch (OperationCanceledException) { Check(true); }
        await qos.Send(SendPriority.Control, 0, () => Mark(1), timeout.Token);
        await qos.Send(SendPriority.Media, 1024, () => Mark(2), timeout.Token);
        await Task.WhenAll(first, last);
        Check(order.SequenceEqual([1, 2, 3, 4]) && qos.Snapshot.Waiting == 0);
        qos.ObserveControl(1, 0, 10);
        Check(qos.TcpProbeDelay == TimeSpan.FromMilliseconds(35));
        qos.SetPath(false, true, true);
        Check(qos.TcpProbeDelay == null);
        qos.SetPath(true, false, false);
        var probes = new List<RelaxDesk.Core.Protocol.Packet>();
        await RelaxDesk.Mobile.ControlHeartbeat.ProbeOnce(8, TimeSpan.Zero, _ => false, probes.Add, timeout.Token);
        await RelaxDesk.Mobile.ControlHeartbeat.ProbeOnce(9, TimeSpan.Zero, _ => true, probes.Add, cancel.Token);
        Check(probes.Count == 0);
        await RelaxDesk.Mobile.ControlHeartbeat.ProbeOnce(10, TimeSpan.Zero, seq => seq == 10, probes.Add, timeout.Token);
        Check(probes.Single() == new RelaxDesk.Core.Protocol.Packet("ping-v2", -10));
        long before = qos.Snapshot.Budget;
        qos.ObserveControl(1, 0, 245);
        qos.ObserveControl(1, 0, 11);
        qos.ObserveControl(1, 0, 44);
        qos.ObserveControl(1, 0);
        Check(qos.Snapshot.Budget == before);
        qos.ObserveControl(1, 0, 45);
        Check(qos.Snapshot.Budget < before);
        qos = new BandwidthCoordinator(65536);
        qos.ObserveControl(15, 5, 90);
        Check(qos.Snapshot.Budget < before);
        qos = new BandwidthCoordinator();
        qos.SetPath(true, true, true);
        qos.ObserveControl(0, 0, 30);
        await qos.Send(SendPriority.File, 1024, () => Mark(5), timeout.Token);
        before = qos.Snapshot.Budget;
        qos.ObserveControl(0, 0, 80);
        qos.ObserveControl(0, 0, 70);
        Check(qos.Snapshot.Budget == before);
        qos.ObserveControl(0, 0, 90);
        Check(qos.Snapshot.Budget < before);
        Console.WriteLine($"PASS {count} background ownership, journal, priority and cancellation checks");
    }
}
