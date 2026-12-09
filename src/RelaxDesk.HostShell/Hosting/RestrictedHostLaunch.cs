using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.HostShell.Hosting;

// Launch the ordinary Host in an elevated Windows Administrator logon session.
internal static class RestrictedHostLaunch
{
    private const int TokenOwnerInfo = 4;
    private const int TokenDefaultDaclInfo = 6;
    private const int TokenIntegrityLevelInfo = 25;
    private const int TokenLogonSidInfo = 28;

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAttributes { public nint Sid; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedBytes;
        public nint ReservedData, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoEx { public StartupInfo Startup; public nint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public nint Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle original, uint flags, int disableCount,
        [In] SidAttributes[] disabled, int deleteCount, nint deleted, int restrictCount, nint restricted,
        out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, nint buffer, uint length, out uint returned);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int kind, nint value, int length);

    [DllImport("advapi32.dll", EntryPoint = "ConvertSidToStringSidW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSidToStringSid(nint sid, out nint text);

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text, uint revision, out nint descriptor, out uint bytes);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorDacl(nint descriptor, out bool present, out nint dacl, out bool defaulted);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value,
        nuint bytes, nint previous, nint returned);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string application, StringBuilder commandLine,
        nint processAttributes, nint threadAttributes, bool inherit, uint flags, nint environment, string directory,
        ref StartupInfoEx startup, out ProcessInfo process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(nint process, uint code);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    internal sealed record Child(Process Process, StreamWriter Input, StreamReader Output, StreamReader Error);

    public static bool Required()
    {
        var token = WindowsInputPrivilege.ReadProcessToken();
        using var identity = WindowsIdentity.GetCurrent();
        return ShouldLaunchRestricted(token, identity.User?.Value,
            new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator));
    }

    internal static bool ShouldLaunchRestricted(WindowsInputToken token, string? sid, bool inAdministrators) =>
        token.Elevated && !token.UiAccess && token.IntegrityRid == 0x3000 &&
        inAdministrators && IsInteractiveUserSid(sid);

    internal static bool IsInteractiveUserSid(string? sid) =>
        sid is not null && sid.StartsWith("S-1-5-21-", StringComparison.Ordinal);

    internal static string BuildDefaultDaclSddl(string ownerSid, string? logonSid)
    {
        if (!IsInteractiveUserSid(ownerSid))
            throw new IOException("Restricted sharing requires an interactive user SID.");
        if (logonSid is not null && !logonSid.StartsWith("S-1-5-5-", StringComparison.Ordinal))
            throw new IOException("Unexpected Windows logon SID.");
        string logonAce = logonSid is null ? "" : $"(A;;GRGX;;;{logonSid})";
        return $"D:(A;;GA;;;{ownerSid})(A;;GA;;;SY)(A;;GA;;;BA){logonAce}";
    }

    // Preserve groups used by the interactive desktop and the current logon.
    // Administrative and site-specific group grants are deny-only in the child.
    private static bool StandardGroup(string sid) => sid is "S-1-1-0" or "S-1-2-0" or "S-1-2-1" or "S-1-5-4" or
                                                         "S-1-5-11" or "S-1-5-14" or "S-1-5-15" or "S-1-5-32-545" or "S-1-5-113" ||
                                                     sid.StartsWith("S-1-5-5-", StringComparison.Ordinal);

    private static nint CopySid(SecurityIdentifier sid)
    {
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        var address = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, address, bytes.Length);
        return address;
    }

    private static string? SidToString(nint sid)
    {
        if (sid == 0 || !ConvertSidToStringSid(sid, out nint text)) return null;
        try { return Marshal.PtrToStringUni(text); }
        finally { LocalFree(text); }
    }

    private static string? ReadLogonSid(SafeAccessTokenHandle token)
    {
        _ = GetTokenInformation(token, TokenLogonSidInfo, 0, 0, out uint needed);
        if (needed == 0 || needed > 4096) return null;
        nint buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetTokenInformation(token, TokenLogonSidInfo, buffer, needed, out _)) return null;
            if (Marshal.ReadInt32(buffer) < 1) return null;
            return SidToString(Marshal.ReadIntPtr(buffer, IntPtr.Size));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static string? ReadTokenOwnerSid(SafeAccessTokenHandle token)
    {
        _ = GetTokenInformation(token, TokenOwnerInfo, 0, 0, out uint needed);
        if (needed < (uint)IntPtr.Size || needed > 4096) return null;
        nint buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetTokenInformation(token, TokenOwnerInfo, buffer, needed, out _)) return null;
            return SidToString(Marshal.ReadIntPtr(buffer));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static SafeAccessTokenHandle RestrictedToken()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate |
            TokenAccessLevels.AssignPrimary | TokenAccessLevels.AdjustDefault | TokenAccessLevels.Impersonate);
        if (identity.User is not { } owner || !IsInteractiveUserSid(owner.Value))
            throw new IOException("Could not identify the interactive Windows user for restricted sharing.");
        var groups = identity.Groups ?? throw new IOException("Could not read the current Windows logon groups.");
        var disabled = new List<SidAttributes>();
        SafeAccessTokenHandle? token = null;
        nint ownerSid = 0, ownerBuffer = 0, daclDescriptor = 0, daclBuffer = 0, integrityBuffer = 0;
        try
        {
            string? logonSid = ReadLogonSid(identity.AccessToken);
            foreach (SecurityIdentifier sid in groups)
                if (!StandardGroup(sid.Value)) disabled.Add(new() { Sid = CopySid(sid) });
            const uint disableMaximumPrivileges = 1;
            Check(CreateRestrictedToken(identity.AccessToken, disableMaximumPrivileges, disabled.Count, disabled.ToArray(),
                0, 0, 0, 0, out token));

            // Elevated Administrator tokens default to TokenOwner=BUILTIN\Administrators
            // and a TokenDefaultDacl without the user SID. Once BA is deny-only, the
            // child fails DLL initialization (0xC0000142) unless owner and default DACL
            // are updated to the user's own SID.
            ownerSid = CopySid(owner);
            ownerBuffer = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(ownerBuffer, ownerSid);
            Check(SetTokenInformation(token, TokenOwnerInfo, ownerBuffer, IntPtr.Size));

            string defaultDaclSddl = BuildDefaultDaclSddl(owner.Value, logonSid);
            Check(ConvertStringSecurityDescriptorToSecurityDescriptor(defaultDaclSddl, 1, out daclDescriptor, out _));
            Check(GetSecurityDescriptorDacl(daclDescriptor, out bool present, out nint dacl, out _));
            if (!present || dacl == 0)
                throw new IOException("Could not build the restricted sharing default DACL.");
            daclBuffer = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(daclBuffer, dacl);
            Check(SetTokenInformation(token, TokenDefaultDaclInfo, daclBuffer, IntPtr.Size));

            var sidMedium = new SecurityIdentifier("S-1-16-8192");
            var mediumBytes = new byte[sidMedium.BinaryLength];
            sidMedium.GetBinaryForm(mediumBytes, 0);
            int headerSize = Marshal.SizeOf<SidAttributes>();
            int totalIntegritySize = headerSize + mediumBytes.Length;
            integrityBuffer = Marshal.AllocHGlobal(totalIntegritySize);
            nint sidDestination = integrityBuffer + headerSize;
            Marshal.Copy(mediumBytes, 0, sidDestination, mediumBytes.Length);
            Marshal.StructureToPtr(new SidAttributes { Sid = sidDestination, Attributes = 0x20 }, integrityBuffer, false);
            Check(SetTokenInformation(token, TokenIntegrityLevelInfo, integrityBuffer, totalIntegritySize));

            WindowsInputPrivilege.EnsureOrdinaryToken(token);
            using var restrictedIdentity = new WindowsIdentity(token.DangerousGetHandle());
            if (restrictedIdentity.User is not { } actual || !owner.Equals(actual) ||
                ReadTokenOwnerSid(token) != owner.Value ||
                new WindowsPrincipal(restrictedIdentity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new IOException("The restricted sharing token has an unexpected user, owner, or administrator group.");
            return token;
        }
        catch { token?.Dispose(); throw; }
        finally
        {
            foreach (var entry in disabled) Marshal.FreeHGlobal(entry.Sid);
            if (ownerSid != 0) Marshal.FreeHGlobal(ownerSid);
            if (ownerBuffer != 0) Marshal.FreeHGlobal(ownerBuffer);
            if (daclBuffer != 0) Marshal.FreeHGlobal(daclBuffer);
            if (daclDescriptor != 0) LocalFree(daclDescriptor);
            if (integrityBuffer != 0) Marshal.FreeHGlobal(integrityBuffer);
        }
    }

    private static void Check(bool succeeded)
    {
        if (!succeeded) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public static Child Start(ProcessStartInfo start) => Start(start, requireInteractiveDesktop: true);

    internal static Child Start(ProcessStartInfo start, bool requireInteractiveDesktop)
    {
        if (!Required() || !Path.IsPathFullyQualified(start.FileName) ||
            !Path.GetFileName(start.FileName).Equals("RelaxDesk.Host.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Restricted sharing requires the installed RelaxDesk Host executable.");
        if (requireInteractiveDesktop) WindowsSessionAccess.EnsureAllowed();
        using var token = RestrictedToken();
        var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        AnonymousPipeServerStream? output = null, error = null;
        nint attributes = 0, inheritedHandles = 0, environment = 0;
        bool initialized = false, started = false;
        ProcessInfo child = default;
        Process? process = null;
        try
        {
            output = new(PipeDirection.In, HandleInheritability.Inheritable);
            error = new(PipeDirection.In, HandleInheritability.Inheritable);
            nint[] handles = [input.ClientSafePipeHandle.DangerousGetHandle(),
                output.ClientSafePipeHandle.DangerousGetHandle(), error.ClientSafePipeHandle.DangerousGetHandle()];
            nuint bytes = 0;
            _ = InitializeProcThreadAttributeList(0, 1, 0, ref bytes);
            attributes = Marshal.AllocHGlobal(checked((nint)bytes));
            Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref bytes));
            initialized = true;
            inheritedHandles = Marshal.AllocHGlobal(handles.Length * IntPtr.Size);
            Marshal.Copy(handles, 0, inheritedHandles, handles.Length);
            Check(UpdateProcThreadAttribute(attributes, 0, 0x20002, inheritedHandles,
                (nuint)(handles.Length * IntPtr.Size), 0, 0));
            var settings = new StartupInfoEx
            {
                Startup = new()
                {
                    // The caller has already passed the active Default desktop
                    // check. Inherit its station and desktop rather than asking
                    // Windows to open a named desktop with the filtered token.
                    Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100,
                    Input = handles[0], Output = handles[1], Error = handles[2]
                },
                Attributes = attributes
            };
            string variables = string.Join('\0', start.Environment
                .Where(pair => pair.Value is not null)
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key}={pair.Value}")) + "\0";
            environment = Marshal.StringToHGlobalUni(variables);
            string command = string.Join(" ", start.ArgumentList.Prepend(start.FileName).Select(Quote));
            const uint extendedStartup = 0x00080000, unicodeEnvironment = 0x400, noWindow = 0x08000000, suspended = 4;
            Check(CreateProcessAsUser(token, start.FileName, new(command), 0, 0, true,
                extendedStartup | unicodeEnvironment | noWindow | suspended, environment,
                Path.GetDirectoryName(start.FileName)!, ref settings, out child));
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
            process = Process.GetProcessById(child.ProcessId);
            // Open and retain the Win32 process handle while the child is still
            // suspended so fast exit cannot race with WaitForExit/ExitCode.
            _ = process.SafeHandle;
            var launched = new Child(process, new StreamWriter(input, new UTF8Encoding(false)) { AutoFlush = true },
                new StreamReader(output, Console.OutputEncoding), new StreamReader(error, Console.OutputEncoding));
            Check(ResumeThread(child.Thread) != uint.MaxValue);
            started = true;
            return launched;
        }
        finally
        {
            if (!started)
            {
                if (child.Process != 0) TerminateProcess(child.Process, 1);
                process?.Dispose();
                input.Dispose();
                output?.Dispose();
                error?.Dispose();
            }
            if (child.Thread != 0) CloseHandle(child.Thread);
            if (child.Process != 0) CloseHandle(child.Process);
            if (initialized) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(inheritedHandles);
            Marshal.FreeHGlobal(environment);
        }
    }

    internal static string Quote(string argument)
    {
        var quoted = new StringBuilder().Append('"');
        int slashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\') { slashes++; continue; }
            quoted.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }
}
