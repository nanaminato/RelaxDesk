using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using RelaxDesk.Core;
using RelaxDesk.Windows;

internal static class IndependentDisplaySmoke
{
    const int Width = 3840, Height = 2160;

    public static void RunPhysical()
    {
        WindowsSessionAccess.EnsureAllowed();
        var selection = new WindowsDisplaySelection(null);
        var layout = new DisplaySessionInfo(selection.Topology, [selection.Device], selection.Device, 1);
        var region = DisplayWindowLayout.CalculateIndependent(layout).Single();
        using (ICaptureBackend capture = selection.RequiresGdi
            ? new GdiCaptureBackend(selection) : new DxgiCaptureBackend(selection.Device))
        using (var encoder = new DisplayCaptureEncoder(capture, region, hardware: !selection.RequiresGdi, fps: 30, bitrate: 8_000_000))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            MediaFrame? frame = null;
            while (frame is null && clock.Elapsed < TimeSpan.FromSeconds(5)) frame = encoder.Read(forceKeyFrame: true);
            if (frame is not { KeyFrame: true, Sequence: 1, DisplayGeneration: 1 })
                throw new IOException("Physical display did not produce a bound keyframe");
            using var decoder = new H264Decoder(frame.Width, frame.Height, hardware: false);
            if (decoder.Decode(frame.Data, frame.Timestamp100ns)?.Length != frame.Width * frame.Height * 4)
                throw new IOException("Could not decode the physical display keyframe");
            Console.WriteLine($"PASS physical {frame.Width}x{frame.Height} display via {capture.Name}, hardware={frame.HardwareEncoded}, capture_us={frame.CaptureMicroseconds}, encode_us={frame.EncodeMicroseconds}");
        }
        if (!GraphicsDiagnostics.Resources().Empty) throw new IOException("Physical display probe leaked native resources");
    }

    public static async Task Run()
    {
        var left = new DisplayInfo("left", new(-Width, 0, Width, Height), 0, 96, 96, false, false);
        var main = new DisplayInfo("main", new(0, 0, Width, Height), 0, 96, 96, true, false);
        var layout = new DisplaySessionInfo([left, main], ["left", "main"], "main", 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var certificate = SessionCertificate.Create();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var pairing = new SemaphoreSlim(1);
        using var host = new DisplayVideoSession(layout);
        using var viewer = new DisplayVideoSession(layout);
        await Task.WhenAll(Exchange("left", red: false), Exchange("main", red: true));
        if (!GraphicsDiagnostics.Resources().Empty)
            throw new IOException("Independent display TLS probe leaked native codec resources");
        Console.WriteLine("PASS two independent 3840x2160 H.264 streams over certificate-pinned TLS, decoded to the correct display");

        async Task Exchange(string displayId, bool red)
        {
            using var outgoing = new TcpClient(AddressFamily.InterNetwork);
            TcpClient accepted;
            await pairing.WaitAsync(timeout.Token);
            try
            {
                await outgoing.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
                accepted = await listener.AcceptTcpClientAsync(timeout.Token);
            }
            finally { pairing.Release(); }
            using var incoming = accepted;
            using var server = new SslStream(incoming.GetStream());
            using var client = new SslStream(outgoing.GetStream(), false, (_, peer, _, _) =>
                peer is not null && peer.GetRawCertData().AsSpan().SequenceEqual(certificate.RawData));
            await Task.WhenAll(
                server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, timeout.Token),
                client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, timeout.Token));

            using var sender = await host.Open(server, displayId, timeout.Token);
            using var receiver = await viewer.Accept(client, timeout.Token);
            var reading = receiver.Channel.Read(timeout.Token);
            await sender.Channel.Write(Encode(red), timeout.Token);
            var frame = await reading;
            if (receiver.Channel.DisplayId != displayId || frame.Sequence != 1 || !DecodedColorMatches(frame, red))
                throw new IOException($"Decoded frame did not match its bound display: {displayId}");
        }
    }

    static MediaFrame Encode(bool red)
    {
        using var encoder = new H264Encoder(null, Width, Height, hardware: false, fps: 30, bitrate: 8_000_000);
        var pixels = new byte[Width * Height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + (red ? 2 : 0)] = 220;
            pixels[i + 3] = 255;
        }
        var encoded = encoder.EncodeBgra(pixels, 0, forceKeyFrame: true) ?? throw new IOException("Missing independent keyframe");
        return new(MediaCodec.H264, 1, encoded.Timestamp, Width, Height, encoded.KeyFrame, false, 0, 0, [],
            encoded.Data, DisplayGeneration: 1, VideoGeneration: 1);
    }

    static bool DecodedColorMatches(MediaFrame frame, bool red)
    {
        using var decoder = new H264Decoder(Width, Height, hardware: false);
        var pixels = decoder.Decode(frame.Data, frame.Timestamp100ns) ?? throw new IOException("Missing decoded independent frame");
        int center = (Width * (Height / 2) + Width / 2) * 4;
        return pixels[center + (red ? 2 : 0)] > 160 && pixels[center + (red ? 0 : 2)] < 60;
    }
}
