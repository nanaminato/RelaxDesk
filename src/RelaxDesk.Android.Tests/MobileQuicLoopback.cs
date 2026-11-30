using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core;
using RelaxDesk.Mobile.Media;

internal static class MobileQuicLoopback
{
    internal static async Task Run(string peer, string certificate, string privateKey, string avcFixture)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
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
            using var reliable = await client.OpenReliableStream(ct, QuicAttachment.ControlPriority);
            var video = new DatagramVideoChannel(budget, client.SendAsync, client.ReceiveAsync,
                displayGeneration: true, videoGeneration: true);
            await using var fixture = File.OpenRead(avcFixture);
            var frame = await MediaProtocol.Read(fixture, ct, displayGeneration: true, videoGeneration: true);
            if (frame.Data.Length <= budget || frame.Codec != MediaCodec.H264 || !frame.KeyFrame)
                throw new InvalidDataException("The mobile QUIC fixture requires a multi-datagram AVC keyframe");
            var receivingFrame = video.Read(ct);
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
            using var pending = await client.OpenReliableStream(ct);
            client.Dispose();
            try
            {
                await pending.ReadAtLeastAsync(reply, 1, false, ct);
                throw new InvalidOperationException("Pending mobile stream survived endpoint shutdown");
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
