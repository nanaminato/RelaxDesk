using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using RelaxDesk.Core;

namespace RelaxDesk.Rendezvous;

internal sealed class RelayBroker(TimeProvider time, RelayLimits limits)
{
    internal sealed class Host(string id)
    {
        public string Id { get; } = id;
        public Channel<DeviceRelayOffer> Offers { get; } = Channel.CreateBounded<DeviceRelayOffer>(32);
    }

    internal sealed class Group(Host host, long created, string viewerKey)
    {
        public Host Host { get; } = host;
        public long Created { get; } = created;
        public string ViewerKey { get; } = viewerKey;
        public long LastSequence;
        public bool ControlOpened;
        public HashSet<SessionStreamKind> Opened { get; } = [];
        public CancellationTokenSource Lifetime { get; } = new();
    }

    internal sealed class Tunnel(Group group, SessionStreamKind kind, string ticket)
    {
        public Group Group { get; } = group;
        public SessionStreamKind Kind { get; } = kind;
        public string Ticket { get; } = ticket;
        public TaskCompletionSource<WebSocket> HostSocket { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly Lock sync = new();
    readonly Dictionary<string, (string DeviceId, long Created)> grants = [];
    readonly Dictionary<string, Host> hosts = [];
    readonly Dictionary<string, Group> groups = [];
    readonly Dictionary<string, Tunnel> pending = [];

    public string? Authorize(string deviceId)
    {
        lock (sync)
        {
            Sweep();
            if (grants.Count >= 256) return null;
            string token = Token();
            grants.Add(token, (deviceId, time.GetTimestamp()));
            return token;
        }
    }

    public Host? Join(string token)
    {
        lock (sync)
        {
            Sweep();
            if (!grants.Remove(token, out var grant)) return null;
            if (hosts.TryGetValue(grant.DeviceId, out var previous)) RemoveHost(previous);
            if (hosts.Count >= limits.MaxHosts) return null;
            var host = new Host(grant.DeviceId);
            hosts.Add(host.Id, host);
            return host;
        }
    }

    public void Leave(Host host)
    {
        lock (sync)
            if (hosts.TryGetValue(host.Id, out var current) && ReferenceEquals(current, host)) RemoveHost(host);
    }

    public void Revoke(string deviceId)
    {
        lock (sync)
        {
            foreach (var (token, grant) in grants)
                if (grant.DeviceId == deviceId) grants.Remove(token);
            if (hosts.TryGetValue(deviceId, out var host)) RemoveHost(host);
        }
    }

    public string? StartSession(string deviceId, string viewerKey)
    {
        if (viewerKey is not { Length: > 0 and <= 160 }) return null;
        try { using var key = DeviceIdentity.Import(viewerKey); }
        catch (Exception error) when (error is FormatException or CryptographicException) { return null; }
        lock (sync)
        {
            Sweep();
            if (!hosts.TryGetValue(deviceId, out var host) || groups.Count >= limits.MaxSessions ||
                groups.Values.Count(group => ReferenceEquals(group.Host, host)) >= limits.MaxSessionsPerHost)
                return null;
            string token = Token();
            groups.Add(token, new(host, time.GetTimestamp(), viewerKey));
            return token;
        }
    }

    public Tunnel? StartTunnel(string session, SessionStreamKind kind, long sequence, string? proof, out bool atCapacity)
    {
        atCapacity = false;
        lock (sync)
        {
            Sweep();
            if (!groups.TryGetValue(session, out var group) || sequence <= group.LastSequence ||
                (!group.ControlOpened && kind != SessionStreamKind.Control) || group.Opened.Contains(kind))
                return null;
            using var viewer = DeviceIdentity.Import(group.ViewerKey);
            if (!DeviceRelayProtocol.VerifyViewer(viewer, session, kind, sequence, proof)) return null;
            if (pending.Count >= limits.MaxPendingChannels)
            {
                atCapacity = true;
                return null;
            }

            string ticket = Token();
            var tunnel = new Tunnel(group, kind, ticket);
            if (!group.Host.Offers.Writer.TryWrite(new(ticket, kind)))
            {
                atCapacity = true;
                return null;
            }
            group.Opened.Add(kind);
            group.LastSequence = sequence;
            if (kind == SessionStreamKind.Control) group.ControlOpened = true;
            pending.Add(ticket, tunnel);
            return tunnel;
        }
    }

    public bool CancelSession(string session, string? proof)
    {
        lock (sync)
        {
            if (!groups.TryGetValue(session, out var group)) return false;
            using var viewer = DeviceIdentity.Import(group.ViewerKey);
            if (!DeviceRelayProtocol.VerifyCancellation(viewer, session, proof)) return false;
            RemoveGroup(session);
            return true;
        }
    }

    public Tunnel? ClaimTunnel(string ticket, SessionStreamKind kind)
    {
        lock (sync)
        {
            if (!pending.TryGetValue(ticket, out var tunnel) || tunnel.Kind != kind || tunnel.Group.Lifetime.IsCancellationRequested)
                return null;
            pending.Remove(ticket);
            return tunnel;
        }
    }

    public void FinishTunnel(string session, Tunnel tunnel)
    {
        lock (sync)
        {
            pending.Remove(tunnel.Ticket);
            if (tunnel.Kind == SessionStreamKind.Control) RemoveGroup(session);
            else if (tunnel.Kind is SessionStreamKind.ClipboardRecovery or SessionStreamKind.AudioRecovery or SessionStreamKind.Microphone)
                tunnel.Group.Opened.Remove(tunnel.Kind);
        }
        tunnel.Done.TrySetResult();
    }

    void RemoveHost(Host host)
    {
        hosts.Remove(host.Id);
        host.Offers.Writer.TryComplete();
        foreach (var (token, group) in groups)
            if (ReferenceEquals(group.Host, host)) RemoveGroup(token);
    }

    void RemoveGroup(string token)
    {
        if (!groups.Remove(token, out var group)) return;
        foreach (var (ticket, tunnel) in pending)
            if (ReferenceEquals(tunnel.Group, group)) pending.Remove(ticket);
        _ = group.Lifetime.CancelAsync();
    }

    void Sweep()
    {
        foreach (var (token, grant) in grants)
            if (time.GetElapsedTime(grant.Created) >= TimeSpan.FromSeconds(30)) grants.Remove(token);
        foreach (var (token, group) in groups)
            if (!group.ControlOpened && time.GetElapsedTime(group.Created) >= TimeSpan.FromSeconds(25)) RemoveGroup(token);
    }

    static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
