using System.Net;
using System.Net.NetworkInformation;

namespace RelaxDesk.Core;

/// <summary>Volatile, identity-bound hints from successfully attached direct paths.</summary>
public sealed class ApprovedDirectPathCache
{
    const int Capacity = 128;
    static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    readonly object sync = new();
    readonly TimeProvider clock;
    readonly bool allowLoopbackForTests;
    readonly Dictionary<Guid, Entry> entries = [];
    long generation;
    long? defaultNetwork;
    string[]? defaultAddresses;

    sealed record Entry(string Fingerprint, ConnectionEndpoint Endpoint, long Timestamp);

    public ApprovedDirectPathCache() : this(TimeProvider.System) { }
    internal ApprovedDirectPathCache(TimeProvider clock, bool allowLoopbackForTests = false)
    {
        this.clock = clock;
        this.allowLoopbackForTests = allowLoopbackForTests;
    }

    public static ApprovedDirectPathCache Desktop { get; } = CreateDesktop();

    static ApprovedDirectPathCache CreateDesktop()
    {
        var cache = new ApprovedDirectPathCache();
        if (OperatingSystem.IsWindows())
        {
            NetworkChange.NetworkAddressChanged += (_, _) => cache.Invalidate();
            NetworkChange.NetworkAvailabilityChanged += (_, _) => cache.Invalidate();
        }
        return cache;
    }

    public void ObserveNetwork(long? handle)
    {
        lock (sync)
        {
            if (defaultNetwork == handle) return;
            defaultNetwork = handle;
            defaultAddresses = null;
            InvalidateLocked();
        }
    }

    public void LoseNetwork(long handle)
    {
        lock (sync)
        {
            if (defaultNetwork != handle) return;
            defaultNetwork = null;
            defaultAddresses = null;
            InvalidateLocked();
        }
    }

    public void ObserveAddresses(long handle, IEnumerable<string> addresses)
    {
        lock (sync)
        {
            if (defaultNetwork != handle) return;
            var snapshot = addresses.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (defaultAddresses is not null && !defaultAddresses.SequenceEqual(snapshot)) InvalidateLocked();
            defaultAddresses = snapshot;
        }
    }

    public void Forget(Guid profile)
    {
        lock (sync)
        {
            entries.Remove(profile);
            generation++;
        }
    }

    public ConnectionEndpoint? Find(Guid profile, string fingerprint) => Read(profile, fingerprint).Endpoint;

    internal void ForgetRejected(Guid profile, string fingerprint, ConnectionEndpoint endpoint, long observedGeneration)
    {
        lock (sync)
        {
            if (generation != observedGeneration || !entries.TryGetValue(profile, out var entry) ||
                entry.Fingerprint != fingerprint || entry.Endpoint != endpoint) return;
            entries.Remove(profile);
            generation++;
        }
    }

    internal (long Generation, ConnectionEndpoint? Endpoint) Read(Guid profile, string fingerprint)
    {
        lock (sync)
        {
            if (entries.TryGetValue(profile, out var entry))
            {
                if (clock.GetElapsedTime(entry.Timestamp) >= Lifetime) entries.Remove(profile);
                else if (entry.Fingerprint == fingerprint) return (generation, entry.Endpoint);
            }
            return (generation, null);
        }
    }

    internal bool IsCurrent(long observedGeneration)
    {
        lock (sync) return generation == observedGeneration;
    }

    internal void Remember(Guid profile, string fingerprint, IPEndPoint endpoint, long observedGeneration)
    {
        if (profile == Guid.Empty || !DeviceDirectoryProtocol.IsHash(fingerprint) || endpoint.Port == 0 ||
            !(DirectTcpCandidates.IsAdvertisable(endpoint.Address) ||
                allowLoopbackForTests && IPAddress.IsLoopback(endpoint.Address))) return;
        lock (sync)
        {
            if (generation != observedGeneration) return;
            if (entries.Count == Capacity && !entries.ContainsKey(profile))
                entries.Remove(entries.MinBy(pair => pair.Value.Timestamp).Key);
            entries[profile] = new(fingerprint, new(endpoint.Address.ToString(), endpoint.Port), clock.GetTimestamp());
        }
    }

    void Invalidate()
    {
        lock (sync) InvalidateLocked();
    }

    void InvalidateLocked()
    {
        entries.Clear();
        generation++;
    }
}
