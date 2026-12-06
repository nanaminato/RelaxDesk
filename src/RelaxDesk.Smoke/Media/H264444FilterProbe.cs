using System.Diagnostics;
using System.Security.Cryptography;
using RelaxDesk.Windows;

internal static class H264444FilterProbe
{
    public static void Run(bool comparePixelFormats = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var codec = H264444Codec.Probe(decode: true, deadline.Token) ??
            throw new InvalidOperationException("A compatible FFmpeg 4:4:4 executable is required");
        foreach (var (width, height) in new[] { (2560, 1440), (3840, 2160) })
        {
            var data = CodecVerification.Pattern(width, height, 12);
            using var encoder = codec.CreateEncoder();
            byte[] payload = encoder.Encode(data, width, height, deadline.Token);
            byte[] result = new byte[data.Length];
            byte[]? expected = null;
            var cases = comparePixelFormats
                ? new[] { (2, false), (2, true), (2, true), (2, false) }
                : new[] { (2, false), (1, false), (4, false), (4, false), (1, false), (2, false) };
            foreach (var (threads, packedBgr) in cases)
            {
                using var decoder = codec.CreateDecoder(threads, packedBgr);
                decoder.DecodeInto(payload, width, height, result, deadline.Token);
                const int repeats = 24;
                var samples = new double[repeats];
                for (int i = 0; i < samples.Length; i++)
                {
                    long started = Stopwatch.GetTimestamp();
                    decoder.DecodeInto(payload, width, height, result, deadline.Token);
                    samples[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }
                byte[] hash = SHA256.HashData(result);
                expected ??= hash;
                if (!hash.AsSpan().SequenceEqual(expected))
                    throw new IOException("Decoded 4:4:4 pixels changed with decoder configuration");
                Array.Sort(samples);
                Console.WriteLine(FormattableString.Invariant(
                    $"4:4:4 {width}x{height} output={(packedBgr ? "bgr24" : "bgra")} filter_threads={threads} p50_ms={samples[11]:F2} p95_ms={samples[22]:F2}"));
            }
        }
    }
}
