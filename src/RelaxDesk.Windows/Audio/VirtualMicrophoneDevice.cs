using System.Runtime.InteropServices;

namespace RelaxDesk.Windows.Audio;

public enum VirtualMicrophoneDeviceState { NotPresent, Started, NotStarted, MultipleInstances, Unknown }
public enum VirtualMicrophoneDriverAction { Install, Upgrade, AlreadyCurrent, NewerInstalled, Repair, Unavailable }

public static class VirtualMicrophoneDevice
{
    private const string DriverService = "RelaxDeskVirtualMicrophone";
    internal const string HardwareId = @"ROOT\RELAXDESKVIRTUALMICROPHONE";
    public static bool PlatformSupported => RuntimeInformation.OSArchitecture == Architecture.X64 &&
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);

    private const uint EnumeratorFilter = 0x00000001, PresentFilter = 0x00000100;
    private static readonly Guid DeviceProperties = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    private static readonly Guid DriverProperties = new("a8b865dd-2e3d-4094-ad97-e593a70c75d6");

    public static VirtualMicrophoneDriverAction SelectAction(Version packageVersion, VirtualMicrophoneDeviceState state,
        Version? installedVersion)
    {
        ArgumentNullException.ThrowIfNull(packageVersion);
        if (state == VirtualMicrophoneDeviceState.NotPresent) return VirtualMicrophoneDriverAction.Install;
        if (state is not (VirtualMicrophoneDeviceState.Started or VirtualMicrophoneDeviceState.NotStarted) ||
            installedVersion is null)
            return VirtualMicrophoneDriverAction.Unavailable;
        int comparison = packageVersion.CompareTo(installedVersion);
        switch (comparison)
        {
            case < 0:
                return VirtualMicrophoneDriverAction.NewerInstalled;
            case > 0:
                return VirtualMicrophoneDriverAction.Upgrade;
            default:
                return state == VirtualMicrophoneDeviceState.Started
                    ? VirtualMicrophoneDriverAction.AlreadyCurrent : VirtualMicrophoneDriverAction.Repair;
        }
    }

    public static unsafe (VirtualMicrophoneDeviceState State, uint Problem, Version? DriverVersion, string? PublishedInf, string? InstanceId) ReadState(
        bool includeNonPresent = false)
    {
        uint filter = EnumeratorFilter | (includeNonPresent ? 0 : PresentFilter);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int result = CM_Get_Device_ID_List_SizeW(out uint length, "ROOT", filter);
            if (result == 0x0d) return (VirtualMicrophoneDeviceState.NotPresent, 0, null, null, null);
            if (result != 0 || length is 0 or > 32768) break;

            var buffer = new char[length];
            fixed (char* list = buffer) result = CM_Get_Device_ID_ListW("ROOT", list, length, filter);
            switch (result)
            {
                case 0x1a:
                    continue; // The device list changed after sizing.
                case 0x0d:
                    return (VirtualMicrophoneDeviceState.NotPresent, 0, null, null, null);
            }

            if (result != 0) break;
            string? instance = null;
            uint node = 0;
            int offset = 0;
            bool changed = false;
            while (offset < buffer.Length && buffer[offset] != '\0')
            {
                int end = Array.IndexOf(buffer, '\0', offset);
                if (end < 0) break;
                string candidate = new(buffer, offset, end - offset);
                offset = end + 1;
                if (CM_Locate_DevNodeW(out uint candidateNode, candidate, includeNonPresent ? 1u : 0u) != 0)
                {
                    changed = true;
                    break;
                }
                bool? matches = HasHardwareId(candidateNode);
                if (matches is null)
                {
                    changed = true;
                    break;
                }
                if (!matches.Value) continue;
                if (instance is not null) return (VirtualMicrophoneDeviceState.MultipleInstances, 0, null, null, null);
                instance = candidate;
                node = candidateNode;
            }
            if (changed || offset >= buffer.Length || buffer[offset] != '\0') continue;
            if (instance is null) return (VirtualMicrophoneDeviceState.NotPresent, 0, null, null, null);
            if (CM_Get_DevNode_Status(out uint status, out uint problem, node, 0) != 0) continue;
            if (!string.Equals(ReadStringProperty(node, DeviceProperties, 6), DriverService, StringComparison.OrdinalIgnoreCase))
                return (VirtualMicrophoneDeviceState.NotStarted, problem, null, null, instance);
            Version.TryParse(ReadStringProperty(node, DriverProperties, 3), out var version);
            string? published = ReadStringProperty(node, DriverProperties, 5);
            if (published is not null && !IsPublishedInf(published)) published = null;
            if ((status & 0x400) != 0) return (VirtualMicrophoneDeviceState.NotStarted, problem, version, published, instance);
            return ((status & 8) != 0 ? VirtualMicrophoneDeviceState.Started : VirtualMicrophoneDeviceState.NotStarted, 0, version, published, instance);
        }
        return (VirtualMicrophoneDeviceState.Unknown, 0, null, null, null);
    }

    private static unsafe bool? HasHardwareId(uint node)
    {
        var key = new DevicePropertyKey(DeviceProperties, 3);
        Span<char> value = stackalloc char[1024];
        const int bufferSmall = 0x1a;
        const int noSuchValue = 0x25;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            uint bytes = (uint)value.Length * sizeof(char);
            int result;
            uint type;
            fixed (char* pointer = value)
                result = CM_Get_DevNode_PropertyW(node, in key, out type, pointer, ref bytes, 0);
            switch (result)
            {
                case noSuchValue:
                    return false;
                case bufferSmall when attempt == 0 &&
                                      bytes > value.Length * sizeof(char) && bytes <= 65536 && bytes % sizeof(char) == 0:
                    value = new char[bytes / sizeof(char)];
                    continue;
            }

            if (result != 0 || type != 0x2012 || bytes > value.Length * sizeof(char) || bytes % sizeof(char) != 0)
                return null;
            return MatchHardwareIds(value[..((int)bytes / sizeof(char))]);
        }
        return null;
    }

    internal static bool? MatchHardwareIds(ReadOnlySpan<char> ids)
    {
        if (ids.Length < 2 || ids[^1] != '\0' || ids[^2] != '\0') return null;
        if (ids.Length == 2) return false;
        bool matched = false;
        while (ids.Length > 1)
        {
            int end = ids.IndexOf('\0');
            if (end <= 0) return null;
            matched |= ids[..end].Equals(HardwareId, StringComparison.OrdinalIgnoreCase);
            ids = ids[(end + 1)..];
        }
        return matched;
    }

    internal static bool IsPublishedInf(ReadOnlySpan<char> value) =>
        value.Length is >= 8 and <= 17 &&
        value.StartsWith("oem", StringComparison.OrdinalIgnoreCase) &&
        value.EndsWith(".inf", StringComparison.OrdinalIgnoreCase) &&
        !value[3..^4].ContainsAnyExceptInRange('0', '9');

    private static unsafe string? ReadStringProperty(uint node, Guid category, uint property)
    {
        var key = new DevicePropertyKey(category, property);
        char* value = stackalloc char[64];
        uint bytes = 64 * sizeof(char);
        if (CM_Get_DevNode_PropertyW(node, in key, out uint type, value, ref bytes, 0) != 0 ||
            type != 0x12 || bytes < 2 || bytes > 128 || bytes % sizeof(char) != 0)
            return null;
        int characters = (int)bytes / sizeof(char);
        if (value[characters - 1] != '\0') return null;
        return new string(value, 0, characters - 1);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DevicePropertyKey(Guid Format, uint Property);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern unsafe int CM_Get_DevNode_PropertyW(uint node, in DevicePropertyKey key, out uint type,
        char* buffer, ref uint bytes, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern unsafe int CM_Get_Device_ID_ListW(string filter, char* buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint node, string instanceId, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
}
