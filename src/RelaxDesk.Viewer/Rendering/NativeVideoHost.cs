using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Viewer;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Rendering;

public sealed class NativeVideoHost : HwndHost
{
    private readonly NativeVideoSurface _surface;

    public NativeVideoHost()
    {
        _surface = new(action => Dispatcher.BeginInvoke(action), () => Keyboard.Focus(this),
            error => ViewerSessionLog.Record("remote-cursor-create", error));
    }

    public Action<int, bool, int, int>? Input { get => _surface.Input; set => _surface.Input = value; }
    public Action<RemoteInput>? RichInput { get => _surface.RichInput; set => _surface.RichInput = value; }
    public Action<int, int>? PointerMove { get => _surface.PointerMove; set => _surface.PointerMove = value; }
    public Action? InputBacklogExceeded { get => _surface.InputBacklogExceeded; set => _surface.InputBacklogExceeded = value; }
    public Action? InputFocusLost { get => _surface.InputFocusLost; set => _surface.InputFocusLost = value; }
    public Action? InputCaptureLost { get => _surface.InputCaptureLost; set => _surface.InputCaptureLost = value; }
    public Func<bool, Action?>? PreparePointerAction { get => _surface.PreparePointerAction; set => _surface.PreparePointerAction = value; }
    public Func<int, nint, bool, bool>? LetWindowsHandleKey { get => _surface.LetWindowsHandleKey; set => _surface.LetWindowsHandleKey = value; }
    public Func<int, int, bool>? LocalPointerOverlay { get => _surface.LocalPointerOverlay; set => _surface.LocalPointerOverlay = value; }
    public Action? RenderInvalidated { get => _surface.RenderInvalidated; set => _surface.RenderInvalidated = value; }
    public Action? PointerRegionChanged { get => _surface.PointerRegionChanged; set => _surface.PointerRegionChanged = value; }

    public void SetViewport(ViewportOptions options) => _surface.SetViewport(options);
    public void SetVideoSize(int width, int height) => _surface.SetVideoSize(width, height);
    public void ReleaseInputCapture() => _surface.ReleaseInputCapture();
    internal void SetFilesDrop(Action<string[]>? handler) => _surface.SetFilesDrop(handler);
    internal static (int Width, int Height) ClientSize(nint hwnd) => NativeVideoSurface.ClientSize(hwnd);
    internal void FocusInput() => _surface.FocusInput();
    internal bool OwnsKeyboard => _surface.OwnsKeyboard;
    internal void SetHostPointer(bool value, CaptureMetadata? pointer = null) => _surface.SetHostPointer(value, pointer);
    internal void SetSyncedCursor(bool active, RemoteCursorMode mode = RemoteCursorMode.Default, nint cursorHandle = 0)
        => _surface.SetSyncedCursor(active, mode, cursorHandle);
    internal nint ActiveCursorHandleForTest => _surface.ActiveCursorHandleForTest;
    internal RemoteCursorMode ActiveCursorModeForTest => _surface.ActiveCursorModeForTest;
    internal bool TryPosition(double x, double y, int width, int height, bool dragging, out int nx, out int ny)
        => _surface.TryPosition(x, y, width, height, dragging, out nx, out ny);

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        Focusable = true;
        InputMethod.SetIsInputMethodEnabled(this, false);
        var child = _surface.Create(parent.Handle);
        ComponentDispatcher.ThreadFilterMessage += FilterKeyboard;
        return new(this, child);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        ComponentDispatcher.ThreadFilterMessage -= FilterKeyboard;
        _surface.Destroy(hwnd.Handle);
    }

    protected override bool TabIntoCore(TraversalRequest request) => _surface.TabInto();
    protected override bool TranslateAcceleratorCore(ref MSG message, ModifierKeys modifiers)
        => RouteKeyboard(message) || base.TranslateAcceleratorCore(ref message, modifiers);
    private void FilterKeyboard(ref MSG message, ref bool handled)
    {
        if (!handled && RouteKeyboard(message)) handled = true;
    }

    private bool RouteKeyboard(MSG message)
        => _surface.RouteKeyboard(message.hwnd, message.message, message.wParam, message.lParam);

    protected override nint WndProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        var result = _surface.ProcessMessage(hwnd, message, wParam, lParam, ref handled);
        return handled ? result : base.WndProc(hwnd, message, wParam, lParam, ref handled);
    }
}
