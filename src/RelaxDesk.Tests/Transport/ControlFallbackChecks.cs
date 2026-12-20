using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Transport;

internal static class ControlFallbackChecks
{
    public static async Task Run()
    {
        await ProactiveHandoff();
        await ProactiveHandoff(stallWrite: true);
        if (!new long[] { 1, 2, 3, long.MaxValue }.Select(n => QuicRecoveryProtocol.VideoRetryInterval(n).TotalSeconds)
            .SequenceEqual([4d, 7d, 15d, 15d])) throw new IOException("Direct video retry backoff changed");
        await ReplacementNotice("media-read");
        await ReplacementNotice("control-write");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var ct = budget.Token;
        var oldPath = await OpenPair(ct);
        var standby = await OpenPair(ct);
        using var viewerPrimary = oldPath.Viewer;
        using var hostPrimary = oldPath.Host;
        using var viewerStandby = standby.Viewer;
        using var hostStandby = standby.Host;
        using var interrupted = new LostWriteReceipt(viewerPrimary.GetStream());
        int released = 0;
        var host = new ControlFallbackChannel(hostPrimary.GetStream(), hostStandby.GetStream(), true, ct, () => released++);
        var viewer = new ControlFallbackChannel(interrupted, viewerStandby.GetStream(), false, ct);

        var oldRead = host.Read(ct);
        var first = new Packet("ping-v2", Sequence: 1);
        await viewer.Write(first, ct);
        if (await oldRead != first) throw new IOException("The ambiguous write did not reach the original channel");

        var nextRead = host.Read(ct);
        var returnRead = viewer.Read(ct);
        while (viewer.UsesPrimary && !returnRead.IsCompleted) await Task.Delay(10, ct);
        var second = new Packet("ping-v2", Sequence: 2);
        await viewer.Write(second, ct);
        if (await nextRead != second || released != 1)
            throw new IOException("The original packet was replayed or input was not released at the handoff");
        var reply = new Packet("pong-v2", Sequence: 2);
        await host.Write(reply, ct);
        if (await returnRead != reply || host.UsesPrimary || viewer.UsesPrimary)
            throw new IOException("The standby control path did not complete the round trip");
        Console.WriteLine("PASS ambiguous control write reached the old path once and was never replayed on the standby path");
        await DirectClosedBeforeOffer();
        await RecoveredControlPreservesOrderedInput();
        await RecoveredControlPreservesOrderedInput(initialQuic: true);
        await FallbackReplaysOnlyUnreceivedInput();
        DirectControlBackoff();
    }

    private static async Task ProactiveHandoff(bool stallWrite = false)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var ct = budget.Token;
        var primary = await OpenPair(ct);
        var standby = await OpenPair(ct);
        using var vp = primary.Viewer;
        using var hp = primary.Host;
        using var vs = standby.Viewer;
        using var hs = standby.Host;
        using var stalled = new LostWriteReceipt(vp.GetStream(), stall: true);
        var viewer = new ControlFallbackChannel(stallWrite ? stalled : vp.GetStream(), vs.GetStream(), false, ct);
        var host = new ControlFallbackChannel(hp.GetStream(), hs.GetStream(), true, ct);
        if (!stallWrite)
        {
            var transaction = viewer.Read(ct);
            var settings = new Packet(RelaxDesk.Core.Media.VideoSettingsProtocol.RequestKind, Sequence: 1);
            await viewer.Write(settings, ct);
            if (await host.Read(ct) != settings || viewer.RequestStandby())
                throw new IOException("Control switched before the pending generation was acknowledged");
            var ack = new Packet(RelaxDesk.Core.Media.VideoSettingsProtocol.StateKind, Sequence: 1);
            await host.Write(ack, ct);
            if (await transaction != ack) throw new IOException("Settings acknowledgement lost");
        }
        var read = viewer.Read(ct);
        if (stallWrite)
            await viewer.Write(new("ping-v2", Sequence: 2), ct);
        if ((!stallWrite && !viewer.RequestStandby()) || viewer.RequestStandby() || host.RequestStandby())
            throw new IOException("Expected a single viewer-initiated handoff");
        var ping = new Packet("ping-v2", Sequence: 3);
        var queued = viewer.Write(ping, ct);
        if (queued.IsCompleted) throw new IOException("Write bypassed pending control confirmation");
        var request = await host.Read(ct);
        await queued;
        if (request != ping || viewer.UsesPrimary || host.UsesPrimary || viewer.RequestStandby())
            throw new IOException("Queued packet was lost or delivered on the wrong transport");
        var pong = new Packet("pong-v2", Sequence: 3);
        await host.Write(pong, ct);
        if (await read != pong) throw new IOException("TLS control could not complete a round trip");
        Console.WriteLine("PASS video fallback moves control to standby without dropping queued commands");
    }

    private static async Task ReplacementNotice(string firstStage)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = budget.Token;
        var primary = await OpenPair(ct);
        var standby = await OpenPair(ct);
        using var vp = primary.Viewer;
        using var hp = primary.Host;
        using var vs = standby.Viewer;
        using var hs = standby.Host;
        using var lifetime = new CancellationTokenSource();
        var viewer = new ControlFallbackChannel(vp.GetStream(), vs.GetStream(), false, ct);
        var host = new ControlFallbackChannel(hp.GetStream(), hs.GetStream(), true, lifetime.Token);
        var pending = viewer.Read(ct);
        var receiving = host.Read(lifetime.Token);
        lifetime.Cancel();
        try { await receiving; throw new IOException("Host accepted input after cancellation"); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        var end = new Packet("session-ended-v2", Text: "host-ended", EndReason: SessionEndReason.ReplacedByViewer);
        var grace = ConnectionRecovery.AwaitTerminalNotice(pending, new("test", firstStage, 1, new EndOfStreamException()), ct);
        await Task.Delay(400, ct);
        if (grace.IsCompleted) throw new IOException("Viewer abandoned the pending replacement notice");
        var finish = host.TryEndOnStandby(end, ct);
        hp.Dispose();
        await grace;
        var received = await pending;
        vs.Dispose();
        if (!await finish) throw new IOException("No standby for replacement");
        if (received != end || !ConnectionRecovery.IsExplicitEnd(received) ||
            ConnectionRecovery.EvaluateTransportFailure(new RemoteSessionEndedException(received.EndReason), true, true, true).Retry)
            throw new IOException("Replacement must terminate without reconnecting");
        Console.WriteLine($"PASS replacement notice after {firstStage} EOF reaches viewer through standby before shutdown");
    }

    private static void DirectControlBackoff()
    {
        var intervals = Enumerable.Range(11, 5)
            .Select(attempt => QuicRecoveryProtocol.DirectControlRetryInterval(attempt, 10).TotalSeconds);
        if (!intervals.SequenceEqual([3d, 6d, 12d, 15d, 15d]) ||
            QuicRecoveryProtocol.DirectControlRetryInterval(2, 0) != TimeSpan.FromSeconds(15) ||
            QuicRecoveryProtocol.DirectControlRetryInterval(long.MaxValue, 1) != TimeSpan.FromSeconds(15) ||
            QuicRecoveryProtocol.DirectControlRetryInterval(15, 14) != TimeSpan.FromSeconds(3))
            throw new IOException("Direct control retry must back off to a fixed cap and reset after a verified recovery");
        Console.WriteLine("PASS direct control retry grows to a 15-second cap and resets after confirmed recovery");
    }

    private static async Task FallbackReplaysOnlyUnreceivedInput()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = budget.Token;
        var primary = await OpenPair(ct);
        var standby = await OpenPair(ct);
        using var viewerPrimary = primary.Viewer;
        using var hostPrimary = primary.Host;
        using var viewerStandby = standby.Viewer;
        using var hostStandby = standby.Host;
        using var interrupted = new LostWriteReceipt(viewerPrimary.GetStream());
        int releases = 0;
        var host = new ControlFallbackChannel(hostPrimary.GetStream(), hostStandby.GetStream(), true, ct,
            beforeHostCommit: () => releases++, preserveInput: true);
        var viewer = new ControlFallbackChannel(interrupted, viewerStandby.GetStream(), false, ct,
            afterCommit: () => releases++, preserveInput: true);
        var down = new Packet("input-v2", Sequence: 1);
        var up = new Packet("input-v2", Sequence: 2);
        var firstRead = host.Read(ct);
        await viewer.Write(down, ct);
        if (await firstRead != down)
            throw new IOException("The unacknowledged key down did not reach the Host");
        await viewer.Write(up, ct);
        var response = viewer.Read(ct);
        if (await host.Read(ct) != up || host.UsesPrimary || releases != 0)
            throw new IOException("Fallback duplicated the delivered key down, lost the key up or reset held input");
        var reply = new Packet("pong-v2", Sequence: 3);
        await host.Write(reply, ct);
        // The Host can receive the replayed key up before the Viewer publishes
        // its switch. Reading the reply synchronizes with that local commit.
        if (await response != reply || viewer.UsesPrimary || releases != 0)
            throw new IOException("Control did not stay available after fallback");
        var end = new Packet("session-ended-v2", Text: "host-ended", EndReason: SessionEndReason.ReplacedByViewer);
        var finish = host.TryEndOnStandby(end, ct);
        if (await viewer.Read(ct) != end) throw new IOException("Replacement on active standby was not terminal");
        viewerStandby.Dispose();
        if (!await finish) throw new IOException("Replacement failed after control fallback");
        Console.WriteLine("PASS confirmed input is not replayed and pending key release crosses the TCP fallback");
    }

    private static async Task RecoveredControlPreservesOrderedInput(bool initialQuic = false)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = budget.Token;
        var original = await OpenPair(ct);
        var recovered = await OpenPair(ct);
        using var viewerTcp = original.Viewer;
        using var hostTcp = original.Host;
        using var viewerPromoted = recovered.Viewer;
        using var hostPromoted = recovered.Host;
        int hostReleases = 0, viewerReleases = 0;
        var initial = await OpenPair(ct);
        using var initialViewer = initial.Viewer;
        using var initialHost = initial.Host;
        var viewer = new DirectControlMigration(viewerTcp.GetStream(), null, false, ct,
            initialChannel: initialQuic ? new(initialViewer.GetStream(), viewerTcp.GetStream(), false, ct, keepStandbyAlive: true) : null,
            pathChanged: () => viewerReleases++, preserveInputOnPromotion: true);
        var host = new DirectControlMigration(hostTcp.GetStream(), null, true, ct,
            initialChannel: initialQuic ? new(initialHost.GetStream(), hostTcp.GetStream(), true, ct, keepStandbyAlive: true) : null,
            releaseHostInput: () => hostReleases++, preserveInputOnPromotion: true);
        if (initialQuic)
        {
            var request = host.Read(ct);
            var response = viewer.Read(ct);
            if (viewer.CanStage || host.CanStage || !viewer.UsesDirect || !host.UsesDirect ||
                !viewer.ActiveChannel!.RequestStandby()) throw new IOException("Expected initial QUIC control");
            while (viewer.UsesDirect) await Task.Delay(5, ct);
            var probe = new Packet("ping-v2", Sequence: 8);
            await viewer.Write(probe, ct);
            if (await request != probe) throw new IOException("Initial fallback lost probe");
            await host.Write(probe, ct);
            if (await response != probe || !host.CanStage || !viewer.CanStage)
                throw new IOException("Initial control did not rearm");
        }
        Packet down = new("input-v2", Sequence: 1), up = new("input-v2", Sequence: 2);
        await viewer.Write(down, ct);
        if (await host.Read(ct) != down || host.UsesDirect || viewer.UsesDirect)
            throw new IOException("The key must go down before recovery on the original carrier");
        viewer.Stage(viewerPromoted.GetStream());
        host.Stage(hostPromoted.GetStream());
        var stillOnTcp = new Packet("ping-v2", Sequence: 1);
        await viewer.Write(stillOnTcp, ct);
        if (await host.Read(ct) != stillOnTcp || host.UsesDirect || viewer.UsesDirect)
            throw new IOException("A prepared control stream replaced TCP before the readiness barrier");
        var readUp = host.Read(ct);
        var readReply = viewer.Read(ct);
        await host.OfferAfterFirstFrame(ct);
        while (!viewer.UsesDirect) await Task.Delay(5, ct);
        await viewer.Write(up, ct);
        if (await readUp != up || !host.UsesDirect || hostReleases != 0 || viewerReleases != 0)
            throw new IOException("Control recovery reordered the key or triggered a synthetic release");
        var reply = new Packet("pong-v2", Sequence: 1);
        await host.Write(reply, ct);
        if (await readReply != reply) throw new IOException("No round trip on the recovered carrier");

        viewerPromoted.Dispose();
        hostPromoted.Dispose();
        var tcpRead = host.Read(ct);
        var tcpReply = viewer.Read(ct);
        while (viewer.UsesDirect) await Task.Delay(5, ct);
        var ping = new Packet("ping-v2", Sequence: 3);
        await viewer.Write(ping, ct);
        if (await tcpRead != ping) throw new IOException("Original TCP control did not resume");
        await host.Write(reply, ct);
        if (await tcpReply != reply || !host.CanStage || !viewer.CanStage)
            throw new IOException("Fallback did not rearm the same session");

        var nextPair = await OpenPair(ct);
        using var viewerNext = nextPair.Viewer;
        using var hostNext = nextPair.Host;
        viewer.Stage(viewerNext.GetStream());
        host.Stage(hostNext.GetStream());
        var nextRead = host.Read(ct);
        var nextReply = viewer.Read(ct);
        await host.OfferAfterFirstFrame(ct);
        while (!viewer.UsesDirect) await Task.Delay(5, ct);
        await viewer.Write(ping with { Sequence = 4 }, ct);
        if (await nextRead != ping with { Sequence = 4 } || !host.UsesDirect || hostReleases != 0 || viewerReleases != 0)
            throw new IOException("The same session could not commit a second reliable carrier");
        await host.Write(reply, ct);
        if (await nextReply != reply) throw new IOException("Second promotion did not carry the response");

        var ready = QuicRecoveryProtocol.Result(1, 1200, controlReady: true);
        if (QuicRecoveryProtocol.IsResult(ready, allowControl: false) ||
            QuicRecoveryProtocol.IsResult(ready with { Width = 0 }, allowControl: true) ||
            QuicRecoveryProtocol.ReadResult(ready, 1, 1200, allowControl: true) != 1200)
            throw new IOException("QUIC recovery control readiness must be negotiated with a bound video carrier");
        Console.WriteLine("PASS staged control recovery preserves a held key and gates the readiness marker on negotiation");
    }

    private static async Task DirectClosedBeforeOffer()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = budget.Token;
        var relayPair = await OpenPair(ct);
        var directPair = await OpenPair(ct);
        using var relayViewer = relayPair.Viewer;
        using var relayHost = relayPair.Host;
        using var directViewer = directPair.Viewer;
        using var directHost = directPair.Host;
        int releases = 0;
        var viewerTransitions = new List<bool>();
        var fellBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DirectControlMigration? viewer = null;
        viewer = new(relayViewer.GetStream(), directViewer.GetStream(), false, ct, pathChanged: () =>
        {
            bool isDirect = viewer!.UsesDirect;
            viewerTransitions.Add(isDirect);
            if (!isDirect) fellBack.TrySetResult();
        });
        var host = new DirectControlMigration(relayHost.GetStream(), directHost.GetStream(), true, ct,
            releaseHostInput: () => releases++);
        var before = new Packet("ping-v2", Sequence: 1);
        await viewer.Write(before, ct);
        if (await host.Read(ct) != before || host.UsesDirect || viewer.UsesDirect)
            throw new IOException("Relay did not carry control before the first-frame offer");

        // The direct stream had already been prepared, but dies before the Relay offer.
        directViewer.Dispose();
        directHost.Dispose();
        var input = host.Read(ct);
        var response = viewer.Read(ct);
        await host.OfferAfterFirstFrame(ct);
        await fellBack.Task.WaitAsync(ct);

        var after = new Packet("ping-v2", Sequence: 2);
        await viewer.Write(after, ct);
        if (await input != after || host.UsesDirect || viewer.UsesDirect ||
            !viewerTransitions.SequenceEqual([true, false]) || releases != 2)
            throw new IOException("Failed direct migration did not converge on the original Relay control path");
        var reply = new Packet("pong-v2", Sequence: 2);
        await host.Write(reply, ct);
        if (await response != reply) throw new IOException("Original Relay did not complete the round trip");
        Console.WriteLine("PASS a prepared direct control stream closed before the offer returns to the original Relay session");
    }

    private static async Task<(TcpClient Viewer, TcpClient Host)> OpenPair(CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var viewer = new TcpClient();
        try
        {
            await viewer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
            return (viewer, await listener.AcceptTcpClientAsync(ct));
        }
        catch { viewer.Dispose(); throw; }
    }

    private sealed class LostWriteReceipt(Stream inner, bool stall = false) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (stall) await Task.Delay(Timeout.Infinite, ct);
            await inner.WriteAsync(buffer, ct);
            throw new IOException("Injected failure after delivery");
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
