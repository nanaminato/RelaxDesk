using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Windows.Verification;

// Offline synthetic input only. The generator never accesses the physical desktop.
internal static class ViewerReplay
{
    private const int Width = 1920, Height = 1080, Fps = 60;
    private static long Timestamp(int index) => index * TimeSpan.TicksPerSecond / Fps;

    internal static void Generate(string path, string scene, int seconds)
    {
        if (scene is not ("static" or "scroll" or "motion") || seconds is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(scene));
        var chart = new PeriodicBlurChart(false);
        var motion = new byte[Width * Height * 4];
        var metadata = MediaProtocol.EmptyCaptureMetadata();
        using var encoder = new H264Encoder(null, Width, Height, hardware: true, fps: Fps, bitrate: 8_000_000);
        if (!encoder.Hardware) throw new NotSupportedException("Replay fixture requires hardware encoding");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        for (int i = 0; i < (seconds + 1) * Fps; i++)
        {
            var pixels = scene switch
            {
                "motion" => Motion(motion, i),
                "scroll" => chart.Frame(i),
                _ => chart.Frame(0)
            };
            var packet = encoder.EncodeBgra(pixels, Timestamp(i), i % Fps == 0);
            if (packet is null || packet.Timestamp != Timestamp(i) || i == 0 && !packet.KeyFrame)
                throw new InvalidDataException($"Encoder delayed or reordered frame {i}");
            var frame = new MediaFrame(MediaCodec.H264, i + 1, packet.Timestamp, Width, Height, packet.KeyFrame,
                true, 0, 0, metadata, packet.Data, 1, 1);
            MediaProtocol.Write(file, frame).GetAwaiter().GetResult();
        }
    }

    // Independent moving bands fill the whole canvas. The encoder reuses one
    // input buffer throughout generation, before either measured process starts.
    private static byte[] Motion(byte[] pixels, int frame)
    {
        var canvas = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(pixels);
        for (int y = 0; y < Height; y++)
        {
            int row = (y + frame * 7) / 48;
            int shift = (frame * (11 + row % 13) + row * 91) % Width;
            var line = canvas.Slice(y * Width, Width);
            for (int x = 0; x < Width;)
            {
                int position = (x + shift) % Width;
                int length = Math.Min(Width - x, 48 - position % 48);
                uint index = (uint)(position / 48 + row * 43);
                uint color = 0xff000000u | (unchecked(index * 2654435761u) & 0x00ffffffu);
                line.Slice(x, length).Fill(color);
                x += length;
            }
        }
        return pixels;
    }

    internal static void Play(string path, string hash, nint hwnd, string client, CancellationToken token)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > 512L * 1024 * 1024 || Convert.ToHexString(SHA256.HashData(file)) != hash)
            throw new InvalidDataException("Unexpected replay file size or hash");
        file.Position = 0;
        var frames = new List<MediaFrame>();
        while (file.Position < file.Length)
        {
            token.ThrowIfCancellationRequested();
            var frame = MediaProtocol.Read(file, token, true, true).GetAwaiter().GetResult();
            if (frames.Count >= 61 * Fps || frame is not { Codec: MediaCodec.H264, Width: Width, Height: Height,
                    DisplayGeneration: 1, VideoGeneration: 1, HardwareEncoded: true } ||
                frame.Sequence != frames.Count + 1 || frame.Timestamp100Ns != Timestamp(frames.Count) ||
                frames.Count == 0 && !frame.KeyFrame) throw new InvalidDataException("Invalid replay sequence");
            frames.Add(frame);
        }
        if (frames.Count < 2 * Fps || frames.Count % Fps != 0) throw new InvalidDataException("Incomplete replay");
        var pointer = new CaptureMetadataCodec.NativePointerDecoder();
        using var decoder = new MediaDecoder(() => throw new InvalidDataException("Lost replay reference"), cancellation: token);
        using var output = new ViewerGpuOutput(hwnd, false, VideoScalingFilter.Automatic, _ => { });
        var viewport = new ViewportOptions();
        var metrics = new PipelineMetrics();
        int submitted = 0;
        long start = Stopwatch.GetTimestamp(), previous = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var frame = frames[i];
            // Warmup includes device creation. Start a separate absolute clock for the measured interval.
            if (i == Fps)
            {
                start = Stopwatch.GetTimestamp();
                metrics = new PipelineMetrics();
            }
            long due = (i >= Fps ? frame.Timestamp100Ns - Timestamp(Fps) : frame.Timestamp100Ns);
            TimeSpan remaining;
            while ((remaining = TimeSpan.FromTicks(due) - Stopwatch.GetElapsedTime(start)) > TimeSpan.Zero)
            {
                if (token.WaitHandle.WaitOne(Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds))))
                    token.ThrowIfCancellationRequested();
            }
            long received = Stopwatch.GetTimestamp();
            metrics.Add("schedule_late", Stopwatch.GetElapsedTime(start, received).TotalMilliseconds - due / 10000d);
            byte[] metadata = pointer.Decode(frame.Metadata);
            if (!ReferenceEquals(metadata, frame.Metadata)) frame = frame with { Metadata = metadata };
            var surface = output.Decode(decoder, frame, received, null);
            if (surface is null) continue;
            if (surface.Timing.ReadbackBytes != 0) throw new InvalidOperationException("Unexpected decoder readback");
            output.ResetForGeneration(decoder);
            output.Initialize();
            metrics.Add("decode", surface.DecodeMilliseconds);
            if (!output.Present(viewport, false, out bool first) || !first || i < Fps) continue;
            long now = Stopwatch.GetTimestamp();
            submitted++;
            metrics.Frame(frame.Data.Length);
            metrics.Add("video_submit_latency", Stopwatch.GetElapsedTime(received, now).TotalMilliseconds);
            if (previous != 0) metrics.Add("frame_interval", Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds);
            previous = now;
        }
        if (submitted == 0) throw new InvalidOperationException("No replay submissions");
        Console.WriteLine("replay_result " + JsonSerializer.Serialize(new
        {
            client, pid = Environment.ProcessId, hash, renderer = "d3d11", warmup = Fps,
            expected = frames.Count - Fps, submitted, timing = metrics.Snapshot(frames.Count - Fps - submitted, 0)
        }));
    }
}
