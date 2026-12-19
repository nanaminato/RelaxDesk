using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Media;

public sealed record WallpaperThumbnailResult(int Width, int Height, byte[]? JpegData, string Sha256);

/// <summary>
/// Captures the current Windows desktop wallpaper (or solid desktop color fallback) as a compact
/// JPEG thumbnail using GDI+ with no WPF or UI framework dependency.
/// </summary>
public static class WindowsWallpaperThumbnail
{
    private const uint SpiGetDeskWallpaper = 0x0073;
    private const int ColorDesktop = 1;
    private const int PixelFormat32bppArgb = 0x0026200A;
    private const int InterpolationModeHighQualityBicubic = 7;
    private const int EncoderParameterValueTypeLong = 4;
    private const long MaxSourceFileBytes = 50L * 1024 * 1024;
    private const long JpegQuality = 82;

    private static readonly Guid JpegEncoderClsid = new("557CF401-1A04-11D3-9A73-0000F81EF32E");
    private static readonly Guid EncoderQualityGuid = new("1D5BE4B5-FA4A-452D-9CDD-5DB35105E7EB");

    private static readonly object StartupLock = new();
    private static IntPtr _gdiplusToken;
    private static bool _gdiplusFailed;

    public static WallpaperThumbnailResult? TryCapture(string? knownSha256 = null)
    {
        if (!EnsureGdiPlus()) return null;

        IntPtr dstBitmap = IntPtr.Zero;
        int width = 0, height = 0;
        try
        {
            string? path = ResolveWallpaperPath();
            if (path is not null)
                (dstBitmap, width, height) = RenderImageFile(path);

            if (dstBitmap == IntPtr.Zero)
                (dstBitmap, width, height) = RenderSolidDesktopColor();

            if (dstBitmap == IntPtr.Zero || width <= 0 || height <= 0)
                return null;

            byte[]? jpeg = EncodeJpeg(dstBitmap, JpegQuality);
            if (jpeg is null || jpeg.Length < 4 || jpeg.Length > WallpaperThumbnailProtocol.MaxBytes)
                return null;

            string sha256 = Convert.ToHexStringLower(SHA256.HashData(jpeg));
            if (knownSha256 is not null && string.Equals(sha256, knownSha256, StringComparison.OrdinalIgnoreCase))
                return new WallpaperThumbnailResult(0, 0, null, sha256);

            return new WallpaperThumbnailResult(width, height, jpeg, sha256);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExternalException or OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            if (dstBitmap != IntPtr.Zero) GdipDisposeImage(dstBitmap);
        }
    }

    private static string? ResolveWallpaperPath()
    {
        char[] buffer = new char[1024];
        if (SystemParametersInfoW(SpiGetDeskWallpaper, (uint)buffer.Length, buffer, 0))
        {
            int end = Array.IndexOf(buffer, '\0');
            string raw = (end >= 0 ? new string(buffer, 0, end) : new string(buffer)).Trim();
            if (IsReadableWallpaperFile(raw))
                return raw;
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData))
        {
            string transcoded = Path.Combine(appData, "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
            if (IsReadableWallpaperFile(transcoded))
                return transcoded;
        }

        return null;
    }

    private static bool IsReadableWallpaperFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length is > 0 and <= MaxSourceFileBytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    private static (IntPtr Bitmap, int Width, int Height) RenderImageFile(string path)
    {
        IntPtr source = IntPtr.Zero;
        IntPtr dest = IntPtr.Zero;
        IntPtr graphics = IntPtr.Zero;
        try
        {
            if (GdipLoadImageFromFile(path, out source) != 0 || source == IntPtr.Zero)
                return default;
            if (GdipGetImageWidth(source, out uint srcW) != 0 || GdipGetImageHeight(source, out uint srcH) != 0 ||
                srcW == 0 || srcH == 0)
                return default;

            double scale = Math.Min(1d, Math.Min((double)WallpaperThumbnailProtocol.MaxWidth / srcW,
                (double)WallpaperThumbnailProtocol.MaxHeight / srcH));
            int dstW = Math.Clamp((int)Math.Round(srcW * scale), 1, WallpaperThumbnailProtocol.MaxWidth);
            int dstH = Math.Clamp((int)Math.Round(srcH * scale), 1, WallpaperThumbnailProtocol.MaxHeight);

            if (GdipCreateBitmapFromScan0(dstW, dstH, 0, PixelFormat32bppArgb, IntPtr.Zero, out dest) != 0 || dest == IntPtr.Zero)
                return default;
            if (GdipGetImageGraphicsContext(dest, out graphics) != 0 || graphics == IntPtr.Zero)
                return default;

            GdipSetInterpolationMode(graphics, InterpolationModeHighQualityBicubic);
            if (GdipDrawImageRectI(graphics, source, 0, 0, dstW, dstH) != 0)
                return default;

            IntPtr result = dest;
            dest = IntPtr.Zero;
            return (result, dstW, dstH);
        }
        finally
        {
            if (graphics != IntPtr.Zero) GdipDeleteGraphics(graphics);
            if (dest != IntPtr.Zero) GdipDisposeImage(dest);
            if (source != IntPtr.Zero) GdipDisposeImage(source);
        }
    }

    private static (IntPtr Bitmap, int Width, int Height) RenderSolidDesktopColor()
    {
        IntPtr dest = IntPtr.Zero;
        IntPtr graphics = IntPtr.Zero;
        try
        {
            uint colorRef = GetSysColor(ColorDesktop);
            uint r = colorRef & 0xFF;
            uint g = (colorRef >> 8) & 0xFF;
            uint b = (colorRef >> 16) & 0xFF;
            uint argb = 0xFF000000u | (r << 16) | (g << 8) | b;

            const int dstW = WallpaperThumbnailProtocol.MaxWidth;
            const int dstH = WallpaperThumbnailProtocol.MaxHeight;
            if (GdipCreateBitmapFromScan0(dstW, dstH, 0, PixelFormat32bppArgb, IntPtr.Zero, out dest) != 0 || dest == IntPtr.Zero)
                return default;
            if (GdipGetImageGraphicsContext(dest, out graphics) != 0 || graphics == IntPtr.Zero)
                return default;
            if (GdipGraphicsClear(graphics, argb) != 0)
                return default;

            IntPtr result = dest;
            dest = IntPtr.Zero;
            return (result, dstW, dstH);
        }
        finally
        {
            if (graphics != IntPtr.Zero) GdipDeleteGraphics(graphics);
            if (dest != IntPtr.Zero) GdipDisposeImage(dest);
        }
    }

    private static unsafe byte[]? EncodeJpeg(IntPtr bitmap, long quality)
    {
        if (CreateStreamOnHGlobal(IntPtr.Zero, true, out IntPtr stream) != 0 || stream == IntPtr.Zero)
            return null;
        try
        {
            long q = quality;
            var encParams = new EncoderParameters1
            {
                Count = 1,
                Parameter = new EncoderParameter
                {
                    Guid = EncoderQualityGuid,
                    NumberOfValues = 1,
                    Type = EncoderParameterValueTypeLong,
                    Value = (IntPtr)(&q)
                }
            };
            Guid clsid = JpegEncoderClsid;
            if (GdipSaveImageToStream(bitmap, stream, ref clsid, ref encParams) != 0)
                return null;

            if (GetHGlobalFromStream(stream, out IntPtr hGlobal) != 0 || hGlobal == IntPtr.Zero)
                return null;
            nuint size = GlobalSize(hGlobal);
            if (size == 0 || size > (nuint)WallpaperThumbnailProtocol.MaxBytes)
                return null;

            IntPtr ptr = GlobalLock(hGlobal);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                byte[] output = new byte[(int)size];
                Marshal.Copy(ptr, output, 0, output.Length);
                return output;
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }
        }
        finally
        {
            Marshal.Release(stream);
        }
    }

    private static bool EnsureGdiPlus()
    {
        if (_gdiplusToken != IntPtr.Zero) return true;
        if (_gdiplusFailed) return false;
        lock (StartupLock)
        {
            if (_gdiplusToken != IntPtr.Zero) return true;
            if (_gdiplusFailed) return false;
            var input = new GdiplusStartupInput { GdiplusVersion = 1 };
            if (GdiplusStartup(out _gdiplusToken, ref input, IntPtr.Zero) != 0 || _gdiplusToken == IntPtr.Zero)
            {
                _gdiplusFailed = true;
                return false;
            }
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public IntPtr DebugEventCallback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EncoderParameter
    {
        public Guid Guid;
        public int NumberOfValues;
        public int Type;
        public IntPtr Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EncoderParameters1
    {
        public int Count;
        public EncoderParameter Parameter;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, [Out] char[] pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int nIndex);

    [DllImport("gdiplus.dll")]
    private static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);

    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
    private static extern int GdipLoadImageFromFile(string filename, out IntPtr image);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageWidth(IntPtr image, out uint width);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageHeight(IntPtr image, out uint height);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, IntPtr scan0, out IntPtr bitmap);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageGraphicsContext(IntPtr image, out IntPtr graphics);

    [DllImport("gdiplus.dll")]
    private static extern int GdipSetInterpolationMode(IntPtr graphics, int interpolationMode);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDrawImageRectI(IntPtr graphics, IntPtr image, int x, int y, int width, int height);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGraphicsClear(IntPtr graphics, uint color);

    [DllImport("gdiplus.dll")]
    private static extern int GdipSaveImageToStream(IntPtr image, IntPtr stream, ref Guid clsidEncoder, ref EncoderParameters1 encoderParams);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDeleteGraphics(IntPtr graphics);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDisposeImage(IntPtr image);

    [DllImport("ole32.dll")]
    private static extern int CreateStreamOnHGlobal(IntPtr hGlobal, [MarshalAs(UnmanagedType.Bool)] bool fDeleteOnRelease, out IntPtr ppstm);

    [DllImport("ole32.dll")]
    private static extern int GetHGlobalFromStream(IntPtr pstm, out IntPtr phglobal);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);
}
