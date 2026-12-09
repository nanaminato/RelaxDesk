using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;

namespace RelaxDesk.Session.Rdp;

/// <summary>
/// Starts a helper process inside an existing interactive Windows session using
/// that session's own user token. Required for the RDP loopback client: the
/// client must run as the session user so Credential Manager entries and the
/// existing logon session are available to it.
/// </summary>
public static class SessionUserProcess
{
    private const uint TokenDuplicate = 0x0002, TokenQuery = 0x0008, TokenAdjustPrivileges = 0x0020,
        MaximumAllowed = 0x02000000, TokenAssignPrimary = 0x0001, TokenAdjustDefault = 0x0080;

    private const int SecurityImpersonation = 2, TokenPrimary = 1;
    private const uint CreateUnicodeEnvironment = 0x00000400, CreateNoWindow = 0x08000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)]
    private struct LuidAndAttributes { public Luid Luid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges { public uint Count; public LuidAndAttributes Privilege; }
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
    private struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(nint token, bool disableAll, ref TokenPrivileges state, uint length,
        out TokenPrivileges previous, out uint required);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(nint existing, uint access, nint attributes, int impersonationLevel, int tokenType, out nint duplicate);
    [DllImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(nint token, string application, string commandLine, nint processAttributes,
        nint threadAttributes, bool inheritHandles, uint creationFlags, nint environment, string? currentDirectory,
        ref StartupInfo startup, out ProcessInformation process);
    [DllImport("advapi32.dll", EntryPoint = "CreateProcessWithTokenW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessWithToken(nint token, uint logonFlags, string application, string commandLine,
        uint creationFlags, nint environment, string? currentDirectory, ref StartupInfo startup, out ProcessInformation process);
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint session, out nint token);
    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out nint environment, nint token, bool inherit);
    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(nint environment);
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    private sealed class PrivilegeScope : IDisposable
    {
        private readonly nint _token;
        private readonly List<(long Luid, TokenPrivileges Previous)> _enabled = new();
        public PrivilegeScope(params string[] names)
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery | TokenAdjustPrivileges, out _token))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                foreach (string name in names)
                {
                    if (!LookupPrivilegeValue(null, name, out long luid)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    var state = new TokenPrivileges
                    {
                        Count = 1,
                        Privilege = new LuidAndAttributes { Luid = new Luid { Low = (uint)luid, High = (int)(luid >> 32) }, Attributes = 2 }
                    };
                    if (!AdjustTokenPrivileges(_token, false, ref state, (uint)Marshal.SizeOf<TokenPrivileges>(), out var previous, out _))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    _enabled.Add((luid, previous));
                }
            }
            catch { Release(); throw; }
        }

        public void Dispose() => Release();

        private void Release()
        {
            foreach (var (luid, _) in _enabled)
            {
                var state = new TokenPrivileges
                {
                    Count = 1,
                    Privilege = new LuidAndAttributes { Luid = new Luid { Low = (uint)luid, High = (int)(luid >> 32) }, Attributes = 0 }
                };
                AdjustTokenPrivileges(_token, false, ref state, (uint)Marshal.SizeOf<TokenPrivileges>(), out _, out _);
            }
            _enabled.Clear();
            CloseHandle(_token);
        }
    }

    public static int Start(uint sessionId, string executable, string arguments, string? desktop = null)
    {
        if (!WindowsSessionTable.IsLocalSystem)
            throw new SecurityException("Starting a process in another interactive session requires the LocalSystem broker");
        if (!Path.IsPathFullyQualified(executable))
            throw new ArgumentException("Executable path must be fully qualified", nameof(executable));
        if (sessionId is 0 or uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(sessionId));

        using var privileges = new PrivilegeScope("SeTcbPrivilege", "SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege");
        if (!WTSQueryUserToken(sessionId, out nint userToken) || userToken == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "No logged-on user token for the target session");
        try
        {
            if (!DuplicateTokenEx(userToken, MaximumAllowed, 0, SecurityImpersonation, TokenPrimary, out nint primary))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                nint environment = 0;
                bool hasEnvironment = CreateEnvironmentBlock(out environment, primary, false);
                try
                {
                    string commandLine = string.IsNullOrWhiteSpace(arguments) ? $"\"{executable}\"" : $"\"{executable}\" {arguments}";
                    var startup = new StartupInfo
                    {
                        Size = (uint)Marshal.SizeOf<StartupInfo>(),
                        Desktop = desktop ?? @"winsta0\default",
                        Flags = 1,
                        ShowWindow = 0
                    };
                    uint flags = CreateUnicodeEnvironment | CreateNoWindow;
                    if (!CreateProcessAsUser(primary, executable, commandLine, 0, 0, false, flags, environment,
                            Path.GetDirectoryName(executable), ref startup, out var info))
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (!CreateProcessWithToken(primary, 0, executable, commandLine, flags, environment,
                                Path.GetDirectoryName(executable), ref startup, out info))
                            throw new Win32Exception(error, $"Session process launch failed (fallback {Marshal.GetLastWin32Error()})");
                    }
                    if (info.Thread != 0) CloseHandle(info.Thread);
                    if (info.Process != 0) CloseHandle(info.Process);
                    return checked((int)info.ProcessId);
                }
                finally { if (hasEnvironment && environment != 0) DestroyEnvironmentBlock(environment); }
            }
            finally { CloseHandle(primary); }
        }
        finally { CloseHandle(userToken); }
    }

    /// <summary>Ends a session process tree; never touches other processes.</summary>
    public static bool TryTerminate(int processId, TimeSpan timeout)
    {
        if (processId <= 0) return true;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            return process.WaitForExit(timeout);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        { return false; }
    }
}
