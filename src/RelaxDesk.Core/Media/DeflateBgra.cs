using System.IO.Compression;

namespace RelaxDesk.Core.Media;

public static class DeflateBgra
{
    public static (byte[] Data, MediaCodec Codec) EncodeBest(ReadOnlySpan<byte> pixels, int width, int height, byte[]? delta)
    {
        byte[]? tiles = LosslessRgbTiles.TryEncode(pixels, width, height, delta?.Length ?? MediaProtocol.PayloadLimit);
        var (data, usedCandidate) = Encode(pixels, tiles ?? delta);
        if (!usedCandidate) return (data, MediaCodec.DeflateBgra);
        return (data, tiles is null ? MediaCodec.DeflateBgraDelta : MediaCodec.DeflateBgraTiles);
    }

    public static (byte[] Data, bool Tiled) Encode(ReadOnlySpan<byte> pixels, byte[]? tiles = null)
    {
        // RFC 1951: a length/distance pair expands to at most 258 bytes
        // and takes at least two bits, even before block overhead.
        const int maximumExpansion = 258 * 4;
        if (tiles is not null && (long)tiles.Length * maximumExpansion < pixels.Length)
            return (tiles, true);

        using var output = new MemoryStream();
        using (var zip = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            if (tiles is null) zip.Write(pixels);
            else
            {
                const int chunkBytes = 64 * 1024;
                while (!pixels.IsEmpty && output.Length < tiles.Length)
                {
                    int length = Math.Min(chunkBytes, pixels.Length);
                    zip.Write(pixels[..length]);
                    pixels = pixels[length..];
                }
            }
        }
        return tiles is not null && (!pixels.IsEmpty || tiles.Length < output.Length)
            ? (tiles, true) : (output.ToArray(), false);
    }

    public static void Decode(MediaFrame frame, Span<byte> pixels)
    {
        if (frame.Codec != MediaCodec.DeflateBgra ||
            pixels.Length != checked(frame.Width * frame.Height * 4))
            throw new InvalidDataException("Invalid RGB lossless frame");

        using var source = new MemoryStream(frame.Data, writable: false);
        using var zip = new DeflateStream(source, CompressionMode.Decompress);
        zip.ReadExactly(pixels);
        if (zip.ReadByte() != -1)
            throw new InvalidDataException("Oversized Deflate image");
    }
}
