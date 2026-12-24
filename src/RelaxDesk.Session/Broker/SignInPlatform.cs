using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Session.Deployment;

namespace RelaxDesk.Session.Broker;

public static partial class LocalAgentPipe
{
    internal static NamedPipeServerStream BootServer(Guid id) =>
        CreateServerCore("RelaxDesk.SignIn." + id.ToString("N"), $"D:P(A;;GA;;;SY)(A;;0x{ClientAccess:X8};;;LS)", true, 1);

    internal static NamedPipeServerStream BootWorkerServer(Guid grant, bool desktop) =>
        CreateServerCore(desktop ? "RelaxDesk.ServiceDesktop." + grant.ToString("N") : AdminName(grant),
            "D:P(A;;GA;;;SY)(A;;GA;;;LS)", true, 1, 65536);

    internal static async Task<NamedPipeClientStream> ConnectBoot(Guid id, int parent, CancellationToken ct)
    {
        var pipe = await ConnectCore("RelaxDesk.SignIn." + id.ToString("N"), 0x10000, ct);
        try
        {
            Check(GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid));
            Check(GetNamedPipeServerSessionId(pipe.SafePipeHandle, out uint session));
            if (session != 0 || pid != parent || parent <= 0) throw new SecurityException();
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    internal static void RequireChild(NamedPipeServerStream pipe, Process child)
    {
        Check(GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid));
        Check(GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint session));
        if (pid != child.Id || child.HasExited || session != 0) throw new SecurityException();
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent(true);
            if (identity?.User?.Value != ServiceFilePolicy.LocalServiceSid) throw new SecurityException();
        });
    }

    // Only used by a SYSTEM worker launched by the broker after a signed challenge.
    public static void RequireSignInCoordinator(NamedPipeClientStream pipe, int expectedPid)
    {
        Check(GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid));
        Check(GetNamedPipeServerSessionId(pipe.SafePipeHandle, out uint session));
        if (!InteractiveSessionLauncher.IsLocalSystem() || pid != expectedPid || session != 0)
            throw new SecurityException();
        using var process = OpenProcess(0x1000, false, pid);
        Check(OpenProcessToken(process, 8, out var token));
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            if (identity.User?.Value != ServiceFilePolicy.LocalServiceSid) throw new SecurityException();
    }
}

public static partial class InteractiveSessionLauncher
{
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUser(string user, string domain, string? password, int type, int provider,
        out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle token, uint flags, uint disableCount,
        nint disable, uint deleteCount, nint delete, uint restrictCount, nint restrict, out SafeAccessTokenHandle result);

    internal static Process LaunchSignInListener(Guid pipe)
    {
        if (!IsLocalSystem() || pipe == Guid.Empty) throw new SecurityException();
        string path = Path.Combine(AppContext.BaseDirectory, "RelaxDesk.Service.exe");
        if (!string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) throw new SecurityException();
        if (!LogonUser("LocalService", "NT AUTHORITY", null, 5, 0, out var service))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using (service)
        {
            const uint disableMaxPrivilege = 1;
            if (!CreateRestrictedToken(service, disableMaxPrivilege, 0, 0, 0, 0, 0, 0, out var restricted))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            using (restricted)
            {
                var startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfo>() };
                if (!CreateProcessAsUser(restricted, path, $"\"{path}\" --signin-listener {pipe:N} {Environment.ProcessId}",
                    0, 0, false, CreateUnicodeEnvironment | CreateNoWindow, 0, AppContext.BaseDirectory, ref startup, out var info))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    var process = Process.GetProcessById(checked((int)info.ProcessId));
                    _ = process.Handle;
                    return process;
                }
                finally { CloseHandle(info.Thread); CloseHandle(info.Process); }
            }
        }
    }
}
