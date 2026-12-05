using System.Runtime.InteropServices;

namespace RelaxPack.Windows;

public sealed record DriverDeviceInspection(string InstanceId, string[] HardwareIds, DriverDeviceBinding Binding,
    Guid? Owner, bool? Started, uint? Problem);

public static unsafe partial class WindowsDriverDeviceQuery
{
    private static readonly PropertyKey HardwareIds = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 3);
    private static readonly PropertyKey Version = new(new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), 3);
    private static readonly PropertyKey Inf = new(new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), 5);
    internal static readonly PropertyKey Owner = new(new Guid("f5a61451-7646-4937-a68a-0578395749e2"), 2);
    private const uint StringType = 0x12, StringListType = 0x2012, GuidType = 0x0D;
    private const int NoSuchNode = 0x0D, BufferSmall = 0x1A, NoSuchValue = 0x25;

    public static DriverDeviceInspection? Inspect(string instanceId)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        ValidateId(instanceId);
        const uint includePhantom = 1;
        int result = Locate(out uint node, instanceId, includePhantom);
        if (result == NoSuchNode)
            return null;
        Check(result);

        return InspectNode(instanceId, node, ReadHardwareIds(node));
    }

    private static DriverDeviceInspection InspectNode(string instanceId, uint node, string[] ids)
    {
        string? inf = ReadString(node, Inf);
        string? version = ReadString(node, Version);
        if ((inf is null) != (version is null))
            throw new IOException("The device binding changed or could not be read completely.");
        byte[]? ownerBytes = ReadProperty(node, Owner, GuidType);
        Guid? owner = ownerBytes switch
        {
            null => null,
            { Length: 16 } => new Guid(ownerBytes),
            _ => throw new InvalidDataException("Invalid driver device ownership property.")
        };
        int result = Status(out uint status, out uint problem, node, 0);
        if (result != NoSuchNode)
            Check(result);
        const uint started = 0x8, hasProblem = 0x400;
        return new(instanceId, ids, new(inf, version), owner,
            result == 0 ? (status & started) != 0 : null,
            result == 0 ? ((status & hasProblem) != 0 ? problem : 0u) : null);
    }

    public static DriverDeviceInspection[] Find(string hardwareId)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        ValidateId(hardwareId);
        string enumerator = hardwareId[..hardwareId.IndexOf('\\')];
        const uint enumeratorFilter = 1;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int status = ListSize(out uint length, enumerator, enumeratorFilter);
            if (status == NoSuchNode)
                return [];
            Check(status);
            if (length is 0 or > 1_048_576)
                throw new IOException("The device instance list has an invalid size.");
            var buffer = new char[length];
            fixed (char* list = buffer)
                status = ReadList(enumerator, list, length, enumeratorFilter);
            if (status == BufferSmall)
                continue;
            Check(status);
            var matches = new List<DriverDeviceInspection>();
            bool changed = false;
            foreach (string id in ParseList(buffer))
            {
                int lookup = Locate(out uint node, id, 1);
                if (lookup == NoSuchNode)
                {
                    changed = true;
                    break;
                }
                Check(lookup);
                string[] ids = ReadHardwareIds(node);
                if (ids.Contains(hardwareId, StringComparer.OrdinalIgnoreCase))
                    matches.Add(InspectNode(id, node, ids));
            }
            if (!changed)
                return matches.ToArray();
        }
        throw new IOException("The device instance list changed during inspection.");
    }

    private static void ValidateId(string value)
    {
        if (value.Length > 200 || value.IndexOf('\\') <= 0 || value.Any(char.IsControl))
            throw new ArgumentException("Supply a Windows device or hardware ID.");
    }

    private static string[] ParseList(ReadOnlySpan<char> value)
    {
        var entries = new List<string>();
        while (!value.IsEmpty)
        {
            int end = value.IndexOf('\0');
            if (end == 0)
                return entries.ToArray();
            if (end < 0)
                break;
            entries.Add(value[..end].ToString());
            value = value[(end + 1)..];
        }
        throw new InvalidDataException("Invalid Windows device ID list.");
    }

    private static string? ReadString(uint node, PropertyKey key)
    {
        var text = ReadText(node, key, StringType);
        if (text is null)
            return null;
        if (text.Length < 2 || text[^1] != '\0' || text.AsSpan(0, text.Length - 1).Contains('\0'))
            throw new InvalidDataException("Invalid Windows device property.");
        return new string(text, 0, text.Length - 1);
    }

    private static string[] ReadHardwareIds(uint node) =>
        ReadText(node, HardwareIds, StringListType) is { } list ? ParseList(list) : [];

    private static char[]? ReadText(uint node, PropertyKey key, uint type)
    {
        byte[]? bytes = ReadProperty(node, key, type);
        if (bytes is null)
            return null;
        if (bytes.Length % 2 != 0)
            throw new InvalidDataException("Invalid Windows device text property.");
        return MemoryMarshal.Cast<byte, char>(bytes).ToArray();
    }

    private static byte[]? ReadProperty(uint node, PropertyKey key, uint expectedType)
    {
        uint length = 0;
        int result = GetProperty(node, in key, out _, null, ref length, 0);
        if (result == NoSuchValue)
            return null;
        if (result != BufferSmall)
            Check(result);
        if (length is 0 or > 65536)
            throw new InvalidDataException("Invalid Windows device property length.");
        var buffer = new byte[length];
        uint type;
        fixed (byte* value = buffer)
            result = GetProperty(node, in key, out type, value, ref length, 0);
        Check(result);
        if (type != expectedType || length != buffer.Length)
            throw new InvalidDataException("The Windows device property type or size changed.");
        return buffer;
    }

    private static void Check(int status)
    {
        if (status != 0)
            throw new IOException($"Windows Configuration Manager returned 0x{status:X}.");
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct PropertyKey(Guid Format, uint Id);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Locate_DevNodeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int Locate(out uint node, string instance, uint flags);
    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_Status")]
    private static partial int Status(out uint status, out uint problem, uint node, uint flags);
    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_PropertyW")]
    private static partial int GetProperty(uint node, in PropertyKey key, out uint type, byte* data, ref uint length, uint flags);
    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_List_SizeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ListSize(out uint length, string filter, uint flags);
    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_ListW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ReadList(string filter, char* list, uint length, uint flags);
}
