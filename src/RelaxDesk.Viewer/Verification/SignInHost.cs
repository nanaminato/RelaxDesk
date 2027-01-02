using RelaxDesk.Windows.Verification;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Viewer.Verification;

// Loopback-only synthetic TLS host shared by both Windows viewer contracts.
internal sealed class SignInHost(TcpListener listener, System.Security.Cryptography.X509Certificates.X509Certificate2 cert,
    ECDsa key, string userName, string password, Action checkHidden, Func<bool, RemoteInput, Task> sendInput, CancellationToken ct)
{
    internal byte[]? Wallpaper { get; init; }
    private readonly Guid grant = Guid.NewGuid();
    private readonly string pin = cert.GetCertHashString(HashAlgorithmName.SHA256);

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    private async Task<SslStream> Accept()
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

    private async Task Challenge(SslStream control, bool locked)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        await Wire.Write(control, new(locked ? FullControlProtocol.LockedConsoleChallenge : FullControlProtocol.DeviceChallenge,
            Data: nonce), ct);
        var proof = await Wire.Read(control, ct);
        Check(locked ? DeviceIdentity.VerifyLockedConsole(key, nonce, pin, proof.Data!) :
            DeviceIdentity.Verify(key, nonce, pin, proof.Data!), "Original device did not sign a new challenge");
    }

    internal async Task Desktop(int attempt, bool endAfterSignIn = false, bool wrongGrant = false, InputMarkerProbe? probe = null,
        bool desktopReconnect = false, bool secureAttention = false)
    {
        bool initial = attempt == 1;
        bool login = initial && probe is null && !desktopReconnect;
        using var control = await Accept();
        var hello = await Wire.Read(control, ct);
        FullControlProtocol.RequireCurrent(hello);
        Check(hello.Kind == FullControlProtocol.PasswordRequest && hello.DeviceKey == DeviceIdentity.Export(key) &&
            hello.Text == userName && hello.Data!.SequenceEqual(PasswordVerifier.EncodePassword(password)) &&
            hello.ReconnectOnly == !initial && hello.SignInGrant == (initial || desktopReconnect ? null : grant) &&
            (initial || !hello.RdpTakeover), "Wrong reconnect credentials or mode");
        if (attempt == 2) checkHidden();
        if (attempt == 2 && !desktopReconnect)
        {
            await Wire.Write(control, new("admission-desktop-unavailable-v5"), ct);
            return;
        }
        await Challenge(control, false);
        if (login) await Challenge(control, true);
        int width = probe is null ? 320 : InputMarkerProbe.Width;
        int height = probe is null ? 180 : InputMarkerProbe.Height;
        string id = login ? "signin" : "desktop";
        var topology = new DisplaySessionInfo([new(id, new(0, 0, width, height), 0, 96, 96, true, false, new string('A', 64))],
            [id], id, 1);
        string Ticket() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var approval = new Packet(FullControlProtocol.Approved, Text: Ticket(), Capabilities: probe is null ? ["deflate"] : ["h264"],
            Features: login ? [] : SessionCapabilities.All, InputVersion: InputProtocol.Version,
            DisplayVersion: DisplayProtocol.TopologyVersion, DisplayState: topology,
            VideoVersion: VideoSettingsProtocol.Version, VideoSettings: hello.VideoSettings! with { MaximumHeight = null },
            DataTicket: login ? null : Ticket(), ClipboardTicket: login ? null : Ticket(),
            AudioTicket: login ? null : Ticket(), SignInGrant: desktopReconnect || probe is not null ? null : wrongGrant ? Guid.NewGuid() : grant,
            EndAfterSignIn: endAfterSignIn);
        if (secureAttention) approval = approval with { LockedConsoleSas = true, SignInGrant = null };
        if (Wallpaper is not null && !login)
        {
            Check(hello.Capabilities?.Contains(WallpaperThumbnailProtocol.Capability) == true, "Missing wallpaper negotiation");
            approval = approval with { Capabilities = ["deflate", WallpaperThumbnailProtocol.Capability] };
        }
        await Wire.Write(control, approval, ct);
        if (wrongGrant) return;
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
        if (probe is not null)
        {
            await probe.Run(control, video!, ct);
            await Wire.Write(control, new("session-ended-v2", Text: "host-ended", EndReason: SessionEndReason.ReplacedByViewer), ct);
            return;
        }
        if (!login && Wallpaper is { } jpeg)
        {
            var request = await SessionControl.Read(control, ct);
            Check(WallpaperThumbnailProtocol.ValidRequest(request), "Invalid wallpaper request");
            await Wire.Write(control, WallpaperThumbnailProtocol.Response(request.Sequence, 96, 54, jpeg,
                Convert.ToHexString(SHA256.HashData(jpeg))), ct);
        }
        var (data, _) = DeflateBgra.Encode(Enumerable.Repeat((byte)attempt, width * height * 4).ToArray());
        await MediaProtocol.Write(video!, new(MediaCodec.DeflateBgra, 1, 1, width, height,
            true, false, 1, 1, MediaProtocol.EmptyCaptureMetadata(), data, 1, 1), ct);
        while (true)
        {
            var command = await SessionControl.Read(control, ct);
            if (command.Kind == "display-ready-v2") break;
            Check(command.Input is null or { Kind: "release" }, "Input before presentation");
        }
        // Deliberately send metadata after presentation to exercise the delayed control path.
        if (hello.RequestEncoderStatus && probe is null)
        {
            var status = new VideoEncoderStatus(MediaCodec.DeflateBgra, false, "fixture-private-encoder", width, height,
                1, 30, null, EncoderRateMode.Unknown, null, EncoderFallbackReason.None,
                CaptureWidth: width, CaptureHeight: height);
            await Wire.Write(control, new(VideoEncoderStatusProtocol.Kind, 1, EncoderStatus: status), ct);
        }
        var move = new RemoteInput("move", X: 20 + attempt, Y: 13);
        await sendInput(login, move);
        while (true)
        {
            var command = await SessionControl.Read(control, ct);
            if (command.Input is null or { Kind: "release" }) continue;
            Check(command.Input == move && command.DisplayGeneration == 1, "Stale or missing input after presentation");
            break;
        }
        if (secureAttention)
        {
            var command = await SessionControl.Read(control, ct);
            Check(command.Input == new RemoteInput("sas") && command.DisplayGeneration == 1 && command.DisplayId is null,
                "Missing authorized locked console shortcut");
            await Wire.Write(control, new("session-ended-v2", Text: "host-ended", EndReason: SessionEndReason.ReplacedByViewer), ct);
            return;
        }
        if (desktopReconnect)
        {
            if (initial) return; // Transport EOF on a fully authorized desktop.
            video!.Dispose();
            await Task.Delay(250, ct);
        }
        if (!login) await Wire.Write(control, new("session-ended-v2", Text: "host-ended",
            EndReason: SessionEndReason.ReplacedByViewer), ct);
    }
}
