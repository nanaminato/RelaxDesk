using System.Diagnostics;
using System.IO;
using System.Text.Json;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Rendering;

internal static partial class OfficeTextQuality
{
    // Measure prefixes of the same bitstream. No desktop capture or additional production readback.
    public static void RunSettle(string mode)
    {
        byte[] reference = RenderReference();
        Task.Run(() =>
        {
            foreach (int bitrate in new[] { 2_000_000, 5_000_000, 8_000_000 })
                MeasureSettle(reference, bitrate, mode);
        }).GetAwaiter().GetResult();
        if (!GraphicsDiagnostics.Resources().Empty) throw new InvalidOperationException("Settle probe leaked codec resources");
    }

    private static void MeasureSettle(byte[] reference, int bitrate, string mode)
    {
        bool hardware = mode != "software", hevc = mode == "hevc", av1 = mode == "av1";
        using var encoder = new H264Encoder(null, Width, Height, hardware, 30, bitrate, hevc: hevc, av1: av1);
        using var decoder = new H264Decoder(Width, Height, hardware, hevc, av1);
        var source = new byte[reference.Length];
        byte[]? visible = null;
        int lastOutput = -1, outputs = 0, keys = 0;
        long total = 0, motionBytes = 0;
        int[] repeats = new int[2];
        var encode = new List<double>();
        var decode = new List<double>();
        var samples = new List<(int Step, int Last, long Bytes, int Keys, byte[] Image)>();
        const int stop = Frames - 1;
        for (int i = 0; i <= stop + 6; i++)
        {
            int offset = Math.Min(i, stop) * 6 * Width * 4;
            reference.AsSpan(offset).CopyTo(source);
            reference.AsSpan(0, offset).CopyTo(source.AsSpan(reference.Length - offset));
            long timestamp = i * 10_000_000L / 30;
            long start = Stopwatch.GetTimestamp();
            var packet = encoder.EncodeBgra(source, timestamp, i == 0);
            encode.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (packet is not null)
            {
                if (packet.Timestamp > timestamp) throw new InvalidDataException("Future access unit");
                total += packet.Data.Length;
                if (i > stop && i <= stop + 2 && packet.Timestamp == timestamp && !packet.KeyFrame)
                    repeats[i - stop - 1] = packet.Data.Length;
                if (packet.KeyFrame) keys++;
                start = Stopwatch.GetTimestamp();
                var pixels = decoder.Decode(packet.Data, packet.Timestamp);
                decode.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                if (pixels is not null)
                {
                    visible = pixels;
                    lastOutput = i;
                    outputs++;
                }
            }
            if (i == stop) motionBytes = total;
            if (i >= stop)
                samples.Add((i - stop, lastOutput, total, keys,
                    visible ?? throw new InvalidDataException("No decoded motion frame")));
        }
        if (outputs < Frames / 2 || keys == 0 || samples.Count != 7)
            throw new InvalidDataException("Insufficient settle samples");
        static double P95(List<double> list) => list.Order().ElementAt((int)Math.Ceiling(.95 * list.Count) - 1);
        var metrics = samples.Select(s => EvaluateMetrics(source, s.Image, Width, Height)).ToArray();
        var codec = av1 ? MediaCodec.Av1 : hevc ? MediaCodec.Hevc : MediaCodec.H264;
        int candidate = StaticRefinementBudget.CanStop(codec, hardware, Width, Height, 30, bitrate,
            repeats[0], repeats[1]) ? 2 : 6;
        foreach (int limit in new[] { 0, 1, 2, 6 })
        {
            var final = samples[limit];
            var quality = metrics[limit];
            if (final.Bytes < motionBytes || !double.IsFinite(quality.LumaMae) || quality.HorizontalEdgeSamples == 0)
                throw new InvalidDataException("Invalid settle measurement");
            var retained = new[] { 100, 300, 500, 1000 }.Select(ms =>
            {
                int step = Math.Min(limit, ms * 30 / 1000);
                return new { ms, step, lastOutputStep = samples[step].Last - stop, metrics = metrics[step] };
            });
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                mode, encoder = encoder.Name, decoderHardware = decoder.Hardware, bitrate, Width, Height, candidate,
                motionFrames = Frames, motionBytes, limit, settleBytes = final.Bytes - motionBytes,
                totalBytes = final.Bytes, keys = final.Keys, lastOutputStep = final.Last - stop,
                fullRunOutputs = outputs, fullRunEncodeP95Ms = P95(encode), fullRunDecodeP95Ms = P95(decode),
                quality, retained
            }));
        }
    }
}
