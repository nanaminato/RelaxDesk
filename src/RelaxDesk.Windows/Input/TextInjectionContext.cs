using System.Runtime.InteropServices;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Input;

public readonly record struct ForegroundWindowSnapshot(
    nint Hwnd,
    nint RootHwnd,
    nint OwnerHwnd,
    uint ThreadId,
    uint ProcessId,
    string ProcessName,
    string WindowClass,
    string RootWindowClass,
    nint KeyboardLayout,
    string InputDesktop,
    long DesktopEpoch,
    bool IsSecureDesktop,
    bool CapsLockOn,
    bool CapsLockReliable,
    bool HasLocalActiveModifier)
{
    public bool SameTarget(ForegroundWindowSnapshot other) =>
        Hwnd != 0 && RootHwnd != 0 && ThreadId != 0 && ProcessId != 0
        && KeyboardLayout != 0 && DesktopEpoch > 0 && !string.IsNullOrEmpty(InputDesktop)
        && Hwnd == other.Hwnd
        && OwnerHwnd == other.OwnerHwnd
        && RootHwnd == other.RootHwnd
        && ThreadId == other.ThreadId
        && ProcessId == other.ProcessId
        && KeyboardLayout == other.KeyboardLayout
        && string.Equals(InputDesktop, other.InputDesktop, StringComparison.OrdinalIgnoreCase)
        && DesktopEpoch == other.DesktopEpoch
        && IsSecureDesktop == other.IsSecureDesktop;
}

public interface IForegroundContextProvider
{
    ForegroundWindowSnapshot Capture();
}

public interface IKeyboardLayoutMapper
{
    short VkKeyScanEx(char ch, nint hkl);
    uint MapVirtualKeyEx(uint code, uint mapType, nint hkl);
    int ToUnicodeEx(uint virtualKey, uint scanCode, byte[] keyState, Span<char> buffer, uint flags, nint hkl);
}

internal sealed class Win32KeyboardLayoutMapper : IKeyboardLayoutMapper
{
    public static readonly Win32KeyboardLayoutMapper Instance = new();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanExW(char ch, nint dwhkl);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyExW(uint uCode, uint uMapType, nint dwhkl);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(
        uint wVirtKey,
        uint wScanCode,
        byte[] lpKeyState,
        [Out] char[] pwszBuff,
        int cchBuff,
        uint wFlags,
        nint dwhkl);

    public short VkKeyScanEx(char ch, nint hkl) => VkKeyScanExW(ch, hkl);

    public uint MapVirtualKeyEx(uint code, uint mapType, nint hkl) => MapVirtualKeyExW(code, mapType, hkl);

    public int ToUnicodeEx(uint virtualKey, uint scanCode, byte[] keyState, Span<char> buffer, uint flags, nint hkl)
    {
        char[] temp = new char[Math.Max(buffer.Length, 8)];
        int written = ToUnicodeEx(virtualKey, scanCode, keyState, temp, temp.Length, flags, hkl);
        if (written > 0)
        {
            int copy = Math.Min(written, buffer.Length);
            temp.AsSpan(0, copy).CopyTo(buffer);
        }
        return written;
    }
}

internal sealed class Win32ForegroundContextProvider : IForegroundContextProvider
{
    public static readonly Win32ForegroundContextProvider Instance = new();

    private const uint GaRoot = 2;
    private const uint GwOwner = 4;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static readonly int[] LocalModifierVirtualKeys =
    [
        0x10, 0xA0, 0xA1, // Shift
        0x11, 0xA2, 0xA3, // Ctrl
        0x12, 0xA4, 0xA5, // Alt
        0x5B, 0x5C        // Win
    ];

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size;
        public uint Flags;
        public nint HwndActive;
        public nint HwndFocus;
        public nint HwndCapture;
        public nint HwndMenuOwner;
        public nint HwndMoveSize;
        public nint HwndCaret;
        public Rect RcCaret;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hWnd, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hWnd, uint cmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo lpgui);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, [Out] char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint idThread);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    public ForegroundWindowSnapshot Capture()
    {
        long epoch = InputDesktopEpoch.Current;
        string? inputDesktop = WindowsDesktopSwitch.ReadActiveDesktop();
        if (epoch <= 0 || string.IsNullOrEmpty(inputDesktop) ||
            WindowsDesktopSwitch.ExpectedInputDesktop is { } expected && expected != inputDesktop)
            return default;
        bool secure = !string.Equals(inputDesktop, "Default", StringComparison.OrdinalIgnoreCase);
        nint foreground = GetForegroundWindow();
        if (foreground == 0) return default;
        uint fgTid = GetWindowThreadProcessId(foreground, out _);
        var gui = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        if (fgTid == 0 || !GetGUIThreadInfo(fgTid, ref gui) || gui.HwndFocus == 0) return default;
        nint targetHwnd = gui.HwndFocus;
        nint root = GetAncestor(targetHwnd, GaRoot);
        if (root == 0 || root != GetAncestor(foreground, GaRoot)) return default;
        nint owner = GetWindow(root, GwOwner);
        uint targetTid = GetWindowThreadProcessId(targetHwnd, out uint pid);
        if (targetTid == 0 || pid == 0) return default;

        string windowClass = ReadWindowClass(targetHwnd);
        string rootClass = targetHwnd == root ? windowClass : ReadWindowClass(root);
        string processName = pid != 0 ? ReadProcessBasename(pid) : "";
        nint hkl = targetTid != 0 ? GetKeyboardLayout(targetTid) : 0;
        // GetKeyState reflects the calling message queue, not another thread's
        // foreground queue (and never the Guest). Verify both states otherwise.
        bool reliable = targetTid == GetCurrentThreadId();
        bool capsLockOn = reliable && (GetKeyState(0x14) & 1) != 0;
        bool modifier = HasAnyLocalModifierDown(GetAsyncKeyState);
        if (!GetGUIThreadInfo(fgTid, ref gui) || gui.HwndFocus != targetHwnd ||
            foreground != GetForegroundWindow() || inputDesktop != WindowsDesktopSwitch.ReadActiveDesktop()
            || epoch != InputDesktopEpoch.Current) return default;

        return new ForegroundWindowSnapshot(
            Hwnd: targetHwnd,
            RootHwnd: root,
            OwnerHwnd: owner,
            ThreadId: targetTid,
            ProcessId: pid,
            ProcessName: processName,
            WindowClass: windowClass,
            RootWindowClass: rootClass,
            KeyboardLayout: hkl,
            InputDesktop: inputDesktop,
            DesktopEpoch: epoch,
            IsSecureDesktop: secure,
            CapsLockOn: capsLockOn,
            CapsLockReliable: reliable,
            HasLocalActiveModifier: modifier);
    }

    internal static bool HasAnyLocalModifierDown(Func<int, short> readState)
    {
        for (int i = 0; i < LocalModifierVirtualKeys.Length; i++)
        {
            if ((readState(LocalModifierVirtualKeys[i]) & 0x8000) != 0)
                return true;
        }
        return false;
    }

    private static string ReadWindowClass(nint hwnd)
    {
        if (hwnd == 0) return "";
        char[] buffer = new char[256];
        int length = GetClassNameW(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, Math.Min(length, buffer.Length)) : "";
    }

    private static string ReadProcessBasename(uint pid)
    {
        nint handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == 0) return "";
        try
        {
            char[] buffer = new char[512];
            uint size = (uint)buffer.Length;
            if (!QueryFullProcessImageNameW(handle, 0, buffer, ref size) || size == 0)
                return "";
            // Extract basename immediately; never retain or log full path.
            ReadOnlySpan<char> fullPath = buffer.AsSpan(0, (int)Math.Min(size, buffer.Length));
            int slash = fullPath.LastIndexOfAny('\\', '/');
            return slash >= 0 ? fullPath[(slash + 1)..].ToString() : fullPath.ToString();
        }
        finally
        {
            CloseHandle(handle);
        }
    }
}
