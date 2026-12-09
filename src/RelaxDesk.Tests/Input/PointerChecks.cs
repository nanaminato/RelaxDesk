using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Tests.Input;

internal static class PointerChecks
{
    public static async Task<int> Run(bool includeTls = true)
    {
        int count = 0;
        void Check(bool ok) { if (!ok) throw new Exception($"Pointer check {count + 1} failed"); count++; }
        void Reject(Action action)
        {
            bool rejected = false;
            try { action(); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected);
        }

        // Non-shape modes round-trip with and without display generation.
        foreach (var mode in new[] { RemoteCursorMode.Default, RemoteCursorMode.Hidden, RemoteCursorMode.HostManaged })
        {
            var plain = PointerProtocol.Encode(new(mode), displayVersion: false);
            Check(PointerProtocol.ValidPacket(plain, displayVersion: false));
            Check(!PointerProtocol.ValidPacket(plain, displayVersion: true));
            var withGen = PointerProtocol.Encode(new(mode, DisplayGeneration: 3), displayVersion: true);
            Check(PointerProtocol.ValidPacket(withGen, displayVersion: true));
            Check(!PointerProtocol.ValidPacket(withGen, displayVersion: false));
            Check(!PointerProtocol.ValidPacket(plain with { Sequence = 1 }));
            Reject(() => PointerProtocol.Validate(new(mode, Width: 1)));
            Reject(() => PointerProtocol.Validate(new(mode, Data: [1])));
            Reject(() => PointerProtocol.Validate(new(mode, Compressed: true)));
        }

        // Small raw shape (<64 bytes) and compressed shapes (>=64 bytes) across types 1, 2, and 4.
        byte[] smallMono = [0xFF, 0x80]; // 8x2 monochrome (8x1 visible)
        Check(PointerProtocol.TryCreateShape(1, 8, 2, 1, 3, 0, smallMono, 1, out var monoUpdate));
        Check(!monoUpdate.Compressed && PointerProtocol.ValidPacket(PointerProtocol.Encode(monoUpdate, true), true));
        Check(PointerProtocol.ExpandShape(monoUpdate, true).SequenceEqual(smallMono));

        byte[] color32 = new byte[32 * 32 * 4];
        for (int i = 0; i < color32.Length; i += 4)
        {
            color32[i] = (byte)(i % 251);
            color32[i + 1] = 80;
            color32[i + 2] = 160;
            color32[i + 3] = (byte)((i / 4) % 3 == 0 ? 0 : 255);
        }
        Check(PointerProtocol.TryCreateShape(2, 32, 32, 128, 6, 2, color32, 2, out var colorUpdate));
        Check(colorUpdate.Compressed && colorUpdate.Data!.Length < color32.Length);
        Check(PointerProtocol.ExpandShape(colorUpdate, true).SequenceEqual(color32));

        byte[] masked16 = new byte[16 * 16 * 4];
        for (int i = 0; i < masked16.Length; i += 4)
        {
            masked16[i] = masked16[i + 1] = masked16[i + 2] = (byte)((i / 4) % 2 * 255);
            masked16[i + 3] = (byte)((i / 4) % 2 * 255);
        }
        Check(PointerProtocol.TryCreateShape(4, 16, 16, 64, 8, 8, masked16, 0, out var maskedUpdate));
        Check(PointerProtocol.ExpandShape(maskedUpdate, false).SequenceEqual(masked16));

        // Reject invalid masked alpha, dimensions, hotspots, pitch, and corrupted payloads.
        byte[] badMasked = (byte[])masked16.Clone();
        badMasked[3] = 128;
        Check(!PointerProtocol.TryCreateShape(4, 16, 16, 64, 0, 0, badMasked, 0, out _));
        Check(!PointerProtocol.TryCreateShape(1, 8, 3, 1, 0, 0, [1, 2, 3], 0, out _)); // odd monochrome height
        Check(!PointerProtocol.TryCreateShape(2, 257, 16, 257 * 4, 0, 0, new byte[257 * 16 * 4], 0, out _)); // exceeds MaxWidth
        Check(!PointerProtocol.TryCreateShape(2, 16, 16, 64, 16, 0, masked16, 0, out _)); // HotspotX out of bounds
        Check(!PointerProtocol.TryCreateShape(1, 8, 2, 1, 0, 1, smallMono, 0, out _)); // HotspotY >= visibleHeight (1)
        Check(!PointerProtocol.TryCreateShape(3, 16, 16, 64, 0, 0, masked16, 0, out _)); // HostManaged type cannot carry shape

        byte[] corrupted = (byte[])colorUpdate.Data!.Clone();
        corrupted[^1] ^= 0xFF;
        Reject(() => PointerProtocol.ExpandShape(colorUpdate with { Data = corrupted }, true));
        byte[] inflatedClaim = (byte[])colorUpdate.Data.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(inflatedClaim, PointerProtocol.MaxUncompressedBytes + 4);
        Reject(() => PointerProtocol.Validate(colorUpdate with { Data = inflatedClaim }, true));

        // AccessGate and ClipboardTextProtocol reject pointer fields on client packets.
        var gate = new AccessGate();
        gate.Approve(inputVersion: InputProtocol.Version, displayVersion: DisplayProtocol.TopologyVersion, videoVersion: VideoSettingsProtocol.Version);
        Check(!gate.AcceptControl(new Packet("ping-v2", 1, PointerSync: true)));
        Check(!gate.AcceptControl(new Packet("ping-v2", 1, Pointer: new(RemoteCursorMode.Default))));
        Check(!gate.Accept(new Packet("input-v2", 1, Input: new("move", X: 10, Y: 20), DisplayGeneration: 1, PointerSync: true)));
        Check(!gate.Accept(new Packet("input-v2", 1, Input: new("move", X: 10, Y: 20), DisplayGeneration: 1, Pointer: new(RemoteCursorMode.Default))));
        var validClip = ClipboardTextProtocol.Encode(new(Guid.NewGuid().ToString("N"), 1, "hello"), 1);
        Check(ClipboardTextProtocol.IsValid(validClip));
        Check(!ClipboardTextProtocol.IsValid(validClip with { PointerSync = true }));
        Check(!ClipboardTextProtocol.IsValid(validClip with { Pointer = new(RemoteCursorMode.Default) }));

        if (!includeTls) return count;

        // TLS handshake negotiation: modern host, legacy host compatibility, and unsolicited offer rejection.
        foreach (string scenario in new[] { "negotiated", "legacy-host", "unsolicited", "unexpected-payload" })
        {
            using var cert = SessionCertificate.Create();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var ct = cts.Token;
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var displayState = new DisplaySessionInfo([new("one", new(0, 0, 640, 360), 0, 96, 96, true, false, new string('A', 64))], ["one", "all"], "one", 1);

            var server = Task.Run(async () =>
            {
                async Task<SslStream> Accept()
                {
                    var sock = await listener.AcceptTcpClientAsync(ct);
                    var tls = new SslStream(sock.GetStream());
                    try { await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, ct); return tls; }
                    catch { tls.Dispose(); sock.Dispose(); throw; }
                }
                using var control = await Accept();
                var hello = await Wire.Read(control, ct);
                Check(hello.PointerSync == (scenario == "unsolicited" ? null : true));
                var approval = new Packet(
                    FullControlProtocol.Approved,
                    Text: new string('A', 64),
                    Capabilities: ["deflate"],
                    Features: SessionCapabilities.All,
                    InputVersion: InputProtocol.Version,
                    DisplayVersion: DisplayProtocol.TopologyVersion,
                    DisplayState: displayState,
                    VideoVersion: VideoSettingsProtocol.Version,
                    VideoSettings: VideoSettingsProtocol.Default,
                    DataTicket: new string('B', 64),
                    ClipboardTicket: new string('C', 64),
                    AudioTicket: new string('D', 64),
                    PointerSync: scenario is "negotiated" or "unsolicited" ? true : null,
                    Pointer: scenario == "unexpected-payload" ? new(RemoteCursorMode.Default) : null);
                await Wire.Write(control, approval, ct);
                if (scenario is "unsolicited" or "unexpected-payload") return;

                var channels = new List<SslStream>();
                try
                {
                    foreach (var (name, ticket) in new[] { ("media", approval.Text), ("data", approval.DataTicket), ("clipboard", approval.ClipboardTicket), ("audio", approval.AudioTicket) })
                    {
                        var tls = await Accept();
                        channels.Add(tls);
                        _ = await Wire.Read(tls, ct);
                        await Wire.Write(tls, new(name + "-approved-v2"), ct);
                    }
                    await Wire.Read(control, ct);
                }
                catch (IOException) { }
                finally { foreach (var ch in channels) ch.Dispose(); }
            }, ct);

            using (var client = new SessionClient { RequestPointerSync = scenario != "unsolicited" })
            {
                if (scenario is "unsolicited" or "unexpected-payload")
                {
                    bool failed = false;
                    try { await client.ConnectByApproval("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, ct); }
                    catch (AuthenticationException) { failed = true; }
                    Check(failed);
                }
                else
                {
                    await client.ConnectByApproval("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, ct);
                    Check(client.SupportsPointerSync == (scenario == "negotiated"));
                }
            }
            await server;
        }

        return count;
    }
}