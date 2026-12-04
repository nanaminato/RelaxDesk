using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public sealed record DriverInfInspection(string Inf, string Catalog, string Version, string Publisher,
    string InspectorArchitecture);

public static unsafe partial class WindowsDriverStore
{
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
}
