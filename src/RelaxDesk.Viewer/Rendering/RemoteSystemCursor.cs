using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Rendering;

// Windows owns color/alpha and AND/XOR composition independently of the video
// SwapChain or WPF bitmap. Cursor position follows the local mouse even while video is idle.
internal sealed class RemoteSystemCursor : IDisposable
{
    private sealed class SafeCursorHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeCursorHandle(nint existingHandle) : base(ownsHandle: true) => SetHandle(existingHandle);
        protected override bool ReleaseHandle() => DestroyCursor(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo { [MarshalAs(UnmanagedType.Bool)] public bool Icon; public uint X, Y; public nint Mask, Color; }
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateBitmap(int width, int height, uint planes, uint bits, byte[] data);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint value);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateIconIndirect(ref IconInfo info);
    [DllImport("user32.dll")]
    private static extern bool DestroyCursor(nint cursor);
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader { public uint Size; public int Width, Height; public ushort Planes, Bits; public uint Compression, ImageBytes; public int XPixels, YPixels; public uint Colors, Important; }
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(nint dc, ref BitmapHeader header, uint usage, out nint bits, nint section, uint offset);

    private readonly SafeCursorHandle _safeHandle;
    private Cursor? _wpfCursor;

    internal nint Handle => _safeHandle.IsClosed ? 0 : _safeHandle.DangerousGetHandle();
    internal int Width { get; }
    internal int Height { get; }
    internal int HotspotX { get; }
    internal int HotspotY { get; }
    internal Cursor WpfCursor
    {
        get
        {
            ObjectDisposedException.ThrowIf(_safeHandle.IsClosed, this);
            return _wpfCursor ??= CursorInteropHelper.Create(_safeHandle);
        }
    }

    internal RemoteSystemCursor(CaptureMetadata pointer) : this(pointer, 1.0, 1.0) { }

    internal RemoteSystemCursor(CaptureMetadata pointer, double scaleX, double scaleY)
    {
        PointerCompositor.Validate(pointer);
        if (pointer.PointerShape.Length == 0) throw new ArgumentException("Pointer shape required");
        int sourceWidth = checked((int)pointer.PointerWidth), sourceTotalHeight = checked((int)pointer.PointerHeight);
        bool mono = pointer.PointerType == 1;
        int sourceVisibleHeight = mono ? sourceTotalHeight / 2 : sourceTotalHeight;
        if (pointer.HotspotX < 0 || pointer.HotspotX >= sourceWidth || pointer.HotspotY < 0 || pointer.HotspotY >= sourceVisibleHeight)
            throw new InvalidDataException("Invalid cursor hotspot");

        if (!double.IsFinite(scaleX) || scaleX <= 0) scaleX = 1.0;
        if (!double.IsFinite(scaleY) || scaleY <= 0) scaleY = 1.0;
        bool unscaled = Math.Abs(scaleX - 1.0) < 0.01 && Math.Abs(scaleY - 1.0) < 0.01;
        int targetWidth = unscaled ? sourceWidth : Math.Clamp((int)Math.Round(sourceWidth * scaleX), 1, 512);
        int targetVisibleHeight = unscaled ? sourceVisibleHeight : Math.Clamp((int)Math.Round(sourceVisibleHeight * scaleY), 1, 512);
        int targetTotalHeight = mono ? targetVisibleHeight * 2 : targetVisibleHeight;
        int targetHotspotX = unscaled
            ? pointer.HotspotX
            : Math.Clamp((int)Math.Round(pointer.HotspotX * ((double)targetWidth / sourceWidth)), 0, targetWidth - 1);
        int targetHotspotY = unscaled
            ? pointer.HotspotY
            : Math.Clamp((int)Math.Round(pointer.HotspotY * ((double)targetVisibleHeight / sourceVisibleHeight)), 0, targetVisibleHeight - 1);

        Width = targetWidth;
        Height = targetVisibleHeight;
        HotspotX = targetHotspotX;
        HotspotY = targetHotspotY;

        // CreateBitmap scanlines are WORD-aligned; DXGI pitch can include more padding.
        int stride = ((targetWidth + 15) / 16) * 2;
        byte[] masks = new byte[checked(stride * targetTotalHeight)];
        byte[]? colorPixels = mono ? null : new byte[checked(targetWidth * targetVisibleHeight * 4)];
        int sourcePitch = (int)pointer.PointerPitch;

        if (mono)
        {
            if (targetWidth == sourceWidth && targetVisibleHeight == sourceVisibleHeight)
            {
                for (int row = 0; row < targetTotalHeight; row++)
                    pointer.PointerShape.AsSpan(checked(row * sourcePitch), (sourceWidth + 7) / 8).CopyTo(masks.AsSpan(row * stride));
            }
            else
            {
                for (int row = 0; row < targetVisibleHeight; row++)
                {
                    int sy = Math.Clamp((int)((row + 0.5) * sourceVisibleHeight / targetVisibleHeight), 0, sourceVisibleHeight - 1);
                    for (int col = 0; col < targetWidth; col++)
                    {
                        int sx = Math.Clamp((int)((col + 0.5) * sourceWidth / targetWidth), 0, sourceWidth - 1);
                        int sBit = 128 >> (sx % 8);
                        int dBit = 128 >> (col % 8);
                        if ((pointer.PointerShape[sy * sourcePitch + sx / 8] & sBit) != 0)
                            masks[row * stride + col / 8] |= (byte)dBit;
                        if ((pointer.PointerShape[(sy + sourceVisibleHeight) * sourcePitch + sx / 8] & sBit) != 0)
                            masks[(row + targetVisibleHeight) * stride + col / 8] |= (byte)dBit;
                    }
                    for (int pad = targetWidth; pad < stride * 8; pad++)
                        masks[row * stride + pad / 8] |= (byte)(128 >> (pad % 8));
                }
            }
        }
        else if (pointer.PointerType == 4)
        {
            for (int row = 0; row < targetVisibleHeight; row++)
            {
                int sy = targetVisibleHeight == sourceVisibleHeight
                    ? row
                    : Math.Clamp((int)((row + 0.5) * sourceVisibleHeight / targetVisibleHeight), 0, sourceVisibleHeight - 1);
                for (int col = 0; col < targetWidth; col++)
                {
                    int sx = targetWidth == sourceWidth
                        ? col
                        : Math.Clamp((int)((col + 0.5) * sourceWidth / targetWidth), 0, sourceWidth - 1);
                    int source = sy * sourcePitch + sx * 4;
                    int target = (row * targetWidth + col) * 4;
                    int alpha = pointer.PointerShape[source + 3];
                    if (alpha == 255) masks[row * stride + col / 8] |= (byte)(128 >> (col % 8));
                    colorPixels![target] = pointer.PointerShape[source];
                    colorPixels[target + 1] = pointer.PointerShape[source + 1];
                    colorPixels[target + 2] = pointer.PointerShape[source + 2];
                    colorPixels[target + 3] = 0;
                }
            }
        }
        else if (targetWidth == sourceWidth && targetVisibleHeight == sourceVisibleHeight)
        {
            for (int row = 0; row < targetVisibleHeight; row++)
            {
                for (int col = 0; col < targetWidth; col++)
                {
                    int source = row * sourcePitch + col * 4;
                    int target = (row * targetWidth + col) * 4;
                    int alpha = pointer.PointerShape[source + 3];
                    if (alpha == 0)
                    {
                        // Zero RGB on transparent pixels so all-transparent ARGB cursors never
                        // fall back to XOR inversion boxes and DWM scaling never bleeds dark halos.
                        masks[row * stride + col / 8] |= (byte)(128 >> (col % 8));
                        continue;
                    }
                    colorPixels![target] = pointer.PointerShape[source];
                    colorPixels[target + 1] = pointer.PointerShape[source + 1];
                    colorPixels[target + 2] = pointer.PointerShape[source + 2];
                    colorPixels[target + 3] = (byte)alpha;
                }
            }
        }
        else
        {
            // Premultiplied bilinear resampling avoids dark border fringes around anti-aliased cursors.
            for (int row = 0; row < targetVisibleHeight; row++)
            {
                double gy = (row + 0.5) * sourceVisibleHeight / targetVisibleHeight - 0.5;
                int y0 = (int)Math.Floor(gy);
                double fy = gy - y0;
                int sy0 = Math.Clamp(y0, 0, sourceVisibleHeight - 1);
                int sy1 = Math.Clamp(y0 + 1, 0, sourceVisibleHeight - 1);
                for (int col = 0; col < targetWidth; col++)
                {
                    double gx = (col + 0.5) * sourceWidth / targetWidth - 0.5;
                    int x0 = (int)Math.Floor(gx);
                    double fx = gx - x0;
                    int sx0 = Math.Clamp(x0, 0, sourceWidth - 1);
                    int sx1 = Math.Clamp(x0 + 1, 0, sourceWidth - 1);

                    double w00 = (1.0 - fx) * (1.0 - fy);
                    double w10 = fx * (1.0 - fy);
                    double w01 = (1.0 - fx) * fy;
                    double w11 = fx * fy;

                    double bSum = 0, gSum = 0, rSum = 0, aSum = 0;
                    void Accumulate(int sx, int sy, double w)
                    {
                        int at = sy * sourcePitch + sx * 4;
                        int a = pointer.PointerShape[at + 3];
                        if (a == 0) return;
                        aSum += w * a;
                        double wa = w * a;
                        bSum += wa * pointer.PointerShape[at];
                        gSum += wa * pointer.PointerShape[at + 1];
                        rSum += wa * pointer.PointerShape[at + 2];
                    }
                    Accumulate(sx0, sy0, w00);
                    Accumulate(sx1, sy0, w10);
                    Accumulate(sx0, sy1, w01);
                    Accumulate(sx1, sy1, w11);

                    int outA = Math.Clamp((int)Math.Round(aSum), 0, 255);
                    int target = (row * targetWidth + col) * 4;
                    if (outA == 0 || aSum <= 0.0)
                    {
                        masks[row * stride + col / 8] |= (byte)(128 >> (col % 8));
                        continue;
                    }
                    colorPixels![target] = (byte)Math.Clamp((int)Math.Round(bSum / aSum), 0, 255);
                    colorPixels[target + 1] = (byte)Math.Clamp((int)Math.Round(gSum / aSum), 0, 255);
                    colorPixels[target + 2] = (byte)Math.Clamp((int)Math.Round(rSum / aSum), 0, 255);
                    colorPixels[target + 3] = (byte)outA;
                }
            }
        }

        nint mask = CreateBitmap(targetWidth, targetTotalHeight, 1, 1, masks);
        if (mask == 0) throw new IOException("Could not create cursor mask");
        nint color = 0;
        try
        {
            if (!mono)
            {
                var header = new BitmapHeader { Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = targetWidth, Height = -targetVisibleHeight, Planes = 1, Bits = 32 };
                color = CreateDIBSection(0, ref header, 0, out nint bits, 0, 0);
                if (color == 0 || bits == 0) throw new IOException("Could not create cursor color bitmap");
                Marshal.Copy(colorPixels!, 0, bits, colorPixels!.Length);
            }
            var info = new IconInfo { X = (uint)targetHotspotX, Y = (uint)targetHotspotY, Mask = mask, Color = color };
            nint created = CreateIconIndirect(ref info);
            if (created == 0) throw new IOException("Could not create cursor");
            _safeHandle = new SafeCursorHandle(created);
        }
        finally
        {
            if (color != 0) DeleteObject(color);
            DeleteObject(mask);
        }
    }

    public void Dispose()
    {
        _wpfCursor?.Dispose();
        _wpfCursor = null;
        if (!_safeHandle.IsClosed)
            _safeHandle.Dispose();
    }
}
