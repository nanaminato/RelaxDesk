using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Devices;

internal enum ComputerReachability { Unknown, Checking, Online, Offline, Unverified }

internal sealed class ComputerPresence(bool desktop = false)
{
    private static bool StorageError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        System.Security.SecurityException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or NotSupportedException;

    private readonly Dictionary<Guid, (SavedComputer Device, ComputerReachability State, int Failures, TimeSpan? RoundTrip)> _states = [];
    private readonly SemaphoreSlim _scan = new(1, 1);
    private long _generation;

    public void Invalidate()
    {
        _generation++;
        _states.Clear();
    }

    public ComputerReachability State(SavedComputer device) =>
        _states.TryGetValue(device.Id, out var current) && SameAddress(device, current.Device)
            ? current.State : ComputerReachability.Unknown;

    public TimeSpan? RoundTrip(SavedComputer device) =>
        _states.TryGetValue(device.Id, out var current) && SameAddress(device, current.Device)
            ? current.RoundTrip : null;

    private static bool SameAddress(SavedComputer device, SavedComputer other) =>
        device.Endpoint == other.Endpoint && device.Relay == other.Relay &&
        device.PathPreference == other.PathPreference &&
        device.RequiredDirectEndpoint == other.RequiredDirectEndpoint &&
        device.VerifiedHostFingerprint == other.VerifiedHostFingerprint &&
        (device.AdditionalDirectoryAliases ?? []).SequenceEqual(other.AdditionalDirectoryAliases ?? []) &&
        (device.AdditionalEndpoints ?? []).SequenceEqual(other.AdditionalEndpoints ?? []);

    public async Task Refresh(SavedComputer[] devices, Action changed, CancellationToken cancellation)
    {
        if (!await _scan.WaitAsync(0, cancellation)) return;
        try
        {
            long observedGeneration = _generation;
            var ids = devices.Select(device => device.Id).ToHashSet();
            foreach (var stale in _states.Keys.Where(id => !ids.Contains(id)).ToArray()) _states.Remove(stale);
            foreach (var device in devices)
                if (!_states.TryGetValue(device.Id, out var current) || !SameAddress(device, current.Device))
                    _states[device.Id] = (device, ComputerReachability.Checking, 0, null);
            changed();

            using var concurrency = new SemaphoreSlim(4);
            using var networkSlots = new SemaphoreSlim(4);
            await Task.WhenAll(devices.Select(async device =>
            {
                await concurrency.WaitAsync(cancellation);
                try
                {
                    if (_generation != observedGeneration) return;
                    TimeSpan? roundTrip = null;
                    var result = await Task.Run(() => Probe(device, cancellation, networkSlots,
                        measured => roundTrip = measured, desktop), cancellation);
                    if (cancellation.IsCancellationRequested || _generation != observedGeneration) return;
                    var previous = _states.GetValueOrDefault(device.Id);
                    int failures = result == ComputerReachability.Offline ? Math.Min(previous.Failures + 1, 2) : 0;
                    if (failures == 1)
                        result = previous.State is ComputerReachability.Checking ? ComputerReachability.Unknown : previous.State;
                    _states[device.Id] = (device, result, failures, roundTrip);
                    changed();
                }
                finally { concurrency.Release(); }
            }));
        }
        finally { _scan.Release(); }
    }

    internal static async Task<ComputerReachability> Probe(SavedComputer device, CancellationToken cancellation,
        SemaphoreSlim? networkSlots = null, Action<TimeSpan>? observeRoundTrip = null, bool desktop = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        string? pin;
        try { pin = device.VerifiedHostFingerprint ?? (desktop ? null : PasswordLoginSettings.ReadServerPin(device.TrustKey)); }
        catch (Exception error) when (StorageError(error)) { return ComputerReachability.Unverified; }
        if (device.PathPreference == ConnectionPathPreference.SpecifiedDirect)
            return device.RequiredDirectEndpoint is { } required &&
                (DeviceDirectoryProtocol.IsHash(pin) || required == device.Endpoint)
                ? await ProbeNetwork(token => ProbeDirect(required, pin, token, observeRoundTrip), TimeSpan.FromSeconds(3))
                : ComputerReachability.Unverified;
        bool allowDirect = device.PathPreference != ConnectionPathPreference.RelayOnly;
        var direct = allowDirect && device.Endpoint is { } primary ? new List<ConnectionEndpoint> { primary } : [];
        if (allowDirect && pin is not null && DeviceDirectoryProtocol.IsHash(pin))
        {
            direct.AddRange(device.AdditionalEndpoints ?? []);
            if (ApprovedDirectPathCache.Desktop.Find(device.Id, pin) is { } observed && !direct.Contains(observed))
                direct.Insert(0, observed);
        }
        var directProbe = ProbeAddresses();
        if (device.PathPreference == ConnectionPathPreference.DirectOnly) return await directProbe;
        DeviceRelayTarget[] routes = device.Relay is { } route
            ? [route, .. device.AdditionalDirectoryAliases ?? []] : device.AdditionalDirectoryAliases ?? [];
        if (routes.Length == 0) return await directProbe;

        var directoryProbe = ProbeDirectories();
        var first = await Task.WhenAny(directProbe, directoryProbe);
        if (await first == ComputerReachability.Online) await deadline.CancelAsync();
        var results = await Task.WhenAll(directProbe, directoryProbe);
        return Best(results[0], results[1]);

        async Task<ComputerReachability> ProbeDirectories()
        {
            var result = ComputerReachability.Offline;
            var perRoute = TimeSpan.FromMilliseconds(routes.Length == 1 ? 3000 : Math.Max(250, 2700 / routes.Length));
            foreach (var route in routes)
            {
                if (deadline.IsCancellationRequested) return Best(result, ComputerReachability.Unknown);
                var status = await ProbeNetwork(async token =>
                {
                    using var directory = new DeviceDirectoryClient(route.Directory) { OpenViewerKey = () => desktop ? WindowsDeviceKey.OpenDesktopViewer(route.Directory) : WindowsDeviceKey.OpenViewer(route.Directory) };
                    var entry = await directory.Lookup(route.DeviceId, token);
                    return entry is null ? ComputerReachability.Offline :
                        route.MatchesFingerprint(entry.HostFingerprint) ? ComputerReachability.Online : ComputerReachability.Unverified;
                }, perRoute, ComputerReachability.Unknown);
                result = Best(result, status);
                if (result is ComputerReachability.Online or ComputerReachability.Unverified) break;
            }
            return result;
        }

        async Task<ComputerReachability> ProbeAddresses()
        {
            var result = ComputerReachability.Offline;
            var perAddress = TimeSpan.FromMilliseconds(direct.Count > 1 ? 2700 / direct.Count : 3000);
            foreach (var endpoint in direct)
            {
                if (deadline.IsCancellationRequested) break;
                var status = await ProbeNetwork(token => ProbeDirect(endpoint, pin, token, observeRoundTrip), perAddress);
                result = Best(result, status);
                if (result == ComputerReachability.Online) break;
            }
            cancellation.ThrowIfCancellationRequested();
            return result;
        }

        async Task<ComputerReachability> ProbeNetwork(Func<CancellationToken, Task<ComputerReachability>> probe, TimeSpan timeout,
            ComputerReachability unavailable = ComputerReachability.Offline)
        {
            try
            {
                if (networkSlots is not null) await networkSlots.WaitAsync(deadline.Token);
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    attempt.CancelAfter(timeout);
                    return await probe(attempt.Token);
                }
                finally { networkSlots?.Release(); }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return unavailable; }
            catch (HttpRequestException error) when (DeviceDirectoryClient.IsAuthenticationFailure(error))
            { return ComputerReachability.Unverified; }
            catch (Exception error) when (error is HttpRequestException or IOException or SocketException) { return unavailable; }
            catch (Exception error) when (error is AuthenticationException || StorageError(error)) { return ComputerReachability.Unverified; }
        }
    }

    private static ComputerReachability Best(ComputerReachability first, ComputerReachability second) =>
        first == ComputerReachability.Online || second == ComputerReachability.Online ? ComputerReachability.Online :
        first == ComputerReachability.Unverified || second == ComputerReachability.Unverified ? ComputerReachability.Unverified :
        first == ComputerReachability.Unknown || second == ComputerReachability.Unknown ? ComputerReachability.Unknown :
        ComputerReachability.Offline;

    private static async Task<ComputerReachability> ProbeDirect(ConnectionEndpoint endpoint, string? pin, CancellationToken token,
        Action<TimeSpan>? observeRoundTrip)
    {
        var result = await HostStatusProtocol.Probe(endpoint, pin, token);
        if (pin is not null && result.RoundTrip is { } measured) observeRoundTrip?.Invoke(measured);
        return result.Reachable ? ComputerReachability.Online : ComputerReachability.Unverified;
    }
}
