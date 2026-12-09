using System.Runtime.InteropServices;
using Android.Graphics;
using Android.Views;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Mobile;

internal sealed class LosslessSurfacePresenter : IDisposable
{
    readonly Paint paint = new() { FilterBitmap = true };
    Bitmap? bitmap;
    int[] pixels = [];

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

    public bool Present(Surface surface, MediaFrame frame)
    {
        if (!surface.IsValid) return false;
        if (bitmap is null || bitmap.Width != frame.Width || bitmap.Height != frame.Height)
        {
            bitmap?.Dispose();
            bitmap = Bitmap.CreateBitmap(frame.Width, frame.Height, Bitmap.Config.Argb8888!);
            pixels = new int[checked(frame.Width * frame.Height)];
        }

        previous.CopyTo(MemoryMarshal.AsBytes(pixels.AsSpan()));
        // Android expects packed ARGB integers. The Host's BGRA bytes on Android's
        // little-endian ABIs have the same channel order in an int; desktop alpha is unused.
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] |= unchecked((int)0xff000000);
        bitmap.SetPixels(pixels, 0, frame.Width, 0, 0, frame.Width, frame.Height);

        Canvas? canvas;
        try { canvas = surface.LockCanvas(null); }
        catch (Java.Lang.IllegalArgumentException) when (!surface.IsValid) { return false; }
        catch (Java.Lang.IllegalStateException) when (!surface.IsValid) { return false; }
        if (canvas is null) return false;
        using (canvas)
        {
            try
            {
                using var destination = new Rect(0, 0, canvas.Width, canvas.Height);
                canvas.DrawBitmap(bitmap, null, destination, paint);
            }
            finally { surface.UnlockCanvasAndPost(canvas); }
        }
        return true;
    }

    public void Dispose()
    {
        bitmap?.Dispose();
        paint.Dispose();
    }
}
