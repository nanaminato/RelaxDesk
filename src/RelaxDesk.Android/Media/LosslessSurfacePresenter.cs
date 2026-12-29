using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Android.Graphics;
using Android.Views;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Mobile;

internal sealed class LosslessSurfacePresenter : IDisposable
{
    readonly Paint paint = new() { FilterBitmap = true };
    readonly Rect destination = new();
    readonly object presentLock = new();
    Bitmap? bitmap;
    int[] stagingPixels = [], readyPixels = [], uploadPixels = [];
    int readyWidth, readyHeight;
    bool hasReadyFrame;
    bool hardwareCanvasUnavailable;

    byte[] current = [], previous = [];
    MediaFrame? reference;

    public bool Decode(MediaFrame frame)
    {
        int length = checked(frame.Width * frame.Height * 4);
        if (current.Length != length)
        {
            current = new byte[length];
            previous = new byte[length];
            reference = null;
        }

        if (frame.Codec == MediaCodec.DeflateBgraDelta)
        {
            if (reference is null || reference.Width != frame.Width || reference.Height != frame.Height ||
                reference.DisplayGeneration != frame.DisplayGeneration || reference.VideoGeneration != frame.VideoGeneration ||
                !LosslessRgbDelta.Decode(frame, previous, reference.Sequence, current))
            {
                reference = null;
                return false;
            }
        }
        else if (frame.Codec == MediaCodec.DeflateBgraTiles)
            LosslessRgbTiles.Decode(frame, current);
        else
            DeflateBgra.Decode(frame, current);

        (current, previous) = (previous, current);
        reference = frame;
        return true;
    }

    public void StageFrame(MediaFrame frame)
    {
        int pixelCount = checked(frame.Width * frame.Height);
        if (stagingPixels.Length != pixelCount)
            stagingPixels = new int[pixelCount];

        // Android expects packed ARGB integers. The Host's BGRA bytes on Android's
        // little-endian ABIs have the same channel order in an int; desktop alpha is unused.
        PackOpaqueArgb(previous.AsSpan(0, pixelCount * 4), stagingPixels.AsSpan());

        lock (presentLock)
        {
            (stagingPixels, readyPixels) = (readyPixels, stagingPixels);
            readyWidth = frame.Width;
            readyHeight = frame.Height;
            hasReadyFrame = true;
        }
    }

    public bool PresentLatest(Surface surface)
    {
        int width, height;
        lock (presentLock)
        {
            if (!hasReadyFrame) return false;
            (readyPixels, uploadPixels) = (uploadPixels, readyPixels);
            width = readyWidth;
            height = readyHeight;
            hasReadyFrame = false;
        }

        if (!surface.IsValid || width <= 0 || height <= 0 || uploadPixels.Length < width * height)
            return false;

        if (bitmap is null || bitmap.Width != width || bitmap.Height != height)
        {
            bitmap?.Dispose();
            bitmap = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!);
            bitmap.HasAlpha = false;
        }

        bitmap.SetPixels(uploadPixels, 0, width, 0, 0, width, height);

        Canvas? canvas = LockSurfaceCanvas(surface);
        if (canvas is null) return false;
        using (canvas)
        {
            try
            {
                destination.Set(0, 0, canvas.Width, canvas.Height);
                canvas.DrawBitmap(bitmap, null, destination, paint);
            }
            finally { surface.UnlockCanvasAndPost(canvas); }
        }
        return true;
    }

    Canvas? LockSurfaceCanvas(Surface surface)
    {
        if (!hardwareCanvasUnavailable)
        {
            try
            {
                return surface.LockHardwareCanvas();
            }
            catch (Java.Lang.IllegalArgumentException) when (!surface.IsValid) { return null; }
            catch (Java.Lang.IllegalStateException) when (!surface.IsValid) { return null; }
            catch (Java.Lang.UnsupportedOperationException) { hardwareCanvasUnavailable = true; }
            catch (Java.Lang.IllegalStateException) { hardwareCanvasUnavailable = true; }
        }

        try { return surface.LockCanvas(null); }
        catch (Java.Lang.IllegalArgumentException) when (!surface.IsValid) { return null; }
        catch (Java.Lang.IllegalStateException) when (!surface.IsValid) { return null; }
    }

    static void PackOpaqueArgb(ReadOnlySpan<byte> bgra, Span<int> dst)
    {
        ReadOnlySpan<int> src = MemoryMarshal.Cast<byte, int>(bgra);
        int i = 0;
        if (Vector128.IsHardwareAccelerated && src.Length >= Vector128<int>.Count)
        {
            var alphaMask = Vector128.Create(unchecked((int)0xff000000));
            int simdEnd = src.Length - Vector128<int>.Count;
            ref int srcRef = ref MemoryMarshal.GetReference(src);
            ref int dstRef = ref MemoryMarshal.GetReference(dst);
            for (; i <= simdEnd; i += Vector128<int>.Count)
                (Vector128.LoadUnsafe(ref srcRef, (nuint)i) | alphaMask).StoreUnsafe(ref dstRef, (nuint)i);
        }
        for (; i < src.Length; i++)
            dst[i] = src[i] | unchecked((int)0xff000000);
    }

    public void Dispose()
    {
        bitmap?.Dispose();
        destination.Dispose();
        paint.Dispose();
    }
}
