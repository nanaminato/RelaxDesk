using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Reflection.PortableExecutable;
using Microsoft.Win32.SafeHandles;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public sealed record DriverInfInspection(string Inf, string Catalog, string Version, string Publisher,
    string InspectorArchitecture);

public sealed record DriverPackageInspection(DriverInfInspection Inf, string Architecture, string[] VerifiedMembers);

public static unsafe partial class WindowsDriverStore
{
    internal static void RejectSecondaryInf(string path)
    {
        using var handle = SetupOpenInfFile(path, 0, 2, 0);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        const int capacity = 256;
        char* buffer = stackalloc char[capacity];
        for (uint index = 0; ; index++)
        {
            if (!SetupEnumInfSections(handle, index, buffer, capacity, out uint length))
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == 259)
                    return;
                throw new Win32Exception(error);
            }
            if (length is 0 or > capacity)
                throw new InvalidDataException("Invalid INF section name.");
            string section = new(buffer, 0, (int)length - 1);
            if (SetupFindFirstLine(handle, section, "CopyINF", out _))
                throw new InvalidDataException("Packages with CopyINF require multi-package recovery.");
            int lookup = Marshal.GetLastPInvokeError();
            if (unchecked((uint)lookup) is not (0xE0000102 or 0x800F0102))
                throw new Win32Exception(lookup);
        }
    }

    public static DriverPackageInspection InspectPackage(string infPath, string architecture, string[] members,
        string? rootHardwareId = null)
    {
        Machine expected = architecture switch
        {
            "x64" => Machine.Amd64,
            "arm64" => Machine.Arm64,
            _ => throw new ArgumentException(nameof(architecture))
        };
        string inf = Path.GetFullPath(infPath);
        string directory = Path.GetDirectoryName(inf)!;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasDriver = false;
        foreach (string relative in members)
        {
            Paths.ValidatePayloadPath(relative);
            string path = Path.GetFullPath(relative, directory);
            if (!paths.Add(path) || string.Equals(path, inf, StringComparison.OrdinalIgnoreCase)
                || Path.GetExtension(path).Equals(".cat", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            Paths.NoLinks(path);
            hasDriver |= Path.GetExtension(path).Equals(".sys", StringComparison.OrdinalIgnoreCase);
        }
        if (!hasDriver)
            throw new InvalidDataException();

        using var infFile = File.OpenRead(inf);
        var inspection = InspectInf(inf);
        using var catalog = File.OpenRead(inspection.Catalog);
        // Verify the INF against the same open catalog used for every other member.
        DriverCatalog.VerifyMember(inspection.Catalog, inf, infFile.SafeFileHandle);
        if (rootHardwareId is not null && (!architecture.Equals(inspection.InspectorArchitecture, StringComparison.Ordinal)
            || !HasRootHardwareId(inf, rootHardwareId)))
            throw new InvalidDataException("The signed INF does not declare the requested ROOT hardware ID for this Windows platform.");
        foreach (string path in paths)
        {
            using var file = File.OpenRead(path);
            if (Path.GetExtension(path).Equals(".sys", StringComparison.OrdinalIgnoreCase))
            {
                using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
                try
                {
                    if (pe.PEHeaders.PEHeader is null || pe.PEHeaders.CoffHeader.Machine != expected)
                        throw new InvalidDataException();
                }
                catch (BadImageFormatException error) { throw new InvalidDataException(null, error); }
                file.Position = 0;
            }
            DriverCatalog.VerifyMember(inspection.Catalog, path, file.SafeFileHandle);
        }
        return new(inspection, architecture, members);
    }

    internal static bool HasRootHardwareId(string inf, string hardwareId)
    {
        if (!hardwareId.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase))
            return false;
        using var handle = SetupOpenInfFile(inf, 0, 2, 0);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        const uint capacity = 4096;
        char* buffer = stackalloc char[(int)capacity];
        const string manufacturer = "Manufacturer";
        int manufacturers = SetupGetLineCount(handle, manufacturer);
        for (int index = 0; index < manufacturers; index++)
        {
            if (!SetupGetLineByIndex(handle, manufacturer, (uint)index, out var context))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (!SetupDiGetActualModelsSection(in context, 0, buffer, capacity, out uint length, 0)
                || length is < 2 or > capacity)
                continue;
            string section = new(buffer, 0, (int)length - 1);
            int models = SetupGetLineCount(handle, section);
            for (int model = 0; model < models; model++)
            {
                if (!SetupGetLineByIndex(handle, section, (uint)model, out var entry))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                // Field 1 is DDInstall, field 2 is the Hardware ID. Additional IDs are compatibility entries.
                if (SetupGetFieldCount(in entry) >= 2 && SetupGetStringField(in entry, 2, buffer, capacity, out length)
                    && length is >= 2 and <= capacity
                    && new ReadOnlySpan<char>(buffer, (int)length - 1).Equals(hardwareId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    public static DriverInfInspection InspectInf(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        string inf = Path.GetFullPath(path);
        if (!Path.GetExtension(inf).Equals(".inf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        Paths.NoLinks(inf);
        using var source = File.OpenRead(inf);
        Version version = ReadVersion(inf);

        var signer = new InfSignerInfo { Size = (uint)sizeof(InfSignerInfo) };
        if (!SetupVerifyInfFile(inf, 0, ref signer))
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        string directory = Path.GetDirectoryName(inf)!;
        string returnedCatalog = new ReadOnlySpan<char>(signer.CatalogFile, 260).TrimEnd('\0').ToString();
        if (returnedCatalog.Length == 0)
            throw new InvalidDataException();
        string catalog = Path.GetFullPath(returnedCatalog, directory);
        Paths.NoLinks(catalog);
        if (!Path.GetExtension(catalog).Equals(".cat", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetDirectoryName(catalog), directory, StringComparison.OrdinalIgnoreCase)
            || !File.Exists(catalog))
            throw new InvalidDataException();

        string publisher = new ReadOnlySpan<char>(signer.DigitalSigner, 260).TrimEnd('\0').ToString();
        return new(inf, catalog, version.ToString(), publisher,
            RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());
    }

    private static Version ReadVersion(string path)
    {
        const uint infStyleWin4 = 2;
        using var handle = SetupOpenInfFile(path, 0, infStyleWin4, 0);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        const int capacity = 96;
        char* text = stackalloc char[capacity];
        if (!SetupGetLineText(0, handle, "Version", "DriverVer", text, capacity, out uint length))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (length is 0 or > capacity)
            throw new InvalidDataException();
        var field = new ReadOnlySpan<char>(text, (int)length - 1);
        int separator = field.IndexOf(',');
        if (separator < 0 || !Version.TryParse(field[(separator + 1)..].Trim(), out var version) || version.Revision < 0)
            throw new InvalidDataException();
        return version;
    }

    private sealed class InfHandle() : SafeHandleMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle()
        {
            SetupCloseInfFile(handle);
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InfSignerInfo
    {
        public uint Size;
        public fixed char CatalogFile[260];
        public fixed char DigitalSigner[260];
        public fixed char DigitalSignerVersion[260];
    }

    [LibraryImport("setupapi.dll", EntryPoint = "SetupVerifyInfFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupVerifyInfFile(string path, nint alternatePlatform, ref InfSignerInfo signer);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupOpenInfFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial InfHandle SetupOpenInfFile(string path, nint deviceClass, uint style, nint errorLine);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupGetLineTextW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupGetLineText(nint context, InfHandle handle, string section, string key,
        char* buffer, uint capacity, out uint required);

    [LibraryImport("setupapi.dll")]
    private static partial void SetupCloseInfFile(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct InfContext
    {
        public nint Inf, CurrentInf;
        public uint Section, Line;
    }

    [LibraryImport("setupapi.dll", EntryPoint = "SetupEnumInfSectionsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupEnumInfSections(InfHandle handle, uint index, char* buffer, uint capacity, out uint required);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupFindFirstLineW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupFindFirstLine(InfHandle handle, string section, string key, out InfContext context);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupGetLineCountW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetupGetLineCount(InfHandle handle, string section);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupGetLineByIndexW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupGetLineByIndex(InfHandle handle, string section, uint index, out InfContext context);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiGetActualModelsSectionW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiGetActualModelsSection(in InfContext context, nint alternatePlatform,
        char* section, uint capacity, out uint required, nint reserved);

    [LibraryImport("setupapi.dll")]
    private static partial uint SetupGetFieldCount(in InfContext context);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupGetStringFieldW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupGetStringField(in InfContext context, uint field, char* buffer, uint capacity, out uint required);
}
