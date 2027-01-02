using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

// The modifier or fullscreen state can change between down and up. Keep
// repeats and releases on the same desktop as the initial key press.
internal sealed class ShortcutRouting(Func<bool> remote)
{
    private readonly HashSet<int> _local = [];

    internal bool IsLocal(int key, nint flags, bool up)
    {
        if (up) return _local.Remove(key);
        if (((long)flags & (1L << 30)) != 0) return _local.Contains(key);
        bool local = !remote() && RemoteKeyboardKeys.IsLocalWindowsShortcut(key, flags);
        if (local) _local.Add(key);
        else _local.Remove(key);
        return local;
    }
}
