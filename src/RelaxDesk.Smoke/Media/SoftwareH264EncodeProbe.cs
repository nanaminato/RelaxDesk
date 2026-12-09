using System.Runtime.InteropServices;
using System.Security.Cryptography;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Smoke.Media;

internal static class SoftwareH264EncodeProbe
{
    private static readonly (int Width, int Height)[] FrameSizes =
        [(642, 358), (1280, 720), (1920, 1080), (2560, 1440), (3840, 2160)];

    private enum PixelPattern { Random, Gray, NearGray, ColorFringes, Mixed }

    public static void Run(string nativeCodec, bool measureTiming)
    {
        nint library = NativeLibrary.Load(Path.GetFullPath(nativeCodec));
        NativeLibrary.SetDllImportResolver(typeof(H264Encoder).Assembly,
            (name, _, _) => name == "RelaxDesk.Native.dll" ? library : 0);
        using var mediaFoundation = MediaFoundationLifetime.TryStart();
        if (measureTiming) MeasureEncoding();
        else PrintPixelDigest();
    }

    private static void PrintPixelDigest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int cases = 0;
        for (int width = 2; width <= 66; width += 2)
            foreach (int height in new[] { 2, 4, 6, 18 }) Record(width, height, PixelPattern.Random);
        foreach (var (width, height) in FrameSizes) Record(width, height, PixelPattern.Random);
        foreach (int width in new[] { 2, 4, 6, 30, 32, 34, 642, 1920 })
        foreach (int height in new[] { 2, 4, 18 })
        foreach (var pattern in new[] { PixelPattern.Gray, PixelPattern.NearGray, PixelPattern.ColorFringes, PixelPattern.Mixed })
            Record(width, height, pattern);
        Console.WriteLine($"encode_color_cases={cases} nv12_sha256={Convert.ToHexString(hash.GetHashAndReset())}");

        void Record(int width, int height, PixelPattern pattern)
        {
            byte[] pixels = new byte[width * height * 4];
            new Random(width * 187 + height * 337).NextBytes(pixels);
            if (pattern != PixelPattern.Random) FillChromaPattern(pixels, width, height, pattern);
            var (nv12, _) = GraphicsDiagnostics.ColorConvertRoundtripForTest(pixels, width, height, hardware: false, optimized: true);
            hash.AppendData(nv12);
            cases++;
        }
    }

    private static void FillChromaPattern(byte[] pixels, int width, int height, PixelPattern pattern)
    {
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int offset = (y * width + x) * 4;
            int gray = 8 + pixels[offset] % 240;
            pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = (byte)gray;
            switch (pattern)
            {
                case PixelPattern.NearGray:
                case PixelPattern.Mixed when x % 11 < 6:
                    pixels[offset] = (byte)(gray + x % 5 - 2);
                    pixels[offset + 2] = (byte)(gray + y % 7 - 3);
                    break;
                case PixelPattern.ColorFringes or PixelPattern.Mixed:
                    pixels[offset] = x % 2 == 0 ? (byte)255 : (byte)0;
                    pixels[offset + 2] = x % 2 == 0 ? (byte)0 : (byte)255;
                    break;
            }
        }
    }

    private static void MeasureEncoding()
    {
        const int frames = 20, warmup = 4;
        foreach (var (width, height) in FrameSizes)
        {
            using var encoder = new H264Encoder(null, width, height, hardware: false);
            var color = new List<double>(frames - warmup);
            var total = new List<double>(frames - warmup);
            for (int frame = 0; frame < frames; frame++)
            {
                byte[] pixels = CodecVerification.Pattern(width, height, frame * 13);
                var noise = new Random(width * 187 + height * 337 + frame);
                for (int y = 10; y < height; y += 9)
                for (int x = 4; x < width; x += 11)
                    noise.NextBytes(pixels.AsSpan((y * width + x) * 4, 3));
                _ = encoder.EncodeBgra(pixels, frame * 333333L, forceKeyFrame: frame == 0)
                    ?? throw new IOException("Expected immediate software H.264 output");
                if (frame < warmup) continue;
                color.Add(encoder.Timing.ColorSubmitMs);
                total.Add(encoder.Timing.TotalMs);
            }

            color.Sort();
            total.Sort();
            Console.WriteLine(FormattableString.Invariant(
                $"encode size={width}x{height} frames={frames} sampled={color.Count} color_p50_ms={Percentile(color, 0.50):F2} color_p95_ms={Percentile(color, 0.95):F2} total_p50_ms={Percentile(total, 0.50):F2} total_p95_ms={Percentile(total, 0.95):F2}"));
        }
    }

    private static double Percentile(List<double> sorted, double fraction) => sorted[(int)Math.Ceiling(sorted.Count * fraction) - 1];
}