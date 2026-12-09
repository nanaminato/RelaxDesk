using System.IO.Compression;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;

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
        RejectTruncatedTile(frame with { Data = Compress([255, 255, 1]) }, decoded);
        new Random(19).NextBytes(pixels);
        if (LosslessRgbTiles.TryEncode(pixels, width, height) is not null)
            throw new InvalidOperationException("Unique tiles should use scanline Deflate");
        await CheckScrollDelta(pixels, width, height);
        Console.WriteLine($"PASS RGB tile TCP round trip and exact partial edge tiles ({baseline.Length} -> {encoded.Length} bytes), invalid references, truncated literals and scanline fallback");
    }

    static async Task CheckScrollDelta(byte[] previous, int width, int height)
    {
        const int dx = 17, dy = 11;
        byte[] shifted = new byte[previous.Length], decoded = new byte[previous.Length];
        new Random(37).NextBytes(shifted);
        for (int y = 0; y < height - dy; y++)
            previous.AsSpan(((y + dy) * width + dx) * 4, (width - dx) * 4)
                .CopyTo(shifted.AsSpan(y * width * 4));

        byte[] delta = LosslessRgbDelta.TryEncode(shifted, previous, width, height, 14) ??
            throw new InvalidOperationException("Expected reuse of the scrolled desktop area");
        var frame = new MediaFrame(MediaCodec.DeflateBgraDelta, 16, 0, width, height, false, false, 0, 0, [], delta);
        using var wire = new MemoryStream();
        var channel = new TcpTlsVideoChannel(wire, false, false);
        await channel.WriteLossless(frame, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20), default);
        wire.Position = 0;
        frame = await channel.Read(default);
        if (LosslessRgbDelta.Decode(frame, previous, 15, decoded))
            throw new InvalidOperationException("Wrong RGB reference was accepted");
        if (delta.Length >= Compress(shifted).Length / 2 ||
            !LosslessRgbDelta.Decode(frame, previous, 14, decoded) || !shifted.AsSpan().SequenceEqual(decoded))
            throw new InvalidOperationException("Scrolled desktop RGB delta failed its exact compressed round trip");
        Console.WriteLine($"PASS RGB scroll delta with missing capture sequence, exact pixels and reference rejection ({delta.Length} bytes)");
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

    static void RejectTruncatedTile(MediaFrame frame, byte[] destination)
    {
        try { LosslessRgbTiles.Decode(frame, destination); }
        catch (EndOfStreamException) { return; }
        throw new InvalidOperationException("Truncated RGB literal tile was accepted");
    }
}
