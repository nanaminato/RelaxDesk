using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RelaxDesk.Viewer;

internal sealed class BitmapFrameBuffer(PixelFormat format)
{
    WriteableBitmap? bitmap;
    WriteableBitmap? spareBitmap;
    bool spareBitmapUnavailable;
    bool published;

    public int SurfacesCreated { get; private set; }
    public bool StagingUnavailable => published && spareBitmapUnavailable;

    public void Prepare(int width, int height)
    {
        // This is optional work while the independent attachment is starting.
        try { GetSpare(EnsureBitmap(width, height)); }
        catch (OutOfMemoryException) { }
    }

    public WriteableBitmap Write(byte[] pixels, int width, int height, out double bitmapLockMs)
    {
        var current = EnsureBitmap(width, height);
        long lockStarted = Stopwatch.GetTimestamp();
        var target = TryLockForWrite(current);
        if (target is null)
        {
            current.Lock();
            target = current;
        }
        bitmapLockMs = Stopwatch.GetElapsedTime(lockStarted).TotalMilliseconds;
        try { target.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0); }
        finally { target.Unlock(); }
        Commit(target);
        return target;
    }

    public WriteableBitmap? TryLockUnpublished(int width, int height)
    {
        var current = EnsureBitmap(width, height);
        if (!published) return TryLockForWrite(current);
        // Leave the displayed surface unlocked while a worker copies into the other surface.
        var spare = GetSpare(current);
        return spare is not null && spare.TryLock(new Duration(TimeSpan.Zero)) ? spare : null;
    }

    public void Commit(WriteableBitmap target)
    {
        if (!ReferenceEquals(target, bitmap))
        {
            spareBitmap = bitmap;
            bitmap = target;
        }
        published = true;
    }

    WriteableBitmap EnsureBitmap(int width, int height)
    {
        if (bitmap is null || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
        {
            bitmap = Create(width, height);
            spareBitmap = null;
            spareBitmapUnavailable = false;
            published = false;
        }
        return bitmap;
    }

    public void Clear()
    {
        bitmap = null;
        spareBitmap = null;
        spareBitmapUnavailable = false;
        published = false;
        SurfacesCreated = 0;
    }

    WriteableBitmap Create(int width, int height)
    {
        var surface = new WriteableBitmap(width, height, 96, 96, format, null);
        SurfacesCreated++;
        return surface;
    }

    WriteableBitmap? TryLockForWrite(WriteableBitmap current)
    {
        var immediate = new Duration(TimeSpan.Zero);
        if (current.TryLock(immediate)) return current;
        // WPF may still be copying to the front buffer. One spare bounds the backing surfaces.
        var spare = GetSpare(current);
        return spare is not null && spare.TryLock(immediate) ? spare : null;
    }

    WriteableBitmap? GetSpare(WriteableBitmap current)
    {
        if (spareBitmap is null && !spareBitmapUnavailable)
        {
            try { spareBitmap = Create(current.PixelWidth, current.PixelHeight); }
            catch (OutOfMemoryException) { spareBitmapUnavailable = true; }
        }
        return spareBitmap;
    }
}
