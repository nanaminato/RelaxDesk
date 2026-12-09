using System.Diagnostics;
using System.Security.Cryptography;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Smoke.Media;

internal static class H264444EncodeProbe
{
    internal static void Run()
    {
        const int measured = 30;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var codec = H264444Codec.Probe(decode: false, deadline.Token) ??
                    throw new InvalidOperationException("A compatible FFmpeg 4:4:4 executable is required");
        foreach (var (width, height) in new[] { (1920, 1080), (2560, 1440) })
        {
            var metrics = new PipelineMetrics();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var encoder = codec.CreateEncoder();
            _ = encoder.Encode(CodecVerification.Pattern(width, height, 0), width, height, deadline.Token);
            long bytes = 0;
            for (int frame = 1; frame <= measured; frame++)
            {
                var input = CodecVerification.Pattern(width, height, frame);
                long began = Stopwatch.GetTimestamp();
                var packet = encoder.Encode(input, width, height, deadline.Token);
                metrics.Add("encode", Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                hash.AppendData(packet);
                bytes += packet.Length;
            }
            var encode = metrics.Snapshot(0, 0).Stages.Single();
            Console.WriteLine(FormattableString.Invariant(
                $"4:4:4 changing source {width}x{height} frames={encode.Samples} encode_p50_ms={encode.P50Milliseconds:F2} encode_p95_ms={encode.P95Milliseconds:F2} bytes={bytes} sha256={Convert.ToHexString(hash.GetHashAndReset())}"));
        }
    }
}