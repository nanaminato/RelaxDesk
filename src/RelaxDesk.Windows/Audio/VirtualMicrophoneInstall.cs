using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RelaxDesk.Windows.Audio;

internal static class VirtualMicrophoneInstall
{
    // The calling maintenance command verifies its package before reaching PnP.
    // Windows also applies its driver signing policy during installation.
    internal static bool Apply(string inf, Version? upgradeVersion = null) =>
        WithMaintenanceLock(() =>
        {
            var device = VirtualMicrophoneDevice.ReadState(includeNonPresent: true);
            if (upgradeVersion is not null)
            {
                var action = VirtualMicrophoneDevice.SelectAction(upgradeVersion, device.State, device.DriverVersion);
                if (action == VirtualMicrophoneDriverAction.AlreadyCurrent) return false;
                if (action != VirtualMicrophoneDriverAction.Upgrade)
                    throw new IOException($"Virtual microphone device state does not allow an upgrade: {action}");
                Check(UpdateDriverForPlugAndPlayDevicesW(0, VirtualMicrophoneDevice.HardwareId, inf, 0, out bool reboot),
                    "Upgrade virtual microphone driver");
                return reboot;
            }
            if (device.State != VirtualMicrophoneDeviceState.NotPresent)
                throw new IOException("A matching virtual microphone device already exists or its state is unknown");
            return RegisterAndInstall(inf);
        });

    internal static (string? PublishedInf, bool RebootRequired) Remove(Action<string> identify,
        Func<string?> findResidual, string? residualInf) =>
        WithMaintenanceLock(() =>
        {
            var current = VirtualMicrophoneDevice.ReadState(includeNonPresent: true);
            if (residualInf is not null && !VirtualMicrophoneDevice.IsPublishedInf(residualInf))
                throw new IOException("Invalid virtual microphone INF from an earlier removal");
            bool deviceAbsent = current.State == VirtualMicrophoneDeviceState.NotPresent;
            string? published = deviceAbsent ? findResidual() : current.PublishedInf;
            if (deviceAbsent && published is null) return ((string?)null, false);
            if (current.State is VirtualMicrophoneDeviceState.MultipleInstances or VirtualMicrophoneDeviceState.Unknown ||
                published is null || !VirtualMicrophoneDevice.IsPublishedInf(published) ||
                (residualInf is not null && !published.Equals(residualInf, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Cannot uniquely identify the virtual microphone driver to remove");
            identify(published);
            if (current.InstanceId is { } instance)
            {
                Guid media = new("4D36E96C-E325-11CE-BFC1-08002BE10318");
                using var devices = SetupDiCreateDeviceInfoList(in media, 0);
                if (devices.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Create device information list");
                var device = new DeviceInfo { Size = (uint)Marshal.SizeOf<DeviceInfo>() };
                Check(SetupDiOpenDeviceInfoW(devices, instance, 0, 0, ref device), "Open the verified virtual microphone device");
                Check(DiUninstallDevice(0, devices, ref device, 0, out bool reboot), "Remove virtual microphone device");
                if (reboot) return (published, true);
                if (VirtualMicrophoneDevice.ReadState(includeNonPresent: true).State != VirtualMicrophoneDeviceState.NotPresent)
                    throw new IOException($"Virtual microphone device is still registered. Retain {published} for retry.");
            }
            Check(SetupUninstallOEMInfW(published, 0, 0), $"Remove virtual microphone driver {published}");
            return (published, false);
        });

    private static T WithMaintenanceLock<T>(Func<T> operation)
    {
        using var mutex = new Mutex(false, @"Global\RelaxDesk.VirtualMicrophone.LabInstall");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                throw new IOException("Another virtual microphone maintenance operation is running");
        }
        catch (AbandonedMutexException) { }
        try { return operation(); }
        finally { mutex.ReleaseMutex(); }
    }

    private static bool RegisterAndInstall(string inf)
    {
        const uint generateDeviceId = 1, hardwareIdProperty = 1, registerDevice = 0x19, removeDevice = 5;
        Guid mediaClass = new("4D36E96C-E325-11CE-BFC1-08002BE10318");
        using var devices = SetupDiCreateDeviceInfoList(in mediaClass, 0);
        if (devices.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Create device information list");
        var device = new DeviceInfo { Size = (uint)Marshal.SizeOf<DeviceInfo>() };
        Check(SetupDiCreateDeviceInfoW(devices, "RelaxDeskVirtualMicrophone", in mediaClass,
            "RelaxDesk Virtual Microphone", 0, generateDeviceId, ref device), "Create root virtual microphone device");
        byte[] ids = Encoding.Unicode.GetBytes(VirtualMicrophoneDevice.HardwareId + "\0\0");
        Check(SetupDiSetDeviceRegistryPropertyW(devices, ref device, hardwareIdProperty, ids, (uint)ids.Length),
            "Assign virtual microphone hardware ID");
        Check(SetupDiCallClassInstaller(registerDevice, devices, ref device), "Register virtual microphone device");
        if (UpdateDriverForPlugAndPlayDevicesW(0, VirtualMicrophoneDevice.HardwareId, inf, 0, out bool reboot))
            return reboot;
        int error = Marshal.GetLastWin32Error();
        bool removed = SetupDiCallClassInstaller(removeDevice, devices, ref device);
        throw new Win32Exception(error, removed ? "Install virtual microphone driver; new device removed" :
            "Install virtual microphone driver; failed to remove the new device");
    }

    private static void Check(bool success, string action)
    {
        if (!success) throw new Win32Exception(Marshal.GetLastWin32Error(), action);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo { public uint Size; public Guid Class; public uint Instance; public nuint Reserved; }

    private sealed class DeviceSet() : SafeHandleMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => SetupDiDestroyDeviceInfoList(handle);
    }

    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    private static extern DeviceSet SetupDiCreateDeviceInfoList(in Guid deviceClass, nint parent);


    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiOpenDeviceInfoW(DeviceSet list, string name, nint parent, uint flags, ref DeviceInfo device);

    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupUninstallOEMInfW(string name, uint flags, nint reserved);

    [DllImport("newdev.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DiUninstallDevice(nint parent, DeviceSet list, ref DeviceInfo device,
        uint flags, [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);

    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiCreateDeviceInfoW(DeviceSet list, string name, in Guid deviceClass, string description,
        nint parent, uint flags, ref DeviceInfo device);

    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(DeviceSet list, ref DeviceInfo device, uint property,
        byte[] buffer, uint size);

    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(uint function, DeviceSet list, ref DeviceInfo device);

    [DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint list);

    [DllImport("newdev.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(nint parent, string hardwareId, string inf,
        uint flags, [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);
}
