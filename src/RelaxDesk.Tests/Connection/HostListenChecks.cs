using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core;

static class HostListenChecks
{
    public static async Task Run()
    {
        if (!HostListenAddress.TryParse("0.0.0.0", out var all) || !all.Equals(IPAddress.Any) ||
            !HostListenAddress.TryParse("127.0.0.1", out var loopback) || !loopback.Equals(IPAddress.Loopback) ||
            !HostListenAddress.TryParse("::", out var allV6) || !allV6.Equals(IPAddress.IPv6Any) ||
            !HostListenAddress.TryParse("::1", out var ipv6) || !ipv6.Equals(IPAddress.IPv6Loopback))
            throw new InvalidOperationException("Valid listen addresses were rejected");

        foreach (string invalid in new[] { "", "0", "0.0", "[::]", "::ffff:0.0.0.0", "example.com" })
            if (HostListenAddress.TryParse(invalid, out _))
                throw new InvalidOperationException($"Invalid listen address accepted: {invalid}");

        await CheckConnection(all, IPAddress.Loopback);
        if (Socket.OSSupportsIPv6) await CheckConnection(allV6, IPAddress.IPv6Loopback);
        else Console.WriteLine("SKIP IPv6 loopback socket: IPv6 is unavailable on this OS");
    }

    static async Task CheckConnection(IPAddress wildcard, IPAddress target)
    {
        using var listener = new TcpListener(wildcard, 0);
        if (wildcard.Equals(IPAddress.IPv6Any)) listener.Server.DualMode = false;
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(target.ToString(), endpoint.Port, deadline.Token);
        using var accepted = await listener.AcceptTcpClientAsync(deadline.Token);
        if (!endpoint.Address.Equals(wildcard) ||
            !((IPEndPoint)accepted.Client.LocalEndPoint!).Address.Equals(target))
            throw new InvalidOperationException("Wildcard listener did not accept a concrete destination");
        Console.WriteLine($"PASS Host {target.AddressFamily} wildcard parsing and TCP loopback connection");
    }
}
