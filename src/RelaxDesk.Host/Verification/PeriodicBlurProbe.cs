using System.Diagnostics;
using RelaxDesk.Core.Media;
using RelaxDesk.Host.Media;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Host.Verification;

// Local interop contract only. No capture, listener, driver override or saved setting.
internal static class PeriodicBlurProbe
{
    public static void Run(bool hardware)
    {
        using var runtime = MediaFoundationLifetime.TryStart();
        const int width = 1920, height = 1080, fps = 60, target = 20_000_000;
        int run = 0;
        foreach (var (ms, gop, rate, expected) in new[]
        {
            (0, 0, target, 2_500_000), (0, 6, target, 2_500_000),
            (750, 0, target, 1_875_000), (750, 0, 5_000_000, 468_750),
            (500, 0, target, 1_250_000), (500, 0, 1_000_000, 65_536),
            (1500, 0, target, 3_750_000), (0, 0, target, 2_500_000)
        })
        {
            byte[] pixels = CodecVerification.Pattern(width, height, 0);
            using var encoder = new H264Encoder(null, width, height, hardware, fps, rate, gop,
                VideoRateControlPreference.ConstantBitrate, diagnosticBufferMs: ms);
            Console.WriteLine($"instance={encoder.Instance} encoder={encoder.Name} gop={encoder.ReadGopFrames()} buffer_ms={ms}");
            CheckBuffer(EncoderBufferStage.Initial, Math.Max(65536, rate / 8));
            CheckBuffer(EncoderBufferStage.Finalized, expected);
            var window = new KeyFrameWindow(Console.WriteLine);
            window.Begin(encoder.Instance, 0, 0, rate);
            int count = ++run <= 2 ? 380 : 8;
            int outputs = 0, qp = 0, mismatches = 0;
            long bytes = 0;
            List<double> times = [];
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
            {
                // Move a horizontal stripe across a fixed synthetic background.
                pixels.AsSpan((100 + i * 2) * width * 4, width * 8).Fill((byte)(i % 2 == 0 ? 20 : 235));
                long timestamp = i * 10_000_000L / fps;
                long start = Stopwatch.GetTimestamp();
                var output = encoder.EncodeBgra(pixels, timestamp, i == 0);
                var elapsed = Stopwatch.GetElapsedTime(start);
                if (output is null) continue;
                times.Add(elapsed.TotalMilliseconds);
                bytes += output.Data.Length;
                if (output.OutputQp.HasValue) ++qp;
                if (output.Timestamp != timestamp) ++mismatches;
                window.Observe(new(output.Timestamp, output.Data.Length, output.OutputQp,
                    (long)elapsed.TotalMicroseconds, output.KeyFrame), output.Timestamp == timestamp ? i == 0 : null,
                    clock.ElapsedMilliseconds);
                ++outputs;
                if (output.KeyFrame) window.Published(outputs, i > 0 && output.Timestamp == timestamp);
                if (outputs == 1) CheckBuffer(EncoderBufferStage.Live, expected);
            }
            window.Finish("session");
            if (outputs == 0) throw new IOException("No output samples");
            times.Sort();
            Console.WriteLine($"outputs={outputs} qp_samples={qp} mismatches={mismatches} bytes={bytes} encode_p95_ms={times[(outputs * 95 - 1) / 100]:F3}");
            if (ms == 750 && rate == target)
            {
                int prior = expected;
                foreach (int next in new[] { 5_000_000, target, 99_999 })
                {
                    int status = encoder.SetBitrateStatus(next);
                    Console.WriteLine($"target={next} bitrate_hr=0x{status:X8}");
                    if (status == 0) prior = next == target ? expected : 468_750;
                    CheckBuffer(EncoderBufferStage.Live, prior);
                }
            }

            void CheckBuffer(EncoderBufferStage stage, int request)
            {
                var value = encoder.ReadBuffer(stage) ?? throw new IOException("Buffer snapshot unavailable");
                Console.WriteLine($"stage={stage} mean={encoder.ReadRateControl()?.MeanBitrate} " +
                    BlurExperiment.BufferFields(value.Requested, value.SetHr, value.ReadValid != 0 ? value.Readback : null, value.ReadHr));
                if (value.Requested != request) throw new IOException($"Expected {request} requested bytes");
            }
        }
    }
}
