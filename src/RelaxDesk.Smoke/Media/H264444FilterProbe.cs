using System.Diagnostics;
using System.Security.Cryptography;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Smoke.Media;

internal static class H264444FilterProbe
{
    public enum Comparison { FilterThreads, OutputFormat, OutputPipe }

    public static void VerifyCompatibility()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var codec = H264444Codec.Probe(true, deadline.Token);
        if (codec is not { IsInProcess: true }) throw new IOException("Bundled libx264rgb required");
        const int size = 128;
        byte[] pixels = new byte[size * size * 4];
        byte[] metadata = CaptureMetadataCodec.Encode(new(0, 1, [], [], 0, 0, false, 0, 0, 0, 0, 0, 0, []));
        foreach (bool predicted in new[] { false, true })
        {
            // Exercise a legacy predicted stream with an ordinary Viewer, without the test GOP capability.
            using var encoder = codec.CreateEncoder(shortGop: predicted);
            int requests = 0;
            using var decoder = new MediaDecoder(() => requests++, highChroma: codec, cancellation: deadline.Token);
            for (int i = 1; i <= 32; i++)
            {
                int channel = i % 2 * 2;
                for (int j = 0; j < pixels.Length; j += 4)
                {
                    pixels[j + channel] = 255;
                    pixels[j + 2 - channel] = 0;
                }
                var unit = encoder.EncodeAccessUnit(pixels, size, size, i == 1, deadline.Token);
                if ((!predicted && !unit.KeyFrame) || (predicted && i == 2 && unit.KeyFrame))
                    throw new IOException($"Unexpected 4:4:4 key frame flag at {i}");
                if (predicted && i == 4) continue;
                var frame = new MediaFrame(MediaCodec.H264444, i, i, size, size, unit.KeyFrame, false, 0, 0, metadata, unit.Data);
                using var image = decoder.DecodePooled(frame);
                if (predicted && i is >= 5 and < 16)
                {
                    if (image is not null || requests != 1) throw new IOException("Missing reference was not discarded");
                }
                else if (image is null || image.Pixels[channel] < 220 || image.Pixels[2 - channel] > 35)
                    throw new IOException($"Incorrect decoded pixels at {i}");
            }
        }
        Console.WriteLine("PASS H.264 4:4:4 all-intra, legacy prediction and gap recovery");
    }

    public static void VerifyShortGop()
    {
        const int width = 128, height = 128;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var codec = H264444Codec.Probe(decode: true, deadline.Token) ??
                    throw new InvalidOperationException("A compatible FFmpeg 4:4:4 executable is required");
        using var encoder = codec.CreateEncoder(shortGop: true);
        var input = new byte[width * height * 4];
        byte[] metadata = CaptureMetadataCodec.Encode(new(0, 1, [], [], 0, 0, false, 0, 0, 0, 0, 0, 0, []));
        int requests = 0;
        using var decoder = new MediaDecoder(() => requests++, highChroma: codec, cancellation: deadline.Token, chromaShortGop: true);
        for (int sequence = 1; sequence <= 21; sequence++)
        {
            bool blue = sequence % 2 == 0;
            for (int i = 0; i < input.Length; i += 4)
            {
                input[i] = blue ? (byte)255 : (byte)0;
                input[i + 2] = blue ? (byte)0 : (byte)255;
            }
            var unit = encoder.EncodeAccessUnit(input, width, height, forceKeyFrame: sequence == 20, deadline.Token);
            if (unit.KeyFrame != (sequence is 1 or 16 or 20)) throw new IOException($"Unexpected IDR cadence at frame {sequence}");
            switch (sequence)
            {
                case 1 when !encoder.WaitForWarmWorkerForVerification():
                    throw new IOException("Refresh worker did not warm up");
                case 20 when !encoder.UsedWarmWorker:
                    throw new IOException("The refresh did not use the warm worker");
                case 17:
                    continue; // Drop the first reference after a periodic IDR.
            }

            var frame = new MediaFrame(MediaCodec.H264444, sequence, sequence, width, height, unit.KeyFrame, false, 0, 0, metadata, unit.Data);
            using var decoded = decoder.DecodePooled(frame);
            if (sequence is 18 or 19)
            {
                if (decoded is not null || requests != 1) throw new IOException("Missing reference did not request a single IDR");
            }
            else if (decoded is null || decoded.Pixels[blue ? 0 : 2] < 220 || decoded.Pixels[blue ? 2 : 0] > 35)
                throw new IOException($"Unexpected 4:4:4 pixels at frame {sequence}");
        }
        if (requests != 1 || decoder.ChromaWorkerStarts != 1)
            throw new IOException("Short GOP recovery did not reuse the decoder after a single request");

        const int resized = 64;
        var resizedUnit = encoder.EncodeAccessUnit(new byte[resized * resized * 4], resized, resized,
            forceKeyFrame: true, deadline.Token);
        var resizedFrame = new MediaFrame(MediaCodec.H264444, 22, 22, resized, resized, resizedUnit.KeyFrame, false, 0, 0,
            metadata, resizedUnit.Data);
        using var resizedDecoded = decoder.DecodePooled(resizedFrame);
        if (!resizedUnit.KeyFrame || encoder.UsedWarmWorker || resizedDecoded is null || decoder.ChromaWorkerStarts != 2 || requests != 1)
            throw new IOException("Resolution change did not replace the short GOP workers at an IDR boundary");
        Console.WriteLine("PASS 4:4:4 short GOP cadence, predicted colors, warm-worker recovery, decoder reuse and resolution change");
    }

    public static void VerifySizeChanges()
    {
        var random = new Random(42);
        for (int pixels = 0; pixels <= 33; pixels++)
        {
            var bgra = new byte[pixels * 4];
            var bgr = new byte[pixels * 3];
            random.NextBytes(bgra);
            H264444Codec.PackBgr(bgra, bgr);
            for (int at = 0; at < pixels; at++)
                if (!bgra.AsSpan(at * 4, 3).SequenceEqual(bgr.AsSpan(at * 3, 3)))
                    throw new IOException($"4:4:4 input packing changed a color channel at pixel {at}");
        }
        Console.WriteLine("PASS 34 BGR24 input packing lengths preserved channel order and discarded alpha");
        int highResolutionThreads = Environment.ProcessorCount >= 8 ? 4 : 2;
        int negotiatedThreads = Environment.ProcessorCount >= 16 ? 6 : highResolutionThreads;
        if (H264444Codec.CodecThreadCount(1920 * 1080) != 2 ||
            H264444Codec.CodecThreadCount(1920 * 1080, allowSixThreads: true) != 2 ||
            H264444Codec.CodecThreadCount(2560 * 1440) != highResolutionThreads ||
            H264444Codec.CodecThreadCount(3840 * 2160) != highResolutionThreads ||
            H264444Codec.CodecThreadCount(2560 * 1440, allowSixThreads: true) != negotiatedThreads ||
            H264444Codec.CodecThreadCount(3840 * 2160, allowSixThreads: true) != negotiatedThreads)
            throw new IOException("Unexpected 4:4:4 encode or decode thread budget");
        Console.WriteLine($"PASS 4:4:4 high-resolution thread budget: logical_processors={Environment.ProcessorCount}, default={highResolutionThreads}, negotiated={negotiatedThreads}");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var codec = H264444Codec.Probe(decode: true, deadline.Token) ??
                    throw new InvalidOperationException("A compatible FFmpeg 4:4:4 executable is required");
        using var encoder = codec.CreateEncoder(allowSixThreads: true);
        using var decoder = codec.CreateDecoder(allowSixThreads: true);
        int pattern = 0;
        (int Width, int Height)[] sizes = [(1280, 720), (1920, 1080), (2560, 1440), (3840, 2160), (1280, 720)];
        foreach (var (width, height) in sizes)
        {
            var pixels = new byte[width * height * 4];
            var reference = new byte[pixels.Length];
            var timings = new double[4];
            for (int frame = 0; frame < timings.Length; frame++)
            {
                byte[] source = CodecVerification.Pattern(width, height, ++pattern);
                byte[] payload = encoder.Encode(source, width, height, deadline.Token);
                long started = Stopwatch.GetTimestamp();
                decoder.DecodeInto(payload, width, height, pixels, deadline.Token);
                timings[frame] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

                using var fresh = codec.CreateDecoder(packedBgr: false);
                fresh.DecodeInto(payload, width, height, reference, deadline.Token);
                if (!pixels.AsSpan().SequenceEqual(reference))
                    throw new IOException($"4:4:4 decoder returned different pixels after resizing to {width}x{height}, frame {frame + 1}");
            }
            Console.WriteLine(FormattableString.Invariant(
                $"PASS 4:4:4 resize {width}x{height} frames={timings.Length} first_decode_ms={timings[0]:F2} warm_mean_ms={timings.Skip(1).Average():F2}"));
        }
    }

    public static void Run(Comparison comparison = Comparison.FilterThreads)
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
            (int Threads, bool PackedBgr, int PipeKiB)[] cases = comparison switch
            {
                Comparison.OutputPipe => [(2, true, 0), (2, true, 64), (2, true, 256),
                    (2, true, 256), (2, true, 64), (2, true, 0)],
                Comparison.OutputFormat => [(2, false, 0), (2, true, 0), (2, true, 0), (2, false, 0)],
                _ => [(2, false, 0), (1, false, 0), (4, false, 0), (4, false, 0), (1, false, 0), (2, false, 0)]
            };
            foreach (var (threads, packedBgr, pipeKiB) in cases)
            {
                using var decoder = codec.CreateDecoder(threads, packedBgr, pipeKiB * 1024);
                decoder.MeasureStages = true;
                decoder.DecodeInto(payload, width, height, result, deadline.Token);
                const int repeats = 24;
                var samples = new double[repeats];
                var pixelPipe = new double[repeats];
                for (int i = 0; i < samples.Length; i++)
                {
                    long started = Stopwatch.GetTimestamp();
                    decoder.DecodeInto(payload, width, height, result, deadline.Token);
                    samples[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    pixelPipe[i] = decoder.LastStages?.PixelPipeMs ?? throw new IOException("Missing pixel pipe timing");
                }
                byte[] hash = SHA256.HashData(result);
                expected ??= hash;
                if (!hash.AsSpan().SequenceEqual(expected))
                    throw new IOException("Decoded 4:4:4 pixels changed with decoder configuration");
                Array.Sort(samples);
                Array.Sort(pixelPipe);
                Console.WriteLine(FormattableString.Invariant(
                    $"4:4:4 {width}x{height} output={(packedBgr ? "bgr24" : "bgra")} filter_threads={threads} pipe_kib={pipeKiB} p50_ms={samples[11]:F2} p95_ms={samples[22]:F2} pipe_p50_ms={pixelPipe[11]:F2} pipe_p95_ms={pixelPipe[22]:F2}"));
            }
        }
    }
}
