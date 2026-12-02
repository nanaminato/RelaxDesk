using System.IO;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

internal enum ComputerReachability { Unknown, Checking, Online, Offline, Unverified }

internal sealed class ComputerPresence
{
    readonly Dictionary<Guid, (SavedComputer Device, ComputerReachability State, int Failures)> states = [];
    readonly SemaphoreSlim scan = new(1, 1);

    public ComputerReachability State(SavedComputer device) =>
        states.TryGetValue(device.Id, out var current) && SameAddress(device, current.Device)
            ? current.State : ComputerReachability.Unknown;

    static bool SameAddress(SavedComputer device, SavedComputer other) =>
        device.Endpoint == other.Endpoint && device.Relay == other.Relay;

    public async Task Refresh(SavedComputer[] devices, Action changed, CancellationToken cancellation)
    {
        if (!await scan.WaitAsync(0, cancellation)) return;
        try
        {
            var ids = devices.Select(device => device.Id).ToHashSet();
            foreach (var stale in states.Keys.Where(id => !ids.Contains(id)).ToArray()) states.Remove(stale);
            foreach (var device in devices)
                if (!states.TryGetValue(device.Id, out var current) || !SameAddress(device, current.Device))
                    states[device.Id] = (device, ComputerReachability.Checking, 0);
            changed();

            using var concurrency = new SemaphoreSlim(4);
            await Task.WhenAll(devices.Select(async device =>
            {
                await concurrency.WaitAsync(cancellation);
                try
                {
                    var result = await Task.Run(() => Probe(device, cancellation), cancellation);
                    if (cancellation.IsCancellationRequested) return;
                    var previous = states.GetValueOrDefault(device.Id);
                    int failures = result == ComputerReachability.Offline ? Math.Min(previous.Failures + 1, 2) : 0;
                    if (failures == 1)
                        result = previous.State is ComputerReachability.Checking ? ComputerReachability.Unknown : previous.State;
                    states[device.Id] = (device, result, failures);
                    changed();
                }
                finally { concurrency.Release(); }
            }));
        }
        finally { scan.Release(); }
    }

    internal static async Task<ComputerReachability> Probe(SavedComputer device, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        try
        {
            if (device.Relay is { } route)
            {
                using var directory = new DeviceDirectoryClient(route.Directory);
                var entry = await directory.Lookup(route.DeviceId, token);
                return entry is null ? ComputerReachability.Offline :
                    route.MatchesFingerprint(entry.HostFingerprint) ? ComputerReachability.Online : ComputerReachability.Unverified;
            }

            var endpoint = device.Endpoint!;
            string? pin = PasswordLoginSettings.ReadServerPin(device.TrustKey);
            bool certificateMismatch = false;
            using var socket = new TcpClient();
            await socket.ConnectAsync(endpoint.Address, endpoint.Port, token);
            using var tls = new SslStream(socket.GetStream(), false, (_, certificate, _, _) =>
            {
                if (certificate is null) return false;
                certificateMismatch = pin is not null &&
                    !string.Equals(pin, certificate.GetCertHashString(HashAlgorithmName.SHA256), StringComparison.OrdinalIgnoreCase);
                return !certificateMismatch;
            });
            try
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = endpoint.Address,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, token);
            }
            catch (AuthenticationException) when (certificateMismatch) { return ComputerReachability.Unverified; }
            await Wire.Write(tls, HostStatusProtocol.Request, token);
            Packet reply;
            try { reply = await Wire.Read(tls, token, 1024); }
            catch (Exception error) when (error is EndOfStreamException or InvalidDataException or System.Text.Json.JsonException)
            { return ComputerReachability.Unverified; }
            if (reply == HostStatusProtocol.Response || (pin is not null && reply == new Packet(FullControlProtocol.UpdateRequired)))
                return ComputerReachability.Online;
            return ComputerReachability.Unverified;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return ComputerReachability.Offline; }
        catch (Exception error) when (error is HttpRequestException or IOException or SocketException) { return ComputerReachability.Offline; }
        catch (Exception error) when (error is AuthenticationException || ComputerLibrary.StorageError(error)) { return ComputerReachability.Unverified; }
    }
}
