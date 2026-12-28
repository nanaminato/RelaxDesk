using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;

namespace RelaxDesk.Core.Rendezvous;

// A route belongs to one offer, including all ticket exchanges on that offer.
// A delayed notification about it cannot cancel the next registration.
internal sealed class RelayRoute : IDisposable
{
    private sealed record Binding(IPAddress Source, IPEndPoint Target);
    private readonly CancellationTokenSource _lost = new();
    private Binding? _binding;
    internal CancellationToken Lost { get; }
    internal RelayRoute() => Lost = _lost.Token;
    internal void Bind(IPAddress source, IPEndPoint target) =>
        Volatile.Write(ref _binding, new Binding(source, target));

    internal void Recheck(Func<IPAddress, IPEndPoint, bool>? usable = null)
    {
        if (Volatile.Read(ref _binding) is not { } binding || _lost.IsCancellationRequested ||
            (usable ?? HasRoute)(binding.Source, binding.Target)) return;
        try { _lost.Cancel(); }
        catch (ObjectDisposedException) { } // The old proxy has already retired.
    }

    internal static bool HasRoute(IPAddress source, IPEndPoint target)
    {
        // No packet is sent. Check the original source, not the new default route.
        try
        {
            using var probe = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            probe.Bind(new IPEndPoint(source, 0));
            probe.Connect(target);
            return true;
        }
        catch (SocketException error)
        {
            return error.SocketErrorCode is not (SocketError.AddressNotAvailable or SocketError.NetworkDown or
                SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.HostDown);
        }
    }

    public void Dispose() => _lost.Dispose();
}

internal sealed partial class RelayMediaGrant
{
    private RelayRoute? _route;
    internal void RecheckRoute(Func<IPAddress, IPEndPoint, bool>? usable = null) =>
        Volatile.Read(ref _route)?.Recheck(usable);
    internal void Retire(RelayRoute route)
    {
        Interlocked.CompareExchange(ref _route, null, route);
        route.Dispose();
    }

    private async Task<HttpResponseMessage> Post<T>(string path, T payload, CancellationToken ct)
    {
        // Both operations are idempotent for the same ticket/exchange and sequence.
        // Reuse the existing deadline. Never retry an HTTP rejection or mint a new pair.
        try { return await SendOnce(path, payload, ct).ConfigureAwait(false); }
        catch (HttpRequestException e) when (!ct.IsCancellationRequested && path != RelayUdpProtocol.RevokePath &&
            e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded)
        {
            return await SendOnce(path, payload, ct).ConfigureAwait(false);
        }
    }

    private async Task<HttpResponseMessage> SendOnce<T>(string path, T payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Origin, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Credential);
        request.Content = JsonContent.Create(payload);
        var response = http is HttpClient client
            ? await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false)
            : await http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            throw new AuthenticationException("Relay media authorization unavailable");
        throw new IOException("Relay media registration unsuccessful");
    }

    internal async Task Revoke(long sequence)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
        try
        {
            using var response = await Post(RelayUdpProtocol.RevokePath, new RelayUdpCancel(sequence), deadline.Token)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or HttpRequestException or
            AuthenticationException or ObjectDisposedException) { }
    }

    internal async Task<RelayUdpProxy> Register(long sequence, int listenerPort, CancellationToken cancellation,
        Action<string>? stage = null)
    {
        var route = new RelayRoute();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation, route.Lost);
        Volatile.Write(ref _route, route);
        deadline.CancelAfter(RelayUdpProtocol.RegistrationLimit);
        var ct = deadline.Token;
        try
        {
            stage?.Invoke("dns");
            var addresses = await Dns.GetHostAddressesAsync(Origin.IdnHost, ct).ConfigureAwait(false);
            var address = addresses.FirstOrDefault(ip => ip.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                ?? throw new IOException("No Relay UDP address");
            IPEndPoint? target = null;
            IPAddress? source = null;
            for (int exchange = 0; exchange < 3; exchange++)
            {
                stage?.Invoke("ticket");
                using var response = await Post(RelayUdpProtocol.TicketPath, new RelayUdpRequest(sequence, exchange), ct)
                    .ConfigureAwait(false);
                await response.Content.LoadIntoBufferAsync(1024, ct).ConfigureAwait(false);
                var ticket = await response.Content.ReadFromJsonAsync<RelayUdpTicket>(ct).ConfigureAwait(false);
                if (ticket is not { Port: > 0 and <= 65535, BytesPerSecond: >= 65536 and <= 67108864 } ||
                    !RelayUdpProtocol.ValidId(ticket.Ticket) || target is not null && target.Port != ticket.Port)
                    throw new IOException("Invalid Relay UDP ticket");
                target ??= new(address, ticket.Port);
                Socket? socket = new(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    if (source is not null) socket.Bind(new IPEndPoint(source, 0));
                    if (address.AddressFamily == AddressFamily.InterNetwork) socket.DontFragment = true;
                    socket.Connect(target);
                    source ??= ((IPEndPoint)socket.LocalEndPoint!).Address;
                    route.Bind(source, target);
                    stage?.Invoke("challenge");
                    var challenge = await Challenge(socket, ticket.Ticket, ct).ConfigureAwait(false);
                    if (challenge is null) continue;
                    stage?.Invoke("confirm");
                    var confirm = new RelayUdpConfirm(sequence, ticket.Ticket, challenge);
                    using var result = await Post(RelayUdpProtocol.ConfirmPath, confirm, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    var proxy = new RelayUdpProxy(this, sequence, listenerPort, socket, ticket.BytesPerSecond, route);
                    socket = null;
                    return proxy;
                }
                finally { socket?.Dispose(); }
            }
            throw new IOException("Relay UDP challenge timed out");
        }
        catch (Exception error)
        {
            Retire(route);
            await Revoke(sequence).ConfigureAwait(false);
            if (error is HttpRequestException or JsonException) throw new IOException("Relay registration failed", error);
            throw;
        }
    }

    private static async Task<string?> Challenge(Socket socket, string ticket, CancellationToken ct)
    {
        byte[] request = new byte[RelayUdpProtocol.RegistrationBytes], reply = new byte[RelayUdpProtocol.MaximumData + 1];
        request[0] = RelayUdpProtocol.Register;
        Convert.FromHexString(ticket, request.AsSpan(1), out _, out _);
        foreach (int delay in new[] { 200, 400, 800 })
        {
            await socket.SendAsync(request, SocketFlags.None, ct).ConfigureAwait(false);
            using var retry = CancellationTokenSource.CreateLinkedTokenSource(ct);
            retry.CancelAfter(delay);
            try
            {
                while (true)
                {
                    int n = await socket.ReceiveAsync(reply, SocketFlags.None, retry.Token).ConfigureAwait(false);
                    if (n == request.Length && reply[0] == RelayUdpProtocol.Challenge)
                        return Convert.ToHexString(reply.AsSpan(1, 16));
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        return null;
    }
}

internal sealed class RelayUdpProxy : IAsyncDisposable
{
    private readonly Socket _outer;
    private readonly Socket _inner = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource _stop;
    internal RelayRoute Route { get; }
    private readonly RelayMediaGrant _grant;
    private readonly long _sequence;
    private readonly Task _worker;
    private IPEndPoint? _peer;
    internal int Port => ((IPEndPoint)_inner.LocalEndPoint!).Port;
    internal AddressFamily RelayFamily => _outer.AddressFamily;
    internal long BytesPerSecond { get; }
    internal Task Completion => _worker;

    internal RelayUdpProxy(RelayMediaGrant grant, long sequence, int listenerPort, Socket socket, long bytesPerSecond, RelayRoute route)
    {
        Route = route;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(route.Lost);
        _grant = grant;
        _sequence = sequence;
        _outer = socket;
        BytesPerSecond = bytesPerSecond;
        if (listenerPort != 0) _peer = new(IPAddress.Loopback, listenerPort);
        try
        {
            _inner.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            // A single lossless frame can arrive in a burst exceeding the
            // Windows default 64 KiB queue. Only enlarge the video direction.
            if (OperatingSystem.IsWindows())
            {
                var input = listenerPort == 0 ? _outer : _inner;
                if (input.ReceiveBufferSize < 256 * 1024) input.ReceiveBufferSize = 256 * 1024;
            }
        }
        catch { _inner.Dispose(); _stop.Dispose(); throw; }
        _worker = Run();
    }

    private async Task Run()
    {
        Task up = Pump(true), down = Pump(false);
        await Task.WhenAny(up, down).ConfigureAwait(false);
        await _stop.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(up, down).ConfigureAwait(false); }
        catch (Exception error) when (error is SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task Pump(bool outbound)
    {
        var ct = _stop.Token;
        var buffer = new byte[RelayUdpProtocol.MaximumData + 1];
        EndPoint any = new IPEndPoint(IPAddress.Loopback, 0);
        while (!ct.IsCancellationRequested)
        {
            if (outbound)
            {
                var packet = await _inner.ReceiveFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false);
                if (packet.ReceivedBytes is < RelayUdpProtocol.MinimumData or > RelayUdpProtocol.MaximumData ||
                    packet.RemoteEndPoint is not IPEndPoint src || !src.Address.Equals(IPAddress.Loopback)) continue;
                var peer = Interlocked.CompareExchange(ref _peer, src, null);
                if (peer is not null && !peer.Equals(src)) continue;
                await _outer.SendAsync(buffer.AsMemory(0, packet.ReceivedBytes), SocketFlags.None, ct).ConfigureAwait(false);
            }
            else
            {
                int n = await _outer.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
                if (n is >= RelayUdpProtocol.MinimumData and <= RelayUdpProtocol.MaximumData && Volatile.Read(ref _peer) is { } peer)
                    await _inner.SendToAsync(buffer.AsMemory(0, n), SocketFlags.None, peer, ct).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _inner.Dispose();
        _outer.Dispose();
        try { await _worker.ConfigureAwait(false); }
        finally
        {
            _stop.Dispose();
            _grant.Retire(Route);
            await _grant.Revoke(_sequence).ConfigureAwait(false);
        }
    }
}
