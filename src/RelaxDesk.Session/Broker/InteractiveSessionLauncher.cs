using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace RelaxDesk.Session.Broker;

/// <summary>
/// Launches the broker-selected protected input worker in the authenticated
/// caller's active interactive session on winsta0\default. The broker must
/// derive the executable, arguments and session from verified local identity.
/// </summary>
public static partial class InteractiveSessionLauncher
{
    private const uint TokenDuplicate = 0x0002;
    private const uint TokenQuery = 0x0008;
    private const uint TokenAdjustPrivileges = 0x0020;
    private static readonly object LaunchSync = new();
    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges { public uint Count; public uint LuidLow; public int LuidHigh; public uint Attributes; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll,
        ref TokenPrivileges state, uint length, out TokenPrivileges previous, out uint required);

    [DllImport("advapi32.dll", EntryPoint = "AdjustTokenPrivileges", SetLastError = true)]
    private static extern bool RestoreTokenPrivileges(SafeAccessTokenHandle token, bool disableAll,
        ref TokenPrivileges state, uint length, nint previous, nint required);

    private sealed class SessionPrivilege : IDisposable
    {
        private readonly SafeAccessTokenHandle _token;
        private TokenPrivileges _previous;
        public SessionPrivilege()
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery | TokenAdjustPrivileges, out _token))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (!LookupPrivilegeValue(null, "SeTcbPrivilege", out long luid)) throw new Win32Exception(Marshal.GetLastWin32Error());
                var enabled = new TokenPrivileges { Count = 1, LuidLow = (uint)luid, LuidHigh = (int)(luid >> 32), Attributes = 2 };
                if (!AdjustTokenPrivileges(_token, false, ref enabled, (uint)Marshal.SizeOf<TokenPrivileges>(), out _previous, out _) ||
                    Marshal.GetLastWin32Error() != 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            catch { _token.Dispose(); throw; }
        }
        public void Dispose()
        {
            try
            {
                if (_previous.Count != 0 &&
                    (!RestoreTokenPrivileges(_token, false, ref _previous, 0, 0, 0) || Marshal.GetLastWin32Error() != 0))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { _token.Dispose(); }
        }
    }

    private const uint TokenAssignPrimary = 0x0001;
    private const uint TokenAdjustDefault = 0x0080;
    private const uint TokenAdjustSessionId = 0x0100;
    private const uint MaximumAllowed = 0x02000000;
    private const int SecurityIdentification = 1;
    private const int TokenPrimary = 1;
    private const int TokenSessionId = 12;
    private const int TokenUiAccess = 26;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public uint Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2;
        public nint Reserved3, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint session, out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle existing, uint access, nint attributes,
        int impersonationLevel, int tokenType, out SafeAccessTokenHandle duplicate);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int infoClass, ref uint sessionId, uint length);
    [DllImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string application, string commandLine,
        nint processAttributes, nint threadAttributes, bool inheritHandles, uint creationFlags,
        nint environment, string? currentDirectory, ref StartupInfo startup, out ProcessInformation process);

    public static bool IsLocalSystem()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
    }

    public static uint ActiveConsoleSessionId()
    {
        return ReadConsoleSessionId() ?? throw new IOException("No active physical console session is available.");
    }

    internal static uint? ReadConsoleSessionId() =>
        WTSGetActiveConsoleSessionId() is > 0 and < uint.MaxValue and var session ? session : null;

    internal static SafeAccessTokenHandle QueryInteractiveUserToken(uint session)
    {
        if (!IsLocalSystem()) throw new SecurityException("Interactive user token query requires LocalSystem.");
        lock (LaunchSync)
        {
            using var privilege = new SessionPrivilege();
            if (WTSQueryUserToken(session, out var token)) return token;
            int error = Marshal.GetLastWin32Error();
            token?.Dispose();
            throw new Win32Exception(error);
        }
    }

    public static uint LaunchInConsoleSession(string executablePath, string arguments, uint? targetSessionId = null)
    {
        if (!IsLocalSystem())
            throw new SecurityException("Interactive SYSTEM session launch requires LocalSystem service identity.");
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath))
            throw new ArgumentException("Executable path must be fully qualified.", nameof(executablePath));

        lock (LaunchSync)
        {
            // TokenSessionId requires SeTcbPrivilege enabled on the caller. Keep it
            // scoped to launch and restore the prior process privilege state.
            using var privilege = new SessionPrivilege();
            uint sessionId = targetSessionId ?? ActiveConsoleSessionId();
            if (sessionId is 0 or uint.MaxValue)
                throw new IOException("Target interactive session is invalid.");

            uint desired = TokenDuplicate | TokenQuery | TokenAssignPrimary | TokenAdjustDefault | TokenAdjustSessionId;
            if (!OpenProcessToken(GetCurrentProcess(), desired, out var currentToken))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            using (currentToken)
            {
                if (!DuplicateTokenEx(currentToken, MaximumAllowed, 0, SecurityIdentification, TokenPrimary, out var sessionToken))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                using (sessionToken)
                {
                    if (!SetTokenInformation(sessionToken, TokenSessionId, ref sessionId, sizeof(uint)))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    uint uiAccess = 1;
                    if (!SetTokenInformation(sessionToken, TokenUiAccess, ref uiAccess, sizeof(uint)))
                        throw new Win32Exception(Marshal.GetLastWin32Error());

                    var startup = new StartupInfo
                    {
                        Size = (uint)Marshal.SizeOf<StartupInfo>(),
                        Desktop = @"winsta0\default"
                    };
                    string commandLine = string.IsNullOrWhiteSpace(arguments)
                        ? $"\"{executablePath}\""
                        : $"\"{executablePath}\" {arguments}";
                    string? workingDirectory = Path.GetDirectoryName(executablePath);

                    if (!CreateProcessAsUser(sessionToken, executablePath, commandLine, 0, 0, false,
                        CreateUnicodeEnvironment | CreateNoWindow, 0, workingDirectory, ref startup, out var info))
                        throw new Win32Exception(Marshal.GetLastWin32Error());

                    if (info.Thread != 0) CloseHandle(info.Thread);
                    if (info.Process != 0) CloseHandle(info.Process);
                    return info.ProcessId;
                }
            }
        }
    }
}
