using System.Net;
using System.Net.Http.Json;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Tests.Rendezvous;

// Run the existing sample through the paired private NetLab hop on just one
// side of the Relay. Keep the TLS name, pins, media grant and QUIC payload intact.
internal static partial class DeviceRelayChecks
{
    internal static string? LabSide { get; set; }
    private static RelayLab? _lab;

    internal static async Task RunRelayLab(string hostPath, string folder, DeviceDirectorySettings settings,
        Func<SocketsHttpHandler> handler, HttpClient wire, CancellationToken ct)
    {
        if (!NetLabHop.Enabled || LabSide is not ("host" or "viewer") || SampleMode is not ("wss" or "quic"))
            throw new InvalidOperationException("Missing private Relay laboratory");
        using var lab = new RelayLab(LabSide, handler, settings.Origin.Port, ct);
        using var hostSockets = new HttpMessageInvoker(lab.Handler("host"));
        using var directory = new DeviceDirectoryClient(settings.Origin, settings.ServerId, lab.Handler("host"));
        _lab = lab;
        try
        {
            await VerifyRealHost(hostPath, folder, settings, handler, hostSockets, wire, directory, ct, null, relayOnly: true);
            lab.Verify(SampleMode);
        }
        finally { _lab = null; }
    }

    private sealed class RelayLab(string side, Func<SocketsHttpHandler> factory, int port, CancellationToken ct) : IDisposable
    {
        private readonly List<NetLabHop.Udp> _hops = [];
        private int _tcp;

        public HttpMessageHandler Handler(string role)
        {
            var handler = factory();
            if (side != role) return handler;
            handler.UseProxy = false;
            handler.ConnectCallback = async (context, opening) =>
            {
                var target = context.DnsEndPoint;
                if (target.Host != "127.0.0.1" || target.Port != port)
                    throw new InvalidOperationException("NetLab requires the loopback Relay fixture");
                Interlocked.Increment(ref _tcp);
                return await NetLabHop.ViaGateway(new(IPAddress.Loopback, port), ct, opening);
            };
            return new TicketHandler(handler, this);
        }

        // Only substitute a loopback port in the already authenticated ticket
        // reply. A fresh exchange can use a new client socket, but the advertised
        // gateway port must stay constant for this attempt. HTTP retries reuse both.
        private sealed class TicketHandler(HttpMessageHandler inner, RelayLab lab) : DelegatingHandler(inner)
        {
            private RelayUdpRequest? _offer;
            private NetLabHop.Udp? _hop;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var response = await base.SendAsync(request, token);
                if (!response.IsSuccessStatusCode || request.RequestUri?.AbsolutePath != RelayUdpProtocol.TicketPath)
                    return response;
                try
                {
                    var offer = await request.Content!.ReadFromJsonAsync<RelayUdpRequest>(token);
                    var ticket = await response.Content.ReadFromJsonAsync<RelayUdpTicket>(token);
                    if (offer is not { Sequence: > 0 } || ticket is not { Port: > 0 and <= 65535 })
                        throw new IOException("Missing gateway media ticket");
                    if (_offer != offer)
                    {
                        int reusePort = _offer?.Sequence == offer.Sequence ? _hop!.Endpoint.Port : 0;
                        if (reusePort != 0) _hop!.Dispose();
                        _hop = new NetLabHop.Udp(new(IPAddress.Loopback, ticket.Port), reusePort);
                        lock (lab._hops) lab._hops.Add(_hop);
                        _offer = offer;
                    }
                    response.Content.Dispose();
                    response.Content = JsonContent.Create(ticket with { Port = _hop!.Endpoint.Port });
                    return response;
                }
                catch { response.Dispose(); throw; }
            }
        }

        public void Verify(string mode)
        {
            lock (_hops)
            {
                long up = _hops.Sum(h => h.Sent), down = _hops.Sum(h => h.Received);
                if (_tcp < 2 || (mode == "wss" ? _hops.Count != 0 : up == 0 || down == 0))
                    throw new IOException("Media did not traverse the requested NetLab leg");
                Console.WriteLine($"RELAY_LEG side={side} tcp={_tcp} udp={_hops.Count} sent={up} received={down}");
            }
        }

        public void Dispose()
        {
            lock (_hops) foreach (var hop in _hops) hop.Dispose();
        }
    }
}
