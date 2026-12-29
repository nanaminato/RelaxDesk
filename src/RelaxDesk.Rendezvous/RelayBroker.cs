using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Rendezvous;

internal sealed partial class RelayBroker(TimeProvider time, RelayLimits limits)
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
        public string? ViewerGrant { get; init; }
        internal MediaControl? Media;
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

    private readonly Lock _sync = new();
    private readonly Dictionary<string, (string DeviceId, long Created)> _grants = [];
    private readonly Dictionary<string, Host> _hosts = [];
    private readonly Dictionary<string, Group> _groups = [];
    private readonly Dictionary<string, Tunnel> _pending = [];

    public string? Authorize(string deviceId)
    {
        lock (_sync)
        {
            Sweep();
            if (_grants.Count >= 256) return null;
            string token = Token();
            _grants.Add(token, (deviceId, time.GetTimestamp()));
            return token;
        }
    }

    public Host? Join(string token)
    {
        lock (_sync)
        {
            Sweep();
            if (!_grants.Remove(token, out var grant)) return null;
            if (_hosts.TryGetValue(grant.DeviceId, out var previous)) RemoveHost(previous);
            if (_hosts.Count >= limits.MaxHosts) return null;
            var host = new Host(grant.DeviceId);
            _hosts.Add(host.Id, host);
            return host;
        }
    }

    public void Leave(Host host)
    {
        lock (_sync)
            if (_hosts.TryGetValue(host.Id, out var current) && ReferenceEquals(current, host)) RemoveHost(host);
    }

    public void Revoke(string deviceId)
    {
        lock (_sync)
        {
            foreach (var (token, grant) in _grants)
                if (grant.DeviceId == deviceId) _grants.Remove(token);
            if (_hosts.TryGetValue(deviceId, out var host)) RemoveHost(host);
        }
    }

    public string? StartSession(string deviceId, string viewerKey, string? viewerGrant = null)
    {
        if (viewerKey is not { Length: > 0 and <= 160 }) return null;
        try { using var key = DeviceIdentity.Import(viewerKey); }
        catch (Exception error) when (error is FormatException or CryptographicException) { return null; }
        lock (_sync)
        {
            Sweep();
            if (!_hosts.TryGetValue(deviceId, out var host) || _groups.Count >= limits.MaxSessions ||
                _groups.Values.Count(group => ReferenceEquals(group.Host, host)) >= limits.MaxSessionsPerHost)
                return null;
            string token = Token();
            _groups.Add(token, new(host, time.GetTimestamp(), viewerKey) { ViewerGrant = viewerGrant });
            return token;
        }
    }

    internal string[] ViewerGrants()
    {
        lock (_sync) return _groups.Values.Select(group => group.ViewerGrant).OfType<string>().Distinct().ToArray();
    }

    internal void RevokeViewer(string id)
    {
        lock (_sync)
            foreach (var (token, group) in _groups)
                if (group.ViewerGrant == id) RemoveGroup(token);
    }

    public Tunnel? StartTunnel(string session, SessionStreamKind kind, long sequence, string? proof, out bool atCapacity)
    {
        atCapacity = false;
        Group? snapshot;
        string viewerKey;
        lock (_sync)
        {
            Sweep();
            if (!_groups.TryGetValue(session, out snapshot) || sequence <= snapshot.LastSequence ||
                (!snapshot.ControlOpened && kind != SessionStreamKind.Control) || snapshot.Opened.Contains(kind))
                return null;
            viewerKey = snapshot.ViewerKey;
        }

        using (var viewer = DeviceIdentity.Import(viewerKey))
        {
            if (!DeviceRelayProtocol.VerifyViewer(viewer, session, kind, sequence, proof)) return null;
        }

        lock (_sync)
        {
            Sweep();
            if (!_groups.TryGetValue(session, out var group) || !ReferenceEquals(group, snapshot) ||
                sequence <= group.LastSequence ||
                (!group.ControlOpened && kind != SessionStreamKind.Control) || group.Opened.Contains(kind))
                return null;
            if (_pending.Count >= limits.MaxPendingChannels)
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
            if (kind == SessionStreamKind.Control)
            {
                group.ControlOpened = true;
                if (limits.Udp is not null) OpenMedia(session, group);
            }
            _pending.Add(ticket, tunnel);
            return tunnel;
        }
    }

    public bool CancelSession(string session, string? proof)
    {
        Group? snapshot;
        string viewerKey;
        lock (_sync)
        {
            if (!_groups.TryGetValue(session, out snapshot)) return false;
            viewerKey = snapshot.ViewerKey;
        }

        using (var viewer = DeviceIdentity.Import(viewerKey))
        {
            if (!DeviceRelayProtocol.VerifyCancellation(viewer, session, proof)) return false;
        }

        lock (_sync)
        {
            if (!_groups.TryGetValue(session, out var group) || !ReferenceEquals(group, snapshot)) return false;
            RemoveGroup(session);
            return true;
        }
    }

    public Tunnel? ClaimTunnel(string ticket, SessionStreamKind kind)
    {
        lock (_sync)
        {
            if (!_pending.TryGetValue(ticket, out var tunnel) || tunnel.Kind != kind || tunnel.Group.Lifetime.IsCancellationRequested)
                return null;
            _pending.Remove(ticket);
            if (kind == SessionStreamKind.Control && tunnel.Group.Media is { } media) media.Claimed = true;
            return tunnel;
        }
    }

    public void FinishTunnel(string session, Tunnel tunnel)
    {
        lock (_sync)
        {
            _pending.Remove(tunnel.Ticket);
            switch (tunnel.Kind)
            {
                case SessionStreamKind.Control:
                    RemoveGroup(session);
                    break;
                case SessionStreamKind.ClipboardRecovery or SessionStreamKind.AudioRecovery or SessionStreamKind.Microphone:
                    tunnel.Group.Opened.Remove(tunnel.Kind);
                    break;
            }
        }
        tunnel.Done.TrySetResult();
    }

    private void RemoveHost(Host host)
    {
        _hosts.Remove(host.Id);
        host.Offers.Writer.TryComplete();
        foreach (var (token, group) in _groups)
            if (ReferenceEquals(group.Host, host)) RemoveGroup(token);
    }

    private void RemoveGroup(string token)
    {
        if (!_groups.Remove(token, out var group)) return;
        if (group.Media is { } media) CloseMedia(media);
        foreach (var (ticket, tunnel) in _pending)
            if (ReferenceEquals(tunnel.Group, group)) _pending.Remove(ticket);
        _ = group.Lifetime.CancelAsync();
    }

    private void Sweep()
    {
        if (limits.Udp is not null) SweepMedia();
        foreach (var (token, grant) in _grants)
            if (time.GetElapsedTime(grant.Created) >= TimeSpan.FromSeconds(30)) _grants.Remove(token);
        foreach (var (token, group) in _groups)
            if (!group.ControlOpened && time.GetElapsedTime(group.Created) >= TimeSpan.FromSeconds(25)) RemoveGroup(token);
    }

    private static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
