using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public sealed unsafe partial class NativeDriverStore(
    DriverPackageInspection? source = null,
    Func<DriverStoreEntry, bool>? isExclusivelyOwned = null) : IDriverStore
{
    private readonly DriverStoreIdentity? sourceIdentity = source is null ? null : Identify(source);

    public static DriverStoreIdentity Identify(DriverPackageInspection package)
        => Identify(package.Inf, package.Architecture);

    private static DriverStoreIdentity Identify(DriverInfInspection inf, string architecture)
    {
        byte[] infHash = FileDigest(inf.Inf);
        byte[] catalogHash = FileDigest(inf.Catalog);
        Span<byte> pair = stackalloc byte[64];
        infHash.CopyTo(pair);
        catalogHash.CopyTo(pair[32..]);
        return new(Convert.ToHexString(SHA256.HashData(pair)), inf.Version, architecture, Convert.ToHexString(infHash));
    }

    public DriverStoreEntry? Find(DriverStoreIdentity identity)
    {
        RequireNativeArchitecture(identity.Architecture);
        if (identity.InfSha256 is null)
            throw new InvalidDataException("Driver identity is missing the INF digest.");

        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        DriverStoreEntry? found = null;
        foreach (string published in Directory.EnumerateFiles(Path.Combine(windows, "INF"), "oem*.inf"))
        {
            string name = Path.GetFileName(published);
            if (!DriverDeployment.IsPublishedInf(name) ||
                !Convert.ToHexString(FileDigest(published)).Equals(identity.InfSha256, StringComparison.OrdinalIgnoreCase))
                continue;

            var installed = WindowsDriverStore.InspectInf(ResolveStoredInf(name));
            if (Identify(installed, identity.Architecture) != identity)
                continue;
            if (found is not null)
                throw new InvalidDataException("More than one published INF matches the driver package identity.");
            found = new(identity, name);
        }
        return found;
    }

    internal static string ResolveStoredInf(string name)
    {
        Paths.ValidatePayloadPath(name);
        if (!string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal)
            || !name.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected a published INF filename.");
        string published = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", name);
        const int capacity = 32768;
        var buffer = new char[capacity];
        fixed (char* location = buffer)
            if (!SetupGetInfDriverStoreLocation(published, 0, 0, location, capacity, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        int end = Array.IndexOf(buffer, '\0');
        if (end <= 0)
            throw new InvalidDataException("SetupAPI returned an invalid Driver Store path.");
        string storedInf = Path.GetFullPath(new string(buffer, 0, end));
        string repository = Path.Combine(Environment.SystemDirectory, "DriverStore", "FileRepository");
        Paths.ValidatePayloadPath(Path.GetRelativePath(repository, storedInf).Replace('\\', '/'));
        Paths.NoLinks(storedInf);
        return storedInf;
    }

    public DriverStageResult Stage(string verifiedInf)
    {
        if (!OperatingSystem.IsWindows() || !MachineInstall.IsAdministrator())
            return new(DriverDeploymentResult.Failed, null);
        if (source is null || !string.Equals(source.Inf.Inf, Path.GetFullPath(verifiedInf), StringComparison.OrdinalIgnoreCase))
            return new(DriverDeploymentResult.Failed, null);
        RequireNativeArchitecture(source.Architecture);
        var verified = WindowsDriverStore.InspectPackage(verifiedInf, source.Architecture, source.VerifiedMembers);
        if (!string.Equals(verified.Inf.Catalog, source.Inf.Catalog, StringComparison.OrdinalIgnoreCase)
            || Identify(verified) != sourceIdentity)
            return new(DriverDeploymentResult.Failed, null);

        const uint pathMedia = 1;
        const uint noOverwrite = 8;
        const int alreadyExists = 80;
        const int capacity = 260;
        Span<char> destination = stackalloc char[capacity];
        destination.Clear();
        bool staged;
        fixed (char* buffer = destination)
        {
            staged = SetupCopyOEMInf(verified.Inf.Inf, 0, pathMedia, noOverwrite, buffer, capacity, out _, 0);
            if (!staged && Marshal.GetLastPInvokeError() != alreadyExists)
                return new(DriverDeploymentResult.Failed, null);
        }
        int end = destination.IndexOf('\0');
        if (end <= 0)
            return new(DriverDeploymentResult.RecoveryRequired, null);
        string name = Path.GetFileName(destination[..end].ToString());
        if (!DriverDeployment.IsPublishedInf(name))
            return new(DriverDeploymentResult.RecoveryRequired, null);
        return new(staged ? DriverDeploymentResult.Success : DriverDeploymentResult.AlreadyInstalled, name);
    }

    public DriverDeploymentResult Remove(DriverStoreEntry entry)
    {
        if (!OperatingSystem.IsWindows() || !MachineInstall.IsAdministrator() || !DriverDeployment.IsPublishedInf(entry.PublishedInf))
            return DriverDeploymentResult.Failed;
        if (isExclusivelyOwned?.Invoke(entry) != true)
            return DriverDeploymentResult.RecoveryRequired;
        var current = Find(entry.Identity);
        if (current is null || !string.Equals(current.PublishedInf, entry.PublishedInf, StringComparison.OrdinalIgnoreCase))
            return DriverDeploymentResult.RecoveryRequired;
        // Flags are zero. Windows must reject removal while devices use this INF.
        return SetupUninstallOEMInf(entry.PublishedInf, 0, 0) ? DriverDeploymentResult.Success : DriverDeploymentResult.Failed;
    }

    // Neither store API supplies durable reboot state. Device installation
    // will use a separate reboot detector when it is connected.
    public bool RebootCompleted(DriverStoreReceipt receipt) => false;

    private static byte[] FileDigest(string path)
    {
        Paths.NoLinks(path);
        using var file = File.OpenRead(path);
        return SHA256.HashData(file);
    }

    private static void RequireNativeArchitecture(string architecture)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture != RuntimeInformation.ProcessArchitecture
            || !architecture.Equals(RuntimeInformation.OSArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new PlatformNotSupportedException("Use a native Windows installer matching the driver architecture.");
    }

    [LibraryImport("setupapi.dll", EntryPoint = "SetupGetInfDriverStoreLocationW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupGetInfDriverStoreLocation(string file, nint platform, nint locale,
        char* destination, uint capacity, out uint required);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupCopyOEMInfW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupCopyOEMInf(string source, nint mediaLocation, uint mediaType, uint flags,
        char* destination, uint capacity, out uint required, nint destinationComponent);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupUninstallOEMInfW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupUninstallOEMInf(string publishedInf, uint flags, nint reserved);
}
