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

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int key);

    internal Action? ToggleFullscreen { get; set; }
    internal Action? FocusToolbar { get; set; }
    private readonly HashSet<int> _shortcuts = [];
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
        if (message == 0x82) // WM_NCDESTROY initiated outside the normal Avalonia teardown
        {
            RemoveWindowSubclass(hwnd, _callback, id);
            Surface.InputFocusLost?.Invoke();
            Surface.Detach(hwnd, destroy: false);
        }
        if (message == 0x08) _shortcuts.Clear();
        if (message is 0x100 or 0x104 && wParam is 0x03 or 0x13 or 0x24 &&
            GetKeyState(0x11) < 0 && GetKeyState(0x12) < 0 && Surface.OwnsKeyboard)
        {
            var shortcut = wParam == 0x24 ? FocusToolbar : ToggleFullscreen;
            if (shortcut is not null)
            {
                if (_shortcuts.Add((int)wParam))
                {
                    Surface.InputFocusLost?.Invoke();
                    Dispatcher.UIThread.Post(shortcut);
                }
                return 0;
            }
        }
        if (message is 0x101 or 0x105 && _shortcuts.Remove((int)wParam)) return 0;
        bool handled = false;
        var result = Surface.ProcessMessage(hwnd, message, wParam, lParam, ref handled);
        return handled ? result : DefSubclassProc(hwnd, message, wParam, lParam);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (Surface.Handle != control.Handle) return;
        RemoveWindowSubclass(control.Handle, _callback, 1);
        Surface.Destroy(control.Handle);
    }
}
