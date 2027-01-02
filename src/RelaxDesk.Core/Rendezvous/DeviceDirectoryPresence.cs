using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;

namespace RelaxDesk.Core.Rendezvous;

public sealed record DeviceDirectoryPresenceState(string? DeviceId, bool Online);

public static class DeviceDirectoryPresence
{
    public static Task Run(DeviceDirectoryClient client, Func<ECDsa> openKey, string fingerprint,
        Action<DeviceDirectoryPresenceState> report, CancellationToken cancellation) =>
        Run(client, openKey, fingerprint, report, Task.Delay, cancellation);

    internal static async Task Run(DeviceDirectoryClient client, Func<ECDsa> openKey, string fingerprint,
        Action<DeviceDirectoryPresenceState> report, Func<TimeSpan, CancellationToken, Task> wait, CancellationToken cancellation)
    {
        string? deviceId = null;
        bool online = false;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    using var key = openKey();
                    // A transient failure must not turn an old publisher into a fresh
                    // registration that overwrites a newer certificate.
                    var result = deviceId is not null && client.PublishedFingerprint is not null
                        ? await client.Heartbeat(key, cancellation) : null;
                    result ??= await client.Register(key, fingerprint, cancellation);
                    online = result is not null;
                    if (result is not null)
                    {
                        deviceId = result.DeviceId;
                        client.PublishedFingerprint = result.HostFingerprint;
                    }
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested &&
                    error is (HttpRequestException or IOException or InvalidDataException or AuthenticationException or
                        CryptographicException or JsonException or FormatException or OperationCanceledException))
                {
                    online = false;
                }

                cancellation.ThrowIfCancellationRequested();
                report(new(deviceId, online));
                await wait(TimeSpan.FromSeconds(online ? 30 : 15), cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }
}
