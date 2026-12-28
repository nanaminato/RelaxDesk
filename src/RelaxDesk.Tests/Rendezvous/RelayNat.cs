using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Tests.Rendezvous;

// This isolated port translator never changes the application sockets, signals a
// network change or calls the broker. One socket per client-side UDP source, and
// one fixed front door shared by Host and Viewer. No system routing changes.
internal sealed class RelayNat : IAsyncDisposable
{
    private sealed class Mapping(IPEndPoint client, UdpClient original)
    {
        internal readonly IPEndPoint Client = client;
        internal readonly UdpClient Original = original;
        internal UdpClient Outbound = original;
        internal int Translated;
        internal int Replies;
        internal int Challenges;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<IPEndPoint, Mapping> _entries = [];
    private readonly List<Task> _workers = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly UdpClient _front = Bind();
    private readonly IPEndPoint _server;
    private readonly Task _forward;
    private Mapping? _viewer, _host;
    private int _registrations;
    private int _cutRegistrations;
    private int _cutReplies;
    private int _blocked;
    private readonly TaskCompletionSource _bothChallenged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IPEndPoint? _allowed;
    private bool _blockOne;
    internal string Mode { get; }
    internal int Port => ((IPEndPoint)_front.Client.LocalEndPoint!).Port;

    internal RelayNat(int relayPort, string mode)
    {
        _server = new(IPAddress.Loopback, relayPort);
        Mode = mode;
        _blockOne = mode == "blocked";
        _forward = Forward(_stop.Token);
    }

    private static UdpClient Bind() => new(new IPEndPoint(IPAddress.Loopback, 0));

    private UdpClient Open()
    {
        var socket = Bind();
        socket.Connect(_server);
        return socket;
    }

    private async Task Forward(CancellationToken ct)
    {
        while (true)
        {
            var (data, client) = await Receive(_front, ct);
            UdpClient outbound;
            lock (_gate)
            {
                bool register = data.Length == RelayUdpProtocol.RegistrationBytes && data[0] == RelayUdpProtocol.Register;
                if (_blockOne && register && (_allowed ??= client) != client)
                {
                    _blocked++;
                    continue;
                }
                if (!_entries.TryGetValue(client, out var entry))
                {
                    if (!register) continue;
                    if (_entries.Count >= 16) throw new IOException("Too many NAT mappings");
                    entry = new(client, Open());
                    _entries.Add(client, entry);
                    _workers.Add(ReturnPackets(entry, entry.Original, ct));
                }
                if (register) _registrations++;
                if (data.Length >= RelayUdpProtocol.MinimumData)
                {
                    // Viewer sends the first QUIC Initial. No CID or payload inspection.
                    _viewer ??= entry;
                    if (_viewer != entry) _host ??= entry;
                }
                outbound = entry.Outbound;
                if (outbound != entry.Original) entry.Translated++;
            }
            await outbound.SendAsync(data, ct);
        }
    }

    private static async Task<(byte[], IPEndPoint)> Receive(UdpClient client, CancellationToken ct)
    {
        var received = await client.ReceiveAsync(ct);
        return (received.Buffer, received.RemoteEndPoint);
    }

    private async Task ReturnPackets(Mapping entry, UdpClient socket, CancellationToken ct)
    {
        while (true)
        {
            var packet = await socket.ReceiveAsync(ct);
            lock (_gate)
            {
                if (socket != entry.Original) throw new IOException("Relay silently accepted an unregistered source");
                if (packet.Buffer.Length == RelayUdpProtocol.RegistrationBytes)
                {
                    entry.Challenges++;
                    if (_entries.Values.Count(e => e.Challenges != 0) >= 2) _bothChallenged.TrySetResult();
                }
                else entry.Replies++;
            }
            if (Mode == "both" && packet.Buffer.Length == RelayUdpProtocol.RegistrationBytes)
                await _resume.Task.WaitAsync(ct);
            try { await _front.SendAsync(packet.Buffer, entry.Client, ct); }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionReset) { }
        }
    }

    internal async Task WhileRegistering(Action notify, CancellationToken ct)
    {
        await _bothChallenged.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
        notify();
        notify();
        _resume.TrySetResult();
    }

    internal void Unblock()
    {
        lock (_gate)
        {
            if (!_blockOne || _blocked == 0 || _entries.Count != 1)
                throw new IOException("Did not isolate one registration source");
            _blockOne = false;
            Console.WriteLine($"PASS single-sided registration blocked packets={_blocked}");
        }
    }

    internal void Remap()
    {
        lock (_gate)
        {
            if (_host is null || _viewer is null || _host.Challenges == 0 || _viewer.Challenges == 0)
                throw new IOException("Missing NAT registrations");
            _cutRegistrations = _registrations;
            _cutReplies = _host.Replies + _viewer.Replies;
            if (Mode is "host" or "both" or "idle") ChangeSource(_host);
            if (Mode is "viewer" or "both" or "idle") ChangeSource(_viewer);
        }

        void ChangeSource(Mapping entry)
        {
            // Keep the old return route open to isolate loss of one direction.
            entry.Outbound = Open();
            _workers.Add(ReturnPackets(entry, entry.Outbound, _stop.Token));
        }
    }

    internal void VerifyCut()
    {
        lock (_gate)
        {
            if (_cutRegistrations != _registrations || _viewer is null || _host is null ||
                _viewer.Translated + _host.Translated == 0 ||
                (Mode == "host" && _host.Translated == 0) || (Mode == "viewer" && _viewer.Translated == 0))
                throw new IOException("Expected silent translation before re-registration");
            Console.WriteLine($"PASS NAT mode={Mode} changed_sources={(Mode is "both" or "idle" ? 2 : 1)} host_packets={_host.Translated} viewer_packets={_viewer.Translated} old_route_returns={_viewer.Replies + _host.Replies - _cutReplies}");
        }
    }

    internal void VerifyNewPair()
    {
        lock (_gate)
        {
            if (_registrations < _cutRegistrations + 2 ||
                _entries.Values.Count(e => e != _host && e != _viewer && e.Challenges > 0 && e.Replies > 0) < 2)
                throw new IOException("Recovery did not validate two fresh NAT endpoints");
            Console.WriteLine("PASS two newly challenged NAT mappings carry recovered QUIC");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await Drain(_forward);
            await Drain(Task.WhenAll(_workers));
        }
        finally
        {
            foreach (var entry in _entries.Values)
            {
                entry.Original.Dispose();
                if (entry.Outbound != entry.Original) entry.Outbound.Dispose();
            }
            _front.Dispose();
            _stop.Dispose();
        }
        static async Task Drain(Task task)
        {
            try { await task; }
            catch (OperationCanceledException) when (task.IsCanceled) { }
        }
    }
}
