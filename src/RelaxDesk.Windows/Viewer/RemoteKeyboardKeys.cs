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
