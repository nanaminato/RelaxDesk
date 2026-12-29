using System.Net;
using System.Security.Cryptography;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Rendezvous;

internal readonly record struct RelayUdpKey(IPEndPoint Listener, IPEndPoint Source)
{
    internal static RelayUdpKey From(IPEndPoint listener, IPEndPoint source) =>
        new(Normalize(listener), Normalize(source));

    private static IPEndPoint Normalize(IPEndPoint endpoint) => endpoint.Address.IsIPv4MappedToIPv6
        ? new(endpoint.Address.MapToIPv4(), endpoint.Port) : endpoint;
}

internal sealed partial class RelayBroker
{
    internal sealed class MediaControl(string session, Group group, Rate account)
    {
        internal readonly string Session = session;
        internal readonly Group Group = group;
        internal readonly Rate Account = account;
        internal readonly Rate Video = new();
        internal readonly Rate Requests = new();
        internal readonly Role Host = new(), Viewer = new();
        internal bool Claimed;
        internal long HighWater, Bytes;
        internal Pair? Current;
    }

    internal sealed class Role
    {
        internal readonly string Grant = Token();
        internal Reservation? Reservation;
    }

    internal sealed class Pair(long sequence, long started)
    {
        internal readonly long Sequence = sequence, Started = started;
        internal readonly TaskCompletionSource<bool> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Active;
    }

    internal sealed class Reservation(MediaControl owner, Pair pair, int exchange, long issued)
    {
        internal readonly MediaControl Owner = owner;
        internal readonly Pair Pair = pair;
        internal readonly int Exchange = exchange;
        internal readonly string Ticket = RandomId();
        internal readonly long Issued = issued;
        internal RelayUdpKey? Source;
        internal long Challenged;
        internal string? Challenge;
        internal bool Confirmed;
        internal int Retries;
    }

    // All dictionaries, budgets and pair transitions share the Control group's lock.
    private readonly Dictionary<string, (MediaControl Owner, Role Side)> _mediaGrants = [];
    private readonly Dictionary<string, Reservation> _tickets = [];
    private readonly Dictionary<RelayUdpKey, Reservation> _endpoints = [];
    private readonly Dictionary<string, Rate> _accounts = [];
    private readonly Rate _total = new();
    private static string RandomId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private void OpenMedia(string session, Group group)
    {
        var key = group.ViewerGrant ?? group.ViewerKey;
        if (!_accounts.TryGetValue(key, out var account)) _accounts.Add(key, account = new());
        account.Users++;
        var owner = group.Media = new MediaControl(session, group, account);
        _mediaGrants.Add(owner.Host.Grant, (owner, owner.Host));
        _mediaGrants.Add(owner.Viewer.Grant, (owner, owner.Viewer));
    }

    private void CloseMedia(MediaControl owner)
    {
        owner.Claimed = false;
        _mediaGrants.Remove(owner.Host.Grant);
        _mediaGrants.Remove(owner.Viewer.Grant);
        if (--owner.Account.Users == 0) _accounts.Remove(owner.Group.ViewerGrant ?? owner.Group.ViewerKey);
        Retire(owner);
    }

    private void Release(Role side)
    {
        if (side.Reservation is not { } item) return;
        side.Reservation = null;
        _tickets.Remove(item.Ticket);
        if (item.Source is { } key && _endpoints.GetValueOrDefault(key) == item) _endpoints.Remove(key);
    }

    private void Retire(MediaControl owner)
    {
        if (owner.Current is not { } pair) return;
        owner.Current = null;
        Release(owner.Host);
        Release(owner.Viewer);
        if (pair.Active) RelayUdpService.Active(-1);
        pair.Active = false;
        pair.Ready.TrySetResult(false);
    }

    private bool Expired(Pair pair) => time.GetElapsedTime(pair.Started) >= RelayUdpProtocol.RegistrationLimit;

    internal void SweepMedia()
    {
        lock (_sync)
            foreach (var group in _groups.Values)
                if (group.Media is { Current: { Active: false } pair } owner && Expired(pair)) Retire(owner);
    }

    internal (int Code, RelayUdpTicket? Ticket) Issue(string grant, RelayUdpRequest request)
    {
        lock (_sync)
        {
            if (!_mediaGrants.TryGetValue(grant, out var auth) || !auth.Owner.Claimed) return (401, null);
            var (owner, side) = auth;
            if (!PermitRequest(owner)) return (429, null);
            if (request.Sequence <= 0 || request.Exchange is < 0 or > 2) return (400, null);
            if (request.Sequence > owner.HighWater)
            {
                if (request.Exchange != 0) return (409, null);
                Retire(owner);
                owner.HighWater = request.Sequence;
                owner.Current = new(request.Sequence, time.GetTimestamp());
            }
            if (owner.Current is not { Active: false } pair || pair.Sequence != request.Sequence ||
                Expired(pair) || side.Reservation?.Confirmed == true) return (409, null);
            if (side.Reservation?.Exchange != request.Exchange)
            {
                if (request.Exchange != (side.Reservation?.Exchange ?? -1) + 1) return (409, null);
                Release(side);
                var next = side.Reservation = new(owner, pair, request.Exchange, time.GetTimestamp());
                _tickets.Add(next.Ticket, next);
            }
            return (200, new(side.Reservation.Ticket, limits.Udp!.AdvertisedPort, limits.BytesPerSecond));
        }
    }

    private bool Challenge(RelayUdpKey key, Span<byte> packet)
    {
        if (packet[0] != RelayUdpProtocol.Register || _endpoints.ContainsKey(key) ||
            !_tickets.TryGetValue(Convert.ToHexString(packet[1..]), out var item) || item.Confirmed ||
            item.Source is { } held && held != key || Expired(item.Pair) ||
            time.GetElapsedTime(item.Issued) >= TimeSpan.FromSeconds(10) || ++item.Retries > 8) return false;
        if (item.Source is null)
        {
            item.Source = key;
            item.Challenged = time.GetTimestamp();
            item.Challenge = RandomId();
        }
        if (time.GetElapsedTime(item.Challenged) >= TimeSpan.FromSeconds(3)) return false;
        packet[0] = RelayUdpProtocol.Challenge;
        Convert.FromHexString(item.Challenge!, packet[1..], out _, out _);
        return true;
    }

    internal Task<int> Confirm(string grant, RelayUdpConfirm request, CancellationToken cancellation)
    {
        Pair pair;
        lock (_sync)
        {
            if (!_mediaGrants.TryGetValue(grant, out var auth) || !auth.Owner.Claimed) return Task.FromResult(401);
            var (owner, side) = auth;
            if (!PermitRequest(owner)) return Task.FromResult(429);
            if (owner.Current is not { } current || current.Sequence != request.Sequence || Expired(current) ||
                side.Reservation is not { Source: { } key, Challenge: not null } item ||
                request.Ticket != item.Ticket || request.Challenge != item.Challenge) return Task.FromResult(409);
            pair = current;
            if (!item.Confirmed)
            {
                if (time.GetElapsedTime(item.Challenged) >= TimeSpan.FromSeconds(3) ||
                    !_endpoints.TryAdd(key, item)) return Task.FromResult(409);
                _tickets.Remove(item.Ticket);
                item.Confirmed = true;
                if (owner.Host.Reservation?.Confirmed == true && owner.Viewer.Reservation?.Confirmed == true)
                {
                    pair.Active = true;
                    RelayUdpService.Active(1);
                    pair.Ready.TrySetResult(true);
                }
            }
        }
        return WaitForPeer(pair, cancellation);
    }

    private async Task<int> WaitForPeer(Pair pair, CancellationToken ct)
    {
        var remaining = RelayUdpProtocol.RegistrationLimit - time.GetElapsedTime(pair.Started);
        if (remaining <= TimeSpan.Zero) return 409;
        try { return await pair.Ready.Task.WaitAsync(remaining, time, ct) ? 204 : 409; }
        catch (TimeoutException) { SweepMedia(); return 409; }
    }

    internal int RevokeMedia(string grant, long sequence)
    {
        lock (_sync)
        {
            if (!_mediaGrants.TryGetValue(grant, out var auth)) return 401;
            if (sequence <= 0) return 400;
            if (sequence >= auth.Owner.HighWater)
            {
                Retire(auth.Owner);
                auth.Owner.HighWater = sequence;
            }
            return 204;
        }
    }

    internal delegate bool SendPacket(RelayUdpKey destination, ReadOnlySpan<byte> packet);

    // Resolve destination and enforce budgets under _sync, then invoke the
    // nonblocking SendTo outside the lock so socket syscalls do not stall other threads.
    internal bool Route(RelayUdpKey key, Span<byte> packet, SendPacket send)
    {
        if ((packet.Length is < RelayUdpProtocol.MinimumData or > RelayUdpProtocol.MaximumData) &&
            packet.Length != RelayUdpProtocol.RegistrationBytes) return false;
        RelayUdpKey destination;
        lock (_sync)
        {
            if (packet.Length == RelayUdpProtocol.RegistrationBytes)
            {
                if (!Challenge(key, packet)) return false;
                destination = key;
            }
            else
            {
                if (!_endpoints.TryGetValue(key, out var item) || !item.Pair.Active ||
                    item.Owner.Current != item.Pair) return false;
                var owner = item.Owner;
                var peer = owner.Host.Reservation == item ? owner.Viewer.Reservation : owner.Host.Reservation;
                if (peer?.Source is not { } target || peer.Pair != item.Pair ||
                    !Spend(owner, packet.Length, udp: true, out _)) return false;
                destination = target;
            }
        }
        return send(destination, packet);
    }

    internal (int Grants, int Tickets, int Endpoints, int Accounts) MediaCounts
    {
        get { lock (_sync) return (_mediaGrants.Count, _tickets.Count, _endpoints.Count, _accounts.Count); }
    }

    internal sealed class Rate
    {
        internal int Users;
        private long _start, _bytes;
        private int _packets;

        internal bool Fits(TimeProvider clock, long now, int bytes, long maxBytes, int maxPackets)
        {
            if (clock.GetElapsedTime(_start, now) >= TimeSpan.FromSeconds(1))
            {
                _start = now;
                _bytes = _packets = 0;
            }
            return _bytes + bytes <= maxBytes && _packets < maxPackets;
        }

        internal TimeSpan RemainingWindow(TimeProvider clock, long now)
        {
            var remaining = TimeSpan.FromSeconds(1) - clock.GetElapsedTime(_start, now);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        internal void Add(int bytes) { _bytes += bytes; _packets++; }
    }

    private bool PermitRequest(MediaControl owner)
    {
        if (!owner.Requests.Fits(time, time.GetTimestamp(), 0, 0, 24)) return false;
        owner.Requests.Add(0);
        return true;
    }

    internal bool TrySpendVideo(Group group, int count, bool udp) => TrySpendVideo(group, count, udp, out _);

    internal bool TrySpendVideo(Group group, int count, bool udp, out TimeSpan retryAfter)
    {
        lock (_sync)
        {
            if (group.Media is { Claimed: true } owner)
                return Spend(owner, count, udp, out retryAfter);
            retryAfter = TimeSpan.Zero;
            return false;
        }
    }

    private bool Spend(MediaControl owner, int count, bool udp, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        if (owner.Bytes + count > limits.ChannelByteLimit)
        {
            RemoveGroup(owner.Session);
            return false;
        }
        long now = time.GetTimestamp();
        var options = limits.Udp!;
        bool videoFits = owner.Video.Fits(time, now, count, limits.BytesPerSecond, options.PacketsPerSecond);
        bool accountFits = owner.Account.Fits(time, now, count, options.AccountBytes, options.AccountPackets);
        bool totalFits = _total.Fits(time, now, count, options.TotalBytes, options.TotalPackets);
        if (!videoFits || !accountFits || !totalFits)
        {
            if (!videoFits)
            {
                var wait = owner.Video.RemainingWindow(time, now);
                if (wait > retryAfter) retryAfter = wait;
            }
            if (!accountFits)
            {
                var wait = owner.Account.RemainingWindow(time, now);
                if (wait > retryAfter) retryAfter = wait;
            }
            if (!totalFits)
            {
                var wait = _total.RemainingWindow(time, now);
                if (wait > retryAfter) retryAfter = wait;
            }
            if (udp) RelayUdpService.Event("overload");
            return false;
        }
        owner.Bytes += count;
        owner.Video.Add(count);
        owner.Account.Add(count);
        _total.Add(count);
        return true;
    }
}
