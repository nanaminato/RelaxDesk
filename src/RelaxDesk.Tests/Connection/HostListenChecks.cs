using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Connection;

static class HostListenChecks
{
    public static async Task Run()
    {
        if (!HostListenAddress.TryParse("0.0.0.0", out var all) || !all.Equals(IPAddress.Any) ||
            !HostListenAddress.TryParse("127.0.0.1", out var loopback) || !loopback.Equals(IPAddress.Loopback) ||
            !HostListenAddress.TryParse("::ffff:127.0.0.1", out var mapped) || !mapped.Equals(IPAddress.Loopback) ||
            !HostListenAddress.TryParse("::", out var allV6) || !allV6.Equals(IPAddress.IPv6Any) ||
            !HostListenAddress.TryParse("::1", out var ipv6) || !ipv6.Equals(IPAddress.IPv6Loopback))
            throw new InvalidOperationException("Valid listen addresses were rejected");

        foreach (string invalid in new[] { "", "0", "0.0", "[::]", "::ffff:0.0.0.0", "example.com" })
            if (HostListenAddress.TryParse(invalid, out _))
                throw new InvalidOperationException($"Invalid listen address accepted: {invalid}");

        await CheckConnection(all, IPAddress.Loopback);
        if (Socket.OSSupportsIPv6) await CheckConnection(allV6, IPAddress.IPv6Loopback);
        else Console.WriteLine("SKIP IPv6 loopback socket: IPv6 is unavailable on this OS");
        await CheckAutomatic();
        CheckFallback();
        CheckCandidateGeneration();
    }

    private static void CheckFallback()
    {
        var attempts = new List<(IPAddress Address, int Port, bool DualMode)>();
        var listeners = HostListenAddress.StartListeners(IPAddress.IPv6Any, 0, automatic: true, backlog: 4,
            supportsIPv6: true, Create);
        try
        {
            int port = ((IPEndPoint)listeners.Single().LocalEndpoint).Port;
            if (!attempts.SequenceEqual([(IPAddress.IPv6Any, 0, true), (IPAddress.Any, 0, false), (IPAddress.IPv6Any, port, false)]))
                throw new InvalidOperationException("Automatic listener did not fall back on the same port");
            Console.WriteLine("PASS unsupported dual-stack and IPv6-only sockets fall back to IPv4");
        }
        finally
        {
            foreach (var listener in listeners) listener.Dispose();
        }

        TcpListener Create(IPAddress target, int port, bool dualMode)
        {
            attempts.Add((target, port, dualMode));
            if (target.AddressFamily == AddressFamily.InterNetworkV6)
                throw new SocketException((int)SocketError.AddressFamilyNotSupported);
            return HostListenAddress.CreateListener(target, port, dualMode);
        }
    }

    private static async Task CheckConnection(IPAddress wildcard, IPAddress target)
    {
        using var listener = HostListenAddress.StartListeners(wildcard, 0, automatic: false, backlog: 4).Single();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        if (wildcard.Equals(IPAddress.IPv6Any) && listener.Server.DualMode)
            throw new InvalidOperationException("Explicit IPv6 wildcard accepted IPv4");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(target.ToString(), endpoint.Port, deadline.Token);
        using var accepted = await listener.AcceptTcpClientAsync(deadline.Token);
        if (!endpoint.Address.Equals(wildcard) ||
            !((IPEndPoint)accepted.Client.LocalEndPoint!).Address.Equals(target))
            throw new InvalidOperationException("Wildcard listener did not accept a concrete destination");
        Console.WriteLine($"PASS Host {target.AddressFamily} wildcard parsing and TCP loopback connection");
    }

    private static async Task CheckAutomatic()
    {
        if (!HostListenAddress.TryParseSelection("auto", out var address, out bool automatic) || !automatic)
            throw new InvalidOperationException("Automatic listening selection was rejected");
        var listeners = HostListenAddress.StartListeners(address, 0, automatic, backlog: 4);
        try
        {
            int port = ((IPEndPoint)listeners[0].LocalEndpoint).Port;
            if (listeners.Any(listener => ((IPEndPoint)listener.LocalEndpoint).Port != port))
                throw new InvalidOperationException("Automatic listeners must share a port");
            await CheckFamily(IPAddress.Loopback);
            if (Socket.OSSupportsIPv6 && listeners.Any(listener => listener.Server.AddressFamily == AddressFamily.InterNetworkV6))
                await CheckFamily(IPAddress.IPv6Loopback);
            else Console.WriteLine("SKIP automatic IPv6 socket: IPv6 listener is unavailable");
            Console.WriteLine("PASS automatic Host listener and IPv4-mapped peer normalization");

            async Task CheckFamily(IPAddress target)
            {
                var listener = listeners.SingleOrDefault(item => item.Server.AddressFamily == target.AddressFamily)
                               ?? listeners.Single();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var client = new TcpClient(target.AddressFamily);
                await client.ConnectAsync(target, port, deadline.Token);
                using var accepted = await listener.AcceptTcpClientAsync(deadline.Token);
                if (!HostListenAddress.Normalize(((IPEndPoint)accepted.Client.LocalEndPoint!).Address).Equals(target) ||
                    AdmissionRateLimits.AddressKey(((IPEndPoint)accepted.Client.RemoteEndPoint!).Address) != AdmissionRateLimits.AddressKey(target))
                    throw new InvalidOperationException("Automatic listener broke destination or peer identity");
            }
        }
        finally
        {
            foreach (var listener in listeners) listener.Dispose();
        }
    }

    private static void CheckCandidateGeneration()
    {
        var loopback = NetworkInterface.GetAllNetworkInterfaces()
            .First(network => network.NetworkInterfaceType == NetworkInterfaceType.Loopback &&
                              network.OperationalStatus == OperationalStatus.Up);
        var loopbackAddresses = LocalCandidateAddresses.Gather([loopback]);
        if (loopbackAddresses.Length == 0 || !LocalCandidateAddresses.Gather([new VanishedAdapter(), loopback]).SequenceEqual(loopbackAddresses))
            throw new InvalidOperationException("A vanished adapter suppressed addresses from a working interface");
        var clock = new Clock();
        IPAddress oldAddress = IPAddress.Parse("10.1.0.2");
        IPAddress newAddress = IPAddress.Parse("fd00::2");
        IPAddress address = oldAddress;
        var candidates = new LocalCandidateAddresses(clock, () => [address]);
        var initial = candidates.Read();
        address = newAddress;
        if (!candidates.Read().Addresses.SequenceEqual([oldAddress]))
            throw new InvalidOperationException("Candidate snapshot was not reused");
        candidates.Invalidate();
        clock.Now += 250;
        candidates.Invalidate();
        if (!candidates.Read().Addresses.SequenceEqual([newAddress]) || candidates.Read().Generation != initial.Generation)
            throw new InvalidOperationException("A pending network change served a stale snapshot or advanced the generation early");
        clock.Now += 500;
        var updated = candidates.Read();
        if (updated.Generation != initial.Generation + 1 || !updated.Addresses.SequenceEqual([newAddress]))
            throw new InvalidOperationException("Network changes were not coalesced");
        address = oldAddress;
        clock.Now += 30_000;
        if (!candidates.Read().Addresses.SequenceEqual([oldAddress]))
            throw new InvalidOperationException("Candidate snapshot did not expire");
        if (DirectTcpCandidates.Classify(newAddress) != DirectTcpCandidates.AddressScope.Private ||
            DirectTcpCandidates.Classify(IPAddress.Parse("::ffff:100.64.0.2")) != DirectTcpCandidates.AddressScope.Shared ||
            DirectTcpCandidates.Classify(IPAddress.Parse("2001:db8::2")) != DirectTcpCandidates.AddressScope.Global)
            throw new InvalidOperationException("Candidate network scope was misclassified");
        Console.WriteLine("PASS candidate scope, network generation, snapshot expiration and vanished adapter isolation");
        var cache = new ApprovedDirectPathCache(clock);
        var profile = Guid.NewGuid();
        string pin = new('A', 64);
        var endpoint = new IPEndPoint(oldAddress, 48200);
        cache.ObserveNetwork(100);
        var (generation, _) = cache.Read(profile, pin);
        cache.Remember(profile, pin, endpoint, generation);
        if (cache.Read(profile, pin).Endpoint?.Port != endpoint.Port ||
            cache.Read(profile, new string('B', 64)).Endpoint is not null ||
            cache.Read(Guid.NewGuid(), pin).Endpoint is not null)
            throw new InvalidOperationException("Cached candidates crossed an identity boundary");
        cache.LoseNetwork(99);
        if (cache.Read(profile, pin).Endpoint is null) throw new InvalidOperationException("An unrelated route loss invalidated the cache");
        clock.Now += 300_000;
        if (cache.Read(profile, pin).Endpoint is not null) throw new InvalidOperationException("Expired path remained cached");
        cache.Remember(profile, pin, endpoint, generation);
        cache.ObserveNetwork(101);
        long oldGeneration = generation;
        cache.Remember(profile, pin, endpoint, generation);
        if (cache.Read(profile, pin).Endpoint is not null || cache.IsCurrent(generation))
            throw new InvalidOperationException("A stale probe repopulated the cache after a network change");
        generation = cache.Read(profile, pin).Generation;
        cache.Remember(profile, pin, new(IPAddress.Loopback, endpoint.Port), generation);
        if (cache.Read(profile, pin).Endpoint is not null) throw new InvalidOperationException("A non-advertisable path was cached");
        cache.Remember(profile, pin, endpoint, generation);
        var oldHint = new ConnectionEndpoint(oldAddress.ToString(), endpoint.Port);
        cache.ForgetRejected(profile, pin, oldHint, oldGeneration);
        if (cache.Find(profile, pin) != oldHint || !cache.IsCurrent(generation))
            throw new InvalidOperationException("An old network's rejected probe removed a newly verified hint");
        var replacement = new IPEndPoint(newAddress, endpoint.Port);
        var replacementHint = new ConnectionEndpoint(newAddress.ToString(), endpoint.Port);
        cache.Remember(profile, pin, replacement, generation);
        cache.ForgetRejected(profile, pin, oldHint, generation);
        cache.ForgetRejected(profile, new string('B', 64), replacementHint, generation);
        if (cache.Find(profile, pin) != replacementHint || !cache.IsCurrent(generation))
            throw new InvalidOperationException("An unrelated rejection removed the current verified hint");
        var rejectedLifetime = cache.GenerationEnd(generation);
        long replacementGeneration = cache.ForgetRejected(profile, pin, replacementHint, generation);
        if (!rejectedLifetime.IsCancellationRequested || cache.GenerationEnd(replacementGeneration).IsCancellationRequested)
            throw new InvalidOperationException("Rejected hint did not isolate the replacement's probe lifetime");
        cache.Remember(profile, pin, replacement, generation);
        if (cache.Find(profile, pin) is not null || cache.IsCurrent(generation))
            throw new InvalidOperationException("The currently rejected hint was retained or repopulated by an in-flight probe");
        generation = cache.Read(profile, pin).Generation;
        if (replacementGeneration != generation)
            throw new InvalidOperationException("Verified replacement lost its cache generation");
        cache.Remember(profile, pin, endpoint, generation);
        cache.Forget(profile);
        cache.Remember(profile, pin, endpoint, generation);
        if (cache.Read(profile, pin).Endpoint is not null) throw new InvalidOperationException("A revoked profile repopulated the cache");
        generation = cache.Read(profile, pin).Generation;
        cache.ObserveLink(101, ["192.0.2.10/24", "2001:db8::10/64"]);
        cache.Remember(profile, pin, endpoint, generation);
        cache.ObserveLink(100, ["192.0.2.99/24"]);
        cache.ObserveLink(101, ["2001:db8::10/64", "192.0.2.10/24"]);
        if (cache.Find(profile, pin) != oldHint || !cache.IsCurrent(generation))
            throw new InvalidOperationException("Unchanged active link addresses invalidated the cache");
        cache.ObserveLink(101, ["192.0.2.11/24", "2001:db8::10/64"]);
        cache.Remember(profile, pin, endpoint, generation);
        if (cache.Find(profile, pin) is not null || cache.IsCurrent(generation))
            throw new InvalidOperationException("A changed active link address retained a hint from the old generation");
        cache.ObserveLink(101, ["192.0.2.11/24", "2001:db8::10/64", "default:0.0.0.0/0:192.0.2.1"]);
        generation = cache.Read(profile, pin).Generation;
        cache.Remember(profile, pin, endpoint, generation);
        cache.ObserveLink(101, ["192.0.2.11/24", "2001:db8::10/64", "default:0.0.0.0/0:192.0.2.2"]);
        if (cache.Find(profile, pin) is not null || cache.IsCurrent(generation))
            throw new InvalidOperationException("A changed default gateway retained an old direct hint");
        Console.WriteLine("PASS approved path cache pin, expiry, network generation and revocation");
    }

    private sealed class VanishedAdapter : NetworkInterface
    {
        public override OperationalStatus OperationalStatus => OperationalStatus.Up;
        public override IPInterfaceProperties GetIPProperties() => throw new NetworkInformationException();
    }

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }
}
