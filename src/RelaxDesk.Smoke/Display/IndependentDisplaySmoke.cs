using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Smoke.Display;

internal static class IndependentDisplaySmoke
{
    private const int Width = 3840, Height = 2160;

    public static void RunQualityBudget()
    {
        var bounds = new DisplayBounds(0, 0, 1280, 720);
        var region = new DisplayWindowRegion("synthetic", 3, bounds, bounds, bounds);
        using var capture = new BudgetCapture(bounds.Width, bounds.Height);
        string? fallback = null;
        using var encoder = new DisplayCaptureEncoder(capture, region, hardware: false, fps: 30,
            bitrate: VideoSettingsProtocol.MinimumBitrate, videoGeneration: 2, diagnostic: message => fallback = message,
            rateControl: VideoRateControlPreference.ConstantQuality, qualityQp: 12);
        if (encoder.EffectiveFramesPerSecond != 6)
            throw new IOException("Independent frame-rate ceiling did not reflect the 100 kbit/s budget");
        var first = encoder.Read(forceKeyFrame: true);
        if (first is not { Sequence: 1, KeyFrame: true } || encoder.ReadRateControl() is not { Mode: 3 })
            throw new IOException("Independent quality-budget fixture did not start in CQ");
        capture.FillPattern();
        if (encoder.Read(forceKeyFrame: true) is not null ||
            fallback?.StartsWith("display_quality_budget_exceeded", StringComparison.Ordinal) != true)
            throw new IOException("An over-budget CQ frame was admitted");
        capture.Clear();
        var recovered = encoder.Read(forceKeyFrame: false);
        if (recovered is not { Sequence: 2, KeyFrame: true, DisplayGeneration: 3, VideoGeneration: 2 } ||
            encoder.ReadRateControl() is not { Mode: 0, MeanBitrate: 100_000 })
            throw new IOException("Independent stream did not recover with a CBR keyframe on its original binding");
        using var decoder = new H264Decoder(bounds.Width, bounds.Height, hardware: false);
        if (decoder.Decode(first.Data, first.Timestamp100Ns) is null ||
            decoder.Decode(recovered.Data, recovered.Timestamp100Ns) is null)
            throw new IOException("Independent decoder could not follow the CQ-to-CBR transition");
        Console.WriteLine("PASS independent CQ reached its 100 kbit/s budget and recovered with a CBR keyframe and a 6 FPS ceiling");
    }

    private sealed class BudgetCapture(int width, int height) : ICaptureBackend
    {
        private readonly byte[] _pixels = new byte[width * height * 4];
        private static readonly CaptureMetadata Metadata = new(0, 0, [], [], 0, 0, false, 0, 0, 0, 0, 0, 0, []);

        public string Name => "quality-budget-fixture";
        public CapturedFrame Capture(int timeoutMilliseconds = 100) => new(width, height, _pixels, Metadata);
        public byte[] ReadPixels(CapturedFrame frame) => _pixels;
        public void FillPattern()
        {
            var colors = new byte[width / 8 * (height / 8)];
            new Random(42).NextBytes(colors);
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int index = (y * width + x) * 4;
                _pixels[index] = _pixels[index + 1] = _pixels[index + 2] = colors[y / 8 * (width / 8) + x / 8];
            }
        }

        public void Clear() => Array.Clear(_pixels);
        public void Dispose() { }
    }

    public static void RunPhysical(bool softwareScaled = false, bool failHardware = false, bool failDuringEncode = false)
        => Run(physical: new WindowsDisplaySelection(null), softwareScaled: softwareScaled, failHardware: failHardware,
            failDuringEncode: failDuringEncode).GetAwaiter().GetResult();

    private static MediaFrame[] CapturePhysical(WindowsDisplaySelection selection, DisplayWindowRegion region, bool softwareScaled,
        CancellationToken cancellation, bool failHardware, bool failDuringEncode)
    {
        WindowsSessionAccess.EnsureAllowed();
        string? fallback = null;
        bool verifySoftwarePacing = softwareScaled && !failDuringEncode;
        int fps = verifySoftwarePacing ? 144 : 30;
        using (ICaptureBackend capture = verifySoftwarePacing || selection.RequiresGdi
                   ? new GdiCaptureBackend(selection) : new DxgiCaptureBackend(selection.Device))
        using (var encoder = new DisplayCaptureEncoder(capture, region,
                   hardware: capture is DxgiCaptureBackend, fps, bitrate: 8_000_000, videoGeneration: 1,
                   gopSeconds: 0, diagnostic: message => fallback = message, failHardwareForVerification: failHardware,
                   failDuringEncodeForVerification: failDuringEncode))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            MediaFrame? frame = null;
            while (frame is null && clock.Elapsed < TimeSpan.FromSeconds(5))
            {
                cancellation.ThrowIfCancellationRequested();
                frame = encoder.Read(forceKeyFrame: true);
            }
            if (frame is not { KeyFrame: true, Sequence: 1, DisplayGeneration: 1 })
                throw new IOException("Physical display did not produce a bound keyframe");
            if (failHardware && (frame.HardwareEncoded || fallback?.StartsWith("display_encoder_fallback", StringComparison.Ordinal) != true))
                throw new IOException("The display did not recover using software encoding");
            Console.WriteLine($"Physical {selection.Bounds.Width}x{selection.Bounds.Height} display via {capture.Name}, encoded={frame.Width}x{frame.Height}, hardware={frame.HardwareEncoded}, capture_us={frame.CaptureMicroseconds}, encode_us={frame.EncodeMicroseconds}");
            if (verifySoftwarePacing)
            {
                var sample = new List<MediaFrame> { frame };
                while (sample.Count < 8)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var next = encoder.Read(forceKeyFrame: true);
                    if (next is { HardwareEncoded: false, KeyFrame: true } && next.Sequence == sample.Count + 1)
                        sample.Add(next);
                    else if (next is not null)
                        throw new IOException("Software pacing changed the stream sequence or encoding path");
                }
                Console.WriteLine($"Independent software pacing requested_fps={fps} effective_fps={encoder.EffectiveFramesPerSecond} encoded_frames={sample.Count}");
                return [.. sample];
            }
            if (!failDuringEncode) return [frame];
            if (!frame.HardwareEncoded)
                throw new IOException("Runtime fallback fixture did not start with hardware encoding");
            var recovered = encoder.Read(forceKeyFrame: true);
            if (recovered is not { Sequence: 2, DisplayGeneration: 1, VideoGeneration: 1, HardwareEncoded: false, KeyFrame: true } ||
                fallback?.StartsWith("display_encoder_runtime_fallback", StringComparison.Ordinal) != true)
                throw new IOException("The independent stream did not preserve its binding during runtime fallback");
            Console.WriteLine($"Recovered {recovered.Width}x{recovered.Height} software keyframe, capture_us={recovered.CaptureMicroseconds}, encode_us={recovered.EncodeMicroseconds}");
            return [frame, recovered];
        }
    }

    public static async Task Run(WindowsDisplaySelection? physical = null, bool softwareScaled = false, bool failHardware = false,
        bool failDuringEncode = false)
    {
        var left = new DisplayInfo("left", new(-Width, 0, Width, Height), 0, 96, 96, false, false);
        var main = new DisplayInfo("main", new(0, 0, Width, Height), 0, 96, 96, true, false);
        var layout = physical is null
            ? new DisplaySessionInfo([left, main], ["left", "main"], "main", 1)
            : new DisplaySessionInfo(physical.Topology, [physical.Device], physical.Device, 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var certificate = SessionCertificate.Create();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var pairing = new SemaphoreSlim(1);
        int? maximumHeight = softwareScaled ? 720 : null;
        using var host = new DisplayVideoSession(layout, maximumHeight);
        using var viewer = new DisplayVideoSession(layout, maximumHeight);
        if (physical is null)
            await Task.WhenAll(Exchange("left", red: false), Exchange("main", red: true));
        else
            await Exchange(physical.Device, red: false);
        if (!GraphicsDiagnostics.Resources().Empty)
            throw new IOException("Independent display TLS probe leaked native codec resources");
        Console.WriteLine(physical is null
            ? "PASS two independent 3840x2160 H.264 streams over certificate-pinned TLS, decoded to the correct display"
            : "PASS physical display keyframe captured, transmitted over certificate-pinned TLS, and decoded on its bound stream");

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
            MediaFrame[] frames = physical is null ? [Encode(red)] :
                CapturePhysical(physical, DisplayWindowLayout.CalculateIndependent(layout, maximumHeight).Single(),
                    softwareScaled, timeout.Token, failHardware, failDuringEncode);
            var received = new List<MediaFrame>(frames.Length);
            foreach (var encoded in frames)
            {
                var reading = receiver.Channel.Read(timeout.Token);
                await sender.Channel.Write(encoded, timeout.Token);
                var frame = await reading;
                if (receiver.Channel.DisplayId != displayId || frame.Sequence != encoded.Sequence)
                    throw new IOException($"Decoded frame did not match its bound display: {displayId}");
                received.Add(frame);
            }
            using var decoder = physical is null ? null : new H264Decoder(frames[0].Width, frames[0].Height, hardware: false);
            foreach (var frame in received)
            {
                byte[]? decoded = decoder?.Decode(frame.Data, frame.Timestamp100Ns);
                if (physical is null ? !DecodedColorMatches(frame, red) :
                        !frame.KeyFrame || decoded?.Length != frame.Width * frame.Height * 4)
                    throw new IOException($"Decoded frame did not match its bound display: {displayId}");
            }
            if (failDuringEncode)
                Console.WriteLine("PASS physical independent stream decoded hardware then software keyframes on the same TLS binding");
        }
    }

    private static MediaFrame Encode(bool red)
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

    private static bool DecodedColorMatches(MediaFrame frame, bool red)
    {
        using var decoder = new H264Decoder(Width, Height, hardware: false);
        var pixels = decoder.Decode(frame.Data, frame.Timestamp100Ns) ?? throw new IOException("Missing decoded independent frame");
        int center = (Width * (Height / 2) + Width / 2) * 4;
        return pixels[center + (red ? 2 : 0)] > 160 && pixels[center + (red ? 0 : 2)] < 60;
    }
}