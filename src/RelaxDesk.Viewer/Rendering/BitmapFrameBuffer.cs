using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RelaxDesk.Viewer.Rendering;

internal sealed class BitmapFrameBuffer(PixelFormat format)
{
    private WriteableBitmap? _bitmap;
    private WriteableBitmap? _spareBitmap;
    private bool _spareBitmapUnavailable;
    private bool _published;

    public int SurfacesCreated { get; private set; }
    public bool StagingUnavailable => _published && _spareBitmapUnavailable;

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
        if (!_published) return TryLockForWrite(current);
        // Leave the displayed surface unlocked while a worker copies into the other surface.
        var spare = GetSpare(current);
        return spare is not null && spare.TryLock(new Duration(TimeSpan.Zero)) ? spare : null;
    }

    public void Commit(WriteableBitmap target)
    {
        if (!ReferenceEquals(target, _bitmap))
        {
            _spareBitmap = _bitmap;
            _bitmap = target;
        }
        _published = true;
    }

    private WriteableBitmap EnsureBitmap(int width, int height)
    {
        if (_bitmap is null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
        {
            _bitmap = Create(width, height);
            _spareBitmap = null;
            _spareBitmapUnavailable = false;
            _published = false;
        }
        return _bitmap;
    }

    public void Clear()
    {
        _bitmap = null;
        _spareBitmap = null;
        _spareBitmapUnavailable = false;
        _published = false;
        SurfacesCreated = 0;
    }

    private WriteableBitmap Create(int width, int height)
    {
        var surface = new WriteableBitmap(width, height, 96, 96, format, null);
        SurfacesCreated++;
        return surface;
    }

    private WriteableBitmap? TryLockForWrite(WriteableBitmap current)
    {
        var immediate = new Duration(TimeSpan.Zero);
        if (current.TryLock(immediate)) return current;
        // WPF may still be copying to the front buffer. One spare bounds the backing surfaces.
        var spare = GetSpare(current);
        return spare is not null && spare.TryLock(immediate) ? spare : null;
    }

    private WriteableBitmap? GetSpare(WriteableBitmap current)
    {
        if (_spareBitmap is null && !_spareBitmapUnavailable)
        {
            try { _spareBitmap = Create(current.PixelWidth, current.PixelHeight); }
            catch (OutOfMemoryException) { _spareBitmapUnavailable = true; }
        }
        return _spareBitmap;
    }
}
