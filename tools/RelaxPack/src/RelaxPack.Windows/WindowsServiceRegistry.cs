using System.ComponentModel;
using System.Runtime.InteropServices;

namespace RelaxPack.Windows;

internal sealed unsafe partial class WindowsServiceRegistry : IServiceRegistry
{
    private const string LocalService = @"NT AUTHORITY\LocalService";
    private const uint OwnProcess = 0x10;
    private const uint AutoStart = 2;
    private const uint DemandStart = 3;
    private const uint DelayedAutoStartInfo = 3;
    private const uint NormalError = 1;
    private const uint ServiceStopped = 1;
    private const uint ScmConnect = 1;
    private const uint ScmCreate = 2;
    private const uint QueryConfig = 1;
    private const uint ChangeConfig = 2;
    private const uint QueryStatus = 4;
    private const uint DeleteAccess = 0x10000;

    public ServiceSnapshot? Read(string name)
    {
        nint manager = OpenManager(ScmConnect);
        try
        {
            nint service = OpenService(manager, name, QueryConfig | QueryStatus);
            if (service == 0)
            {
                if (Marshal.GetLastPInvokeError() is 1060 or 1072)
                    return null;
                throw Error(name);
            }
            try
            {
                const uint bufferSize = 8192; // Maximum documented QUERY_SERVICE_CONFIG buffer.
                byte* buffer = stackalloc byte[(int)bufferSize];
                if (QueryServiceConfig(service, buffer, bufferSize, out _) == 0
                    || QueryServiceStatus(service, out var state) == 0)
                    throw Error(name);
                var config = *(ServiceConfig*)buffer;
                string binary = Marshal.PtrToStringUni(config.BinaryPath) ?? "";
                string display = Marshal.PtrToStringUni(config.DisplayName) ?? "";
                if (QueryServiceConfig2(service, DelayedAutoStartInfo, out int delayed, sizeof(int), out _) == 0)
                    throw Error(name);
                bool standard = config.ServiceType == OwnProcess && (config.StartType is DemandStart or AutoStart) && delayed == 0
                    && config.ErrorControl == NormalError && config.Tag == 0
                    && string.IsNullOrEmpty(Marshal.PtrToStringUni(config.LoadGroup))
                    && string.IsNullOrEmpty(Marshal.PtrToStringUni(config.Dependencies))
                    && string.Equals(Marshal.PtrToStringUni(config.Account), LocalService, StringComparison.OrdinalIgnoreCase);
                return new ServiceSnapshot(new ServiceRegistration(binary, display, config.StartType == AutoStart),
                    standard, state.CurrentState == ServiceStopped);
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    public void CheckAccess(string name, bool exists, bool remove)
    {
        nint manager = OpenManager(exists ? ScmConnect : ScmCreate);
        try
        {
            if (exists)
            {
                nint service = OpenService(manager, name, remove ? DeleteAccess : ChangeConfig);
                if (service == 0)
                    throw Error(name);
                CloseServiceHandle(service);
            }
        }
        finally { CloseServiceHandle(manager); }
    }

    public void Save(string name, ServiceRegistration registration, bool exists)
    {
        nint manager = OpenManager(exists ? ScmConnect : ScmCreate);
        try
        {
            uint startType = registration.AutomaticStart ? AutoStart : DemandStart;
            nint service = exists ? OpenService(manager, name, ChangeConfig)
                : CreateService(manager, name, registration.DisplayName, QueryConfig, OwnProcess, startType,
                    NormalError, registration.BinaryCommand, 0, 0, 0, LocalService, "");
            if (service == 0)
                throw Error(name);
            try
            {
                if (exists && ChangeServiceConfig(service, uint.MaxValue, startType, uint.MaxValue,
                    registration.BinaryCommand, 0, 0, 0, 0, 0, registration.DisplayName) == 0)
                    throw Error(name);
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    public void Delete(string name)
    {
        nint manager = OpenManager(ScmConnect);
        try
        {
            nint service = OpenService(manager, name, DeleteAccess);
            if (service == 0)
                throw Error(name);
            try
            {
                if (DeleteService(service) == 0)
                    throw Error(name);
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    private static nint OpenManager(uint access)
    {
        nint manager = OpenScManager(0, 0, access);
        return manager != 0 ? manager : throw Error("local Service Control Manager");
    }

    private static IOException Error(string service) =>
        new($"Windows denied or failed a service operation for {service}.", new Win32Exception(Marshal.GetLastPInvokeError()));

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceConfig
    {
        internal uint ServiceType, StartType, ErrorControl;
        internal nint BinaryPath, LoadGroup;
        internal uint Tag;
        internal nint Dependencies, Account, DisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        internal uint ServiceType, CurrentState, Accepted, ExitCode, ServiceExitCode, Checkpoint, WaitHint;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true)]
    private static partial nint OpenScManager(nint machine, nint database, uint access);
    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint OpenService(nint manager, string name, uint access);
    [LibraryImport("advapi32.dll", EntryPoint = "CreateServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateService(nint manager, string name, string display, uint access, uint type, uint start,
        uint error, string binary, nint group, nint tag, nint dependencies, string account, string password);
    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int ChangeServiceConfig(nint service, uint type, uint start, uint error, string binary,
        nint group, nint tag, nint dependencies, nint account, nint password, string display);
    [LibraryImport("advapi32.dll", EntryPoint = "QueryServiceConfigW", SetLastError = true)]
    private static partial int QueryServiceConfig(nint service, byte* buffer, uint size, out uint needed);
    [LibraryImport("advapi32.dll", EntryPoint = "QueryServiceConfig2W", SetLastError = true)]
    private static partial int QueryServiceConfig2(nint service, uint level, out int value, uint size, out uint needed);
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int QueryServiceStatus(nint service, out ServiceStatus status);
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int DeleteService(nint service);
    [LibraryImport("advapi32.dll")]
    private static partial int CloseServiceHandle(nint handle);
}
