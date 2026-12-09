using System.Runtime.InteropServices;

namespace RelaxDesk.Windows.Clipboard;

public sealed partial class WindowsTextClipboard
{
    private const uint DibV5 = 17;
    private const uint RenderFormat = 0x0305, RenderAllFormats = 0x0306, DestroyClipboard = 0x0307;
    private const nuint ImageSubclass = 1;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint ClipboardWindowProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(nint hwnd, ClipboardWindowProc callback, nuint id, nuint data);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern nint GetClipboardOwner();

    private ClipboardWindowProc? _imageWindowProc;
    private Func<Guid, Task<byte[]?>>? _pullImage;
    private Guid? _delayedImage;
    private byte[]? _renderedPng;
    private bool _pngPublished, _dibPublished;
    private (long Version, nint Owner) _imageSource;

    public void ConfigureImagePull(Func<Guid, Task<byte[]?>> pull)
    {
        Verify();
        ClipboardWindowProc callback = HandleClipboardMessage;
        if (!SetWindowSubclass(_window, callback, ImageSubclass, 0))
            throw new IOException("Delayed image clipboard window unavailable");
        _imageWindowProc = callback;
        _pullImage = pull;
    }

    public bool IsCurrentImageSource(long version)
    {
        // Win32 sequence/owner queries do not open or read the clipboard.
        return _imageSource.Version == version && GetClipboardSequenceNumber() == version &&
            GetClipboardOwner() == _imageSource.Owner;
    }

    private void RegisterDelayedImage(Guid id)
    {
        if (_pullImage is null) throw new IOException("Delayed images were not negotiated");
        _delayedImage = id;
        uint png = Format(ref _pngFormat, "PNG");
        SetClipboardData(png, 0);
        SetClipboardData(DibV5, 0);
        if (!IsClipboardFormatAvailable(png) || !IsClipboardFormatAvailable(DibV5))
            throw new IOException("Could not register delayed clipboard image formats");
    }

    private void ForgetDelayedImage()
    {
        _delayedImage = null;
        _renderedPng = null;
        _pngPublished = _dibPublished = false;
    }

    private nint HandleClipboardMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        try
        {
            switch (message)
            {
                case DestroyClipboard:
                    ForgetDelayedImage();
                    return 0;
                case RenderFormat when _delayedImage is { } offer && (wParam == _pngFormat || wParam == DibV5):
                    if (GetClipboardOwner() == hwnd && _pullImage is { } pull)
                    {
                        if (_renderedPng is null && pull(offer).GetAwaiter().GetResult() is { } received)
                            _renderedPng = NormalizePng(received);
                        if (_renderedPng is not null) RenderImageFormat((uint)wParam);
                    }
                    return 0;
                case RenderAllFormats when _delayedImage is not null:
                    // Clipboard teardown is not an application image read.
                    // Retain already downloaded bytes only.
                    if (_renderedPng is null || !OpenClipboard(hwnd)) return 0;
                    try
                    {
                        if (GetClipboardOwner() == hwnd)
                        {
                            RenderImageFormat(_pngFormat);
                            RenderImageFormat(DibV5);
                        }
                    }
                    finally { CloseClipboard(); }
                    return 0;
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or
            ArgumentException or OverflowException or ExternalException or ObjectDisposedException)
        {
            return 0;
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private void RenderImageFormat(uint format)
    {
        bool png = format == _pngFormat;
        if (png ? _pngPublished : _dibPublished) return;
        var bytes = png ? _renderedPng! : ClipboardImageCodec.PngToDib(_renderedPng!);
        nint memory = Allocate(bytes);
        if (SetClipboardData(format, memory) == 0)
        {
            GlobalFree(memory);
            return;
        }
        if (png) _pngPublished = true;
        else _dibPublished = true;
    }
}
