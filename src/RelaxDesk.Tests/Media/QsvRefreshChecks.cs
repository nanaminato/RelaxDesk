#if WINDOWS
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Tests.Media;

internal static class QsvRefreshChecks
{
    public static void Run()
    {
        foreach (string codec in new[] { "h264", "hevc", "av1" })
        {
            try
            {
                using var mft = new H264Encoder(null, 1280, 720, true, 60, 8_000_000, 120,
                    hevc: codec == "hevc", av1: codec == "av1");
                Console.WriteLine($"{codec} {mft.Name} requested=7200 readback={mft.ReadGopFrames()}");
            }
            catch (System.Runtime.InteropServices.ExternalException error)
            {
                Console.WriteLine($"{codec} unavailable: {error.Message}");
            }
        }
        using (var weak = new H264Encoder(null, 1280, 720, true, 60, 8_000_000, 3, qsvIntraRefresh: true))
        {
            if (weak.UsesQsv || weak.ReadGopFrames() != 180) throw new IOException("Short GOP fallback unavailable");
            Console.WriteLine("PASS short GOP overrides QSV preference");
        }
        Verify(false);
        Verify(true);
        if (Environment.GetEnvironmentVariable("RELAXDESK_INTEL_ENCODER") is "dynamic" or "vpl")
        {
            VerifyRate(false);
            VerifyRate(true);
        }
    }

    private static void VerifyRate(bool hevc)
    {
        var chart = new PeriodicBlurChart(false);
        const int width = PeriodicBlurChart.Width, height = PeriodicBlurChart.Height;
        using var encoder = new H264Encoder(null, width, height, true, 60, 16_000_000, 120, hevc: hevc, qsvIntraRefresh: true);
        using var decoder = new H264Decoder(width, height, true, hevc: hevc);
        if (!encoder.UsesQsv || encoder.TrySetBitrate(0) || encoder.TrySetBitrate(100_000_001)) throw new IOException("Unexpected bitrate support");
        int[] targets = [16_000_000, 4_000_000, 16_000_000];
        double[] rates = new double[3];
        int decoded = 0;
        for (int phase = 0; phase < targets.Length; ++phase)
        {
            if (phase != 0 && !encoder.TrySetBitrate(targets[phase]))
                throw new IOException($"Reset failed on {encoder.Name}");
            long bytes = 0;
            for (int j = 0; j < 180; ++j)
            {
                int i = phase * 180 + j;
                var frame = encoder.EncodeBgra(chart.Frame(i), i * 10000000L / 60, i == 0)
                    ?? throw new IOException("No encoded packet after reset");
                if (frame.KeyFrame != (i == 0)) throw new IOException($"Unexpected IDR {i} on {encoder.Name}");
                if (decoder.Decode(frame.Data, frame.Timestamp) is not null) decoded++;
                if (j >= 60) bytes += frame.Data.Length;
            }
            rates[phase] = bytes * 8 / 2e6;
        }
        Console.WriteLine($"{encoder.Name} 1080p60 Mbps={string.Join(",", rates)} decoded={decoded}/540");
        if (decoded < 535 || rates[1] >= rates[0] * .65 || rates[2] <= rates[1] * 1.5)
            throw new IOException("Bitrate step response or decoder continuity failed");
        var refresh = encoder.EncodeBgra(chart.Frame(540), 90_000_000, true);
        using var restarted = new H264Decoder(width, height, true, hevc: hevc);
        if (refresh is not { KeyFrame: true } || restarted.Decode(refresh.Data, refresh.Timestamp) is null)
            throw new IOException("No independent recovery after bitrate reset");
    }

    private static void Verify(bool hevc)
    {
        const int width = 1280, height = 720;
        var pixels = new byte[width * height * 4];
        using var encoder = new H264Encoder(null, width, height, true, 60, 8_000_000, 120, hevc: hevc, qsvIntraRefresh: true);
        if (!encoder.UsesQsv) throw new InvalidOperationException($"QSV unavailable, selected {encoder.Name}");
        using var decoder = new H264Decoder(width, height, true, hevc: hevc);
        int points = 0, before = 0, during = 0, decoded = 0;
        for (int i = 0; i < 240; i++)
        {
            bool force = i is 0 or 210;
            pixels.AsSpan(i * width * 4, width * 4).Fill(255);
            var frame = encoder.EncodeBgra(pixels, i * 10000000L / 60, force) ?? throw new IOException("No encoded packet");
            var header = VideoRefreshHeader.Inspect(frame.Data, hevc);
            if (frame.KeyFrame != force || header.Independent != force) throw new IOException($"Unexpected IDR at {i}");
            // Ignore trailing CBR padding when comparing the two windows.
            int bytes = frame.Data.AsSpan().TrimEnd((byte)0).Length;
            if (i is >= 150 and < 180) before += bytes;
            if (i is >= 180 and < 210) during += bytes;
            if (decoder.Decode(frame.Data, frame.Timestamp) is not null) decoded++;
            if (i == 210)
            {
                using var restarted = new H264Decoder(width, height, true, hevc: hevc);
                if (restarted.Decode(frame.Data, frame.Timestamp) is null)
                    throw new IOException("Recovery IDR could not restart a fresh decoder");
            }
            if (!force && header.RecoveryPrefix >= 0) points++;
        }
        Console.WriteLine($"decoded={decoded} preceding_bytes={before} refresh_window_bytes={during}");
        if (decoded < 235) throw new IOException("Decoder stalled");
        if (!hevc && points == 0) throw new IOException("No QSV recovery point");
        Console.WriteLine($"PASS {encoder.Name} 240 frames, {points} recovery points, 2 independent IDRs");
    }
}
#endif
