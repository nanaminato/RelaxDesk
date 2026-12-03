using System.Net;
using System.Net.NetworkInformation;

namespace RelaxDesk.Core;

// One process-wide snapshot for short-lived, post-approval offers.
internal sealed class LocalCandidateAddresses
{
    internal static readonly Lazy<LocalCandidateAddresses> Shared = new(() => new());
    static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(500);
    static readonly TimeSpan MaximumAge = TimeSpan.FromSeconds(30);
    readonly object sync = new();
    readonly TimeProvider clock;
    readonly Func<IPAddress[]> gather;
    long? changedAt;
    long collectedAt;
    long generation;
    IPAddress[]? cached;

    LocalCandidateAddresses() : this(TimeProvider.System, Gather)
    {
        NetworkChange.NetworkAddressChanged += (_, _) => Invalidate();
        NetworkChange.NetworkAvailabilityChanged += (_, _) => Invalidate();
    }

    internal LocalCandidateAddresses(TimeProvider clock, Func<IPAddress[]> gather)
    {
        this.clock = clock;
        this.gather = gather;
    }

    internal void Invalidate()
    {
        lock (sync)
        {
            changedAt = clock.GetTimestamp();
            cached = null;
        }
    }

    internal (long Generation, IPAddress[] Addresses) Read()
    {
        lock (sync)
        {
            long now = clock.GetTimestamp();
            if (changedAt is long changed)
            {
                if (clock.GetElapsedTime(changed, now) < QuietPeriod)
                    return (generation, gather());
                generation++;
                changedAt = null;
            }
            if (cached is null || clock.GetElapsedTime(collectedAt, now) >= MaximumAge)
            {
                cached = gather();
                collectedAt = now;
            }
            return (generation, cached);
        }
    }

    static IPAddress[] Gather()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(network => network.OperationalStatus == OperationalStatus.Up)
                .SelectMany(network => network.GetIPProperties().UnicastAddresses)
                .Select(address => HostListenAddress.Normalize(address.Address))
                .Distinct().ToArray();
        }
        catch (NetworkInformationException) { return []; }
    }
}
