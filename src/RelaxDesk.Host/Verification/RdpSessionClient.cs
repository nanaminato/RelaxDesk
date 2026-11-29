using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using RelaxDesk.Core;
using RelaxDesk.Session;

namespace RelaxDesk.Host;

/// <summary>
/// In-session RDP loopback client. Keeps a local RDP connection to this same
/// Windows session on a hidden (or off-screen) surface so the session keeps a
/// real display without any external mstsc. The Viewer never sees this surface;
/// it renders the session desktop through the normal Host capture pipeline.
/// Runs either as the session user or as LocalSystem (which starts mstsc with
/// that session's own user token).
/// </summary>
static class RdpSessionClient
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public uint Size; public string? Reserved; public string? Desktop; public string? Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2;
        public nint Reserved3, StdInput, StdOutput, StdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    struct SecurityAttributes { public uint Length; public nint Descriptor; public int Inherit; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateDesktopExW(string name, string? device, nint deviceMode, uint flags, uint access,
        ref SecurityAttributes attributes, uint heapSize);
    [DllImport("user32.dll", SetLastError = true)] static extern bool CloseDesktop(nint desktop);
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string? application, string commandLine, nint processAttributes, nint threadAttributes,
        bool inheritHandles, uint creationFlags, nint environment, string? currentDirectory,
        ref StartupInfo startup, out ProcessInformation process);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
    [DllImport("kernel32.dll")] static extern nint GetCurrentProcess();
    [DllImport("userenv.dll", SetLastError = true)] static extern bool CreateEnvironmentBlock(out nint environment, nint token, bool inherit);
    [DllImport("userenv.dll", SetLastError = true)] static extern bool DestroyEnvironmentBlock(nint environment);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, nint parameter);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    delegate bool EnumProc(nint window, nint parameter);

    const uint DesktopAllAccess = 0x000F01FF, CreateUnicodeEnvironment = 0x00000400, CreateNewProcessGroup = 0x00000200;
    const uint SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;

    public static async Task<int> RunAsync(int relayPort, string placement, string? logPath, int? width, int? height, int maxSeconds)
    {
        if (relayPort is < 1 or > 65535 || maxSeconds is < 5 or > 3600) throw new ArgumentException("Invalid client relay port or duration");
        if (placement is not ("offscreen" or "hidden")) throw new ArgumentException("Placement must be offscreen or hidden");
        string log = logPath ?? Path.Combine(Path.GetTempPath(), $"relaxdesk-rdp-client-{Environment.ProcessId}.log");
        ProcessIdToSessionId((uint)Environment.ProcessId, out uint session);
        bool system = WindowsSessionTable.IsLocalSystem;
        string? userSid = system ? WindowsSessionTable.ReadSessionSid(session) : CurrentSid();
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RelaxDesk", "rdp");
        if (!system) directory = Path.GetTempPath();
        string rdpFile = Path.Combine(directory, "client-" + Guid.NewGuid().ToString("N") + ".rdp");
        nint desktop = 0;
        int mstscPid = 0;
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(rdpFile, RdpConnectionFile.Build(relayPort, width, height), new UTF8Encoding(false));
            if (system) AllowUserRead(rdpFile, userSid);
            string desktopName = "RelaxDeskRdp-" + Environment.ProcessId;
            if (placement == "hidden")
            {
                desktop = CreatePrivateDesktop(desktopName, userSid);
                if (desktop == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Private desktop creation failed");
            }
            string mstsc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "mstsc.exe");
            if (!File.Exists(mstsc)) throw new FileNotFoundException("mstsc.exe is missing", mstsc);
            string arguments = $"\"{rdpFile}\"";
            string? desktopPath = desktop == 0 ? null : @"winsta0\" + desktopName;
            mstscPid = system
                ? SessionUserProcess.Start(session, mstsc, arguments, desktopPath)
                : Start(mstsc, arguments, desktopPath, placement == "offscreen");
            Log(log, $"client_started pid={mstscPid} placement={placement} session={session} relay_port={relayPort} system={system}");
            var clock = Stopwatch.StartNew();
            using var process = Process.GetProcessById(mstscPid);
            if (placement == "offscreen") MoveOffscreen(mstscPid, log);
            bool logged = false;
            while (!process.HasExited && clock.Elapsed.TotalSeconds < maxSeconds)
            {
                await Task.Delay(500);
                if (!logged && clock.Elapsed.TotalSeconds >= 3) { logged = true; Log(log, "client_alive"); }
            }
            bool exited = process.HasExited;
            int code = exited ? SafeExitCode(process, log) : 0;
            if (!exited)
            {
                Log(log, $"client_duration_limit seconds={maxSeconds}");
                process.Kill(entireProcessTree: true);
            }
            Log(log, $"client_stopped pid={mstscPid} exited={exited} exit_code={code}");
            return 0;
        }
        catch (Exception error)
        {
            Log(log, $"client_failed type={error.GetType().Name} hresult=0x{error.HResult:X8} win32={(error as Win32Exception)?.NativeErrorCode}");
            return 2;
        }
        finally
        {
            try { if (File.Exists(rdpFile)) File.Delete(rdpFile); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            if (desktop != 0) CloseDesktop(desktop);
        }
    }

    static nint CreatePrivateDesktop(string name, string? userSid)
    {
        // The desktop is created by the launching identity (LocalSystem helper
        // or the user itself) while mstsc runs with the session user token, so
        // the DACL must grant that user access explicitly.
        nint descriptor = 0;
        try
        {
            var acl = new RawAcl(GenericAcl.AclRevision, 3);
            acl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, (int)DesktopAllAccess,
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), false, null));
            acl.InsertAce(1, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, (int)DesktopAllAccess,
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), false, null));
            if (userSid is not null)
                acl.InsertAce(2, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, (int)DesktopAllAccess,
                    new SecurityIdentifier(userSid), false, null));
            var security = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent,
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), null, null, acl);
            byte[] bytes = new byte[security.BinaryLength];
            security.GetBinaryForm(bytes, 0);
            descriptor = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, descriptor, bytes.Length);
            var attributes = new SecurityAttributes
            {
                Length = (uint)Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor, Inherit = 0
            };
            return CreateDesktopExW(name, null, 0, 0, DesktopAllAccess, ref attributes, 0);
        }
        finally { if (descriptor != 0) Marshal.FreeHGlobal(descriptor); }
    }

    static string? CurrentSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value;
    }

    static void AllowUserRead(string path, string? userSid)
    {
        try
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            if (userSid is not null)
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(userSid), FileSystemRights.Read,
                    AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or System.Security.Principal.IdentityNotMappedException) { }
    }

    static int SafeExitCode(Process process, string log)
    {
        try { return process.ExitCode; }
        catch (InvalidOperationException) { Log(log, "client_exit_code_unavailable"); return -1; }
    }

    static void MoveOffscreen(int pid, string log)
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            nint found = 0;
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out uint owner);
                if (owner == (uint)pid && IsWindowVisible(window)) { found = window; return false; }
                return true;
            }, 0);
            if (found != 0)
            {
                bool moved = SetWindowPos(found, 0, -32000, -32000, 640, 480, SwpNoZOrder | SwpNoActivate);
                Log(log, $"client_window_offscreen moved={moved}");
                return;
            }
            Thread.Sleep(100);
        }
        Log(log, "client_window_missing");
    }

    static int Start(string application, string arguments, string? desktop, bool show)
    {
        nint token = 0, environment = 0;
        try
        {
            bool hasEnvironment = OpenProcessToken(GetCurrentProcess(), 0x0008, out token) && CreateEnvironmentBlock(out environment, token, false);
            var startup = new StartupInfo
            {
                Size = (uint)Marshal.SizeOf<StartupInfo>(), Desktop = desktop, Flags = 1, ShowWindow = show ? (ushort)4 : (ushort)0
            };
            string command = "\"" + application + "\" " + arguments;
            if (!CreateProcess(application, command, 0, 0, false, CreateUnicodeEnvironment | CreateNewProcessGroup,
                    environment, Path.GetDirectoryName(application), ref startup, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (info.Thread != 0) CloseHandle(info.Thread);
            if (info.Process != 0) CloseHandle(info.Process);
            return checked((int)info.ProcessId);
        }
        finally
        {
            if (environment != 0) DestroyEnvironmentBlock(environment);
            if (token != 0) CloseHandle(token);
        }
    }

    static void Log(string path, string message)
    {
        string line = DateTimeOffset.UtcNow.ToString("O") + " " + message;
        Console.WriteLine(line);
        try
        {
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream);
            writer.WriteLine(line);
            writer.Flush();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
