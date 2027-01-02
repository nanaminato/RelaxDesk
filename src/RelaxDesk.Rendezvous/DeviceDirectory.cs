using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Rendezvous;

internal sealed class DeviceDirectory(DeviceRegistry registry, TimeProvider time, RelayBroker relay)
{
    private const int MaxChallenges = 4096;
    internal static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan LeaseLifetime = TimeSpan.FromSeconds(90);

    private sealed record Pending(DeviceDirectoryChallengeRequest Request, long Created);

    private sealed record Lease(DeviceDirectoryEntry Entry, long Renewed, bool PinBound);

    private readonly Lock _sync = new();
    private readonly Dictionary<string, Pending> _challenges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Lease> _leases = new(StringComparer.Ordinal);
    private long _lastSweep = time.GetTimestamp();

    public Guid ServerId => registry.ServerId;

    public DeviceDirectoryChallenge? Challenge(DeviceDirectoryChallengeRequest request)
    {
        if (!DeviceDirectoryProtocol.IsChallengeRequest(request)) return null;
        try { using var key = DeviceIdentity.Import(request.PublicKey); }
        catch (Exception error) when (error is FormatException or CryptographicException) { return null; }

        lock (_sync)
        {
            long now = time.GetTimestamp();
            Sweep(now);
            if (_challenges.Count >= MaxChallenges) return null;
            string nonce;
            do { nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)); }
            while (!_challenges.TryAdd(nonce, new(request, now)));
            return new(ServerId, nonce);
        }
    }

    public DeviceDirectoryRegistration? Complete(DeviceDirectoryProof proof, out bool fingerprintConflict)
    {
        fingerprintConflict = false;
        if (!DeviceDirectoryProtocol.IsHash(proof.Nonce) || proof.Signature is not { Length: 64 }) return null;
        Pending? pending;
        lock (_sync)
        {
            if (!_challenges.Remove(proof.Nonce, out pending) ||
                time.GetElapsedTime(pending.Created) >= ChallengeLifetime) return null;
        }

        var request = pending.Request;
        using var key = DeviceIdentity.Import(request.PublicKey);
        bool valid = proof.Delegation is { } grant
            ? grant.Verify(ServerId, key, request, proof)
            : DeviceDirectoryProtocol.Verify(key, new(ServerId, proof.Nonce), request, proof.Signature);
        if (!valid) return null;

        lock (_sync)
        {
            long now = time.GetTimestamp();
            if (time.GetElapsedTime(pending.Created, now) >= ChallengeLifetime) return null;
            Sweep(now);
            var previous = registry.FindActive(request.PublicKey);
            var entry = request.Operation == DeviceDirectoryOperation.Register
                ? registry.Register(request.PublicKey, request.HostFingerprint!)
                : previous;
            if (entry is null || proof.Delegation is { } delegation && entry.HostFingerprint != delegation.Pin) return null;
            var live = FindLive(entry.DeviceId, now);
            bool renewal = request.Operation is DeviceDirectoryOperation.Heartbeat or DeviceDirectoryOperation.RelayHost;
            if (renewal && (request.HostFingerprint is { } pin
                ? pin != entry.HostFingerprint : proof.Delegation is null && live?.PinBound == true))
            {
                fingerprintConflict = true;
                return null;
            }

            // An expired lease can still have a live WSS bridge or outstanding grants.
            // Retire both before making the new certificate visible to lookups.
            if (previous is not null && previous.HostFingerprint != entry.HostFingerprint)
                relay.Revoke(entry.DeviceId);

            // Once a publisher has proved the pin, do not let a legacy bridge
            // take over the live lease with only the shared directory key.
            bool bound = renewal && request.HostFingerprint is not null ||
                live is { PinBound: true } && live.Entry.HostFingerprint == entry.HostFingerprint;
            switch (request.Operation)
            {
                case DeviceDirectoryOperation.RelayHost:
                    if (live is null || relay.Authorize(entry.DeviceId) is not { } token) return null;
                    if (bound && !live.PinBound) _leases[entry.DeviceId] = live with { PinBound = true };
                    return new(entry.DeviceId, token, entry.HostFingerprint);
                case DeviceDirectoryOperation.Revoke:
                    registry.Revoke(request.PublicKey);
                    _leases.Remove(entry.DeviceId);
                    relay.Revoke(entry.DeviceId);
                    break;
                default:
                {
                    if (request.Operation == DeviceDirectoryOperation.Heartbeat && proof.Delegation is null && live is null)
                        return null;
                    _leases[entry.DeviceId] = new(entry, now, bound);
                    break;
                }
            }

            return new(entry.DeviceId, HostFingerprint: entry.HostFingerprint);
        }
    }

    public DeviceDirectoryEntry? Lookup(string deviceId)
    {
        if (!DeviceDirectoryProtocol.IsDeviceId(deviceId)) return null;
        lock (_sync) return FindLive(deviceId, time.GetTimestamp())?.Entry;
    }

    private Lease? FindLive(string deviceId, long now)
    {
        if (!_leases.TryGetValue(deviceId, out var lease)) return null;
        if (time.GetElapsedTime(lease.Renewed, now) < LeaseLifetime) return lease;
        _leases.Remove(deviceId);
        return null;
    }

    private void Sweep(long now)
    {
        if (time.GetElapsedTime(_lastSweep, now) < TimeSpan.FromSeconds(5)) return;
        _lastSweep = now;
        foreach (var (nonce, pending) in _challenges)
            if (time.GetElapsedTime(pending.Created, now) >= ChallengeLifetime) _challenges.Remove(nonce);
        foreach (var (id, lease) in _leases)
            if (time.GetElapsedTime(lease.Renewed, now) >= LeaseLifetime) _leases.Remove(id);
    }
}
