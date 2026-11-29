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
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool ImpersonateLoggedOnUser(nint token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool RevertToSelf();
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSQueryUserToken(uint session, out nint token);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public string? TargetAlias;
        public string UserName;
    }
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, nint parameter);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(nint parent, EnumProc callback, nint parameter);
    [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
    static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(nint window, StringBuilder text, int maximum);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint window, StringBuilder text, int maximum);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    delegate bool EnumProc(nint window, nint parameter);

    const uint DesktopAllAccess = 0x000F01FF, CreateUnicodeEnvironment = 0x00000400, CreateNewProcessGroup = 0x00000200;
    const uint SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;

    public static async Task<int> RunAsync(int relayPort, string placement, string? logPath, int? width, int? height, int maxSeconds,
        bool useRdpFile = false, string? credentialFile = null)
    {
        if (relayPort is < 1 or > 65535 || maxSeconds is < 5 or > 86400) throw new ArgumentException("Invalid client relay port or duration");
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
            if (useRdpFile)
            {
                File.WriteAllText(rdpFile, RdpConnectionFile.Build(relayPort, width, height), new UTF8Encoding(false));
                if (system) AllowUserRead(rdpFile, userSid);
                Log(log, $"client_rdp_file bytes={new FileInfo(rdpFile).Length} address=full address:s:127.0.0.1:{relayPort}");
            }
            string desktopName = "RelaxDeskRdp-" + Environment.ProcessId;
            if (placement == "hidden")
            {
                desktop = CreatePrivateDesktop(desktopName, userSid);
                if (desktop == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Private desktop creation failed");
            }
            string mstsc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "mstsc.exe");
            if (!File.Exists(mstsc)) throw new FileNotFoundException("mstsc.exe is missing", mstsc);
            if (system && credentialFile is not null) StoreCredential(session, credentialFile, log);
            string arguments = useRdpFile ? $"\"{rdpFile}\"" : $"/v:127.0.0.1:{relayPort}" + (width is > 0 && height is > 0 ? $" /w:{width} /h:{height}" : "");
            string? desktopPath = desktop == 0 ? null : @"winsta0\" + desktopName;
            mstscPid = system
                ? SessionUserProcess.Start(session, mstsc, arguments, desktopPath)
                : Start(mstsc, arguments, desktopPath, placement == "offscreen");
            Log(log, $"client_started pid={mstscPid} placement={placement} session={session} relay_port={relayPort} system={system}");
            if (desktop != 0)
            {
                // Certificate/credential dialogs live on the private desktop;
                // only a thread switched to that desktop can accept them.
                var dismisser = new Thread(() =>
                {
                    if (!SetThreadDesktop(desktop)) return;
                    var until = DateTime.UtcNow.AddMinutes(15);
                    while (DateTime.UtcNow < until)
                    {
                        DismissSecurityPrompt(mstscPid, log);
                        DismissCertificatePrompt(mstscPid, log);
                        Thread.Sleep(300);
                    }
                }) { IsBackground = true, Name = "rdp-hidden-dialogs" };
                dismisser.Start();
            }
            var clock = Stopwatch.StartNew();
            using var process = Process.GetProcessById(mstscPid);
            if (placement == "offscreen") MoveOffscreen(mstscPid, log);
            bool logged = false;
            var titled = new HashSet<int>();
            while (!process.HasExited && clock.Elapsed.TotalSeconds < maxSeconds)
            {
                DismissSecurityPrompt(mstscPid, log);
                DismissCertificatePrompt(mstscPid, log);
                await Task.Delay(500);
                if (!logged && clock.Elapsed.TotalSeconds >= 3) { logged = true; Log(log, "client_alive"); }
                foreach (int at in new[] { 2, 5, 10, 20, 40 })
                    if (clock.Elapsed.TotalSeconds >= at && titled.Add(at))
                        Log(log, $"client_windows t={at}s [{string.Join(" | ", WindowTitles(mstscPid))}]");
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
            var owner = CurrentSid() is { } sid ? new SecurityIdentifier(sid) : WindowsIdentity.GetCurrent().User!;
            var security = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent, owner, null, null, acl);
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

    /// <summary>
    /// Stores the RDP credential in the session user's Windows Credential
    /// Manager while impersonating that interactive logon. The temporary file
    /// is deleted and its contents are never logged.
    /// </summary>
    static bool StoreCredential(uint session, string path, string log)
    {
        try
        {
            string[] lines = File.ReadAllLines(path);
            if (lines.Length < 2 || lines[0].Trim().Length == 0) throw new InvalidDataException("credential file requires user and password lines");
            string user = lines[0].Trim(), password = lines[1];
            if (!WTSQueryUserToken(session, out nint token) || token == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "No session user token");
            try
            {
                if (!ImpersonateLoggedOnUser(token)) throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    nint blob = Marshal.StringToCoTaskMemUni(password);
                    try
                    {
                        var credential = new Credential
                        {
                            Type = 1, TargetName = "TERMSRV/127.0.0.1",
                            CredentialBlobSize = (uint)(password.Length * 2), CredentialBlob = blob,
                            Persist = 2, UserName = user
                        };
                        bool written = CredWrite(ref credential, 0);
                        Log(log, "credential_writer " + (written ? "stored" : "failed win32=" + Marshal.GetLastWin32Error()));
                        return written;
                    }
                    finally
                    {
                        Marshal.Copy(new byte[password.Length * 2], 0, blob, password.Length * 2);
                        Marshal.FreeCoTaskMem(blob);
                    }
                }
                finally { RevertToSelf(); }
            }
            finally { CloseHandle(token); }
        }
        catch (Exception error)
        {
            Log(log, "credential_writer_error type=" + error.GetType().Name);
            return false;
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal sealed record HiddenClient(int Pid, nint DesktopHandle);

    internal static HiddenClient LaunchHiddenLoopbackClient(int relayPort, string log)
    {
        string mstsc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "mstsc.exe");
        if (!File.Exists(mstsc)) throw new FileNotFoundException("mstsc.exe is missing", mstsc);
        string name = "RelaxDeskHost-" + Environment.ProcessId;
        nint desktop = CreatePrivateDesktop(name, CurrentSid());
        if (desktop == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Private desktop creation failed");
        try
        {
            int pid = Start(mstsc, $"/v:127.0.0.1:{relayPort}", @"winsta0\" + name, show: false);
            Log(log, $"auto_client_started pid={pid} relay_port={relayPort} desktop={name}");
            // Dialogs (certificate trust, credentials) live on the private
            // desktop. Only a thread that switched to that desktop can see and
            // accept them, so the client never touches the visible desktop.
            var dismisser = new Thread(() =>
            {
                if (!SetThreadDesktop(desktop)) return;
                var until = DateTime.UtcNow.AddMinutes(15);
                while (DateTime.UtcNow < until)
                {
                    DismissSecurityPrompt(pid, log);
                    DismissCertificatePrompt(pid, log);
                    Thread.Sleep(300);
                }
            }) { IsBackground = true, Name = "rdp-hidden-dialogs" };
            dismisser.Start();
            return new(pid, desktop);
        }
        catch
        {
            CloseDesktop(desktop);
            throw;
        }
    }

    internal static void ReleaseDesktop(nint desktop)
    {
        if (desktop != 0) CloseDesktop(desktop);
    }

    internal static int LaunchLoopbackClient(int relayPort, string log)
    {
        string mstsc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "mstsc.exe");
        if (!File.Exists(mstsc)) throw new FileNotFoundException("mstsc.exe is missing", mstsc);
        int pid = Start(mstsc, $"/v:127.0.0.1:{relayPort}", null, show: true);
        MoveOffscreen(pid, log);
        Log(log, $"auto_client_started pid={pid} relay_port={relayPort}");
        return pid;
    }

    internal static void PumpClientDialogs(int pid, string log)
    {
        DismissSecurityPrompt(pid, log);
        DismissCertificatePrompt(pid, log);
    }

    internal static bool ClientRunning(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    internal static void TerminateClient(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException) { }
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

    static void DismissCertificatePrompt(int pid, string log) =>
        ClickDialogButton(pid, text => text.Contains("证书", StringComparison.Ordinal) ||
            text.Contains("身份", StringComparison.Ordinal) ||
            text.Contains("certificate", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("identity", StringComparison.OrdinalIgnoreCase),
            new[] { "是", "Yes" }, "client_certificate_prompt_accepted", log);

    static void ClickDialogButton(int pid, Func<string, bool> matchesDialog, string[] labels, string logMessage, string log)
    {
        nint dialog = 0;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out uint owner);
            if (owner != (uint)pid) return true;
            var name = new StringBuilder(64);
            GetClassNameW(window, name, name.Capacity);
            if (name.ToString() != "#32770") return true;
            if (!matchesDialog(ChildText(window))) return true;
            dialog = window;
            return false;
        }, 0);
        if (dialog == 0) return;
        nint button = 0;
        EnumChildWindows(dialog, (child, _) =>
        {
            var name = new StringBuilder(64);
            GetClassNameW(child, name, name.Capacity);
            if (name.ToString() != "Button") return true;
            var text = new StringBuilder(64);
            GetWindowTextW(child, text, text.Capacity);
            string value = text.ToString();
            if (labels.Any(label => value.StartsWith(label, StringComparison.Ordinal) || value.Equals(label, StringComparison.OrdinalIgnoreCase)))
            { button = child; return false; }
            return true;
        }, 0);
        if (button == 0) return;
        SendMessage(button, 0x00F5, 0, 0);
        SendMessage(dialog, 0x0111, 1, button);
        Log(log, logMessage);
    }

    static string ChildText(nint parent)
    {
        var builder = new StringBuilder();
        EnumChildWindows(parent, (child, _) =>
        {
            var text = new StringBuilder(512);
            GetWindowTextW(child, text, text.Capacity);
            builder.Append(text);
            return true;
        }, 0);
        return builder.ToString();
    }

    /// <summary>
    /// mstsc shows an "opening an RDP file" security confirmation for a
    /// generated .rdp file. Accept only that exact dialog; never click through
    /// credential or error dialogs.
    /// </summary>
    static bool DismissSecurityPrompt(int pid, string log)
    {
        nint dialog = 0;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out uint owner);
            if (owner != (uint)pid) return true;
            var name = new StringBuilder(64);
            GetClassNameW(window, name, name.Capacity);
            if (name.ToString() != "#32770") return true;
            if (!ChildText(window).Contains("RDP", StringComparison.OrdinalIgnoreCase)) return true;
            dialog = window;
            return false;
        }, 0);
        if (dialog == 0) return false;
        nint button = 0;
        EnumChildWindows(dialog, (child, _) =>
        {
            var name = new StringBuilder(64);
            GetClassNameW(child, name, name.Capacity);
            if (name.ToString() != "Button") return true;
            var text = new StringBuilder(64);
            GetWindowTextW(child, text, text.Capacity);
            if (text.ToString() is "确定" or "OK") { button = child; return false; }
            return true;
        }, 0);
        if (button == 0) return false;
        SendMessage(button, 0x00F5, 0, 0);
        Log(log, "client_security_prompt_dismissed");
        return true;
    }

    static List<string> WindowTitles(int pid)
    {
        var titles = new List<string>();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out uint owner);
            if (owner != (uint)pid) return true;
            titles.Add(Describe(window));
            EnumChildWindows(window, (child, _) =>
            {
                string text = Describe(child);
                if (text.Length > 0) titles.Add("  " + text);
                return true;
            }, 0);
            return true;
        }, 0);
        return titles;
    }

    static string Describe(nint window)
    {
        var text = new StringBuilder(256);
        var name = new StringBuilder(128);
        GetWindowTextW(window, text, text.Capacity);
        GetClassNameW(window, name, name.Capacity);
        string label = text.ToString().Replace('\r', ' ').Replace('\n', ' ');
        if (label.Length > 120) label = label[..120];
        return "[" + name + "]" + (label.Length == 0 ? "" : " " + label);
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
