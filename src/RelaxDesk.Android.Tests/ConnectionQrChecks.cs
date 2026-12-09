using System.Net;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;

internal static class ConnectionQrChecks
{
    public static void Run()
    {
        int checks = 0;
        void Check(bool result, string message)
        {
            if (!result) throw new InvalidOperationException(message);
            checks++;
        }

        string[] local = ["192.168.1.2", "10.1.0.4", "fd00::1", "2001:db8::1", "fe80::1%9",
            "127.0.0.1", "0.0.0.0", "ff02::1", "192.168.1.2"];
        string[] ipv4 = ConnectionQr.DirectAddresses(IPAddress.Any, local);
        string[] ipv6 = ConnectionQr.DirectAddresses(IPAddress.IPv6Any, local);
        Check(ipv4.SequenceEqual(["192.168.1.2", "10.1.0.4"]), "IPv4 wildcard includes only distinct portable IPv4 addresses");
        Check(ipv6.SequenceEqual(["fd00::1", "2001:db8::1"]), "IPv6 wildcard excludes scoped and multicast addresses");
        Check(ConnectionQr.DirectAddresses(IPAddress.Parse("10.1.0.4"), local).SequenceEqual(["10.1.0.4"]),
            "A specific listener publishes only its own address");
        Check(ConnectionQr.DirectAddresses(IPAddress.Loopback, local).Length == 0, "Loopback cannot be shared by QR");
        Check(ConnectionQr.DirectAddresses(IPAddress.Any, Enumerable.Range(1, 30).Select(i => $"10.0.0.{i}")).Length == 24,
            "Wildcard addresses fit the bounded QR payload");

        var server = new DeviceDirectorySettings(new Uri("https://relay.example"),
            Guid.Parse("1dfb08dd-8218-4f5a-9d05-459ef40e3913"), new string('a', 64));
        string code = new ConnectionQr(48200, ipv6, new(server, "123456789")).Encode();
        var decoded = ConnectionQr.Parse(code);
        Check(decoded?.Port == 48200 && decoded.Addresses.SequenceEqual(ipv6) &&
            decoded.Relay?.DeviceId == "123456789" && decoded.Relay.Server.ServerId == server.ServerId &&
            decoded.Relay.Server.Origin == server.Origin, "Connection QR round-trips addresses, port and relay");
        Check(decoded?.Relay?.Server.CertificateSha256 is null && !code.Contains(new string('a', 64)),
            "QR cannot grant certificate trust");
        Check(ConnectionQr.Parse(new ConnectionQr(48200, [], new(server, "123456789")).Encode())?.Addresses.Count == 0,
            "Relay-only QR is valid");
        Check(ConnectionQr.Parse("https://relay.example") is null, "Ordinary URLs are not connection QR codes");
        Check(ConnectionQr.Parse(code.Replace("connect:1:", "connect:2:")) is null, "Unsupported version is rejected");
        Check(ConnectionQr.Parse(code.Replace("48200", "0")) is null, "Invalid ports are rejected");
        Check(ConnectionQr.Parse(code.Replace("https:", "http:")) is null, "Insecure relay URL is rejected");
        Check(ConnectionQr.Parse(code.Replace("123456789", "123")) is null, "Invalid relay ID is rejected");
        Check(ConnectionQr.Parse(code.Replace("fd00::1", "fe80::1%9")) is null, "Only portable IPs may be selected");
        Check(ConnectionQr.Parse(code + new string(' ', 1800)) is null, "Oversized codes are rejected");
        Check(ConnectionQr.Parse(code.Replace("fd00::1", "\\uD800")) is null, "Malformed Unicode is rejected");
        Console.WriteLine($"Connection QR contracts: {checks}");
    }
}
