using System.Net;

namespace RelaxDesk.Smoke.Network;

internal sealed class MediaLink(NetworkImpairmentRelay.SharedBudget budget, TimeSpan delay, double lossProbability) : IAsyncDisposable
{
    private readonly List<UdpLossRelay> _udp = [];
    private bool _impaired, _disposed;
    public NetworkImpairmentRelay.Link? Tcp { get; set; }

    public IPEndPoint RouteUdp(IPEndPoint endpoint)
    {
        lock (_udp)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!IPAddress.IsLoopback(endpoint.Address)) throw new ArgumentException("Expected loopback", nameof(endpoint));
            var relay = new UdpLossRelay(endpoint, queueDownstream: true);
            if (_impaired) relay.ConfigureDownstream(delay, lossProbability, budget);
            _udp.Add(relay);
            return relay.Endpoint;
        }
    }

    public void SetImpaired(bool value)
    {
        lock (_udp)
        {
            _impaired = value;
            foreach (var relay in _udp)
            {
                if (value) relay.ConfigureDownstream(delay, lossProbability, budget);
                else relay.ConfigureDownstream(TimeSpan.Zero);
            }
        }
        Tcp?.ShareDownstream(value ? budget : null);
    }

    public (long UdpBytes, long TcpBytes, long Drops, long Overflow) Read()
    {
        lock (_udp) return (_udp.Sum(relay => relay.DownstreamBytes), Tcp?.DownstreamBytes ?? 0,
            _udp.Sum(relay => (long)relay.Dropped), _udp.Sum(relay => (long)relay.DelayQueueDrops));
    }

    public object Evidence()
    {
        lock (_udp) return new
        {
            impaired = _impaired,
            budget.ChargedBytes, budget.WaitMs,
            tcp = new { Tcp?.DownstreamBytes, Tcp?.UpstreamBytes, Tcp?.ChargedBytes },
            udp = _udp.Select(r => new
            {
                endpoint = r.Endpoint.ToString(), host = r.Host.ToString(), r.UpstreamBytes, r.DownstreamBytes,
                r.ReceivedPackets, r.Dropped, r.DelayQueueDrops, r.DelayedPackets, r.QueueMs, r.ChargedBytes
            }).ToArray()
        };
    }

    internal UdpLossRelay SingleRelay => _udp.Single();

    public async ValueTask DisposeAsync()
    {
        UdpLossRelay[] relays;
        lock (_udp)
        {
            _disposed = true;
            relays = _udp.ToArray();
        }
        foreach (var relay in relays) await relay.DisposeAsync();
    }
}
