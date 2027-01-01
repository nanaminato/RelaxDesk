using RelaxDesk.Core.Input;
using System.Runtime.InteropServices;

namespace RelaxDesk.Windows.Viewer;

internal static class RemoteKeyboardKeys
{
    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    public static bool IsLocalWindowsShortcut(int key, nint flags) =>
        IsWindowsShortcut(key, (GetKeyState(0x5B) | GetKeyState(0x5C)) < 0,
            ((long)flags & (1L << 29)) != 0, GetKeyState(0x11) < 0);

    internal static bool IsWindowsShortcut(int key, bool windows, bool alt, bool control) =>
        windows || key is 0x5B or 0x5C ||
        alt && key is 0x09 or 0x1B or 0x20 or 0x73 || control && key == 0x1B;

    internal static readonly (int VirtualKey, int ScanCode, bool Extended)[] PointerModifiers =
    [
        (0xA0, 0x2A, false), // Left Shift
        (0xA1, 0x36, false), // Right Shift
        (0xA2, 0x1D, false), // Left Ctrl
        (0xA3, 0x1D, true),  // Right Ctrl
        (0xA4, 0x38, false), // Left Alt
        (0xA5, 0x38, true),  // Right Alt
    ];

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    internal static bool IsDown(int key) => GetAsyncKeyState(key) < 0;

    internal static Action? SynchronizePointerModifiers(bool keepHeld, Func<int, bool> localDown,
        PressedRemoteInputs held, Action<RemoteInput> send)
    {
        List<RemoteInput>? temporary = null;
        foreach (var (vk, scan, extended) in PointerModifiers)
        {
            if (!localDown(vk) || held.IsKeyHeld(vk)) continue;
            var down = new RemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: extended);
            send(down);
            if (keepHeld || !held.IsKeyHeld(vk)) continue;
            temporary ??= [];
            temporary.Add(down with { Up = true });
        }
        if (temporary is null) return null;
        return () =>
        {
            for (int i = temporary.Count - 1; i >= 0; i--) send(temporary[i]);
        };
    }

    public static int Resolve(int key, nint flags)
    {
        bool extended = ((long)flags & (1L << 24)) != 0;
        int scan = (int)(((long)flags >> 16) & 255);
        return key switch
        {
            0x10 => scan == 0x36 ? 0xA1 : 0xA0,
            0x11 => extended ? 0xA3 : 0xA2,
            0x12 => extended ? 0xA5 : 0xA4,
            _ => key
        };
    }
}
