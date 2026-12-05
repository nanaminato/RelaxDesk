using System.IO.Compression;
using RelaxDesk.Core;

internal static class LosslessRgbTileChecks
{
    public static async Task Run()
    {
        const int width = 641, height = 385, period = 128;
        byte[] tile = new byte[period * period * 4], pixels = new byte[width * height * 4];
        new Random(71).NextBytes(tile);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                tile.AsSpan(((y % period) * period + x % period) * 4, 4).CopyTo(pixels.AsSpan((y * width + x) * 4, 4));

        byte[] encoded = LosslessRgbTiles.TryEncode(pixels, width, height) ??
            throw new InvalidOperationException("Expected repeated RGB blocks");
        byte[] baseline = Compress(pixels);
        if (encoded.Length >= baseline.Length / 2)
            throw new InvalidOperationException("Independent RGB references should reduce repeated-image payload");
        var frame = new MediaFrame(MediaCodec.DeflateBgraTiles, 1, 0, width, height, true, false, 0, 0, [], encoded);
        using var wire = new MemoryStream();
        var channel = new TcpTlsVideoChannel(wire, false, false);
        await channel.WriteLossless(frame, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20), default);
        wire.Position = 0;
        byte[] decoded = new byte[pixels.Length];
        LosslessRgbTiles.Decode(await channel.Read(default), decoded);
        if (!pixels.AsSpan().SequenceEqual(decoded))
            throw new InvalidOperationException("RGB tile frame changed pixels");

        Reject(frame with { Data = Compress([0, 0]) }, decoded); // Forward reference.
        Reject(frame with { KeyFrame = false }, decoded);
        new Random(19).NextBytes(pixels);
        if (LosslessRgbTiles.TryEncode(pixels, width, height) is not null)
            throw new InvalidOperationException("Unique tiles should use scanline Deflate");
        Console.WriteLine($"PASS RGB tile TCP round trip and exact partial edge tiles ({baseline.Length} -> {encoded.Length} bytes), invalid references and scanline fallback");
    }

    static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zip = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true)) zip.Write(data);
        return output.ToArray();
    }

    static void Reject(MediaFrame frame, byte[] destination)
    {
        try { LosslessRgbTiles.Decode(frame, destination); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid RGB tile frame was accepted");
    }
}
