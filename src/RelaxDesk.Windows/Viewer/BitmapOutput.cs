using System.Runtime.InteropServices;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Viewer;

// Compatibility path for pooled top-down BGRA. Keep the same child, physical
// viewport and Win32 input owner when hardware decoding becomes unavailable.
internal static class BitmapOutput
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageBytes;
        public int XPixels, YPixels;
        public uint Colors, Important;
    }

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("gdi32.dll")]
    private static extern bool PatBlt(nint dc, int x, int y, int width, int height, uint operation);
    [DllImport("gdi32.dll")]
    private static extern int StretchDIBits(nint dc, int x, int y, int width, int height,
        int sourceX, int sourceY, int sourceWidth, int sourceHeight, byte[] bits, ref Header info, uint usage, uint operation);

    internal static bool Present(nint hwnd, DecodedMedia decoded, ViewportOptions viewport, DisplayBounds? region = null) =>
        Present(hwnd, decoded.Frame, decoded.Pixels, viewport, region);

    internal static bool Present(nint hwnd, MediaFrame frame, byte[] pixels, ViewportOptions viewport, DisplayBounds? region = null)
    {
        if (hwnd == 0 || !IsWindowVisible(hwnd)) return false;
        var (width, height) = NativeVideoSurface.ClientSize(hwnd);
        if (width <= 0 || height <= 0) return false;
        var rect = VideoViewport.Calculate(width, height, region?.Width ?? frame.Width, region?.Height ?? frame.Height, viewport);
        int sourceX = checked((region?.X ?? 0) + rect.SourceX);
        int sourceY = checked((region?.Y ?? 0) + rect.SourceY);
        if (sourceX < 0 || sourceY < 0 || (long)sourceX + rect.SourceWidth > frame.Width ||
            (long)sourceY + rect.SourceHeight > frame.Height) return false;
        var info = new Header { Size = (uint)Marshal.SizeOf<Header>(), Width = frame.Width, Height = -frame.Height, Planes = 1, Bits = 32 };
        if (pixels.Length < checked(frame.Width * frame.Height * 4)) throw new InvalidDataException("Truncated BGRA frame");
        var dc = GetDC(hwnd);
        if (dc == 0) return false;
        try
        {
            const uint black = 0x42, copy = 0xCC0020;
            int right = rect.DestinationX + rect.DestinationWidth, bottom = rect.DestinationY + rect.DestinationHeight;
            if (rect.DestinationX > 0) PatBlt(dc, 0, 0, rect.DestinationX, height, black);
            if (right < width) PatBlt(dc, right, 0, width - right, height, black);
            if (rect.DestinationY > 0) PatBlt(dc, 0, 0, width, rect.DestinationY, black);
            if (bottom < height) PatBlt(dc, 0, bottom, width, height - bottom, black);
            return StretchDIBits(dc, rect.DestinationX, rect.DestinationY, rect.DestinationWidth, rect.DestinationHeight,
                sourceX, sourceY, rect.SourceWidth, rect.SourceHeight, pixels, ref info, 0, copy) > 0;
        }
        finally { ReleaseDC(hwnd, dc); }
    }
}
