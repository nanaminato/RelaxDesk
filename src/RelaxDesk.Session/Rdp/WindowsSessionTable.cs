using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using RelaxDesk.Core;

namespace RelaxDesk.Session;

/// <summary>
/// Read-only view of Windows terminal services sessions and the local RDP
/// listener. Nothing here changes a session, token or desktop.
/// </summary>
public static class WindowsSessionTable
{
    const int UserName = 5, DomainName = 7, ConnectState = 8, ClientName = 10, ClientAddress = 14,
        ClientProtocolType = 16, SessionInfoEx = 25, IsRemoteSession = 29;

    // WTS_SESSION_INFOW: SessionId, then the station name pointer, then state.
    // The 4+8+4 fields are 8-byte aligned on x64 (24-byte stride).
    [StructLayout(LayoutKind.Sequential)]
    struct WtsSessionInfo
    {
        public uint SessionId;
        public nint WinStationName;
        public int State;
    }

    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    static extern bool EnumerateSessions(nint server, uint reserved, uint version, out nint sessions, out int count);
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    static extern bool QuerySession(nint server, uint session, int infoClass, out nint value, out uint bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(nint value);
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSQueryUserToken(uint session, out nint token);
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSDisconnectSession(nint server, uint session, bool wait);

    /// <summary>Disconnects the session's current RDP client (the account keeps running).</summary>
    public static bool DisconnectSession(uint session) => WTSDisconnectSession(0, session, false);

    /// <summary>
    /// Address of the session's current RDP client. The RelaxDesk loopback
    /// client reports 127.0.0.1; an external mstsc reports a real address.
    /// </summary>
    public static string? ReadClientAddress(uint session)
    {
        nint memory = 0;
        try
        {
            if (!QuerySession(0, session, ClientAddress, out memory, out uint bytes) || memory == 0 || bytes < 8) return null;
            int family = Marshal.ReadInt32(memory);
            return family == 2
                ? $"{Marshal.ReadByte(memory, 4)}.{Marshal.ReadByte(memory, 5)}.{Marshal.ReadByte(memory, 6)}.{Marshal.ReadByte(memory, 7)}"
                : null;
        }
        finally { if (memory != 0) WTSFreeMemory(memory); }
    }
    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(nint handle);

    public static bool IsLocalSystem
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
        }
    }

    public static uint ActiveConsoleSessionId => WTSGetActiveConsoleSessionId();

    /// <summary>Port the local RDP listener is registered on; null when the role is absent.</summary>
    public static int? ReadRdpListenerPort()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp");
            if (key?.GetValue("PortNumber") is int port and > 0 and <= 65535) return port;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return null;
    }

    public static IReadOnlyList<WindowsSessionEntry> ReadAll(bool includeUserSid = true)
    {
        if (!EnumerateSessions(0, 0, 1, out nint memory, out int count) || memory == 0)
        {
            int error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, "WTS session enumeration failed");
        }
        try
        {
            var sessions = new List<WindowsSessionEntry>(count);
            int size = Marshal.SizeOf<WtsSessionInfo>();
            for (int index = 0; index < count; index++)
            {
                var info = Marshal.PtrToStructure<WtsSessionInfo>(memory + index * size);
                if (info.SessionId == uint.MaxValue) continue;
                string? user = ReadString(info.SessionId, UserName);
                string? domain = ReadString(info.SessionId, DomainName);
                int? state = ReadInt(info.SessionId, ConnectState);
                int? protocol = ReadInt(info.SessionId, ClientProtocolType);
                if (protocol is null && ReadInt(info.SessionId, IsRemoteSession) == 1) protocol = 2;
                if (protocol is null && info.SessionId == WTSGetActiveConsoleSessionId()) protocol = 0;
                bool? locked = ReadLocked(info.SessionId);
                string? client = ReadString(info.SessionId, ClientName);
                sessions.Add(new WindowsSessionEntry(info.SessionId, includeUserSid ? ReadSessionSid(info.SessionId) : null,
                    string.IsNullOrEmpty(user) ? null : string.IsNullOrEmpty(domain) ? user : domain + "\\" + user,
                    state is >= 0 and <= 9 ? (WtsConnectState)state.Value : WtsConnectState.Down, locked, protocol, client));
            }
            return sessions;
        }
        finally { WTSFreeMemory(memory); }
    }

    public static WindowsSessionInventory ReadSnapshot(bool includeUserSid = true) =>
        new(ActiveConsoleSessionId, ReadAll(includeUserSid), ReadRdpListenerPort());

    public static string? ReadSessionSid(uint session)
    {
        if (!IsLocalSystem) return null;
        if (!WTSQueryUserToken(session, out nint token) || token == 0) return null;
        try
        {
            using var identity = new WindowsIdentity(token);
            return identity.User?.Value;
        }
        finally { CloseHandle(token); }
    }

    static bool? ReadLocked(uint session)
    {
        nint memory = 0;
        try
        {
            if (!QuerySession(0, session, SessionInfoEx, out memory, out uint bytes) || memory == 0 || bytes < 20 ||
                Marshal.ReadInt32(memory) != 1 || unchecked((uint)Marshal.ReadInt32(memory, 8)) != session) return null;
            return Marshal.ReadInt32(memory, 16) switch { 0 => true, 1 => false, _ => null };
        }
        finally { if (memory != 0) WTSFreeMemory(memory); }
    }

    static string? ReadString(uint session, int infoClass)
    {
        nint memory = 0;
        try
        {
            if (!QuerySession(0, session, infoClass, out memory, out uint bytes) || memory == 0 || bytes < 2) return null;
            return Marshal.PtrToStringUni(memory);
        }
        finally { if (memory != 0) WTSFreeMemory(memory); }
    }

    static int? ReadInt(uint session, int infoClass)
    {
        nint memory = 0;
        try
        {
            return QuerySession(0, session, infoClass, out memory, out uint bytes) && memory != 0 && bytes == 4
                ? Marshal.ReadInt32(memory) : null;
        }
        finally { if (memory != 0) WTSFreeMemory(memory); }
    }

    public static string Describe(WindowsSessionInventory snapshot)
    {
        var text = new System.Text.StringBuilder();
        text.Append("console=").Append(snapshot.ConsoleSessionId)
            .Append(" rdp_port=").Append(snapshot.RdpListenerPort?.ToString() ?? "none");
        foreach (var session in snapshot.Sessions.OrderBy(item => item.SessionId))
            text.AppendLine().Append("session=").Append(session.SessionId)
                .Append(" user=").Append(session.UserName ?? "none")
                .Append(" sid=").Append(session.UserSid ?? "unknown")
                .Append(" state=").Append((int)session.State).Append('(').Append(session.State).Append(')')
                .Append(" locked=").Append(session.Locked?.ToString() ?? "unknown")
                .Append(" protocol=").Append(session.ProtocolType?.ToString() ?? "unknown")
                .Append(" client=").Append(session.ClientName ?? "none");
        return text.ToString();
    }
}
