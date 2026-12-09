using System.Net;
using System.Net.NetworkInformation;

namespace RelaxDesk.Core;

// One process-wide snapshot for short-lived, post-approval offers.
internal sealed class LocalCandidateAddresses
{
    internal static readonly Lazy<LocalCandidateAddresses> Shared = new(() => new());
    static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(500);
    static readonly TimeSpan MaximumAge = TimeSpan.FromSeconds(30);
    readonly object _sync = new();
    readonly TimeProvider _clock;
    readonly Func<IPAddress[]> _gather;
    long? _changedAt;
    long _collectedAt;
    long _generation;
    IPAddress[]? _cached;

    LocalCandidateAddresses() : this(TimeProvider.System, Gather)
    {
        NetworkChange.NetworkAddressChanged += (_, _) => Invalidate();
        NetworkChange.NetworkAvailabilityChanged += (_, _) => Invalidate();
    }

    internal LocalCandidateAddresses(TimeProvider clock, Func<IPAddress[]> gather)
    {
        this._clock = clock;
        this._gather = gather;
    }

    internal void Invalidate()
    {
        lock (_sync)
        {
            _changedAt = _clock.GetTimestamp();
            _cached = null;
        }
    }

    internal (long Generation, IPAddress[] Addresses) Read()
    {
        lock (_sync)
        {
            long now = _clock.GetTimestamp();
            if (_changedAt is long changed)
            {
                if (_clock.GetElapsedTime(changed, now) < QuietPeriod)
                    return (_generation, _gather());
                _generation++;
                _changedAt = null;
            }
            if (_cached is null || _clock.GetElapsedTime(_collectedAt, now) >= MaximumAge)
            {
                _cached = _gather();
                _collectedAt = now;
            }
            return (_generation, _cached);
        }
    }

    static IPAddress[] Gather()
    {
        NetworkInterface[] interfaces;
        try { interfaces = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return []; }
        return Gather(interfaces);
    }

    internal static IPAddress[] Gather(IEnumerable<NetworkInterface> interfaces)
    {
        var addresses = new List<IPAddress>();
        foreach (var network in interfaces)
        {
            try
            {
                if (network.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var address in network.GetIPProperties().UnicastAddresses)
                    addresses.Add(HostListenAddress.Normalize(address.Address));
            }
            catch (NetworkInformationException)
            {
                // An adapter can disappear during enumeration. Keep the other interfaces' candidates.
            }
        }
        return addresses.Distinct().ToArray();
    }
}
