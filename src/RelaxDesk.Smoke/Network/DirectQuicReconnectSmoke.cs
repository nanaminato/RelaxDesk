using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Smoke.Support;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Smoke.Network;

internal static class DirectQuicReconnectSmoke
{
    public static async Task Run(string hostPath, string mode)
    {
        bool offerUpgrade = mode != "tcp";
        bool expectUpgrade = mode is "upgrade" or "cancel" or "probe-failure";
        var fixture = Directory.CreateTempSubdirectory("relaxdesk-quic-reconnect-");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        const string user = "quic-smoke";
        string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var start = ChildProcess.Create(hostPath, "--shell", "--file-root", fixture.FullName,
            "127.0.0.1", port.ToString(), "test-software");
        start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(PasswordVerifier.Create(user, secret));
        using var host = Process.Start(start) ?? throw new IOException("Host launch failed");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var ct = deadline.Token;
        UdpLossRelay? udp = null;
        using var viewer = new SessionClient
        {
            Network = NetworkMode.Tcp,
            RequestQuicRecovery = true,
            RecoverDirectQuicAfterTcpReconnect = offerUpgrade,
            RequestFileResume = false,
            OpenDeviceKey = () => ECDsa.Create(ECCurve.NamedCurves.nistP256),
            ConnectQuic = (endpoint, certificate) =>
            {
                if (mode == "probe-failure") throw new IOException("Injected QUIC attachment failure");
                udp = new UdpLossRelay(endpoint);
                return WindowsQuicDatagrams.Connect(udp.Endpoint, certificate);
            }
        };
        try
        {
            string pin = (await ReadEvent("listening")).GetProperty("serverFingerprint").GetString() ??
                         throw new IOException("Missing Host pin");
            var connecting = viewer.ConnectWithPassword("127.0.0.1", port, pin, user, secret,
                (_, _) => throw new IOException("Reconnect requested new certificate trust"), ct, reconnectOnly: true);
            var approval = await ReadEvent("approval-request");
            if (!approval.GetProperty("reconnectOnly").GetBoolean() ||
                string.IsNullOrEmpty(approval.GetProperty("deviceFingerprint").GetString()))
                throw new IOException("Host did not verify the reconnect device");
            await host.StandardInput.WriteLineAsync("APPROVE " + approval.GetProperty("sessionId").GetString());
            await host.StandardInput.FlushAsync(ct);
            await connecting;
            var control = viewer.Control;
            if (viewer.DisplayState is { } display)
                await Wire.Write(control, new("display-ready-v2", 1, DisplayGeneration: display.Generation), ct);
            var firstTcp = await viewer.Video.Read(ct);
            if (viewer.ReadSessionPaths() != new SessionPaths(SessionPath.DirectTcp, SessionPath.DirectTcp) ||
                viewer.SupportsQuicRecovery != expectUpgrade)
                throw new IOException("Initial reconnect frame or negotiated capability did not match expectations");

            switch (mode)
            {
                case "cancel":
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(4));
                    viewer.Dispose();
                    var ended = await ReadEvent("session-ended");
                    if (ended.GetProperty("sessionId").GetString() != approval.GetProperty("sessionId").GetString() ||
                        udp is not null)
                        throw new IOException("Closing the TCP session did not cancel its pending QUIC upgrade");
                    await ReadEvent("listening");
                    Console.WriteLine("PASS Closing the TCP reconnect cancels the pending QUIC upgrade and Host listens again");
                    return;
                }
                case "probe-failure":
                {
                    var offer = await ReadRecoveryOffer();
                    var rejected = await viewer.ProbeQuicRecovery(offer, ct);
                    if (rejected != QuicRecoveryProtocol.Result(offer.Sequence, 0))
                        throw new IOException("Failed direct QUIC probe reported a usable attachment");
                    await Wire.Write(control, rejected, ct);
                    var nextTcp = await viewer.Video.Read(ct);
                    if (nextTcp.Sequence <= firstTcp.Sequence ||
                        viewer.ReadSessionPaths() != new SessionPaths(SessionPath.DirectTcp, SessionPath.DirectTcp))
                        throw new IOException("Failed direct QUIC probe interrupted TCP video");
                    break;
                }
                default:
                {
                    if (expectUpgrade)
                    {
                        var offer = await ReadRecoveryOffer();
                        var accepted = await viewer.ProbeQuicRecovery(offer, ct);
                        if (accepted.Width <= 0) throw new IOException("Direct QUIC recovery attachment did not bind");
                        await Wire.Write(control, accepted, ct);
                        MediaFrame upgraded;
                        do { upgraded = await viewer.Video.Read(ct); }
                        while (viewer.ReadSessionPaths().Video != SessionPath.DirectQuic);
                        var fault = udp ?? throw new IOException("QUIC recovery did not open the UDP fixture");
                        fault.EnableLoss(every: 1);
                        MediaFrame fallback;
                        do { fallback = await viewer.Video.Read(ct); }
                        while (viewer.ReadSessionPaths().Video != SessionPath.DirectTcp);
                        if (fault.Dropped == 0 || !fallback.KeyFrame || fallback.Sequence <= upgraded.Sequence)
                            throw new IOException("The original TCP video stream did not deliver a fresh key frame after the UDP fault");
                        Console.WriteLine("PASS Loss of recovered direct QUIC video restores the original TCP video stream");

                        await fault.DisposeAsync();
                        udp = null;
                        var retryOffer = ReadRecoveryOffer();
                        Task<MediaFrame> next = viewer.Video.Read(ct);
                        int tcpFrames = 0;
                        while (await Task.WhenAny(retryOffer, next) == next)
                        {
                            if ((await next).Sequence > fallback.Sequence) tcpFrames++;
                            next = viewer.Video.Read(ct);
                        }
                        var retry = await retryOffer;
                        if (tcpFrames == 0 || retry.Sequence <= offer.Sequence || retry.QuicTicket == offer.QuicTicket)
                            throw new IOException("Direct QUIC retry did not preserve TCP video and use a fresh offer and ticket");
                        var retryResult = await viewer.ProbeQuicRecovery(retry, ct);
                        if (retryResult.Width <= 0) throw new IOException("Second direct QUIC attachment did not bind");
                        await Wire.Write(control, retryResult, ct);
                        var restored = await next;
                        while (viewer.ReadSessionPaths().Video != SessionPath.DirectQuic)
                            restored = await viewer.Video.Read(ct);
                        if (!restored.KeyFrame || restored.Sequence <= fallback.Sequence)
                            throw new IOException("The second direct QUIC upgrade did not deliver a fresh key frame");
                        Console.WriteLine("PASS Direct video upgrades again with a fresh QUIC ticket after TCP fallback");
                    }

                    break;
                }
            }

            await Wire.Write(control, new("ping-v2", 2), ct);
            Packet reply;
            do { reply = await SessionControl.Read(control, ct); }
            while (reply.Kind != "pong-v2" || reply.Sequence != 2);
            if (viewer.ReadSessionPaths().Control != SessionPath.DirectTcp)
                throw new IOException("Direct video upgrade changed the authenticated TCP control path");
            Console.WriteLine(mode == "probe-failure"
                ? "PASS Failed direct QUIC probe preserves TCP video and control"
                : expectUpgrade
                    ? "PASS Direct TCP reconnect presents a first frame and upgrades video to QUIC on the original TCP control flow"
                    : offerUpgrade
                        ? "PASS Legacy Host ignores the direct QUIC reconnect capability and preserves TCP video and control"
                        : "PASS Explicit TCP reconnect does not negotiate a QUIC video upgrade");
        }
        finally
        {
            if (udp is not null) await udp.DisposeAsync();
            if (!host.HasExited) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
            fixture.Delete();
        }

        async Task<JsonElement> ReadEvent(string expected)
        {
            while (await host.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                using var document = JsonDocument.Parse(line[9..]);
                if (document.RootElement.GetProperty("type").GetString() == expected)
                    return document.RootElement.Clone();
            }
            throw new IOException($"Host did not report {expected}");
        }

        async Task<Packet> ReadRecoveryOffer()
        {
            Packet packet;
            do { packet = await SessionControl.Read(viewer.Control, ct); }
            while (packet.Kind != QuicRecoveryProtocol.OfferKind);
            return packet;
        }
    }
}