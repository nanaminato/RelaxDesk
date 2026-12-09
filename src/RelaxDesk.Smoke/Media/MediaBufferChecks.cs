using System.Diagnostics;
using System.IO.Compression;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Smoke.Media;

internal static class MediaBufferChecks
{
    public static void Run()
    {
        const int width = 1920, height = 1080, frames = 64;
        byte[] flat = new byte[width * height * 4];
        Array.Fill(flat, (byte)40);
        byte[] metadata = CaptureMetadataCodec.Encode(new(0, 1, [], [], 0, 0, false, 0, 0, 0, 0, 0, 0, []));
        var frame = new MediaFrame(MediaCodec.DeflateBgra, 1, 0, width, height, true, false, 0, 0, metadata, DeflateBgra.Encode(flat).Data);
        using (var decoder = new MediaDecoder(() => throw new IOException("Unexpected keyframe request")))
        {
            using var held = decoder.DecodePooled(frame)!;
            byte[] other = new byte[flat.Length];
            Array.Fill(other, (byte)180);
            var next = frame with { Sequence = 2, Data = DeflateBgra.Encode(other).Data };
            var queue = new LatestQueue<DecodedMedia>(1, item => item.Dispose());
            var dropped = decoder.DecodePooled(next)!;
            queue.Write(dropped);
            var retained = decoder.DecodePooled(next with { Sequence = 3 })!;
            queue.Write(retained);
            using var reused = decoder.DecodePooled(next with { Sequence = 4 })!;
            Check(ReferenceEquals(dropped.Pixels, reused.Pixels) && !ReferenceEquals(held.Pixels, reused.Pixels));
            Check(held.Pixels.AsSpan().SequenceEqual(flat) && reused.Pixels.AsSpan().SequenceEqual(other));
            Check(queue.TryRead(out var pending) && ReferenceEquals(pending, retained));
            retained.Dispose();
            try
            {
                using var invalid = decoder.DecodePooled(next with { Sequence = 5, Data = [] });
                throw new InvalidOperationException("Truncated Deflate was accepted");
            }
            catch (EndOfStreamException) { }
            using var recovered = decoder.DecodePooled(next with { Sequence = 6 })!;
            Check(ReferenceEquals(retained.Pixels, recovered.Pixels) && recovered.Pixels.AsSpan().SequenceEqual(other));
        }

        CheckRgbDelta(metadata);
        MeasureDecode(pooled: false);
        MeasureDecode(pooled: true);
        MeasureRgb("flat", flat);
        var tiledNoise = new byte[flat.Length];
        byte[] tile = new byte[64 * 64 * 4];
        new Random(42).NextBytes(tile);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x += 64)
            tile.AsSpan(y % 64 * 64 * 4, 64 * 4).CopyTo(tiledNoise.AsSpan((y * width + x) * 4));
        MeasureRgb("repeated_noise", tiledNoise);
        Console.WriteLine("PASS media buffer ownership, queue drop, decode failure return, and byte-exact RGB selection");

        void MeasureDecode(bool pooled)
        {
            using var decoder = new MediaDecoder(() => throw new IOException("Unexpected keyframe request"));
            for (int i = 1; i <= 8; i++) Decode(i);
            var sample = Measure(frames, i => Decode(i + 9));
            Console.WriteLine($"decode_1080p pooled={pooled} bytes_per_frame={sample.Bytes} mean_ms={sample.Milliseconds:F3} frames={frames}");

            void Decode(int sequence)
            {
                var next = frame with { Sequence = sequence };
                using var output = (pooled ? decoder.DecodePooled(next) : decoder.Decode(next))!;
                Check(output.Pixels[0] == 40 && output.Pixels[^1] == 40);
            }
        }

        void MeasureRgb(string workload, byte[] pixels)
        {
            var tiles = LosslessRgbTiles.TryEncode(pixels, width, height);
            Check(tiles is not null);
            (byte[] Data, bool Tiled) Baseline()
            {
                using var output = new MemoryStream();
                using (var zip = new DeflateStream(output, CompressionLevel.Fastest, true)) zip.Write(pixels);
                return tiles!.Length < output.Length ? (tiles, true) : (output.ToArray(), false);
            }

            var previous = Baseline();
            var candidate = DeflateBgra.Encode(pixels, tiles);
            Check(previous.Data.Length == candidate.Data.Length);
            var output = new byte[pixels.Length];
            var encoded = frame with { Codec = candidate.Tiled ? MediaCodec.DeflateBgraTiles : MediaCodec.DeflateBgra, Data = candidate.Data };
            if (candidate.Tiled) LosslessRgbTiles.Decode(encoded, output);
            else DeflateBgra.Decode(encoded, output);
            Check(pixels.AsSpan().SequenceEqual(output));
            var before = Measure(24, _ => Baseline());
            var after = Measure(24, _ => DeflateBgra.Encode(pixels, tiles));
            Console.WriteLine($"rgb_comparison workload={workload} bytes={candidate.Data.Length} before_alloc={before.Bytes} after_alloc={after.Bytes} before_ms={before.Milliseconds:F3} after_ms={after.Milliseconds:F3}");
        }
    }

    private static void CheckRgbDelta(byte[] metadata)
    {
        const int width = 257, height = 193, period = 128;
        byte[] tile = new byte[period * period * 4], first = new byte[width * height * 4];
        new Random(13).NextBytes(tile);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            tile.AsSpan(((y % period) * period + x % period) * 4, 4).CopyTo(first.AsSpan((y * width + x) * 4, 4));
        byte[] shifted = new byte[first.Length];
        first.AsSpan(width * 4 * 17).CopyTo(shifted);
        byte[] tiles = LosslessRgbTiles.TryEncode(first, width, height) ?? throw new IOException("Expected repeated RGB tiles");
        Check(LosslessRgbTiles.TryEncode(first, width, height, tiles.Length - 1) is null);
        Check(LosslessRgbTiles.TryEncode(first, width, height, tiles.Length)!.AsSpan().SequenceEqual(tiles));
        var key = new MediaFrame(MediaCodec.DeflateBgraTiles, 10, 0, width, height, true, false, 0, 0, metadata, tiles);
        int requests = 0;
        using var decoder = new MediaDecoder(() => requests++, losslessRgbDelta: true);

        using (var output = decoder.DecodePooled(key)) Check(output is not null && first.AsSpan().SequenceEqual(output.Pixels));
        int generation = decoder.Generation;
        var delta = key with
        {
            Codec = MediaCodec.DeflateBgraDelta, Sequence = 13, KeyFrame = false,
            Data = Encode(shifted, first, key.Sequence)
        };
        var independent = DeflateBgra.Encode(shifted, LosslessRgbTiles.TryEncode(shifted, width, height));
        var selected = DeflateBgra.EncodeBest(shifted, width, height, delta.Data);
        Check(selected.Codec == MediaCodec.DeflateBgraDelta && selected.Data.Length < independent.Data.Length);
        Check(selected.Data.AsSpan().SequenceEqual(delta.Data));
        var bestIndependent = DeflateBgra.EncodeBest(shifted, width, height, null);
        Check(bestIndependent.Codec == (independent.Tiled ? MediaCodec.DeflateBgraTiles : MediaCodec.DeflateBgra));
        Check(bestIndependent.Data.AsSpan().SequenceEqual(independent.Data));
        using (var output = decoder.DecodePooled(delta)) Check(output is not null && shifted.AsSpan().SequenceEqual(output.Pixels));
        Check(decoder.Generation == generation && requests == 0);

        // The previous frame was released to the pool; even the tile copied below must survive its reuse.
        var second = delta with { Sequence = 15, Data = Encode(first, shifted, delta.Sequence) };
        using (var output = decoder.DecodePooled(second)) Check(output is not null && first.AsSpan().SequenceEqual(output.Pixels));
        Check(decoder.DecodePooled(delta with { Sequence = 16 }) is null && requests == 1);
        Check(decoder.DecodePooled(second with { Sequence = 17 }) is null && requests == 1);

        var refresh = key with { Sequence = 20, Codec = MediaCodec.DeflateBgra, Data = DeflateBgra.Encode(first).Data };
        using (var output = decoder.DecodePooled(refresh)) Check(output is not null && first.AsSpan().SequenceEqual(output.Pixels));
        delta = delta with { Data = Encode(shifted, first, refresh.Sequence) };
        Check(decoder.DecodePooled(delta with { Sequence = 21, DisplayGeneration = 2 }) is null && requests == 2);
        using (var output = decoder.DecodePooled(refresh with { Sequence = 22, DisplayGeneration = 2 })) Check(output is not null);
        Check(decoder.DecodePooled(delta with { Sequence = 23, DisplayGeneration = 2, VideoGeneration = 2 }) is null && requests == 3);
        using (var output = decoder.DecodePooled(key with { Sequence = 24, DisplayGeneration = 2, VideoGeneration = 2 })) Check(output is not null);
        delta = delta with { Sequence = 26, DisplayGeneration = 2, VideoGeneration = 2, Data = Encode(shifted, first, 24) };
        using (var output = decoder.DecodePooled(delta)) Check(output is not null && shifted.AsSpan().SequenceEqual(output.Pixels));
        try { using var replay = decoder.DecodePooled(delta); }
        catch (InvalidDataException)
        {
            Console.WriteLine("PASS Windows RGB tile/delta pixels, buffer ownership, sequence gaps, refresh, generation and replay checks");
            return;
        }
        throw new InvalidDataException("Replayed RGB delta was accepted");

        static byte[] Encode(byte[] current, byte[] previous, long sequence) =>
            LosslessRgbDelta.TryEncode(current, previous, width, height, sequence) ?? throw new IOException("Expected RGB delta");
    }

    private static (long Bytes, double Milliseconds) Measure(int frames, Action<int> action)
    {
        long bytes = GC.GetAllocatedBytesForCurrentThread(), started = Stopwatch.GetTimestamp();
        for (int i = 0; i < frames; i++) action(i);
        return ((GC.GetAllocatedBytesForCurrentThread() - bytes) / frames, Stopwatch.GetElapsedTime(started).TotalMilliseconds / frames);
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidDataException("Media buffer contract failed");
    }
}