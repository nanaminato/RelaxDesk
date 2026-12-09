using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace RelaxDesk.Core.Media;

/// <summary>Lossless tile copies from the last frame sent on the same ordered stream.</summary>
public static class LosslessRgbDelta
{
    public const string Capability = "rgb-delta-v1";
    private const int Side = 64;
    private const int TileBytes = Side * Side * 4;

    public static byte[]? TryEncode(ReadOnlySpan<byte> current, ReadOnlySpan<byte> previous, int width, int height, long sequence)
    {
        Validate(current.Length, previous.Length, width, height);
        var offsets = FindOffsets(MemoryMarshal.Cast<byte, uint>(current), MemoryMarshal.Cast<byte, uint>(previous), width, height);
        int[] sources = new int[((width + Side - 1) / Side) * ((height + Side - 1) / Side)];
        int index = 0, reused = 0;
        for (int y = 0; y < height; y += Side)
        for (int x = 0; x < width; x += Side)
        {
            int tileWidth = Math.Min(Side, width - x), tileHeight = Math.Min(Side, height - y);
            int source = -1;
            foreach (var (dx, dy) in offsets)
            {
                int sx = x + dx, sy = y + dy;
                if (sx < 0 || sy < 0 || sx > width - tileWidth || sy > height - tileHeight)
                    continue;
                int row = 0;
                while (row < tileHeight && Row(current, width, x, y + row, tileWidth).SequenceEqual(
                    Row(previous, width, sx, sy + row, tileWidth))) row++;
                if (row != tileHeight) continue;
                source = sy * width + sx;
                reused += tileWidth * tileHeight;
                break;
            }
            sources[index++] = source;
        }
        if (reused < width * height / 4) return null;

        using var output = new MemoryStream();
        using (var zip = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            Span<byte> block = stackalloc byte[sizeof(int) + TileBytes];
            BinaryPrimitives.WriteInt64LittleEndian(block, sequence);
            zip.Write(block[..sizeof(long)]);
            index = 0;
            for (int y = 0; y < height; y += Side)
            for (int x = 0; x < width; x += Side)
            {
                int source = sources[index++];
                BinaryPrimitives.WriteInt32LittleEndian(block, source);
                int length = sizeof(int);
                if (source < 0)
                {
                    int tileWidth = Math.Min(Side, width - x), tileHeight = Math.Min(Side, height - y);
                    int rowBytes = tileWidth * 4;
                    for (int row = 0; row < tileHeight; row++, length += rowBytes)
                        Row(current, width, x, y + row, tileWidth).CopyTo(block.Slice(length, rowBytes));
                }
                zip.Write(block[..length]);
            }
        }
        return output.Length <= MediaProtocol.PayloadLimit ? output.ToArray() : null;
    }

    // Sample textured rows and use exact short matches to discover integer scroll
    // offsets. Tile-wide verification is required before any copy is emitted.
    private static List<(int X, int Y)> FindOffsets(ReadOnlySpan<uint> current, ReadOnlySpan<uint> previous, int width, int height)
    {
        var offsets = new List<(int, int)> { (0, 0) };
        if (width < 32 || height < 16) return offsets;
        // Office scrolling keeps the columns fixed. Search near the same rows before scanning the frame.
        var vertical = FindVerticalOffsets(current, previous, width, height);
        if (vertical.Count > 0)
        {
            offsets.AddRange(vertical);
            return offsets;
        }
        var votes = new Dictionary<(int X, int Y), int>();
        for (int anchor = 1; anchor <= 5; anchor++)
        {
            int x = width * anchor / 7, y = height * anchor / 7;
            var sample = current.Slice(y * width + x, 8);
            if (sample[1..].IndexOfAnyExcept(sample[0]) < 0) continue;
            int start = 0;
            int matches = 0;
            while (start < previous.Length && matches < 128)
            {
                int relative = previous[start..].IndexOf(sample[0]);
                if (relative < 0) break;
                int candidate = start + relative;
                start = candidate + 1;
                matches++;
                if (candidate > previous.Length - sample.Length || candidate % width > width - sample.Length || !previous.Slice(candidate, sample.Length).SequenceEqual(sample))
                    continue;
                var offset = (candidate % width - x, candidate / width - y);
                votes[offset] = votes.GetValueOrDefault(offset) + 1;
            }
        }
        offsets.AddRange(votes.Where(item => item.Key != (0, 0))
            .OrderByDescending(item => item.Value).ThenBy(item => Math.Abs(item.Key.X) + Math.Abs(item.Key.Y))
            .Take(4).Select(item => item.Key));
        return offsets;
    }

    private static List<(int X, int Y)> FindVerticalOffsets(ReadOnlySpan<uint> current, ReadOnlySpan<uint> previous, int width, int height)
    {
        const int sampleWidth = 8, rowSpacing = 7;
        int range = Math.Min(256, height / 4);
        Span<int> votes = stackalloc int[2 * range + 1];
        votes.Clear();
        for (int row = 1; row <= 7; row++)
        for (int column = 1; column <= 5; column++)
        {
            int x = Math.Min(width - sampleWidth, width * column / 6);
            int y = Math.Min(height - rowSpacing - 1, height * row / 8);
            var upper = current.Slice(y * width + x, sampleWidth);
            var lower = current.Slice((y + rowSpacing) * width + x, sampleWidth);
            if (upper[0] == lower[0] && upper[1..].IndexOfAnyExcept(upper[0]) < 0 && lower[1..].IndexOfAnyExcept(upper[0]) < 0)
                continue;
            for (int dy = Math.Max(-range, -y); dy <= Math.Min(range, height - rowSpacing - 1 - y); dy++)
            {
                if (dy == 0) continue;
                int index = (y + dy) * width + x;
                if (previous.Slice(index, sampleWidth).SequenceEqual(upper) &&
                    previous.Slice(index + rowSpacing * width, sampleWidth).SequenceEqual(lower))
                    votes[range + dy]++;
            }
        }

        var offsets = new List<(int, int)>();
        for (int i = 0; i < 4; i++)
        {
            int best = range;
            for (int j = 0; j < votes.Length; j++)
                if (votes[j] > votes[best] || votes[j] == votes[best] && Math.Abs(j - range) < Math.Abs(best - range))
                    best = j;
            if (votes[best] < 2) break;
            offsets.Add((0, best - range));
            votes[best] = 0;
        }
        return offsets;
    }

    public static bool Decode(MediaFrame frame, ReadOnlySpan<byte> previous, long sequence, Span<byte> current)
    {
        int width = frame.Width, height = frame.Height;
        Validate(current.Length, previous.Length, width, height);
        using var input = new MemoryStream(frame.Data, writable: false);
        using var zip = new DeflateStream(input, CompressionMode.Decompress);
        Span<byte> entry = stackalloc byte[8];
        zip.ReadExactly(entry);
        if (BinaryPrimitives.ReadInt64LittleEndian(entry) != sequence) return false;
        Span<byte> tile = stackalloc byte[TileBytes];
        for (int y = 0; y < height; y += Side)
        for (int x = 0; x < width; x += Side)
        {
            int tileWidth = Math.Min(Side, width - x), tileHeight = Math.Min(Side, height - y);
            zip.ReadExactly(entry[..4]);
            int source = BinaryPrimitives.ReadInt32LittleEndian(entry);
            if (source == -1)
            {
                int rowBytes = tileWidth * 4;
                zip.ReadExactly(tile[..(tileHeight * rowBytes)]);
                for (int row = 0; row < tileHeight; row++)
                    tile.Slice(row * rowBytes, rowBytes).CopyTo(current.Slice(((y + row) * width + x) * 4, rowBytes));
                continue;
            }
            if (source < 0 || source % width > width - tileWidth || source / width > height - tileHeight)
                throw new InvalidDataException("Invalid previous RGB tile source");
            for (int row = 0; row < tileHeight; row++)
                Row(previous, width, source % width, source / width + row, tileWidth)
                    .CopyTo(current.Slice(((y + row) * width + x) * 4, tileWidth * 4));
        }
        if (zip.ReadByte() != -1) throw new InvalidDataException("Oversized RGB delta frame");
        return true;
    }

    private static ReadOnlySpan<byte> Row(ReadOnlySpan<byte> pixels, int width, int x, int y, int count) =>
        pixels.Slice((y * width + x) * 4, count * 4);

    private static void Validate(int current, int previous, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 8_294_400 ||
            current != (long)width * height * 4 || previous != current)
            throw new InvalidDataException("Invalid RGB delta dimensions");
    }
}
