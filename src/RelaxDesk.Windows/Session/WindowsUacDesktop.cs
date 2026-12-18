using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RelaxDesk.Windows.Session;

// Winlogon is also used for lock/logon. Only an unlocked session with the
// Windows consent executable in the foreground is eligible for UAC remoting.
internal static class WindowsUacDesktop
{
    private static readonly string ConsentPath = Path.Combine(Environment.SystemDirectory, "consent.exe");
    private const double CacheWindowMs = 50;

    [ThreadStatic] private static nint _cachedHwnd;
    [ThreadStatic] private static uint _cachedPid;
    [ThreadStatic] private static bool _cachedResult;
    [ThreadStatic] private static long _cachedAt;

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint process);
    [DllImport("kernel32.dll", EntryPoint="QueryFullProcessImageNameW", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern unsafe bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, char* path, ref uint size);

    public static unsafe bool ConsentIsForeground()
    {
        nint foreground = GetForegroundWindow();
        if (foreground == 0)
        {
            _cachedHwnd = 0;
            return false;
        }
        _ = GetWindowThreadProcessId(foreground, out uint processId);
        if (processId == 0)
        {
            _cachedHwnd = 0;
            return false;
        }
        long now = Stopwatch.GetTimestamp();
        if (foreground == _cachedHwnd && processId == _cachedPid &&
            Stopwatch.GetElapsedTime(_cachedAt, now).TotalMilliseconds < CacheWindowMs)
        {
            return _cachedResult;
        }

        using var process = OpenProcess(0x1000, false, processId);
        if (process.IsInvalid)
        {
            _cachedHwnd = 0;
            return false;
        }
        const int stackCapacity = 1024;
        char* buffer = stackalloc char[stackCapacity];
        uint size = stackCapacity;
        bool isConsent = QueryFullProcessImageName(process, 0, buffer, ref size) &&
            new ReadOnlySpan<char>(buffer, (int)size).Equals(ConsentPath, StringComparison.OrdinalIgnoreCase);

        _cachedHwnd = foreground;
        _cachedPid = processId;
        _cachedResult = isConsent;
        _cachedAt = now;
        return isConsent;
    }
}
