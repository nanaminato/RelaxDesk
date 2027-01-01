using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed class VideoHost : NativeControlHost
{
    private delegate nint Subclass(nint hwnd, int message, nint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(nint hwnd, Subclass callback, nuint id, nuint data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint hwnd, Subclass callback, nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hwnd, int message, nint wParam, nint lParam);

    private readonly Subclass _callback;
    internal NativeVideoSurface Surface { get; }

    public VideoHost()
    {
        Focusable = true;
        _callback = Process;
        Surface = new(action => Dispatcher.UIThread.Post(action), () => Focus(),
            error => System.Diagnostics.Trace.WriteLine(error.GetType().Name));
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var hwnd = Surface.Create(parent.Handle);
        if (!SetWindowSubclass(hwnd, _callback, 1, 0))
        {
            var error = new Win32Exception();
            Surface.Destroy(hwnd);
            throw error;
        }
        return new PlatformHandle(hwnd, "HWND");
    }

    private nint Process(nint hwnd, int message, nint wParam, nint lParam, nuint id, nuint data)
    {
        bool handled = false;
        var result = Surface.ProcessMessage(hwnd, message, wParam, lParam, ref handled);
        return handled ? result : DefSubclassProc(hwnd, message, wParam, lParam);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        RemoveWindowSubclass(control.Handle, _callback, 1);
        Surface.Destroy(control.Handle);
    }
}
