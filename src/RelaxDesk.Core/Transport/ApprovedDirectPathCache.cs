using System.Net;
using System.Net.NetworkInformation;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Core.Transport;

/// <summary>Volatile, identity-bound hints from successfully attached direct paths.</summary>
public sealed class ApprovedDirectPathCache
{
    private const int Capacity = 128;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly object _sync = new();
    private readonly TimeProvider _clock;
    private readonly bool _allowLoopbackForTests;
    private readonly Dictionary<Guid, Entry> _entries = [];
    private long _generation;
    private CancellationTokenSource? _generationEnd;

    internal CancellationToken GenerationEnd(long generation)
    {
        lock (_sync)
            return generation == _generation
                ? (_generationEnd ??= new CancellationTokenSource()).Token
                : new CancellationToken(canceled: true);
    }

    private void AdvanceGeneration()
    {
        _generation++;
        // Never run socket or TLS cancellation callbacks under the cache lock.
        if (_generationEnd is { } previous)
        {
            _generationEnd = null;
            _ = previous.CancelAsync();
        }
    }
    private long? _defaultNetwork;
    private string[]? _defaultLink;

    private sealed record Entry(string Fingerprint, ConnectionEndpoint Endpoint, long Timestamp);

    public ApprovedDirectPathCache() : this(TimeProvider.System) { }
    internal ApprovedDirectPathCache(TimeProvider clock, bool allowLoopbackForTests = false)
    {
        _clock = clock;
        _allowLoopbackForTests = allowLoopbackForTests;
    }

    public static ApprovedDirectPathCache Desktop { get; } = CreateDesktop();

    private static ApprovedDirectPathCache CreateDesktop()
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
        lock (_sync)
        {
            if (_defaultNetwork == handle) return;
            _defaultNetwork = handle;
            _defaultLink = null;
            InvalidateLocked();
        }
    }

    public void LoseNetwork(long handle)
    {
        lock (_sync)
        {
            if (_defaultNetwork != handle) return;
            _defaultNetwork = null;
            _defaultLink = null;
            InvalidateLocked();
        }
    }

    public void ObserveLink(long handle, IEnumerable<string> linkEntries)
    {
        lock (_sync)
        {
            if (_defaultNetwork != handle) return;
            var snapshot = linkEntries.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (_defaultLink is not null && !_defaultLink.SequenceEqual(snapshot)) InvalidateLocked();
            _defaultLink = snapshot;
        }
    }

    public void Forget(Guid profile)
    {
        lock (_sync)
        {
            _entries.Remove(profile);
            AdvanceGeneration();
        }
    }

    public ConnectionEndpoint? Find(Guid profile, string fingerprint) => Read(profile, fingerprint).Endpoint;

    internal long ForgetRejected(Guid profile, string fingerprint, ConnectionEndpoint endpoint, long observedGeneration)
    {
        lock (_sync)
        {
            if (_generation != observedGeneration || !_entries.TryGetValue(profile, out var entry) ||
                entry.Fingerprint != fingerprint || entry.Endpoint != endpoint) return observedGeneration;
            _entries.Remove(profile);
            AdvanceGeneration();
            return _generation;
        }
    }

    internal (long Generation, ConnectionEndpoint? Endpoint) Read(Guid profile, string fingerprint)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(profile, out var entry))
            {
                if (_clock.GetElapsedTime(entry.Timestamp) >= Lifetime) _entries.Remove(profile);
                else if (entry.Fingerprint == fingerprint) return (_generation, entry.Endpoint);
            }
            return (_generation, null);
        }
    }

    internal bool IsCurrent(long observedGeneration)
    {
        lock (_sync) return _generation == observedGeneration;
    }

    internal void Remember(Guid profile, string fingerprint, IPEndPoint endpoint, long observedGeneration)
    {
        if (profile == Guid.Empty || !DeviceDirectoryProtocol.IsHash(fingerprint) || endpoint.Port == 0 ||
            !(DirectTcpCandidates.IsAdvertisable(endpoint.Address) ||
                _allowLoopbackForTests && IPAddress.IsLoopback(endpoint.Address))) return;
        lock (_sync)
        {
            if (_generation != observedGeneration) return;
            if (_entries.Count == Capacity && !_entries.ContainsKey(profile))
                _entries.Remove(_entries.MinBy(pair => pair.Value.Timestamp).Key);
            _entries[profile] = new(fingerprint, new(endpoint.Address.ToString(), endpoint.Port), _clock.GetTimestamp());
        }
    }

    private void Invalidate()
    {
        lock (_sync) InvalidateLocked();
    }

    private void InvalidateLocked()
    {
        _entries.Clear();
        AdvanceGeneration();
    }
}
