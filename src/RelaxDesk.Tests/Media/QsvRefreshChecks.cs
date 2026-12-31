#if WINDOWS
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;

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
