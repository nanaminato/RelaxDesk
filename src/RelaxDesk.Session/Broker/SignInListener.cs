using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Session.Deployment;

namespace RelaxDesk.Session.Broker;

// Separate restricted LocalService process. One authorized console and one viewer
// per lifetime. No interactive-user stores, network attachments or general Host commands.
public static class SignInListener
{
    public static async Task Run(Guid id, int parent)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var self = Process.GetCurrentProcess();
        if (identity.User?.Value != ServiceFilePolicy.LocalServiceSid || self.SessionId != 0) throw new SecurityException();
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var pipe = await LocalAgentPipe.ConnectBoot(id, parent, startup.Token);
        await Wire.Write(pipe, new("signin-open"), startup.Token);
        var packet = await Wire.Read(pipe, startup.Token, 32768);
        if (packet.Kind != "signin-profile" || packet.Data is not { } bytes ||
            JsonSerializer.Deserialize<BootAccess>(packet.Text!) is not { Valid: true } access)
            throw new SecurityException();
        BootCredentials profile;
        try { profile = JsonSerializer.Deserialize<BootCredentials>(bytes) ?? throw new SecurityException(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (!access.SignIn || !access.HasActiveDevice() || profile.Id != access.Id || profile.Verifier is not { IsValid: true }) throw new SecurityException();
        using var cert = Load(profile.Certificate);
        if (!cert.HasPrivateKey || cert.NotAfter <= DateTime.Now || cert.GetCertHashString(HashAlgorithmName.SHA256) != access.Pin ||
            !HostListenAddress.TryParseSelection(access.Address, out var address, out var automatic))
            throw new SecurityException();
        using var listener = HostListenAddress.CreateListener(address, access.Port, automatic && address.Equals(IPAddress.IPv6Any));
        listener.Server.ExclusiveAddressUse = true;
        listener.Start(8);
        await Wire.Write(pipe, new("signin-listening"), startup.Token);
        using var lifetime = new CancellationTokenSource();
        // If the broker disappears even while idle, close the endpoint and any worker pipes.
        var link = Wire.Read(pipe, lifetime.Token, 2048);
        var relay = PublishRelay(profile, access, (IPEndPoint)listener.LocalEndpoint, lifetime.Token);
        try
        {
            var serving = Serve(listener, cert, access, profile.Verifier, StartWorker, lifetime.Token,
                token => Wire.Write(pipe, new("signin-rejected"), token));
            if (await Task.WhenAny(link, serving) == link && !link.IsCompletedSuccessfully) lifetime.Cancel();
            await serving;
        }
        finally
        {
            lifetime.Cancel();
            try { await relay; }
            finally { if (profile.RelayKey is not null) CryptographicOperations.ZeroMemory(profile.RelayKey); }
        }

        async Task<(AdminInputConnection, DisplaySessionInfo)> StartWorker(Stream tls, string key, CancellationToken ct)
        {
            Guid grant = Guid.NewGuid();
            var input = LocalAgentPipe.BootWorkerServer(grant, false);
            var desktop = LocalAgentPipe.BootWorkerServer(grant, true);
            AdminInputConnection? worker = null;
            try
            {
                await Wire.Write(pipe, new("signin-device", DeviceKey: key), ct);
                var challenge = await link.WaitAsync(ct);
                if (challenge.Kind != "signin-challenge" || challenge.Data is not { Length: 32 }) throw new SecurityException();
                await Wire.Write(tls, new(FullControlProtocol.LockedConsoleChallenge, Data: challenge.Data), ct);
                var proof = await Wire.Read(tls, ct, 2048);
                if (proof.Data is not { Length: 64 } signature ||
                    proof != new Packet(FullControlProtocol.LockedConsoleProof, Data: signature)) throw new SecurityException();
                await Wire.Write(pipe, new("signin-proof", Origin: grant.ToString("N"), Data: signature), ct);
                var ready = await Wire.Read(pipe, ct, 8192);
                if (ready.Kind != "signin-worker" || ready.Text is null) throw new SecurityException();
                _ = WatchBroker();
                int pid = checked((int)ready.Sequence);
                uint console = checked((uint)ready.Revision);
                worker = await AdminInputConnection.Accept(input, grant, pid, ct, ready.Text,
                    systemWorker: true, signInSession: console);
                worker.Desktop = await ServiceDesktopConnection.Accept(desktop, grant, pid, ready.Text,
                    ServiceDesktopProtocol.ConsolePrimary, worker.FailDesktop, ct, true, console);
                return (worker, worker.Desktop.ConsoleTopology!);
            }
            catch
            {
                if (worker is not null) await worker.DisposeAsync();
                input.Dispose();
                desktop.Dispose();
                throw;
            }
        }

        async Task WatchBroker()
        {
            try { await Wire.Read(pipe, lifetime.Token, 2048); }
            catch (Exception) { }
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    internal static async Task PublishRelay(BootCredentials profile, BootAccess access, IPEndPoint endpoint, CancellationToken ct)
    {
        if (access.Relay is not { } target || profile.Delegation is not { } delegation ||
            delegation.Pin != access.Pin || profile.RelayKey is not { } key) return;
        ECDsa Open()
        {
            var agent = ECDsa.Create();
            try { agent.ImportPkcs8PrivateKey(key, out _); return agent; }
            catch { agent.Dispose(); throw; }
        }
        var settings = target.Directory;
        using var client = new DeviceDirectoryClient(settings) { SignInDelegation = delegation };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var presence = DeviceDirectoryPresence.Run(client, Open, access.Pin, state =>
        {
            if (state.Online && state.DeviceId != target.DeviceId) lifetime.Cancel();
        }, lifetime.Token);
        var relay = DeviceRelayHost.Run(client, settings, endpoint, Open, lifetime.Token);
        await Task.WhenAny(presence, relay);
        await lifetime.CancelAsync();
        await Task.WhenAll(presence, relay);
    }

    internal static X509Certificate2 Load(byte[] pfx)
    {
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    internal static bool LocalAddress(IPAddress address)
    {
        var ip = HostListenAddress.Normalize(address);
        return IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.GetAddressBytes() is
            [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [169, 254, _, _] ||
            ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.GetAddressBytes()[0] is 0xfc or 0xfd;
    }

    internal static async Task Serve(TcpListener listener, X509Certificate2 cert, BootAccess access, PasswordVerifier verifier,
        Func<Stream, string, CancellationToken, Task<(AdminInputConnection Worker, DisplaySessionInfo Display)>> start,
        CancellationToken stop, Func<CancellationToken, Task>? rejected = null)
    {
        var limits = new AdmissionRateLimits();
        Task Reject(CancellationToken token) => rejected is not null && limits.Take("alerts", "all", 6)
            ? rejected(token) : Task.CompletedTask;
        var tlsOptions = new SslServerAuthenticationOptions
        {
            ServerCertificate = cert, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        };
        while (true)
        {
            using var socket = await listener.AcceptTcpClientAsync(stop);
            var address = ((IPEndPoint)socket.Client.RemoteEndPoint!).Address;
            string key = AdmissionRateLimits.AddressKey(address);
            if (!LocalAddress(address) || !limits.Take("tls", key, 90)) continue;
            socket.NoDelay = true;
            using var control = new SslStream(socket.GetStream());
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            var ct = deadline.Token;
            Packet hello;
            try
            {
                await control.AuthenticateAsServerAsync(tlsOptions, ct);
                hello = await Wire.Read(control, ct, 16384);
                if (hello == HostStatusProtocol.Request)
                {
                    await Wire.Write(control, HostStatusProtocol.Response, ct);
                    continue;
                }
                bool valid;
                try
                {
                    FullControlProtocol.RequireCurrent(hello);
                    valid = hello.Kind == FullControlProtocol.PasswordRequest &&
                        (hello.Capabilities?.Contains("deflate") == true || hello.Capabilities?.Contains(FullControlProtocol.SignInDeflate) == true) && hello.DeviceKey is { Length: > 0 and <= 160 } &&
                        VideoSettingsProtocol.ValidInitialRequest(hello.VideoSettings, hello.VideoScaling == true) &&
                        limits.Take("login", key, 12) && limits.Take("total", "all", 40) &&
                        limits.CanVerifyPassword(key) && verifier.Verify(hello.Text, hello.Data);
                }
                finally { if (hello.Data is not null) CryptographicOperations.ZeroMemory(hello.Data); }
                if (!valid)
                {
                    limits.PasswordFailed(key);
                    await Reject(ct);
                    await AdmissionFeedback.FromRequest(control, hello).Reject(FullControlProtocol.PasswordRejected, ct);
                    continue;
                }
                using var device = DeviceIdentity.Import(hello.DeviceKey!);
                var nonce = RandomNumberGenerator.GetBytes(32);
                await Wire.Write(control, new(FullControlProtocol.DeviceChallenge, Data: nonce), ct);
                var response = await Wire.Read(control, ct, 2048);
                if (response.Data is not { Length: 64 } signature ||
                    response != new Packet(FullControlProtocol.DeviceProof, Data: signature) ||
                    !DeviceIdentity.Verify(device, nonce, access.Pin, signature))
                {
                    await Reject(ct);
                    await AdmissionFeedback.FromRequest(control, hello).Reject("denied-v2", ct);
                    continue;
                }
                if (!access.SignIn || !access.Allows(DeviceIdentity.Fingerprint(device)))
                {
                    await Reject(ct);
                    await AdmissionFeedback.FromRequest(control, hello).Reject(AdmissionFeedback.SignInDenied, ct);
                    continue;
                }
                // During a WTS transition the old listener can still be reachable.
                // A desktop reconnect must never start another sign-in worker.
                if (hello.SignInGrant is { } grant)
                {
                    await AdmissionFeedback.FromRequest(control, hello).Reject(
                        grant == access.Id ? AdmissionFeedback.DesktopUnavailable : "denied-v2", ct);
                    continue;
                }
            }
            catch (Exception) when (!stop.IsCancellationRequested) { continue; }

            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var (worker, display) = await start(control, hello.DeviceKey!, ct);
            await using var input = worker;
            var topology = ServiceDesktopProtocol.ValidateConsolePrimary(display);
            var requested = (hello.VideoSettings ?? VideoSettingsProtocol.Default) with { MaximumHeight = null };
            var (settings, flags) = new VideoPolicy(MaximumFramesPerSecond: 10).Apply(requested);
            string ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await Wire.Write(control, new(FullControlProtocol.Approved, Text: ticket, Capabilities: ["deflate"], Features: [], SignInGrant: access.Id, EndAfterSignIn: !access.Reconnect,
                InputVersion: InputProtocol.Version, DisplayVersion: DisplayProtocol.TopologyVersion, DisplayState: topology,
                VideoVersion: VideoSettingsProtocol.Version, VideoSettings: settings, VideoLimits: flags), ct);
            while (true)
            {
                using var attachment = await listener.AcceptTcpClientAsync(ct);
                if (!((IPEndPoint)attachment.Client.RemoteEndPoint!).Address.Equals(address)) continue;
                using var video = new SslStream(attachment.GetStream());
                using var bind = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bind.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    await video.AuthenticateAsServerAsync(tlsOptions, bind.Token);
                    if (await Wire.Read(video, bind.Token, 2048) != new Packet("media-v2", Text: ticket)) continue;
                    await Wire.Write(video, new("media-approved-v2"), bind.Token);
                }
                catch (Exception) when (!ct.IsCancellationRequested) { continue; }
                listener.Stop();
                await StreamConsole(control, video, worker, topology, settings.FramesPerSecond, stop);
                return;
            }
        }
    }

    private static async Task StreamConsole(Stream control, Stream media, AdminInputConnection worker,
        DisplaySessionInfo topology, int fps, CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        lifetime.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = lifetime.Token;
        var desktop = worker.Desktop!;
        var gate = new AccessGate();
        gate.Approve(inputVersion: InputProtocol.Version, displayVersion: DisplayProtocol.TopologyVersion,
            videoVersion: VideoSettingsProtocol.Version);
        long sentEpoch = 0;
        var frames = Frames();
        var commands = Commands();
        try
        {
            var first = await Task.WhenAny(frames, commands, worker.Completion);
            await first;
        }
        finally
        {
            gate.Revoke();
            await lifetime.CancelAsync();
            try { await Task.WhenAll(frames, commands); } catch (Exception) { }
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await worker.End(release.Token); } catch (Exception) { }
        }

        async Task Frames()
        {
            long sequence = 0;
            var bounds = topology.Displays.Single(d => d.Id == topology.Selected).Bounds;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1d / fps));
            while (await timer.WaitForNextTickAsync(ct))
            {
                long begin = Stopwatch.GetTimestamp();
                var frame = await desktop.Capture(topology.Selected, ct);
                long capture = Stopwatch.GetTimestamp();
                if (frame.Kind == ServiceDesktopKind.Transition && sequence == 0) continue;
                if (frame.Kind != ServiceDesktopKind.Secure || frame.Width != bounds.Width || frame.Height != bounds.Height ||
                    sequence != 0 && frame.Epoch != Interlocked.Read(ref sentEpoch))
                    throw new IOException("Sign-in desktop changed");
                var (data, _) = DeflateBgra.Encode(frame.Pixels);
                long encoded = Stopwatch.GetTimestamp();
                using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
                write.CancelAfter(TimeSpan.FromSeconds(8));
                await MediaProtocol.Write(media, new(MediaCodec.DeflateBgra, ++sequence,
                    (long)(begin * (10_000_000d / Stopwatch.Frequency)), frame.Width, frame.Height, true, false,
                    Stopwatch.GetElapsedTime(begin, capture).Ticks / 10, Stopwatch.GetElapsedTime(capture, encoded).Ticks / 10,
                    MediaProtocol.EmptyCaptureMetadata(), data, 1, 1), write.Token);
                Interlocked.Exchange(ref sentEpoch, frame.Epoch);
            }
        }

        async Task Commands()
        {
            while (true)
            {
                var packet = await SessionControl.Read(control, ct);
                if (!gate.AcceptControl(packet)) throw new SecurityException();
                long epoch = Interlocked.Read(ref sentEpoch);
                switch (packet.Kind)
                {
                    case "ping-v2":
                        await Wire.Write(control, new("pong-v2", packet.Sequence), ct);
                        break;
                    case "display-ready-v2" when packet.DisplayGeneration == 1 && epoch > 0:
                        desktop.TryConfirmDisplayed(epoch);
                        break;
                    case "input-v2" when packet.DisplayGeneration == 1 && packet.DisplayId is null &&
                        epoch > 0 && desktop.InputEpoch == epoch && packet.Input is { Kind: not "sas" } command:
                        if (command.Kind == "release") await worker.Release(ct);
                        else await worker.Send(command, ct, epoch, stillAuthorized: () => gate.InputAuthorized);
                        break;
                }
            }
        }
    }
}
