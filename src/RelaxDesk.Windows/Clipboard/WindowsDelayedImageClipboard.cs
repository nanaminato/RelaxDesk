using System.Runtime.InteropServices;

namespace RelaxDesk.Windows;

public sealed partial class WindowsTextClipboard
{
    const uint DibV5 = 17;
    const uint RenderFormat = 0x0305, RenderAllFormats = 0x0306, DestroyClipboard = 0x0307;
    const nuint ImageSubclass = 1;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate nint ClipboardWindowProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(nint hwnd, ClipboardWindowProc callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")] static extern nint GetClipboardOwner();

    ClipboardWindowProc? imageWindowProc;
    Func<Guid, Task<byte[]?>>? pullImage;
    Guid? delayedImage;
    byte[]? renderedPng;
    bool pngPublished, dibPublished;
    (long Version, nint Owner) imageSource;

    public void ConfigureImagePull(Func<Guid, Task<byte[]?>> pull)
    {
        Verify();
        ClipboardWindowProc callback = HandleClipboardMessage;
        if (!SetWindowSubclass(window, callback, ImageSubclass, 0))
            throw new IOException("Delayed image clipboard window unavailable");
        imageWindowProc = callback;
        pullImage = pull;
    }

    public bool IsCurrentImageSource(long version)
    {
        // Win32 sequence/owner queries do not open or read the clipboard.
        return imageSource.Version == version && GetClipboardSequenceNumber() == version &&
            GetClipboardOwner() == imageSource.Owner;
    }

    void RegisterDelayedImage(Guid id)
    {
        if (pullImage is null) throw new IOException("Delayed images were not negotiated");
        delayedImage = id;
        uint png = Format(ref pngFormat, "PNG");
        SetClipboardData(png, 0);
        SetClipboardData(DibV5, 0);
        if (!IsClipboardFormatAvailable(png) || !IsClipboardFormatAvailable(DibV5))
            throw new IOException("Could not register delayed clipboard image formats");
    }

    void ForgetDelayedImage()
    {
        delayedImage = null;
        renderedPng = null;
        pngPublished = dibPublished = false;
    }

    nint HandleClipboardMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        try
        {
            switch (message)
            {
                case DestroyClipboard:
                    ForgetDelayedImage();
                    return 0;
                case RenderFormat when delayedImage is { } offer && (wParam == pngFormat || wParam == DibV5):
                    if (GetClipboardOwner() == hwnd && pullImage is { } pull)
                    {
                        if (renderedPng is null && pull(offer).GetAwaiter().GetResult() is { } received)
                            renderedPng = NormalizePng(received);
                        if (renderedPng is not null) RenderImageFormat((uint)wParam);
                    }
                    return 0;
                case RenderAllFormats when delayedImage is not null:
                    // Clipboard teardown is not an application image read.
                    // Retain already downloaded bytes only.
                    if (renderedPng is null || !OpenClipboard(hwnd)) return 0;
                    try
                    {
                        if (GetClipboardOwner() == hwnd)
                        {
                            RenderImageFormat(pngFormat);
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

    void RenderImageFormat(uint format)
    {
        bool png = format == pngFormat;
        if (png ? pngPublished : dibPublished) return;
        var bytes = png ? renderedPng! : ClipboardImageCodec.PngToDib(renderedPng!);
        nint memory = Allocate(bytes);
        if (SetClipboardData(format, memory) == 0)
        {
            GlobalFree(memory);
            return;
        }
        if (png) pngPublished = true;
        else dibPublished = true;
    }
}
