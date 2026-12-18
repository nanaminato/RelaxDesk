using Android.Views;
using RelaxDesk.Mobile.Media.Input;

namespace RelaxDesk.Mobile;

/// <summary>
/// Thin Android wrapper over <see cref="AndroidKeyTable"/> mapping hardware keyboard
/// scan codes and Keycodes to Windows VirtualKey / ScanCode / Extended tuples.
/// </summary>
internal static class AndroidKeyMapper
{
    public static bool TryMap(KeyEvent ev, out int virtualKey, out int scanCode, out bool extended)
    {
        if (AndroidKeyTable.TryMap(ev.ScanCode, (int)ev.KeyCode, out var mapping))
        {
            virtualKey = mapping.VirtualKey;
            scanCode = mapping.ScanCode;
            extended = mapping.Extended;
            return true;
        }
        virtualKey = 0;
        scanCode = 0;
        extended = false;
        return false;
    }

    public static bool TryMap(Keycode keyCode, out int virtualKey, out int scanCode, out bool extended)
    {
        if (AndroidKeyTable.TryMap(0, (int)keyCode, out var mapping))
        {
            virtualKey = mapping.VirtualKey;
            scanCode = mapping.ScanCode;
            extended = mapping.Extended;
            return true;
        }
        virtualKey = 0;
        scanCode = 0;
        extended = false;
        return false;
    }
}
