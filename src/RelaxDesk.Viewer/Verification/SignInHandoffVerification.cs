using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Windows;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    // Actual Viewer, TLS and frames. Both desktops are fixtures. No Windows
    // credentials, input injection, persistent device keys or real clipboard.
    internal static void VerifySignInHandoff(Application app)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cert = SessionCertificate.Create();
        string pin = cert.GetCertHashString(HashAlgorithmName.SHA256);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var grant = Guid.NewGuid();
        var window = new ViewerWindow(null, managed: true) { ShowActivated = false };
        window.ConfigureManagedSessionFixture();
        window._sessionDeviceKeyForVerification = () => ECDsa.Create(key.ExportParameters(true));
        var target = new ConnectionTarget("127.0.0.1", port, true, pin, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            SessionCapabilities.All, Network: NetworkMode.Tcp, FullControl: true, UserName: "fixture");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException(message);
        }

        async Task<SslStream> Accept()
        {
            var socket = await listener.AcceptTcpClientAsync(ct);
            var stream = new SslStream(socket.GetStream());
            try
            {
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, ct);
                return stream;
            }
            catch { stream.Dispose(); throw; }
        }

        async Task Challenge(SslStream control, bool locked)
        {
            byte[] nonce = RandomNumberGenerator.GetBytes(32);
            await Wire.Write(control, new(locked ? FullControlProtocol.LockedConsoleChallenge : FullControlProtocol.DeviceChallenge,
                Data: nonce), ct);
            var proof = await Wire.Read(control, ct);
            Check(locked ? DeviceIdentity.VerifyLockedConsole(key, nonce, pin, proof.Data!) :
                DeviceIdentity.Verify(key, nonce, pin, proof.Data!), "Original device did not sign a new challenge");
        }

        async Task Desktop(int attempt)
        {
            bool login = attempt == 1;
            using var control = await Accept();
            var hello = await Wire.Read(control, ct);
            FullControlProtocol.RequireCurrent(hello);
            Check(hello.Kind == FullControlProtocol.PasswordRequest && hello.DeviceKey == DeviceIdentity.Export(key) &&
                hello.Text == target.UserName && hello.Data!.SequenceEqual(PasswordVerifier.EncodePassword(target.Token)) &&
                hello.ReconnectOnly == !login && hello.SignInGrant == (login ? null : grant) &&
                (login || !hello.RdpTakeover), "Wrong reconnect credentials or mode");
            if (attempt == 2)
            {
                Check(window._reconnectCover is { HasFrame: false }, "Login image retained during handoff");
                await Wire.Write(control, new("admission-desktop-unavailable-v5"), ct);
                return;
            }
            await Challenge(control, false);
            if (login) await Challenge(control, true);
            const int width = 320, height = 180;
            string id = login ? "signin" : "desktop";
            var topology = new DisplaySessionInfo([new(id, new(0, 0, width, height), 0, 96, 96, true, false, new string('A', 64))],
                [id], id, 1);
            string Ticket() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var approval = new Packet(FullControlProtocol.Approved, Text: Ticket(), Capabilities: ["deflate"],
                Features: login ? [] : SessionCapabilities.All, InputVersion: InputProtocol.Version,
                DisplayVersion: DisplayProtocol.TopologyVersion, DisplayState: topology,
                VideoVersion: VideoSettingsProtocol.Version, VideoSettings: hello.VideoSettings! with { MaximumHeight = null },
                DataTicket: login ? null : Ticket(), ClipboardTicket: login ? null : Ticket(),
                AudioTicket: login ? null : Ticket(), SignInGrant: grant);
            await Wire.Write(control, approval, ct);
            async Task<SslStream?> Bind(string channel, string? ticket)
            {
                if (ticket is null) return null;
                var stream = await Accept();
                Check(await Wire.Read(stream, ct) == new Packet(channel + "-v2", Text: ticket), "Wrong attachment");
                await Wire.Write(stream, new(channel + "-approved-v2"), ct);
                return stream;
            }
            using var video = await Bind("media", approval.Text);
            using var files = await Bind("data", approval.DataTicket);
            using var clipboard = await Bind("clipboard", approval.ClipboardTicket);
            using var audio = await Bind("audio", approval.AudioTicket);
            var (data, _) = DeflateBgra.Encode(Enumerable.Repeat((byte)attempt, width * height * 4).ToArray());
            await MediaProtocol.Write(video!, new(MediaCodec.DeflateBgra, 1, 1, width, height,
                true, false, 1, 1, MediaProtocol.EmptyCaptureMetadata(), data, 1, 1), ct);
            while (true)
            {
                var command = await SessionControl.Read(control, ct);
                if (command.Kind == "display-ready-v2") break;
                Check(command.Input is null or { Kind: "release" }, "Input before presentation");
            }
            Check(window._reconnectCover is null && window._inputAuthorized &&
                window._sessionPermissions?.Allows(SessionCapabilities.FileTransfer) == !login, "Desktop did not resume");
            // CPU viewport readiness is posted at Render priority after display-ready.
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Check(window._viewportInputReady, $"Viewport still blocked on attempt {attempt}");
            var move = new RemoteInput("move", X: 20 + attempt, Y: 13);
            window.SendRich(move);
            while (true)
            {
                var command = await SessionControl.Read(control, ct);
                if (command.Input is null or { Kind: "release" }) continue;
                Check(command.Input == move && command.DisplayGeneration == 1, "Stale or missing input after presentation");
                break;
            }
            if (!login) await Wire.Write(control, new("session-ended-v2", Text: "host-ended",
                EndReason: SessionEndReason.ReplacedByViewer), ct);
        }

        window.Loaded += async (_, _) =>
        {
            Task? running = null;
            try
            {
                running = window.RunConnection(target);
                await Desktop(1);
                var elapsed = Stopwatch.StartNew();
                await Desktop(2);
                await Desktop(3);
                await running.WaitAsync(ct);
                Check(window.CurrentPhase == ConnectionPhase.Disconnected && window._connectionGeneration == 3,
                    "Explicit stop triggered another attempt");
                Console.WriteLine($"PASS WPF sign-in EOF, pending desktop, authenticated full session, frames, fresh input and explicit end in {elapsed.ElapsedMilliseconds} ms (loopback fixture)");
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"{e} viewer={window.ConnectionMessage} phase={window.CurrentPhase} failure={window._lastPipelineFailure?.Error}");
                Environment.ExitCode = 1;
            }
            finally
            {
                window.StopConnection();
                if (running is not null) try { await running; } catch { }
                window.Close();
            }
        };
        app.Run(window);
    }
}
