using System.Buffers.Binary;
using System.IO.Compression;

namespace RelaxDesk.Core.Media;

/// <summary>Independent BGRA frames with exact back references to earlier tiles in the same frame.</summary>
public static class LosslessRgbTiles
{
    public const string Capability = "rgb-tiles-v1";
    private const int TileSide = 64;
    private const ushort Literal = ushort.MaxValue;

    public static byte[]? TryEncode(ReadOnlySpan<byte> pixels, int width, int height, int maximumBytes = MediaProtocol.PayloadLimit)
    {
        ValidateImage(pixels.Length, width, height);
        maximumBytes = Math.Min(maximumBytes, MediaProtocol.PayloadLimit);
        int columns = (width + TileSide - 1) / TileSide;
        int count = TileCount(height, columns);
        if (count > Literal) return null;

        var earlier = new Dictionary<int, int>(count);
        ushort[] references = new ushort[count];
        Span<byte> tilePixels = stackalloc byte[TileSide * TileSide * 4];
        int reusedBytes = 0;
        for (int i = 0; i < count; i++)
        {
            var tile = GetTile(i, columns, width, height);
            var candidate = new HashCode();
            candidate.Add(tile.Width);
            candidate.Add(tile.Height);
            for (int row = 0; row < tile.Height; row++)
                candidate.AddBytes(pixels.Slice(Offset(width, tile, row), tile.RowBytes));
            int hash = candidate.ToHashCode();
            if (earlier.TryGetValue(hash, out int previous) && Matches(pixels, width, tile, GetTile(previous, columns, width, height)))
            {
                references[i] = (ushort)previous;
                reusedBytes += tile.Bytes;
            }
            else
            {
                earlier[hash] = i;
                references[i] = Literal;
            }
        }

        // Keep the original scanline encoder for frames with little duplication.
        if (reusedBytes < pixels.Length / 4) return null;
        using var output = new MemoryStream();
        using (var zip = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            Span<byte> entry = stackalloc byte[2];
            for (int i = 0; i < count; i++)
            {
                // Compressed bytes already written cannot shrink when the stream is finalized.
                if (output.Length > maximumBytes) return null;
                ushort reference = references[i];
                BinaryPrimitives.WriteUInt16LittleEndian(entry, reference);
                zip.Write(entry);
                if (reference != Literal) continue;
                var tile = GetTile(i, columns, width, height);
                var packed = tilePixels[..tile.Bytes];
                Pack(pixels, width, tile, packed);
                zip.Write(packed);
            }
        }
        return output.Length <= maximumBytes ? output.ToArray() : null;
    }

    public static void Decode(MediaFrame frame, Span<byte> pixels)
    {
        if (frame.Codec != MediaCodec.DeflateBgraTiles || !frame.KeyFrame)
            throw new InvalidDataException("Expected an independent RGB tile frame");
        int width = frame.Width, height = frame.Height;
        ValidateImage(pixels.Length, width, height);
        int columns = (width + TileSide - 1) / TileSide;
        int count = TileCount(height, columns);
        if (count > Literal) throw new InvalidDataException("Too many RGB tiles");

        using var source = new MemoryStream(frame.Data, writable: false);
        using var zip = new DeflateStream(source, CompressionMode.Decompress);
        Span<byte> entry = stackalloc byte[2];
        Span<byte> tilePixels = stackalloc byte[TileSide * TileSide * 4];
        for (int i = 0; i < count; i++)
        {
            zip.ReadExactly(entry);
            ushort reference = BinaryPrimitives.ReadUInt16LittleEndian(entry);
            if (reference != Literal && reference >= i)
                throw new InvalidDataException("Invalid RGB tile back reference");
            var destination = GetTile(i, columns, width, height);
            if (reference == Literal)
            {
                var packed = tilePixels[..destination.Bytes];
                zip.ReadExactly(packed);
                for (int row = 0; row < destination.Height; row++)
                    packed.Slice(row * destination.RowBytes, destination.RowBytes)
                        .CopyTo(Row(pixels, width, destination, row));
                continue;
            }

            var previous = GetTile(reference, columns, width, height);
            if (previous.Width != destination.Width || previous.Height != destination.Height)
                throw new InvalidDataException("Mismatched RGB tile dimensions");
            for (int row = 0; row < destination.Height; row++)
                Row(pixels, width, previous, row).CopyTo(Row(pixels, width, destination, row));
        }
        if (zip.ReadByte() != -1) throw new InvalidDataException("Oversized RGB tile frame");
    }

    private static void ValidateImage(int bytes, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 8_294_400 || bytes != (long)width * height * 4)
            throw new InvalidDataException("Invalid RGB tile image dimensions");
    }

    private static int TileCount(int height, int columns) => columns * ((height + TileSide - 1) / TileSide);

    private readonly record struct Tile(int X, int Y, int Width, int Height)
    {
        public int RowBytes => Width * 4;
        public int Bytes => RowBytes * Height;
    }

    private static Tile GetTile(int index, int columns, int width, int height)
    {
        int x = index % columns * TileSide, y = index / columns * TileSide;
        return new(x, y, Math.Min(TileSide, width - x), Math.Min(TileSide, height - y));
    }

    private static int Offset(int width, Tile tile, int row) => ((tile.Y + row) * width + tile.X) * 4;

    private static Span<byte> Row(Span<byte> pixels, int width, Tile tile, int row) =>
        pixels.Slice(Offset(width, tile, row), tile.RowBytes);

    private static void Pack(ReadOnlySpan<byte> pixels, int width, Tile tile, Span<byte> destination)
    {
        for (int row = 0; row < tile.Height; row++)
            pixels.Slice(Offset(width, tile, row), tile.RowBytes).CopyTo(destination[(row * tile.RowBytes)..]);
    }

    private static bool Matches(ReadOnlySpan<byte> pixels, int width, Tile a, Tile b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return false;
        for (int row = 0; row < a.Height; row++)
            if (!pixels.Slice(Offset(width, a, row), a.RowBytes).SequenceEqual(pixels.Slice(Offset(width, b, row), b.RowBytes)))
                return false;
        return true;
    }
}
