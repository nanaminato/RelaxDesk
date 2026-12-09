using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace RelaxDesk.Session.Deployment;

internal sealed record MicrophoneDriverPayload(string InfPath, Version Version)
{
    private const string DriverPrefix = "VirtualMicrophoneDriver/RelaxDeskVirtualMicrophone.";

    internal static MicrophoneDriverPayload VerifyRelease(string packageRoot)
    {
        var payload = Read(packageRoot);
        VerifyInf(payload.InfPath, allowLabPublisher: false);
        return payload;
    }

    internal static MicrophoneDriverPayload VerifyProtectedRelease(string packageRoot)
    {
        string root = ServiceFilePolicy.FullPath(packageRoot);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!ServiceFilePolicy.Child(root, programFiles))
            throw new UnauthorizedAccessException("Virtual microphone installation requires a protected Host package under Program Files");
        var policy = new ServiceFilePolicy(root);
        for (string? directory = root; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            policy.Check(directory);
            if (directory.Equals(programFiles, StringComparison.OrdinalIgnoreCase)) break;
        }
        policy.Check(ServiceFilePolicy.Member(root, "package.json"));
        policy.Check(ServiceFilePolicy.Member(root, "VirtualMicrophoneDriver"));
        foreach (string extension in new[] { "cat", "inf", "sys" })
            policy.Check(ServiceFilePolicy.Member(root, DriverPrefix + extension));
        string host = ServiceFilePolicy.Member(root, "Host");
        policy.Check(ServiceFilePolicy.Member(root, "Host/RelaxDesk.Host.exe"));
        CheckHostRuntime(policy, host);
        return VerifyRelease(root);
    }

    private static void CheckHostRuntime(ServiceFilePolicy policy, string root)
    {
        // Check before descending so a reparse point cannot redirect enumeration.
        var directories = new Stack<string>();
        directories.Push(root);
        int count = 0;
        while (directories.TryPop(out string? directory))
        {
            policy.Check(directory);
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++count > 10_000) throw new InvalidDataException("Host deployment contains too many runtime entries");
                policy.Check(entry);
                if (Directory.Exists(entry)) directories.Push(entry);
            }
        }
    }

    internal void VerifyInstalledCopy(string publishedInf)
    {
        if (publishedInf.Length is < 8 or > 17 || !publishedInf.StartsWith("oem", StringComparison.OrdinalIgnoreCase) ||
            !publishedInf.EndsWith(".inf", StringComparison.OrdinalIgnoreCase) ||
            publishedInf.AsSpan(3, publishedInf.Length - 7).ContainsAnyExceptInRange('0', '9'))
            throw new InvalidDataException("Invalid published virtual microphone INF name");
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var installed = new StringBuilder(1024);
        string published = Path.Combine(windows, "Inf", publishedInf);
        if (!SetupGetInfDriverStoreLocationW(published, 0, null, installed, (uint)installed.Capacity, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Locate the installed virtual microphone driver");
        string storeInf = Path.GetFullPath(installed.ToString());
        if (!ServiceFilePolicy.Child(storeInf, Path.Combine(windows, @"System32\DriverStore\FileRepository")) ||
            !Path.GetFileName(storeInf).Equals(Path.GetFileName(InfPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Driver Store did not resolve the RelaxDesk virtual microphone INF");
        if (!MatchesInstalledCopy(storeInf))
            throw new InvalidDataException("Installed microphone driver differs from the signed Host package");
    }

    internal string? FindResidualPublishedInf()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string repository = Path.Combine(windows, @"System32\DriverStore\FileRepository");
        string original = Path.GetFileName(InfPath);
        string? match = null;
        foreach (string directory in Directory.EnumerateDirectories(repository, original + "_*"))
        {
            string storeInf = Path.Combine(directory, original);
            if (!MatchesInstalledCopy(storeInf)) continue;
            var published = new StringBuilder(1024);
            if (!SetupGetInfPublishedNameW(storeInf, published, (uint)published.Capacity, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Resolve residual microphone INF");
            string name = Path.GetFileName(published.ToString());
            if (match is not null && !string.Equals(match, name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Multiple matching microphone driver packages are registered");
            match = name;
        }
        return match;
    }

    private bool MatchesInstalledCopy(string storeInf)
    {
        foreach (string extension in new[] { ".inf", ".sys", ".cat" })
        {
            string member = Path.ChangeExtension(storeInf, extension);
            ServiceFilePolicy.NoReparse(member);
            if (!File.Exists(member) || !ServiceFilePolicy.Hash(member).Equals(
                ServiceFilePolicy.Hash(Path.ChangeExtension(InfPath, extension)), StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    internal static MicrophoneDriverPayload Read(string packageRoot)
    {
        string root = ServiceFilePolicy.FullPath(packageRoot);
        using var document = JsonDocument.Parse(
            ServiceFilePolicy.ReadMetadata(ServiceFilePolicy.Member(root, "package.json")),
            new() { MaxDepth = 8, AllowDuplicateProperties = false });
        var package = document.RootElement;
        if (package.GetProperty("format").GetInt32() != 1 || package.GetProperty("role").GetString() != "host" ||
            package.GetProperty("rid").GetString() != "win-x64" ||
            !Version.TryParse(package.GetProperty("microphone_driver_version").GetString(), out var version) ||
            version.Revision < 0)
            throw new InvalidDataException("Unsupported Host microphone driver package");

        var members = package.GetProperty("microphone_driver_member_sha256");
        ValidateMember(root, "cat", package.GetProperty("microphone_driver_catalog_sha256").GetString());
        ValidateMember(root, "sys", members.GetProperty("sys").GetString());
        string infPath = ValidateMember(root, "inf", members.GetProperty("inf").GetString());
        if (ReadInfVersion(infPath) != version)
            throw new InvalidDataException("Host microphone driver version differs from the INF");
        return new(infPath, version);
    }

    internal static Version ReadInfVersion(string path)
    {
        const uint infStyleWin4 = 2;
        using var inf = SetupOpenInfFileW(path, "MEDIA", infStyleWin4, 0);
        if (inf.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Open virtual microphone INF");
        var value = new StringBuilder(96);
        if (!SetupGetLineTextW(0, inf, "Version", "DriverVer", value, (uint)value.Capacity, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Read virtual microphone INF DriverVer");
        string field = value.ToString();
        int separator = field.IndexOf(',');
        if (separator < 0 || !Version.TryParse(field.AsSpan(separator + 1).Trim(), out var version) || version.Revision < 0)
            throw new InvalidDataException("Virtual microphone INF DriverVer is invalid");
        return version;
    }

    private static string ValidateMember(string root, string extension, string? expectedHash)
    {
        string path = ServiceFilePolicy.Member(root, DriverPrefix + extension);
        if (expectedHash is not { Length: 64 } || !expectedHash.All(char.IsAsciiHexDigit) ||
            new FileInfo(path).Length is <= 0 or > 16 * 1024 * 1024 ||
            !expectedHash.Equals(ServiceFilePolicy.Hash(path), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Host microphone driver package has an invalid {extension} member");
        return path;
    }

    internal static string VerifyInf(string infPath, bool allowLabPublisher)
    {
        string inf = Path.GetFullPath(infPath);
        if (!string.Equals(Path.GetFileName(inf), "RelaxDeskVirtualMicrophone.inf", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(inf))
            throw new ArgumentException("Expected a RelaxDesk virtual microphone INF", nameof(infPath));
        ServiceFilePolicy.NoReparse(inf);
        var signer = new InfSignerInfo { Size = (uint)Marshal.SizeOf<InfSignerInfo>() };
        if (!SetupVerifyInfFileW(inf, 0, ref signer))
        {
            int error = Marshal.GetLastWin32Error();
            // A non-WHQL but trusted Authenticode publisher is reported as an error code.
            if (!allowLabPublisher || unchecked((uint)error) is not (0xE0000241 or 0x800F0241))
                throw new Win32Exception(error, "Untrusted virtual microphone INF catalog");
        }
        if (!allowLabPublisher && (signer.CatalogFile is not { Length: > 0 } catalog ||
            !string.Equals(catalog, Path.ChangeExtension(inf, ".cat"), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("SetupAPI did not verify the catalog included in the Host package");
        return inf;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct InfSignerInfo
    {
        public uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? CatalogFile;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? DigitalSigner;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? DigitalSignerVersion;
    }

    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupVerifyInfFileW(string inf, nint alternatePlatform, ref InfSignerInfo signer);

    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupGetInfDriverStoreLocationW(string file, nint alternatePlatform, string? locale,
        StringBuilder value, uint capacity, out uint required);

    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupGetInfPublishedNameW(string driverStoreLocation, StringBuilder value, uint capacity, out uint required);

    private sealed class InfHandle() : SafeHandleMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { SetupCloseInfFile(handle); return true; }
    }

    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern InfHandle SetupOpenInfFileW(string file, string deviceClass, uint style, nint errorLine);

    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupGetLineTextW(nint context, InfHandle inf, string section, string key,
        StringBuilder value, uint capacity, out uint required);

    [DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern void SetupCloseInfFile(nint inf);
}
