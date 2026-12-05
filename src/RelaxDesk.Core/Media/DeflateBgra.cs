using System.IO.Compression;

namespace RelaxDesk.Core;

public static class DeflateBgra
{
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
