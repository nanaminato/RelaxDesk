using System.Runtime.InteropServices;
using RelaxDesk.Core.Input;

namespace RelaxDesk.Windows.Capture;

internal sealed class WindowsCursorShape
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo { public uint Size, Flags; public nint Cursor; public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo { public int IsIcon, HotspotX, HotspotY; public nint Mask, Color; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bitmap { public int Type, Width, Height, RowBytes; public ushort Planes, BitsPerPixel; public nint Bits; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitsPerPixel;
        public uint Compression, ImageSize;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColorsUsed, ColorsImportant, Black, White;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(nint cursor, out IconInfo info);
    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static extern int GetBitmap(nint handle, int size, out Bitmap bitmap);
    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint dc, nint bitmap, uint start, uint lines, [Out] byte[] bits, ref BitmapInfo info, uint usage);

    private static readonly CaptureMetadata Hidden = new(0, 0, [], [], 0, 0, false, 0, 0, 0, 0, 0, 0, []);
    private nint _previousHandle;
    private CaptureMetadata? _previousShape;

    // null means the cursor query or shape read failed. A non-null invisible sample means Windows hid it.
    public CaptureMetadata? Sample()
    {
        var info = new CursorInfo { Size = (uint)Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info)) return null;
        if ((info.Flags & 1) == 0)
        {
            _previousHandle = 0;
            _previousShape = null;
            return Hidden;
        }
        if (_previousShape is not null && _previousHandle == info.Cursor) return _previousShape;
        _previousHandle = info.Cursor;
        return _previousShape = ReadShape(info.Cursor);
    }

    internal static CaptureMetadata? ReadShape(nint cursor)
    {
        if (cursor == 0 || !GetIconInfo(cursor, out var icon)) return null;
        nint dc = 0;
        try
        {
            bool monochrome = icon.Color == 0;
            nint bitmap = monochrome ? icon.Mask : icon.Color;
            if (GetBitmap(bitmap, Marshal.SizeOf<Bitmap>(), out var dimensions) == 0) return null;
            int width = dimensions.Width, height = dimensions.Height;
            int visibleHeight = monochrome ? height / 2 : height;
            if (width is < 1 or > PointerProtocol.MaxWidth || visibleHeight is < 1 or > PointerProtocol.MaxVisibleHeight ||
                (monochrome && height % 2 != 0) || (uint)icon.HotspotX >= width || (uint)icon.HotspotY >= visibleHeight)
                return null;

            dc = CreateCompatibleDC(0);
            if (dc == 0) return null;
            int pitch = monochrome ? MaskPitch(width) : width * 4;
            byte[]? bits = ReadBits(dc, bitmap, width, height, pitch, monochrome ? (ushort)1 : (ushort)32);
            if (bits is null) return null;

            uint type = monochrome ? 1u : 2u;
            if (!monochrome && !HasAlpha(bits))
            {
                int maskPitch = MaskPitch(width);
                byte[]? mask = ReadBits(dc, icon.Mask, width, height, maskPitch, 1);
                if (mask is null) return null;
                // Legacy color cursors use an AND mask plus XOR RGB, matching DXGI masked color.
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                        bits[y * pitch + x * 4 + 3] = (mask[y * maskPitch + x / 8] & (0x80 >> (x % 8))) == 0 ? (byte)0 : (byte)255;
                type = 4;
            }
            return new(0, 0, [], [], 0, 0, true, type, (uint)width, (uint)height, (uint)pitch, icon.HotspotX, icon.HotspotY, bits);
        }
        finally
        {
            if (dc != 0) DeleteDC(dc);
            if (icon.Mask != 0) DeleteObject(icon.Mask);
            if (icon.Color != 0) DeleteObject(icon.Color);
        }
    }

    private static int MaskPitch(int width) => ((width + 31) / 32) * 4;

    private static bool HasAlpha(byte[] bits)
    {
        for (int i = 3; i < bits.Length; i += 4)
            if (bits[i] != 0) return true;
        return false;
    }

    private static byte[]? ReadBits(nint dc, nint bitmap, int width, int height, int pitch, ushort depth)
    {
        if (bitmap == 0) return null;
        var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitsPerPixel = depth, White = 0x00ffffff };
        var pixels = new byte[pitch * height];
        return GetDIBits(dc, bitmap, 0, (uint)height, pixels, ref info, 0) == height ? pixels : null;
    }
}
