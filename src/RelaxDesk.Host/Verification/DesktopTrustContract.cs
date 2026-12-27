using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Session;
using RelaxDesk.Session.Deployment;

namespace RelaxDesk.Host.Verification;

internal static class DesktopTrustContract
{
    public static async Task Run()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var shell = new ShellBridge(stop, readCommands: false);
        using var identity = new HostMediaIdentity();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string device = DeviceIdentity.Fingerprint(key);
        string pin = identity.Certificate.GetCertHashString(HashAlgorithmName.SHA256);
        const string user = "desktop-test";
        string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var password = PasswordVerifier.Create(user, secret);
        var folder = Directory.CreateTempSubdirectory("relaxdesk-desktop-trust-");
        string path = Path.Combine(folder.FullName, "trust.json");
        var trust = new DeviceTrustStore(path);
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var access = new BootAccess(Guid.NewGuid(), "127.0.0.1", port, new string('A', 64), pin);
        int reads = 0;
        var host = new HostAdmission(identity, shell, password, "test-deflate", null, null, null, stop.Token, trust)
        {
            CurrentAccess = () => { Interlocked.Increment(ref reads); return access; }
        }.Run(IPAddress.Loopback, port, automatic: false, stop);
        try
        {
            await trust.Save(device);
            using (var handoff = Client(access.Id))
            {
                try
                {
                    await Connect(handoff, reconnect: true);
                    throw new IOException("Desktop trust accepted an unauthorized sign-in handoff");
                }
                catch (HostConsentRejectedException) { }
            }
            if (Volatile.Read(ref reads) == 0) throw new IOException("Sign-in handoff skipped machine policy");
            Interlocked.Exchange(ref reads, 0);
            using var desktop = Client(null);
            await Connect(desktop, reconnect: false);
            // Keep the connection past the machine lease timer's first tick.
            await Task.Delay(1500, stop.Token);
            if (Volatile.Read(ref reads) != 0 || !SessionCapabilities.All.All(desktop.Features.Contains))
                throw new IOException("Ordinary desktop admission depended on unattended access");
            Console.WriteLine("PASS desktop trust admits an unlisted device without a machine lease and rejects sign-in handoff");
        }
        finally
        {
            await stop.CancelAsync();
            try { await host; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            File.Delete(path);
            folder.Delete();
        }

        SessionClient Client(Guid? grant) => new()
        {
            Network = NetworkMode.Tcp, ClientPlatform = "Android", ResumeSignInGrant = grant,
            PathPreference = ConnectionPathPreference.SpecifiedDirect,
            RequiredDirectEndpoint = new(access.Address, port),
            OpenDeviceKey = () => ECDsa.Create(key.ExportParameters(true))
        };
        Task Connect(SessionClient client, bool reconnect) => client.ConnectWithPassword(
            access.Address, port, pin, user, secret, (_, _) => Task.FromResult(false), stop.Token, reconnect);
    }
}
