using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using RelaxDesk.Core.Audio;

namespace RelaxDesk.Windows.Verification;

public static class SystemAudioCodecBenchmark
{
    public static async Task Run()
    {
        if (!SystemAudioOpus.IsPackaged) throw new InvalidOperationException("The x64 Opus library is required");
        const int frameCount = 3000;
        const long period = 200_000;
        var signal = Enumerable.Range(0, 50).Select(index =>
        {
            byte[] pcm = new byte[SystemAudioFormat.PcmBytes];
            var samples = MemoryMarshal.Cast<byte, short>(pcm);
            for (int frame = 0; frame < SystemAudioFormat.FrameSamples; frame++)
            {
                double seconds = index * 0.02 + frame / (double)AudioProtocol.Rate;
                samples[2 * frame] = (short)(10_000 * Math.Sin(2 * Math.PI * 440 * seconds));
                samples[2 * frame + 1] = (short)(8_000 * Math.Sin(2 * Math.PI * 660 * seconds));
            }
            return pcm;
        }).ToArray();
        var halves = signal.Select(pcm => (First: pcm[..(pcm.Length / 2)], Second: pcm[(pcm.Length / 2)..])).ToArray();
        foreach (var mode in new (string Name, int Bitrate, int Updated)[]
        {
            ("pcm", 0, 0), ("saver", 64_000, 64_000), ("standard", 128_000, 128_000),
            ("high", 256_000, 256_000), ("auto-step", 128_000, 192_000)
        })
        {
            int bitrate = mode.Bitrate;
            using var wire = new MemoryStream(SystemAudioFormat.PcmBytes + AudioProtocol.HeaderSize);
            using var sender = bitrate == 0 ? null : new SystemAudioOpusSender();
            using var receiver = bitrate == 0 ? null : new SystemAudioOpusReceiver();
            Action<long, int> sent = (_, _) => { };
            long bytes = 0;
            using var process = Process.GetCurrentProcess();
            TimeSpan cpu = process.TotalProcessorTime;
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < frameCount; i++)
            {
                wire.SetLength(0);
                bool boundary = i == 0 || i == frameCount / 2;
                int target = i >= frameCount * 3 / 4 ? mode.Updated : bitrate;
                long timestamp = i * period + (i >= frameCount / 2 ? period * 4 : 0);
                byte[] pcm = signal[i % signal.Length];
                if (sender is null)
                    await AudioProtocol.Write(wire, new(i + 1, timestamp, boundary, pcm));
                else
                {
                    // Produce the same samples using two 10 ms source packets.
                    var split = halves[i % halves.Length];
                    var first = new AudioFrame(i * 2 + 1, timestamp, boundary, split.First);
                    var second = new AudioFrame(i * 2 + 2, timestamp + period / 2, false, split.Second);
                    await sender.Send(wire, first, boundary, target, sent, default);
                    if (wire.Length != 0) throw new IOException("Opus emitted a partial frame");
                    await sender.Send(wire, second, false, target, sent, default);
                }
                bytes += wire.Length;
                wire.Position = 0;
                var decoded = receiver is null ? await AudioProtocol.Read(wire) : (await receiver.Read(wire, default)).Frame;
                if (decoded.Sequence != i + 1 || decoded.Timestamp100Ns != timestamp || decoded.Discontinuity != boundary ||
                    decoded.Frames != SystemAudioFormat.FrameSamples || wire.Position != wire.Length ||
                    receiver is null && !decoded.Data.AsSpan().SequenceEqual(pcm))
                    throw new IOException("Unexpected audio codec round trip");
                if (receiver is not null && i > 5 && !boundary && AudioProtocol.IsSilent(decoded.Data))
                    throw new IOException("Opus output lost the test signal");
            }
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                mode = mode.Name,
                bitrate,
                adjustedBitrate = mode.Updated,
                frames = frameCount,
                applicationBytes = bytes,
                applicationBitsPerSecond = bytes * 8 / (frameCount / 50),
                elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds,
                allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocated
            }));
        }
    }
}
