using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Transport;

static class IceCandidateChecks
{
    private const string Credentials = "a=ice-ufrag:Test\r\na=ice-pwd:0123456789abcdefghijkl\r\n";

    public static void Run()
    {
        var relay = new Packet("approved-v2");
        Check(SessionClient.ValidateVideoRecovery(relay, true, true, 1, 1) == (true, true),
            "Relay TCP bootstrap must allow requested key-frame repair on the later ICE path");
        Check(SessionClient.ValidateVideoRecovery(relay, true, false, 1, 0) == (true, false), "ICE without repair");
        Check(SessionClient.ValidateVideoRecovery(relay with { QuicPort = 48201 }, false, true, 0, 1).Repair,
            "initial QUIC repair");
        Check(SessionClient.ValidateVideoRecovery(relay with { QuicRecovery = true }, false, true, 0, 1).Repair,
            "direct QUIC recovery repair");
        void Reject(Packet packet, bool ice, bool repair, int paths, int markers)
        {
            try { SessionClient.ValidateVideoRecovery(packet, ice, repair, paths, markers); }
            catch (AuthenticationException) { return; }
            throw new InvalidOperationException("Invalid recovery capability accepted");
        }
        Reject(relay, true, true, 0, 1);
        Reject(relay, false, true, 1, 1);
        Reject(relay, true, false, 1, 1);
        Reject(relay, true, true, 2, 1);
        Reject(relay, true, true, 1, 2);
        Reject(relay with { QuicRecovery = true }, true, true, 1, 1);
        Reject(relay with { QuicPort = 48201 }, true, true, 1, 1);
        Reject(relay with { IceVideo = true }, true, true, 1, 1);
        Console.WriteLine("PASS Relay bootstrap and ICE key-frame repair negotiation");
        const string primary = "stun.example";
        const string backups = "https://ignored.example, STUN.EXAMPLE, 192.0.2.8, 2001:db8::8, fourth.example, excluded.example";
        Check(LibjuiceIceVideoPath.SelectStunHost(primary, backups, 0) == primary &&
              LibjuiceIceVideoPath.SelectStunHost(primary, backups, 1) == "192.0.2.8" &&
              LibjuiceIceVideoPath.SelectStunHost(primary, backups, 2) == "2001:db8::8" &&
              LibjuiceIceVideoPath.SelectStunHost(primary, backups, 3) == "fourth.example" &&
              LibjuiceIceVideoPath.SelectStunHost(primary, backups, 4) == primary &&
              LibjuiceIceVideoPath.SelectStunHost(null, new string('a', 1025), 1) is null,
            "STUN retries must rotate through at most four unique configured nodes");

        string[] crowded = [.. Enumerable.Range(1, 27).Select(index =>
                $"a=candidate:h{index} 1 UDP {500 - index} 10.0.0.{index} 48210 typ host ext {new string('a', 130)}"),
            "a=candidate:v6 1 UDP 300 fd00::2 48210 typ host",
            "a=candidate:ref4 1 UDP 200 198.51.100.2 48210 typ srflx raddr 10.0.0.2 rport 48210",
            "a=candidate:ref6 1 UDP 100 2001:db8::2 48210 typ srflx raddr fd00::2 rport 48210"];
        string raw = Credentials + string.Join("\r\n", crowded) + "\r\n";
        string offer = IceVideoProtocol.FilterLocalDescription(raw) ??
                       throw new InvalidOperationException("A large native description could not be reduced");
        var lines = offer.Split("\r\n").Where(line => line.StartsWith("a=candidate:", StringComparison.Ordinal)).ToArray();
        Check(raw.Length >= 4096 && IceVideoProtocol.FilterDescription(raw) is null &&
              offer.Length < 4096 && IceVideoProtocol.FilterDescription(offer) == offer,
            "Native input allowance must not extend the on-wire description limit");
        Check(lines.Length == 24 && lines.Any(line => line.Contains("fd00::2 48210 typ host", StringComparison.Ordinal)) &&
              lines.Any(line => line.Contains("198.51.100.2 48210 typ srflx", StringComparison.Ordinal)) &&
              lines.Any(line => line.Contains("2001:db8::2 48210 typ srflx", StringComparison.Ordinal)),
            "A host candidate flood displaced another family or late reflexive candidates");
        Check(!offer.Contains(" raddr ", StringComparison.Ordinal) && !offer.Contains(" ext ", StringComparison.Ordinal),
            "Offer leaked unused related-address or extension fields");

        string? unique = IceVideoProtocol.FilterDescription(Credentials +
                                                            "a=candidate:low 1 UDP 10 ::ffff:10.0.0.2 48210 typ host\r\n" +
                                                            "a=candidate:high 1 UDP 20 10.0.0.2 48210 typ host\r\n" +
                                                            "a=candidate:scope 1 UDP 30 fd00::1%3 48210 typ host\r\n" +
                                                            "a=candidate:link 1 UDP 30 169.254.5.7 48210 typ host\r\n" +
                                                            "a=candidate:site 1 UDP 30 fec0::2 48210 typ host\r\n" +
                                                            "a=candidate:compatible 1 UDP 30 ::10.0.0.2 48210 typ host\r\n" +
                                                            "a=candidate:reflectedloop 1 UDP 30 ::1 48210 typ srflx\r\n" +
                                                            "a=candidate:reserved 1 UDP 30 0.1.2.3 48210 typ host\r\n");
        Check(unique == Credentials + "a=candidate:high 1 UDP 20 10.0.0.2 48210 typ host\r\na=end-of-candidates\r\n",
            "Duplicate endpoints, reserved or interface-scoped routes were accepted");
        foreach (var ip in new[] { "127.0.0.1", "127.0.0.2", "::1", "::ffff:127.0.0.1" })
        {
            string loopback = Credentials + $"a=candidate:l 1 UDP 10 {ip} 48210 typ host\r\n";
            Check(IceVideoProtocol.FilterDescription(loopback) is null &&
                  IceVideoProtocol.FilterLocalDescription(loopback) is null &&
                  IceVideoProtocol.FilterLoopbackProbe(loopback) is not null, "Loopback leaked outside the probe");
        }
        foreach (var ip in new[] { "fd00::1", "64:ff9b::c000:201" })
        {
            string description = Credentials + $"a=candidate:f 1 UDP 10 {ip} 48210 typ host\r\n";
            Check(IceVideoProtocol.ValidateRemote(description, AddressFamilyPreference.IPv4Only) is null &&
                  IceVideoProtocol.ValidateRemote(description, AddressFamilyPreference.IPv6Only) is not null &&
                  IceVideoProtocol.ParseSelected($"a=candidate:f 1 UDP 10 {ip} 48210 typ host")?.Diagnostic ==
                      "remote_family=v6 remote_type=host", "ULA or synthesized IPv6 address misclassified");
        }
        foreach (var preference in Enum.GetValues<AddressFamilyPreference>())
        {
            Check(AddressPreference.Parse(preference.WireName()) == preference, "Address preference wire value");
            var json = System.Text.Json.JsonSerializer.Serialize(preference);
            Check(json == $"\"{preference.WireName()}\"", "Noncanonical address preference");
        }
        Check(IceVideoProtocol.ValidateRemote(unique, AddressFamilyPreference.IPv6Only) is null, "IPv4 leaked through IPv6Only");
        Check(IceVideoProtocol.FilterLocalDescription(raw, AddressFamilyPreference.IPv6Only) is { } only &&
              !only.Contains("10.0.0.") && only.Contains("fd00::2"), "Filter before quota");
        Check(IceVideoProtocol.ParseSelected("a=candidate:x 1 UDP 22 ::ffff:192.0.2.2 33 typ prflx")?.Diagnostic ==
              "remote_family=v4 remote_type=prflx" && IceVideoProtocol.ParseSelected("broken") is null, "Selected peer evidence");
        string? diagnostic = null;
        using var path = new FixedCandidates(raw);
        var gathered = IceVideoProtocol.GatherRecoveryDescription(path, CancellationToken.None, message => diagnostic = message)
            .GetAwaiter().GetResult();
        Check(gathered == offer && diagnostic is not null && diagnostic.StartsWith(
                  "ice_gather result=ready host=22 srflx=2 ipv4=22 ipv6=2 elapsed_ms=", StringComparison.Ordinal) &&
              int.TryParse(diagnostic[(diagnostic.LastIndexOf('=') + 1)..], out _),
            "Recovery diagnostic must report only counts of filtered candidates and elapsed time");
        Console.WriteLine("PASS ICE candidate quota, native description cap, family and source balance, and recovery diagnostic privacy");
    }

    private const string HostDescription = Credentials + "a=candidate:h 1 UDP 10 192.0.2.1 48210 typ host\r\n";

    private sealed class ExchangePath(string? initial, bool complete, string? update = null, bool stall = false)
        : IIceVideoPath, IIceCandidateRefresh
    {
        internal int RefreshCalls, Nominations;
        public IPEndPoint LocalProxy => throw new NotSupportedException();
        public Task<string?> Gather(CancellationToken cancellation) => throw new NotSupportedException();
        public Task<IceCandidateSnapshot> GatherInitial(CancellationToken cancellation) =>
            Task.FromResult(new IceCandidateSnapshot(initial, complete));
        public async Task<string?> Refresh(CancellationToken cancellation)
        {
            RefreshCalls++;
            if (stall) await Task.Delay(Timeout.Infinite, cancellation);
            return update;
        }
        public Task<bool> Nominate(string description, CancellationToken cancellation)
        {
            Check(description == IceVideoProtocol.FilterDescription(HostDescription), "Unexpected offer at nomination");
            Nominations++;
            return Task.FromResult(true);
        }
        public void Dispose() { }
    }

    public static async Task CheckExchange()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        var left = client.GetStream();
        var right = peer.GetStream();
        async Task Verify(ExchangePath a, ExchangePath b, bool expected, int refreshA, int refreshB)
        {
            using (a)
            using (b)
            {
                var results = await Task.WhenAll(IceVideoProtocol.Exchange(left, a, ct, refresh: true),
                    IceVideoProtocol.Exchange(right, b, ct, refresh: true));
                Check(results.All(r => r == expected) && a.Nominations == (expected ? 1 : 0) &&
                      b.Nominations == a.Nominations && a.RefreshCalls == refreshA && b.RefreshCalls == refreshB,
                    "Description exchange was asymmetric");
                var choice = new Packet("quic-media-choice-v2", Width: 0);
                var selected = new Packet("quic-media-selected-v2", Width: 0);
                await Wire.Write(left, choice, ct);
                Check(await Wire.Read(right, ct, 2048) == choice, "Host consumed wrong frame after ICE");
                await Wire.Write(right, selected, ct);
                Check(await Wire.Read(left, ct, 2048) == selected, "Viewer consumed wrong frame after ICE");
            }
        }
        await Verify(new(null, true), new(HostDescription, true), false, 0, 0);
        await Verify(new(HostDescription, false, HostDescription), new(null, true), false, 1, 0);
        await Verify(new(HostDescription, true), new(null, false, HostDescription), true, 0, 1);
        await Verify(new(null, false), new(HostDescription, false), false, 1, 1);
        await Verify(new(HostDescription, false, stall: true), new(HostDescription, true), true, 1, 0);
        using var late = new ExchangePath(HostDescription, false, stall: true);
        var gathered = await IceVideoProtocol.GatherRecoveryDescription(late, ct);
        Check(gathered == IceVideoProtocol.FilterDescription(HostDescription) && late.RefreshCalls == 1,
            "Slow STUN discarded a usable initial host candidate");
        using var bad = new ExchangePath(HostDescription, true);
        var exchange = IceVideoProtocol.Exchange(left, bad, ct, refresh: true);
        var initial = await Wire.Read(right, ct, 8192);
        await Wire.Write(right, initial with { Text = "malformed" }, ct);
        try { await exchange; throw new IOException("Malformed description accepted as empty"); }
        catch (InvalidDataException) { }
        Check(bad.Nominations == 0, "Invalid description reached the agent");
        Console.WriteLine("PASS symmetric empty ICE, one-sided refresh, next media choice, late STUN and malformed SDP");
    }

    public static async Task Native()
    {
        LibjuiceIceVideoPath.RequireRuntime();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        await Task.WhenAll(Enum.GetValues<AddressFamilyPreference>().Select(async preference =>
        {
            var family = preference.PreferredFamily();
            string bind = family == System.Net.Sockets.AddressFamily.InterNetwork ? "127.0.0.1" : "::1";
            using var a = new LibjuiceIceVideoPath(preference, null, null, 3478, bind);
            using var b = new LibjuiceIceVideoPath(preference, null, null, 3478, bind);
            string offer = IceVideoProtocol.FilterLoopbackProbe(await a.Gather(ct)) ?? throw new IOException("Empty offer");
            string answer = IceVideoProtocol.FilterLoopbackProbe(await b.Gather(ct)) ?? throw new IOException("Empty answer");
            bool[] nominated = await Task.WhenAll(a.Nominate(answer, ct), b.Nominate(offer, ct));
            Check(nominated.All(ok => ok) && a.SelectedRemote?.Family == family && b.SelectedRemote?.Family == family,
                "Missing or incorrect remote family after nomination");
        }));
        Console.WriteLine("PASS four concurrent libjuice preferences and remote candidate queries");
    }

    private sealed class FixedCandidates(string description) : IIceVideoPath
    {
        public System.Net.IPEndPoint LocalProxy => throw new NotSupportedException();
        public Task<string?> Gather(CancellationToken cancellation) => Task.FromResult<string?>(description);
        public Task<bool> Nominate(string remote, CancellationToken cancellation) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}