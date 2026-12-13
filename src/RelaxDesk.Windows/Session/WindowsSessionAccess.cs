using System.Runtime.InteropServices;
using System.Text;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Windows.Session;

public sealed record WindowsSessionSnapshot(uint? SessionId, int? ConnectionState, bool? VisibleWindowStation,
    string? ThreadDesktop, string? InputDesktop, bool? Locked = null, uint? ConsoleSessionId = null,
    int? InputDesktopOpenError = null, bool AllowSecureDesktop = false)
{
    private static bool DesktopAllowed(string? name, bool allowSecure) =>
        name == "Default" || (allowSecure && string.Equals(name, "Winlogon", StringComparison.OrdinalIgnoreCase));

    public string? Denial => SessionId is null ? "session-query-failed" : SessionId == 0 ? "session-zero" :
        ConnectionState != 0 ? "session-not-active" : Locked == true ? "session-locked" : VisibleWindowStation != true ? "window-station-not-visible" :
        !DesktopAllowed(ThreadDesktop, AllowSecureDesktop) ? "thread-desktop-unsupported" : InputDesktop is null ? "input-desktop-unavailable" :
        !DesktopAllowed(InputDesktop, AllowSecureDesktop) ? "input-desktop-unsupported" : null;
    public void EnsureAllowed() { if (Denial is { } reason) throw new WindowsSessionUnavailableException(reason); }

    public bool TemporaryInputDesktopUnavailable =>
        Denial is "input-desktop-unavailable" or "input-desktop-unsupported";

    // A disconnected RDP session and an active locked console both can have
    // a Winlogon desktop. Only the latter has the console terminal attached.
    public bool IsActiveLockedConsole =>
        SessionId is > 0 and < uint.MaxValue && SessionId == ConsoleSessionId &&
        ConnectionState == 0 && Locked == true && VisibleWindowStation == true;

    public void EnsureBrokerLeaseAllowedFrom(WindowsSessionSnapshot original)
    {
        if (SessionChangeFrom(original) is { } change)
            throw new WindowsSessionUnavailableException(change);
        if (!TemporaryInputDesktopUnavailable) EnsureAllowed();
    }

    public string? SessionChangeFrom(WindowsSessionSnapshot original) => SessionId is null ? "session-query-failed" :
        SessionId != original.SessionId || original.ConsoleSessionId == original.SessionId && ConsoleSessionId != original.ConsoleSessionId
            ? "physical-console-session-changed" : null;
}

public sealed class WindowsSessionUnavailableException(string reason) : IOException(
    Strings.Get("Ui.WindowsSessionAccess.Text233") + reason)
{
    public string Reason { get; } = reason;
}

/// <summary>Read-only checks of this process/session. Never changes desktops, tokens or sessions.</summary>
public static class WindowsSessionAccess
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint threadId);
    [DllImport("user32.dll")]
    private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", SetLastError = true)]
    private static extern unsafe bool GetName(nint handle, int index, void* buffer, uint length, out uint needed);
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    private static extern bool QuerySession(nint server, uint sessionId, int info, out nint buffer, out uint bytes);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint buffer);

    private const int ConnectState = 8, SessionInfoEx = 25;
    private static readonly uint? CachedSessionId = ProcessIdToSessionId((uint)Environment.ProcessId, out uint id) ? id : null;

    private static (int? State, bool? Locked) ReadSessionState(uint sessionId)
    {
        nint memory = 0;
        // WTSINFOEXW level 1 holds an 8-byte-aligned union. Its prefix is
        // the session ID, connection state, and lock flags.
        try
        {
            if (QuerySession(0, sessionId, SessionInfoEx, out memory, out uint length) && memory != 0 &&
                length >= 20 && Marshal.ReadInt32(memory) == 1 && unchecked((uint)Marshal.ReadInt32(memory, 8)) == sessionId)
                return (Marshal.ReadInt32(memory, 12), Marshal.ReadInt32(memory, 16) switch { 0 => true, 1 => false, _ => null });
        }
        finally { if (memory != 0) WTSFreeMemory(memory); }
        memory = 0;
        try
        {
            return (QuerySession(0, sessionId, ConnectState, out memory, out uint length) && memory != 0 && length == 4
                ? Marshal.ReadInt32(memory) : null, null);
        }
        finally { if (memory != 0) WTSFreeMemory(memory); }
    }

    private static unsafe string? Name(nint handle)
    {
        const int capacity = 512;
        byte* bytes = stackalloc byte[capacity];
        if (handle == 0 || !GetName(handle, 2, bytes, capacity, out uint length) || length < 2 || length > capacity || length % 2 != 0) return null;
        return Encoding.Unicode.GetString(new ReadOnlySpan<byte>(bytes, (int)length - 2));
    }

    private enum DesktopCheckResult { Unavailable, Unsupported, Allowed }

    private static unsafe DesktopCheckResult CheckDesktopHandle(nint handle, bool allowSecure)
    {
        const int capacityChars = 256;
        char* chars = stackalloc char[capacityChars];
        if (handle == 0 || !GetName(handle, 2, chars, capacityChars * sizeof(char), out uint length) ||
            length < 2 || length > capacityChars * sizeof(char) || (length & 1) != 0)
            return DesktopCheckResult.Unavailable;
        var span = new ReadOnlySpan<char>(chars, (int)(length / sizeof(char)) - 1);
        if (span.SequenceEqual("Default") || (allowSecure && span.Equals("Winlogon", StringComparison.OrdinalIgnoreCase)))
            return DesktopCheckResult.Allowed;
        return DesktopCheckResult.Unsupported;
    }

    public static unsafe WindowsSessionSnapshot Read()
    {
        uint? id = CachedSessionId;
        (int? state, bool? locked) = id is { } value ? ReadSessionState(value) : (null, null);
        uint* flags = stackalloc uint[3];
        nint station = GetProcessWindowStation();
        bool? visible = station != 0 && GetName(station, 1, flags, 12, out uint size) && size == 12 ? (flags[2] & 1) != 0 : null;
        string? thread = Name(GetThreadDesktop(GetCurrentThreadId()));
        nint input = OpenInputDesktop(0, false, 1);
        int? inputOpenError = input == 0 ? Marshal.GetLastPInvokeError() : null;
        string? inputName;
        try { inputName = Name(input); } finally { if (input != 0) CloseDesktop(input); }
        return new(id, state, visible, thread, inputName, locked, WTSGetActiveConsoleSessionId(), inputOpenError, WindowsDesktopSwitch.IsLocalSystemProcess);
    }

    public static unsafe void EnsureAllowed()
    {
        uint? id = CachedSessionId;
        if (id is null) throw new WindowsSessionUnavailableException("session-query-failed");
        if (id.Value == 0) throw new WindowsSessionUnavailableException("session-zero");
        (int? state, bool? locked) = ReadSessionState(id.Value);
        if (state != 0) throw new WindowsSessionUnavailableException("session-not-active");
        if (locked == true) throw new WindowsSessionUnavailableException("session-locked");
        uint* flags = stackalloc uint[3];
        nint station = GetProcessWindowStation();
        if (station == 0 || !GetName(station, 1, flags, 12, out uint size) || size != 12 || (flags[2] & 1) == 0)
            throw new WindowsSessionUnavailableException("window-station-not-visible");
        bool allowSecure = WindowsDesktopSwitch.IsLocalSystemProcess;
        if (CheckDesktopHandle(GetThreadDesktop(GetCurrentThreadId()), allowSecure) != DesktopCheckResult.Allowed)
            throw new WindowsSessionUnavailableException("thread-desktop-unsupported");
        nint input = OpenInputDesktop(0, false, 1);
        DesktopCheckResult inputCheck;
        try { inputCheck = CheckDesktopHandle(input, allowSecure); }
        finally { if (input != 0) CloseDesktop(input); }
        if (inputCheck == DesktopCheckResult.Unavailable)
            throw new WindowsSessionUnavailableException("input-desktop-unavailable");
        if (inputCheck == DesktopCheckResult.Unsupported)
            throw new WindowsSessionUnavailableException("input-desktop-unsupported");
    }

    public static async Task Watch(CancellationToken ct, Func<WindowsSessionSnapshot>? read = null, TimeSpan? interval = null, Action<WindowsSessionSnapshot>? authorize = null)
    {
        var delay = interval ?? TimeSpan.FromMilliseconds(250);
        if (delay <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        WindowsSessionSnapshot? original = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = (read ?? Read)();
            original ??= snapshot;
            if (snapshot.SessionChangeFrom(original) is { } change)
                throw new WindowsSessionUnavailableException(change);
            if (authorize is null) snapshot.EnsureAllowed();
            else authorize(snapshot);
            await Task.Delay(delay, ct);
        }
    }
}
