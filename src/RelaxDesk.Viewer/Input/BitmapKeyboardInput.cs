using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using RelaxDesk.Core.Input;
using RelaxDesk.Viewer.Input;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    [DllImport("imm32.dll")]
    private static extern uint ImmGetVirtualKey(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint flags);

    private readonly HashSet<int> _localConnectionKeys = [];
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        InitializeFullscreenPresentation();
        InstallFullscreenKeyboard();
        // The bitmap fallback must also use the remote machine's IME and
        // consume commands before WPF focus navigation/command bindings.
        InputMethod.SetIsInputMethodEnabled(image, false);
        ComponentDispatcher.ThreadFilterMessage += FilterBitmapKeyboard;
        image.PreviewKeyDown += (_, args) => ForwardBitmapKey(args, false);
        image.PreviewKeyUp += (_, args) => ForwardBitmapKey(args, true);
    }
    protected override void OnClosed(EventArgs e)
    {
        ComponentDispatcher.ThreadFilterMessage -= FilterBitmapKeyboard;
        RemoveFullscreenKeyboard();
        base.OnClosed(e);
    }

    private void FilterBitmapKeyboard(ref MSG message, ref bool handled)
    {
        if (!handled && FilterDisplayWindowKeyboard(message, ref handled)) return;
        if (!handled && HandleConnectionKeys(message, Keyboard.Modifiers)) { handled = true; return; }
        if (handled || !IsActive || !image.IsVisible || _session is null || _session.IsCancellationRequested || message.hwnd != new WindowInteropHelper(this).Handle) return;
        if (message.message == 0x20E && _inputVersion == InputProtocol.Version)
        {
            int delta = (short)((long)message.wParam >> 16);
            if (delta != 0 && PresentationSource.FromVisual(videoPanel) is not null)
            {
                int sx = (short)((long)message.lParam & 65535);
                int sy = (short)((long)message.lParam >> 16);
                if (SendBitmapWheel(videoPanel.PointFromScreen(new Point(sx, sy)), 0, delta)) handled = true;
            }
            return;
        }
        if (!image.IsKeyboardFocusWithin) return;
        switch (message.message)
        {
            case 0x100 or 0x101 or 0x104 or 0x105:
            {
                int code = (int)message.wParam;
                if (LetWindowsHandleKey(code, message.lParam, message.message is 0x101 or 0x105)) return;
                if (code == 0xE5) code = (int)ImmGetVirtualKey(message.hwnd);
                if (code is > 0 and < 255 && code != 0xE5) SendRawKey(code,message.lParam,message.message is 0x101 or 0x105);
                handled = true;
                break;
            }
            case 0x102 or 0x103 or 0x106 or 0x107 or 0x286:
                handled = true;
                break;
        }
    }

    internal bool HandleConnectionKeys(MSG message, ModifierKeys modifiers, bool auxiliary = false)
    {
        if (_sessionToolbar is null || (!IsActive && !auxiliary) || message.message is not (0x100 or 0x101 or 0x104 or 0x105)) return false;
        nint owner = new WindowInteropHelper(this).Handle;
        if (!auxiliary && message.hwnd != owner && GetAncestor(message.hwnd, 2) != owner) return false;
        int key = (int)message.wParam;
        if (message.message is 0x101 or 0x105) return _localConnectionKeys.Remove(key);
        bool repeated = ((long)message.lParam & (1L << 30)) != 0;
        switch (repeated)
        {
            case true when _localConnectionKeys.Contains(key):
                return true;
            case false:
                _localConnectionKeys.Remove(key);
                break;
        }

        if (!IsConnectionShortcut(key, modifiers)) return false;
        _localConnectionKeys.Add(key);
        if (auxiliary) Activate();
        ExecuteConnectionShortcut(key);
        return true;
    }

    private static bool IsConnectionShortcut(int key, ModifierKeys modifiers) =>
        modifiers == (ModifierKeys.Control | ModifierKeys.Alt) && key is 0x03 or 0x13 or 0x24;

    private void ExecuteConnectionShortcut(int key)
    {
        if (key == 0x24)
        {
            ReleaseHeldInputs();
            _sessionToolbar?.OpenSessionMenu();
        }
        else ToggleFullScreen();
    }

    private void ForwardBitmapKey(KeyEventArgs args, bool up)
    {
        if (!IsActive || !image.IsVisible || !image.IsKeyboardFocusWithin || _session is null || _session.IsCancellationRequested) return;
        int code = KeyInterop.VirtualKeyFromKey(args.Key == Key.System ? args.SystemKey : args.Key);
        nint flags = (args.Key == Key.System ? 1 << 29 : 0) | (args.IsRepeat ? 1 << 30 : 0);
        if (LetWindowsHandleKey(code, flags, up)) return;
        if (code is > 0 and < 256 && code != 0xE5) Send(code, up);
        args.Handled = true;
    }
}
