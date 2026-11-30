using System.Security.Cryptography;
using RelaxDesk.Core;

namespace RelaxDesk.Rendezvous;

internal sealed class DeviceDirectory(DeviceRegistry registry, TimeProvider time, RelayBroker relay)
{
    const int MaxChallenges = 4096;
    internal static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan LeaseLifetime = TimeSpan.FromSeconds(90);

    sealed record Pending(DeviceDirectoryChallengeRequest Request, long Created);
    sealed record Lease(DeviceDirectoryEntry Entry, long Renewed);

    readonly Lock sync = new();
    readonly Dictionary<string, Pending> challenges = new(StringComparer.Ordinal);
    readonly Dictionary<string, Lease> leases = new(StringComparer.Ordinal);
    long lastSweep = time.GetTimestamp();

    public Guid ServerId => registry.ServerId;

    public DeviceDirectoryChallenge? Challenge(DeviceDirectoryChallengeRequest request)
    {
        if (!DeviceDirectoryProtocol.IsChallengeRequest(request)) return null;
        try { using var key = DeviceIdentity.Import(request.PublicKey); }
        catch (Exception error) when (error is FormatException or CryptographicException) { return null; }

        lock (sync)
        {
            long now = time.GetTimestamp();
            Sweep(now);
            if (challenges.Count >= MaxChallenges) return null;
            string nonce;
            do { nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)); }
            while (!challenges.TryAdd(nonce, new(request, now)));
            return new(ServerId, nonce);
        }
    }

    public DeviceDirectoryRegistration? Complete(DeviceDirectoryProof proof)
    {
        if (!DeviceDirectoryProtocol.IsHash(proof.Nonce) || proof.Signature is not { Length: 64 }) return null;
        Pending? pending;
        lock (sync)
        {
            if (!challenges.Remove(proof.Nonce, out pending) ||
                time.GetElapsedTime(pending.Created) >= ChallengeLifetime) return null;
        }

        var request = pending.Request;
        using var key = DeviceIdentity.Import(request.PublicKey);
        if (!DeviceDirectoryProtocol.Verify(key, new(ServerId, proof.Nonce), request, proof.Signature)) return null;

        lock (sync)
        {
            long now = time.GetTimestamp();
            if (time.GetElapsedTime(pending.Created, now) >= ChallengeLifetime) return null;
            Sweep(now);
            var entry = request.Operation == DeviceDirectoryOperation.Register
                ? registry.Register(request.PublicKey, request.HostFingerprint!)
                : registry.FindActive(request.PublicKey);
            if (entry is null) return null;

            if (request.Operation == DeviceDirectoryOperation.RelayHost)
            {
                return FindLive(entry.DeviceId, now) is not null && relay.Authorize(entry.DeviceId) is { } token
                    ? new(entry.DeviceId, token) : null;
            }
            if (request.Operation == DeviceDirectoryOperation.Revoke)
            {
                registry.Revoke(request.PublicKey);
                leases.Remove(entry.DeviceId);
                relay.Revoke(entry.DeviceId);
            }
            else
            {
                if (request.Operation == DeviceDirectoryOperation.Heartbeat && FindLive(entry.DeviceId, now) is null)
                    return null;
                leases[entry.DeviceId] = new(entry, now);
            }
            return new(entry.DeviceId);
        }
    }

    public DeviceDirectoryEntry? Lookup(string deviceId)
    {
        if (!DeviceDirectoryProtocol.IsDeviceId(deviceId)) return null;
        lock (sync) return FindLive(deviceId, time.GetTimestamp())?.Entry;
    }

    Lease? FindLive(string deviceId, long now)
    {
        if (!leases.TryGetValue(deviceId, out var lease)) return null;
        if (time.GetElapsedTime(lease.Renewed, now) < LeaseLifetime) return lease;
        leases.Remove(deviceId);
        return null;
    }

    void Sweep(long now)
    {
        if (time.GetElapsedTime(lastSweep, now) < TimeSpan.FromSeconds(5)) return;
        lastSweep = now;
        foreach (var (nonce, pending) in challenges)
            if (time.GetElapsedTime(pending.Created, now) >= ChallengeLifetime) challenges.Remove(nonce);
        foreach (var (id, lease) in leases)
            if (time.GetElapsedTime(lease.Renewed, now) >= LeaseLifetime) leases.Remove(id);
    }
}
