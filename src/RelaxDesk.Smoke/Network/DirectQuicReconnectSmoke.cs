using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core;
using RelaxDesk.Windows;

internal static class DirectQuicReconnectSmoke
{
    public static async Task Run(string hostPath, bool offerUpgrade, bool expectUpgrade)
    {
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
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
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
            _ = await viewer.Video.Read(ct);
            if (viewer.ReadSessionPaths() != new SessionPaths(SessionPath.DirectTcp, SessionPath.DirectTcp) ||
                viewer.SupportsQuicRecovery != expectUpgrade)
                throw new IOException("Initial reconnect frame or negotiated capability did not match expectations");

            if (expectUpgrade)
            {
                Packet offer;
                do { offer = await SessionControl.Read(control, ct); }
                while (offer.Kind != QuicRecoveryProtocol.OfferKind);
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
            }
            await Wire.Write(control, new("ping-v2", 2), ct);
            Packet reply;
            do { reply = await SessionControl.Read(control, ct); }
            while (reply.Kind != "pong-v2" || reply.Sequence != 2);
            if (viewer.ReadSessionPaths().Control != SessionPath.DirectTcp)
                throw new IOException("Direct video upgrade changed the authenticated TCP control path");
            Console.WriteLine(expectUpgrade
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
    }
}
