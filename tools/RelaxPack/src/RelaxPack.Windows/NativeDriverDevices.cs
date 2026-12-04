using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RelaxPack.Windows;

public sealed unsafe partial class NativeDriverDevices(string hardwareId) : IDriverDevices
{
    private const uint CompatibleDrivers = 2;

    public Guid BootId
    {
        get
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException();
            const int systemBootEnvironmentInformation = 90;
            var information = new BootInformation();
            int status = NtQuerySystemInformation(systemBootEnvironmentInformation, &information,
                (uint)sizeof(BootInformation), out uint length);
            if (status != 0 || length < 16 || information.Identifier == Guid.Empty)
                throw new IOException($"Windows boot session query failed (0x{unchecked((uint)status):X8}).");
            return information.Identifier;
        }
    }

    public DriverDeviceSnapshot? Read(string instanceId)
    {
        var observed = WindowsDriverDeviceQuery.Inspect(instanceId);
        if (observed is null)
            return null;
        if (!observed.HardwareIds.Contains(hardwareId, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("The device instance has a different hardware ID.");
        return new(instanceId, hardwareId, observed.Binding, observed.Owner);
    }

    public bool CanBind(DriverDeviceSnapshot expected, DriverDeviceBinding desired)
    {
        if (Read(expected.InstanceId) != expected)
            return false;
        using var set = Open(expected.InstanceId, out var device);
        return desired.PublishedInf is null
            ? desired.Version is null
            : SelectCompatible(set, ref device, desired, out _);
    }

    public DriverDeploymentResult Bind(DriverDeviceSnapshot expected, DriverDeviceBinding desired)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture != RuntimeInformation.ProcessArchitecture
            || !MachineInstall.IsAdministrator())
            return DriverDeploymentResult.Failed;
        if (Read(expected.InstanceId) != expected)
            return DriverDeploymentResult.RecoveryRequired;

        using var set = Open(expected.InstanceId, out var device);
        bool clear = desired.PublishedInf is null;
        DriverInfo candidate = default;
        if (clear ? desired.Version is not null : !SelectCompatible(set, ref device, desired, out candidate))
            return DriverDeploymentResult.Failed;
        if (Read(expected.InstanceId) != expected)
            return DriverDeploymentResult.RecoveryRequired;
        const uint installNullDriver = 4;
        if (!DiInstallDevice(0, set, ref device, clear ? null : &candidate, clear ? installNullDriver : 0, out bool reboot))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return reboot ? DriverDeploymentResult.RebootRequired : DriverDeploymentResult.Success;
    }

    public DriverDeploymentResult CreateRoot(DriverDeviceTarget target, Guid owner) => DriverDeploymentResult.Failed;
    public DriverDeploymentResult RemoveRoot(DriverDeviceSnapshot expected) => DriverDeploymentResult.Failed;

    private static DeviceSet Open(string instance, out DeviceInfo device)
    {
        var set = SetupDiCreateDeviceInfoList(0, 0);
        try
        {
            Check(!set.IsInvalid);
            device = new() { Size = (uint)sizeof(DeviceInfo) };
            Check(SetupDiOpenDeviceInfo(set, instance, 0, 0, ref device));
            return set;
        }
        catch { set.Dispose(); throw; }
    }

    private static bool SelectCompatible(DeviceSet set, ref DeviceInfo device, DriverDeviceBinding desired, out DriverInfo selected)
    {
        selected = default;
        string inf = desired.PublishedInf!;
        if (inf.Length is < 5 or > 100 || !inf.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)
            || !inf.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
            || !Version.TryParse(desired.Version, out var expected) || expected.Revision < 0)
            return false;
        string source = NativeDriverStore.ResolveStoredInf(inf);
        if (source.Length >= 260)
            return false;
        WindowsDriverStore.RejectSecondaryInf(source);

        var parameters = new InstallParameters { Size = (uint)sizeof(InstallParameters) };
        Check(SetupDiGetDeviceInstallParams(set, ref device, ref parameters));
        const uint enumerateSingleInf = 0x00010000, quietInstall = 0x00800000, allowExcludedDrivers = 0x00000800;
        parameters.Flags |= enumerateSingleInf | quietInstall;
        parameters.FlagsEx |= allowExcludedDrivers;
        source.AsSpan().CopyTo(new Span<char>(parameters.DriverPath, 260));
        parameters.DriverPath[source.Length] = '\0';
        Check(SetupDiSetDeviceInstallParams(set, ref device, ref parameters));
        Check(SetupDiBuildDriverInfoList(set, ref device, CompatibleDrivers));

        bool found = false;
        for (uint index = 0; ; index++)
        {
            var candidate = new DriverInfo { Size = (uint)sizeof(DriverInfo) };
            if (!SetupDiEnumDriverInfo(set, ref device, CompatibleDrivers, index, ref candidate))
            {
                const int noMoreItems = 259;
                int error = Marshal.GetLastPInvokeError();
                if (error == noMoreItems)
                    return found;
                throw new Win32Exception(error);
            }
            ulong value = candidate.Version;
            var version = new Version((int)(value >> 48), (int)((value >> 32) & 0xffff),
                (int)((value >> 16) & 0xffff), (int)(value & 0xffff));
            if (version != expected)
                continue;
            if (found)
                return false;
            selected = candidate;
            found = true;
        }
    }

    private static void Check(bool success)
    {
        if (!success)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BootInformation { public Guid Identifier; public uint Firmware; public ulong Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo { public uint Size; public Guid Class; public uint Instance; public nuint Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    private struct InstallParameters
    {
        public uint Size, Flags, FlagsEx;
        public nint Parent, Callback, CallbackContext, Queue, ClassReserved;
        public uint Reserved;
        public fixed char DriverPath[260];
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct DriverInfo
    {
        public uint Size, Type;
        public nuint Reserved;
        public fixed char Description[256], Manufacturer[256], Provider[256];
        public uint DateLow, DateHigh;
        public ulong Version;
    }
    private sealed class DeviceSet() : SafeHandleMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => SetupDiDestroyDeviceInfoList(handle);
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQuerySystemInformation(int informationClass, BootInformation* information, uint size, out uint length);
    [LibraryImport("setupapi.dll", SetLastError = true)]
    private static partial DeviceSet SetupDiCreateDeviceInfoList(nint classGuid, nint window);
    [LibraryImport("setupapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiDestroyDeviceInfoList(nint set);
    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiOpenDeviceInfoW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiOpenDeviceInfo(DeviceSet set, string instance, nint parent, uint flags, ref DeviceInfo device);
    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInstallParamsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiGetDeviceInstallParams(DeviceSet set, ref DeviceInfo device, ref InstallParameters parameters);
    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiSetDeviceInstallParamsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiSetDeviceInstallParams(DeviceSet set, ref DeviceInfo device, ref InstallParameters parameters);
    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiBuildDriverInfoList(DeviceSet set, ref DeviceInfo device, uint type);
    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiEnumDriverInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiEnumDriverInfo(DeviceSet set, ref DeviceInfo device, uint type, uint index, ref DriverInfo driver);
    [LibraryImport("newdev.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DiInstallDevice(nint parent, DeviceSet set, ref DeviceInfo device, DriverInfo* driver,
        uint flags, [MarshalAs(UnmanagedType.Bool)] out bool reboot);
}
