using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Media;

// Only use already decoded BGRA pixels. Never request a GPU surface readback.
internal sealed record BitmapThumbnail(int Width, int Height, byte[] Pixels)
{
    internal static BitmapThumbnail Copy(DecodedMedia frame) =>
        Copy(frame.Frame.Width, frame.Frame.Height, frame.Pixels);

    internal static BitmapThumbnail Copy(int sourceWidth, int sourceHeight, byte[] pixels)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || pixels.Length < checked(sourceWidth * sourceHeight * 4))
            throw new ArgumentException("Invalid BGRA frame");
        double scale = Math.Min(1, Math.Min((double)WallpaperThumbnailProtocol.MaxWidth / sourceWidth,
            (double)WallpaperThumbnailProtocol.MaxHeight / sourceHeight));
        int width = Math.Max(1, (int)(sourceWidth * scale)), height = Math.Max(1, (int)(sourceHeight * scale));
        byte[] bytes = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                Buffer.BlockCopy(pixels, ((y * sourceHeight / height) * sourceWidth + x * sourceWidth / width) * 4,
                    bytes, (y * width + x) * 4, 4);
        return new(width, height, bytes);
    }
}
