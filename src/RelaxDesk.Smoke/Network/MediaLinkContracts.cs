using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace RelaxDesk.Smoke.Network;

internal static class MediaLinkContracts
{
    public static async Task Run()
    {
        await Verify("B", 250_000, 60, .02);
        await Verify("C", 100_000, 100, .05);
    }

    private static async Task Verify(string profile, int rate, int delay, double loss)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var budget = new NetworkImpairmentRelay.SharedBudget(rate);
        await using var proxy = new NetworkImpairmentRelay(((IPEndPoint)listener.LocalEndpoint).Port, 1);
        await using var link = new MediaLink(budget, TimeSpan.FromMilliseconds(delay), loss);
        using var viewer = new TcpClient();
        await viewer.ConnectAsync(IPAddress.Loopback, proxy.Port, ct);
        using var host = await listener.AcceptTcpClientAsync(ct);
        link.Tcp = await proxy.Connected(0, ct);
        link.SetImpaired(true);

        using var source = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        sink.Client.ReceiveBufferSize = 1024 * 1024;
        var endpoint = link.RouteUdp((IPEndPoint)source.Client.LocalEndPoint!);
        var udp = link.SingleRelay;
        await sink.SendAsync(new byte[8], endpoint, ct);
        var request = await source.ReceiveAsync(ct);
        if (!endpoint.Equals(request.RemoteEndPoint)) throw new IOException("Bypassed relay");

        var timer = Stopwatch.StartNew();
        var payload = new byte[rate];
        await host.GetStream().WriteAsync(payload, ct);
        var drain = viewer.GetStream().ReadExactlyAsync(new byte[rate], ct);
        for (int i = 0; i < 100; ++i)
        {
            await source.SendAsync(payload.AsMemory(0, 1000), endpoint, ct);
            await Task.Delay(1, ct);
        }
        await drain;
        while (udp.ReceivedPackets < 100 || udp.DownstreamBytes < (100 - udp.Dropped) * 1000)
            await Task.Delay(10, ct);
        var elapsed = timer.Elapsed.TotalSeconds;
        for (int i = 0; i < 100 - udp.Dropped; ++i)
            if ((await sink.ReceiveAsync(ct)).Buffer.Length != 1000) throw new IOException("Packet size");
        Console.WriteLine(JsonSerializer.Serialize(new { networkProfile = profile, elapsed, evidence = link.Evidence() }));
        if (udp.Dropped is 0 or >= 100 || udp.DelayQueueDrops != 0 || udp.UpstreamBytes != 8 ||
            udp.DelayedPackets != 100 - udp.Dropped || udp.QueueMs < (delay - 2) * udp.DelayedPackets ||
            udp.ChargedBytes != udp.DownstreamBytes || link.Tcp.ChargedBytes != rate ||
            budget.ChargedBytes != rate + udp.ChargedBytes || budget.WaitMs <= 0 ||
            elapsed < budget.ChargedBytes / (double)rate - .05)
            throw new IOException("Impairment not applied");
        link.SetImpaired(false);
        long charged = budget.ChargedBytes;
        await host.GetStream().WriteAsync(payload, ct);
        await viewer.GetStream().ReadExactlyAsync(payload, ct);
        await source.SendAsync(new byte[8], endpoint, ct);
        if ((await sink.ReceiveAsync(ct)).Buffer.Length != 8 || budget.ChargedBytes != charged)
            throw new IOException("Budget remained active after recovery");
    }
}
