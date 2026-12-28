using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Mobile.Media;

internal static class MobileQuicLoopback
{
    internal static async Task Run(string peer, string certificate, string privateKey, string avcFixture,
        bool expectStatistics, bool silentLoss = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        var options = new ProcessStartInfo(peer)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        options.ArgumentList.Add(certificate);
        options.ArgumentList.Add(privateKey);
        options.ArgumentList.Add("--serve");
        using var server = Process.Start(options) ?? throw new IOException("Mobile QUIC test peer did not start");
        try
        {
            if (!int.TryParse(await server.StandardOutput.ReadLineAsync(ct), out int port))
                throw new IOException("Mobile QUIC test peer did not publish its port");
            if (!MobileQuicDatagrams.ReliableStreamsAvailable)
                throw new IOException("Mobile native QUIC ABI 2 is unavailable");
            using var pin = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(certificate, ct));
            using var client = MobileQuicDatagrams.Connect(new(IPAddress.Loopback, port), pin);
            byte[] bytes = [15, 86, 31, 23];
            int budget = await client.WaitForBudget(ct);
            await client.SendAsync(bytes, ct);
            if (!(await client.ReceiveAsync(ct)).Span.SequenceEqual(bytes))
                throw new IOException("Managed mobile QUIC datagram mismatch");
            var statistics = client.ReadPathStatistics();
            if (expectStatistics ? statistics is not { RttMicroseconds: > 0, ReceivedPackets: > 0, Send: { SentPackets: > 0 } }
                : statistics is not null || client.ReadPathStatistics() is not null)
                throw new IOException("Managed mobile QUIC statistics did not match the native library capabilities");
            Console.WriteLine(expectStatistics ? "PASS managed mobile QUIC publishes RTT and packet counters" :
                "PASS older mobile QUIC ABI 2 continues without optional statistics");
            using var reliable = await client.OpenReliableStream(ct, QuicAttachment.ControlPriority);
            var video = new DatagramVideoChannel(budget, client.SendAsync, client.ReceiveAsync,
                displayGeneration: true, videoGeneration: true, detectSilence: true);
            await using var fixture = File.OpenRead(avcFixture);
            var frame = await MediaProtocol.Read(fixture, ct, displayGeneration: true, videoGeneration: true);
            if (frame.Data.Length <= budget || frame.Codec != MediaCodec.H264 || !frame.KeyFrame)
                throw new InvalidDataException("The mobile QUIC fixture requires a multi-datagram AVC keyframe");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var standbySocket = new TcpClient();
            var accept = listener.AcceptTcpClientAsync(ct);
            await standbySocket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
            using var standbyPeer = await accept;
            using var standby = new SslStream(standbySocket.GetStream(), false,
                (_, certificate, _, _) => certificate is not null && certificate.GetRawCertData().SequenceEqual(pin.RawData));
            using var sender = new SslStream(standbyPeer.GetStream());
            using var standbyIdentity = X509Certificate2.CreateFromPemFile(certificate, privateKey);
            await Task.WhenAll(
                sender.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = standbyIdentity }, ct),
                standby.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, ct));
            string? fallbackReason = null;
            var fallback = new AutoFallbackVideoChannel(video, new TcpTlsVideoChannel(standby, true, true),
                standby, () => { }, reason => fallbackReason = reason);
            var receivingFrame = fallback.Read(ct);
            await video.Write(frame, ct);
            await reliable.WriteAsync(bytes, ct);
            var reply = new byte[bytes.Length];
            await reliable.ReadExactlyAsync(reply, ct);
            if (!reply.SequenceEqual(bytes) || await reliable.ReadAsync(reply, ct) != 0)
                throw new IOException("Managed mobile QUIC reliable stream mismatch");
            var assembled = await receivingFrame;
            if (!assembled.KeyFrame || assembled.DisplayGeneration != frame.DisplayGeneration ||
                assembled.VideoGeneration != frame.VideoGeneration || !assembled.Data.SequenceEqual(frame.Data))
                throw new IOException("Mobile QUIC video frame assembly mismatch");
            if (new AvcFrameGate().Accept(assembled) != FrameAction.Reconfigure ||
                !AvcAccessUnit.TryGetCodecSpecificData(assembled.Data, out _, out _))
                throw new IOException("Reassembled AVC keyframe was rejected by the Android decoder gate");
            var resumeFrame = frame with { Sequence = frame.Sequence + 1 };
            using var pending = await client.OpenReliableStream(ct);
            var receivingStandby = fallback.Read(ct);
            await server.StandardInput.WriteLineAsync((silentLoss ? "BLACKHOLE" : "CUT").AsMemory(), ct);
            await server.StandardInput.FlushAsync(ct);
            if (await Wire.Read(sender, ct) != QuicRecoveryProtocol.Fallback(0))
                throw new IOException("Lost mobile QUIC path did not request TCP fallback");
            await new TcpTlsVideoChannel(sender, true, true).Write(resumeFrame, ct);
            var recovered = await receivingStandby;
            var expectedReason = silentLoss ? "udp-datagrams-silent" : "udp-interrupted";
            if (fallback.TransportName != "TCP/TLS" || fallback.TransportRevision != 1 || fallbackReason != expectedReason ||
                !recovered.KeyFrame || recovered.Sequence != resumeFrame.Sequence || !recovered.Data.SequenceEqual(frame.Data))
                throw new IOException("Mobile video did not switch to the pinned TCP keyframe");
            Console.WriteLine($"PASS mobile QUIC video switches to a pinned TCP keyframe after {fallbackReason}");
            try
            {
                await pending.ReadAtLeastAsync(reply, 1, false, ct);
                throw new InvalidOperationException("Pending mobile stream survived peer shutdown");
            }
            catch (IOException) { }
            Console.WriteLine("PASS managed mobile QUIC AVC decoder admission, prioritized reliable stream, EOF and endpoint shutdown");
        }
        finally
        {
            server.StandardInput.Close();
            try { await server.WaitForExitAsync(ct); }
            catch (OperationCanceledException)
            {
                if (!server.HasExited) server.Kill(entireProcessTree: true);
                throw;
            }
        }
    }
}
