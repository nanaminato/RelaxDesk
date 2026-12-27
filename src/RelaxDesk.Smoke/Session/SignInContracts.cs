using System.Diagnostics;
using RelaxDesk.Windows.Media;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Session.Broker;
using RelaxDesk.Session.Deployment;

namespace RelaxDesk.Smoke.Session;

internal static class SignInContracts
{
    internal static async Task Run(DeviceDirectorySettings? directory = null)
    {
        static void Check(bool ok)
        {
            if (!ok) throw new InvalidDataException("Unexpected sign-in admission or frame");
        }
        Check(SignInListener.LocalAddress(IPAddress.Parse("192.168.1.1")) &&
            SignInListener.LocalAddress(IPAddress.Parse("::ffff:10.0.0.1")) &&
            !SignInListener.LocalAddress(IPAddress.Parse("203.0.113.1")) &&
            !SignInListener.LocalAddress(IPAddress.Parse("2001:db8::1")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(4);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=RelaxDesk Password Server", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var original = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(3));
        using var viewerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var identity = WindowsIdentity.GetCurrent();
        string owner = identity.User!.Value;
        const string user = "boot-fixture";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var verifier = PasswordVerifier.Create(user, password);
        var access = new BootAccess(Guid.NewGuid(), "127.0.0.1", port, DeviceIdentity.Fingerprint(viewerKey),
            original.GetCertHashString(HashAlgorithmName.SHA256));
        using var host = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var agent = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (directory is not null)
        {
            using var registry = new DeviceDirectoryClient(directory);
            var registration = await registry.Register(host, access.Pin, ct) ?? throw new IOException("Test directory registration");
            access = access with { Relay = new(directory, registration.DeviceId, access.Pin) };
        }
        var sealedProfile = SystemEnvelope.Protect(JsonSerializer.SerializeToUtf8Bytes(
            new BootCredentials(access.Id, verifier, original.Export(X509ContentType.Pfx),
                directory is null ? null : DirectoryDelegation.Issue(directory.ServerId, host, agent, access.Pin),
                directory is null ? null : agent.ExportPkcs8PrivateKey())));
        var opened = JsonSerializer.Deserialize<BootCredentials>(SystemEnvelope.Open(sealedProfile))!;
        using var certificate = SignInListener.Load(opened.Certificate);
        Check(opened.Id == access.Id && certificate.HasPrivateKey && opened.Certificate.All(b => b == 0) &&
            certificate.GetCertHashString(HashAlgorithmName.SHA256) == access.Pin);
        var display = new DisplaySessionInfo([new("fixture", new(0,0,64,48), 0,96,96,true,false,new string('A',64))],
            ["fixture"], "fixture", 1);
        Guid grant = Guid.NewGuid();
        using var inputServer = LocalAgentPipe.CreateAdminServer(grant, owner);
        using var desktopServer = LocalAgentPipe.CreateDesktopServer(grant, owner);
        var received = new TaskCompletionSource<(int X, long Epoch)>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        var inputPeer = Input();
        var desktopPeer = Desktop();
        var publishing = SignInListener.PublishRelay(opened, access, (IPEndPoint)listener.LocalEndpoint, ct);
        var server = SignInListener.Serve(listener, certificate, access, opened.Verifier, Start, ct);
        try
        {
            Check((await HostStatusProtocol.Probe(new(access.Address, port), access.Pin, ct)).Reachable);
            await Reject(viewerKey, password + "x");
            await Reject(otherKey, password);
            using (var unlisted = Client(otherKey, feedback: true))
            {
                try { await Connect(unlisted, password); throw new InvalidDataException("Unlisted device reached sign-in"); }
                catch (HostAdmissionException e) when (e.Reason == AdmissionFeedback.SignInDenied) { }
            }
            foreach (var enrollment in new[] { access.Id, Guid.NewGuid() })
            {
                using var retry = new SessionClient
                {
                    OpenDeviceKey = () => ECDsa.Create(viewerKey.ExportParameters(true)),
                    ResumeSignInGrant = enrollment,
                    PathPreference = ConnectionPathPreference.SpecifiedDirect,
                    RequiredDirectEndpoint = new(access.Address, port)
                };
                try
                {
                    await retry.ConnectWithPassword(access.Address, port, access.Pin, user, password,
                        (_, _) => throw new InvalidOperationException(), ct, reconnectOnly: true);
                    throw new InvalidDataException("Desktop retry reentered sign-in");
                }
                catch (HostAdmissionException e) when (enrollment == access.Id && e.Reason == "admission-desktop-unavailable-v5") { }
                catch (HostConsentRejectedException) when (enrollment != access.Id) { }
            }
            Check(starts == 0);
            using var transport = access.Relay is { } target ? new DeviceRelayTransport(target) : null;
            if (transport is not null)
            {
                for (int i = 0; ; i++)
                {
                    await Task.Delay(250, ct);
                    try
                    {
                        using var path = new DeviceRelayTransport(access.Relay!);
                        using var pending = new SessionClient
                        {
                            OpenDeviceKey = () => ECDsa.Create(viewerKey.ExportParameters(true)),
                            ResumeSignInGrant = access.Id, Transport = path, PathPreference = ConnectionPathPreference.RelayOnly
                        };
                        await pending.ConnectWithPassword(access.Address, port, access.Pin, user, password,
                            (_, _) => throw new InvalidOperationException(), ct, reconnectOnly: true);
                        throw new InvalidOperationException("Relay resumed into old sign-in process");
                    }
                    catch (HostAdmissionException e) when (e.Reason == "admission-desktop-unavailable-v5") { break; }
                    catch (IOException) when (i < 20) { }
                }
            }
            using var viewer = Client(viewerKey, transport);
            long begin = Stopwatch.GetTimestamp();
            await Connect(viewer, password);
            Check(viewer.SignInGrant == access.Id && viewer.SignInRelay == access.Relay &&
                (directory is null ? viewer.DirectControlEndpoint == new ConnectionEndpoint(access.Address, port) : viewer.DirectControlEndpoint is null));
            Check(starts == 1 && viewer.Features.Length == 0 && viewer.Data is null && viewer.AudioData is null &&
                viewer.ClipboardData is null && viewer.DisplayState?.Selected == display.Selected);
            Task Move(int x, long sequence, long generation) => Wire.Write(viewer.Control,
                InputProtocol.Encode(new("move", X: x), sequence, generation), ct);
            await Move(1, 1, 1);
            var frame = await viewer.Video.Read(ct);
            using var decoder = new MediaDecoder(() => throw new InvalidDataException(), preferHardware: false);
            using var decoded = decoder.DecodePooled(frame);
            Check(frame.KeyFrame && frame.DisplayGeneration == 1 && decoded is not null && decoded.Pixels.All(b => b == 123));
            var elapsed = Stopwatch.GetElapsedTime(begin);
            await Wire.Write(viewer.Control, new("display-ready-v2", 2, DisplayGeneration: 1), ct);
            await Move(2, 3, 2);
            await Move(3, 4, 1);
            Check(await received.Task.WaitAsync(ct) == (3, 7L));
            Console.WriteLine($"PASS sign-in via {(directory is null ? "LAN" : "delegated Relay")}, wrong password and device rejection, TLS and device proof, restricted streams, frame and gated input. Synthetic 64x48 first frame {elapsed.TotalMilliseconds:F0} ms; simulated broker, WTS and desktop.");
        }
        catch when (server.IsFaulted) { await server; throw; }
        finally
        {
            await timeout.CancelAsync();
            foreach (var task in new[] { server, inputPeer, desktopPeer, publishing })
                try { await task; } catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        }

        SessionClient Client(ECDsa key, DeviceRelayTransport? relay = null, bool feedback = false) => new()
        {
            RequestAdmissionFeedback = feedback,
            Transport = relay, PathPreference = relay is null ? ConnectionPathPreference.Automatic : ConnectionPathPreference.RelayOnly,
            H264Only = true, AllowSignInDeflate = true, ClientPlatform = "Android",
            OpenDeviceKey = () => ECDsa.Create(key.ExportParameters(true)),
            RequestedInitialVideoSettings = new(60, 8_000_000, 1)
        };
        Task Connect(SessionClient client, string secret) => client.ConnectWithPassword(access.Address, port, access.Pin,
            user, secret, (_, _) => Task.FromResult(false), ct);
        async Task Reject(ECDsa key, string secret)
        {
            using var viewer = Client(key);
            try { await Connect(viewer, secret); throw new InvalidDataException(); }
            catch (Exception error) when (error is PasswordLoginRejectedException or HostConsentRejectedException) { }
        }

        async Task<(AdminInputConnection, DisplaySessionInfo)> Start(Stream tls, string key, CancellationToken token)
        {
            starts++;
            var peer = new SessionAgentIdentity(owner, 1, Environment.ProcessId);
            var challenge = new LockedConsoleChallenge(peer, key, access.Pin, TimeProvider.System);
            await Wire.Write(tls, new(FullControlProtocol.LockedConsoleChallenge, Data: challenge.Nonce), token);
            var proof = await Wire.Read(tls, token, 2048);
            Check(proof.Kind == FullControlProtocol.LockedConsoleProof &&
                challenge.TryVerify(peer, proof.Data!, device => device == access.Device));
            var input = await AdminInputConnection.Accept(inputServer, grant, Environment.ProcessId, token);
            await desktopServer.WaitForConnectionAsync(token);
            input.Desktop = await ServiceDesktopConnection.Initialize(desktopServer, grant, display.Selected,
                input.FailDesktop, true, token);
            return (input, display);
        }

        async Task Input()
        {
            using var pipe = await LocalAgentPipe.ConnectAdmin(grant, ct);
            await Wire.Write(pipe, new(AdminInputChannel.Ready, Origin: grant.ToString("N")), ct);
            await AdminInputChannel.Run(pipe, grant, _ => throw new InvalidDataException(), () => { }, ct, _ => { },
                (command, epoch) => received.TrySetResult((command.X, epoch)));
        }

        async Task Desktop()
        {
            using var pipe = await LocalAgentPipe.ConnectDesktop(grant, ct);
            byte[] pixels = Enumerable.Repeat((byte)123, 64 * 48 * 4).ToArray();
            while (true)
            {
                var request = await Wire.Read(pipe, ct, 2048);
                await ServiceDesktopProtocol.Write(pipe, new(request.Sequence, 7, ServiceDesktopKind.Secure, 64, 48, pixels), ct);
            }
        }
    }
}
