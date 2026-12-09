using System.Runtime.InteropServices;
using RelaxDesk.Core.Audio;

namespace RelaxDesk.Tests.Audio;

internal static class AudioDriftChecks
{
    public static int Run()
    {
        int checks = 0;
        foreach ((double sourcePpm, double outputPpm) in new[] { (400d, -200d), (-400d, 200d), (0d, 0d) })
        {
            var drift = new AudioDriftCorrector();
            byte[] pcm = new byte[SystemAudioFormat.PcmBytes];
            var stereo = MemoryMarshal.Cast<byte, short>(pcm);
            for (int i = 0; i < stereo.Length; i += 2) { stereo[i] = 1000; stereo[i + 1] = -1200; }
            byte[] scratch = new byte[AudioDriftCorrector.ScratchBytes];
            const int iterations = 15_000; // Five minutes of clock time.
            long rendered = 0;
            double sourceScale = 1 + sourcePpm / 1_000_000;
            double outputScale = 1 + outputPpm / 1_000_000;
            for (int i = 0; i < iterations; i++)
            {
                long now = i * 200_000L;
                if (i % 250 == 0) drift.ObserveOutput(i * 960d * outputScale, now);
                long jitter = i % 2 == 0 ? 0 : 1500;
                int bytes = drift.Correct(new(i + 1, (long)(now / sourceScale) + jitter, false, pcm), scratch);
                rendered += bytes < 0 ? 960 : bytes / AudioProtocol.FrameBytes;
                if (bytes > 0 && (MemoryMarshal.Cast<byte, short>(scratch)[0] != 1000 ||
                                  MemoryMarshal.Cast<byte, short>(scratch)[1] != -1200))
                    throw new IOException("Drift correction changed constant stereo levels");
            }
            double target = iterations * 960d * outputScale / sourceScale;
            if (Math.Abs(rendered - target) > 400)
                throw new IOException($"Drift correction did not converge: rendered={rendered} target={target}");
            if (drift.Correct(new(iterations + 1, 0, true, pcm), scratch) != -1)
                throw new IOException("A discontinuity retained a previous clock estimate");
            checks += 2;
        }
        Console.WriteLine("PASS five-minute drift simulation in both directions with independent capture and playback clocks");
        return checks;
    }
}