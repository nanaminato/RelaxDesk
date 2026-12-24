using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using RelaxDesk.Core.Session;

namespace RelaxDesk.Session.Rdp;

/// <summary>
/// Read-only view of Windows terminal services sessions and the local RDP
/// listener. Nothing here changes a session, token or desktop.
/// </summary>
public static class WindowsSessionTable
{
    private const int UserName = 5, DomainName = 7, ConnectState = 8, ClientName = 10,
        ClientProtocolType = 16, SessionInfoEx = 25, IsRemoteSession = 29;

    // WTS_SESSION_INFOW: SessionId, then the station name pointer, then state.
    // The 4+8+4 fields are 8-byte aligned on x64 (24-byte stride).
    [StructLayout(LayoutKind.Sequential)]
    private struct WtsSessionInfo
    {
        public uint SessionId;
        public nint WinStationName;
        public int State;
    }

    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    private static extern bool EnumerateSessions(nint server, uint reserved, uint version, out nint sessions, out int count);
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    private static extern bool QuerySession(nint server, uint session, int infoClass, out nint value, out uint bytes);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint value);
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint session, out nint token);
    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    public static bool IsLocalSystem
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
        }
    }

    public static uint ActiveConsoleSessionId => WTSGetActiveConsoleSessionId();

    public static bool IsLoopbackPeer(IPEndPoint peer) =>
        IPAddress.IsLoopback(peer.Address.IsIPv4MappedToIPv6 ? peer.Address.MapToIPv4() : peer.Address);

    // TCP rows do not carry a WTS session ID. Never attribute a connection
    // when more than one active RDP session or established RDP peer exists.
    public static IPEndPoint? ReadRdpPeer(uint session, int? listenerPort = null)
    {
        if (session == ActiveConsoleSessionId || ReadInt(session, ConnectState) != 0 || ReadProtocol(session) != 2)
            return null;
        int? port = listenerPort ?? ReadRdpListenerPort();
        if (port is null) return null;
        try
        {
            var sessions = ReadAll(includeUserSid: false);
            if (!sessions.Any(entry => entry.SessionId == session && entry.IsRemote && entry.State == WtsConnectState.Active) ||
                sessions.Any(entry => entry.SessionId != session && entry.IsRemote && entry.State == WtsConnectState.Active))
                return null;
            var peers = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                .Where(row => row.State == TcpState.Established && row.LocalEndPoint.Port == port)
                .Take(2).ToArray();
            return peers.Length == 1 ? peers[0].RemoteEndPoint : null;
        }
        catch (Exception error) when (error is Win32Exception or NetworkInformationException or UnauthorizedAccessException)
        { return null; }
    }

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
                int? protocol = ReadProtocol(info.SessionId);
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

    internal static bool EmptyConsole(uint session) => ReadInt(session, ConnectState) is 0 or 1 &&
        ReadString(session, UserName) == "" && session == ActiveConsoleSessionId;

    internal static bool? ReadLocked(uint session)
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

    private static string? ReadString(uint session, int infoClass)
    {
        nint memory = 0;
        try
        {
            if (!QuerySession(0, session, infoClass, out memory, out uint bytes) || memory == 0 || bytes < 2) return null;
            return Marshal.PtrToStringUni(memory);
        }
        finally { if (memory != 0) WTSFreeMemory(memory); }
    }

    private static int? ReadInt(uint session, int infoClass)
    {
        nint memory = 0;
        try
        {
            return QuerySession(0, session, infoClass, out memory, out uint bytes) && memory != 0 && bytes == 4
                ? Marshal.ReadInt32(memory) : null;
        }
        finally { if (memory != 0) WTSFreeMemory(memory); }
    }

    private static int? ReadProtocol(uint session)
    {
        nint memory = 0;
        try
        {
            return QuerySession(0, session, ClientProtocolType, out memory, out uint bytes) && memory != 0 && bytes == sizeof(ushort)
                ? unchecked((ushort)Marshal.ReadInt16(memory)) : null;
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
