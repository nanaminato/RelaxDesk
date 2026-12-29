using System.Diagnostics.Metrics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Rendezvous;

internal sealed record RelayUdpOptions(IPAddress[] Addresses, int Port, int AdvertisedPort, int PacketsPerSecond,
    long AccountBytes, int AccountPackets, long TotalBytes, int TotalPackets)
{
    internal static RelayUdpOptions? Read(IConfiguration configuration)
    {
        var config = configuration.GetSection("Relay:Udp");
        if (!config.GetValue<bool>("Enabled")) return null;
        int port = config.GetValue<int>("Port"), advertised = config.GetValue<int>("AdvertisedPort");
        int packets = config.GetValue("PacketsPerSecond", 12000);
        long accountBytes = config.GetValue("AccountBytesPerSecond", 32L << 20);
        int accountPackets = config.GetValue("AccountPacketsPerSecond", 48000);
        long totalBytes = config.GetValue("GlobalBytesPerSecond", 256L << 20);
        int totalPackets = config.GetValue("GlobalPacketsPerSecond", 320000);
        if (port is < 1 or > 65535 || advertised is < 1 or > 65535 ||
            packets <= 0 || accountPackets <= 0 || totalPackets <= 0 || accountBytes < 65536 || totalBytes < 65536)
            throw new InvalidOperationException("Invalid Relay UDP limits or ports");
        var addresses = new HashSet<IPAddress>();
        foreach (var value in (config["Listen"] ?? "").Split(',', StringSplitOptions.TrimEntries))
        {
            if (!IPAddress.TryParse(value, out var address) || address.IsIPv4MappedToIPv6 || address.IsIPv6Multicast)
                throw new InvalidOperationException("Expected explicit Relay UDP listen addresses");
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            {
                // Bind each actual unicast address at startup. This preserves the exact
                // destination IP as reply source even on multihomed wildcard deployments.
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
                    foreach (var local in nic.GetIPProperties().UnicastAddresses)
                        if (local.Address.AddressFamily == address.AddressFamily) addresses.Add(local.Address);
            }
            else addresses.Add(address);
        }
        if (addresses.Count is 0 or > 64) throw new InvalidOperationException("Invalid Relay UDP address count");
        return new(addresses.ToArray(), port, advertised, packets, accountBytes, accountPackets, totalBytes, totalPackets);
    }
}

internal sealed class RelayUdpService(RelayBroker broker, RelayLimits limits) : BackgroundService
{
    private static readonly Meter Meter = new("RelaxDesk.Relay.Udp");
    private static readonly Counter<long> Events = Meter.CreateCounter<long>("relaxdesk.relay.udp.events");
    private static readonly Counter<long> Bytes = Meter.CreateCounter<long>("relaxdesk.relay.udp.forwarded_bytes", "By");
    private static readonly UpDownCounter<long> Bindings = Meter.CreateUpDownCounter<long>("relaxdesk.relay.udp.bindings");
    internal static void Active(int delta) => Bindings.Add(delta);
    internal static void Event(string outcome) => Events.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    private readonly Dictionary<IPEndPoint, Socket> _listeners = [];

    internal static void Map(WebApplication app)
    {
        app.MapPost(RelayUdpProtocol.TicketPath, (HttpContext context, RelayBroker relay, RelayUdpRequest request) =>
        {
            var result = relay.Issue(Grant(context), request);
            Event(result.Code == 200 ? "issue" : "rejected");
            return result.Ticket is { } ticket ? Results.Ok(ticket) : Results.StatusCode(result.Code);
        });
        app.MapPost(RelayUdpProtocol.ConfirmPath, async (HttpContext context, RelayBroker relay, RelayUdpConfirm request) =>
        {
            int status = await relay.Confirm(Grant(context), request, context.RequestAborted);
            Event(status == 204 ? "confirmed" : "conflict");
            return Results.StatusCode(status);
        });
        app.MapPost(RelayUdpProtocol.RevokePath, (HttpContext context, RelayBroker relay, RelayUdpCancel request) =>
            Results.StatusCode(relay.RevokeMedia(Grant(context), request.Sequence)));
    }

    private static string Grant(HttpContext context)
    {
        var value = context.Request.Headers.Authorization.ToString();
        return value.StartsWith("Bearer ", StringComparison.Ordinal) && value.Length == 71 ? value[7..] : "";
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var options = limits.Udp!;
            foreach (var address in options.Addresses)
            {
                var local = new IPEndPoint(address, options.Port);
                var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                _listeners.Add(local, socket);
                socket.Blocking = false;
                const int socketBufferBytes = 4 * 1024 * 1024;
                try { socket.ReceiveBufferSize = socketBufferBytes; } catch (SocketException) { }
                try { socket.SendBufferSize = socketBufferBytes; } catch (SocketException) { }
                if (address.AddressFamily == AddressFamily.InterNetwork) socket.DontFragment = true;
                else socket.DualMode = false;
                socket.Bind(local);
            }
            await base.StartAsync(cancellationToken);
        }
        catch
        {
            foreach (var socket in _listeners.Values) socket.Dispose();
            throw;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        try
        {
            var tasks = _listeners.Select(entry => Receive(entry.Key, entry.Value, lifetime.Token))
                .Append(Sweep(lifetime.Token)).ToArray();
            await Task.WhenAny(tasks);
            await lifetime.CancelAsync();
            await Task.WhenAll(tasks);
        }
        finally { foreach (var socket in _listeners.Values) socket.Dispose(); }
    }

    private async Task Sweep(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(ct)) broker.SweepMedia();
    }

    private async Task Receive(IPEndPoint local, Socket socket, CancellationToken ct)
    {
        byte[] buffer = new byte[RelayUdpProtocol.MaximumData + 1];
        var remoteAddress = new SocketAddress(socket.AddressFamily);
        byte[] lastAddress = new byte[remoteAddress.Size];
        int lastAddressSize = 0;
        RelayUdpKey lastKey = default;
        RelayBroker.SendPacket send = Send;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                int received = await socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, remoteAddress, ct);
                var addrSpan = remoteAddress.Buffer.Span[..remoteAddress.Size];
                if (lastAddressSize != remoteAddress.Size || !addrSpan.SequenceEqual(lastAddress.AsSpan(0, lastAddressSize)))
                {
                    if (lastAddress.Length < remoteAddress.Size) lastAddress = new byte[remoteAddress.Size];
                    addrSpan.CopyTo(lastAddress);
                    lastAddressSize = remoteAddress.Size;
                    lastKey = RelayUdpKey.From(local, (IPEndPoint)local.Create(remoteAddress));
                }
                if (!broker.Route(lastKey, buffer.AsSpan(0, received), send)) Event("drop");
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.MessageSize or
                SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.HostUnreachable or
                SocketError.NetworkUnreachable) { Event("receive_error"); }
        }
    }

    private bool Send(RelayUdpKey key, ReadOnlySpan<byte> payload)
    {
        try
        {
            if (_listeners[key.Listener].SendTo(payload, SocketFlags.None, key.Source) != payload.Length) return false;
            if (payload.Length >= RelayUdpProtocol.MinimumData) Bytes.Add(payload.Length);
            return true;
        }
        catch (SocketException) { Event("send_error"); return false; }
    }
}
