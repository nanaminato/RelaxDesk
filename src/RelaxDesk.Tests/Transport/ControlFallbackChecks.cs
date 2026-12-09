using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Transport;

internal static class ControlFallbackChecks
{
    public static async Task Run()
    {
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

    private sealed class LostWriteReceipt(Stream inner) : Stream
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