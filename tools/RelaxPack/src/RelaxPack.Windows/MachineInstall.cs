using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using RelaxPack.Core;

namespace RelaxPack.Windows;

[SupportedOSPlatform("windows")]
public static class MachineInstall
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    private const FileSystemRights Mutation = FileSystemRights.WriteData | FileSystemRights.AppendData
        | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete
        | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
        | (FileSystemRights)0x50000000;

    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static string Destination(string productId)
    {
        if (!Paths.IsProductId(productId))
            throw new InvalidDataException("Invalid product ID for a machine installation.");
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!Path.IsPathFullyQualified(programFiles) || !Directory.Exists(programFiles))
            throw new IOException("Windows did not provide the Program Files directory.");
        return Path.Combine(programFiles, "RelaxPack." + productId, "App");
    }

    internal static void PreventUserScopeOverlap(string path)
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (Path.IsPathFullyQualified(programFiles)
            && Path.GetRelativePath(programFiles, path).StartsWith("RelaxPack.", StringComparison.OrdinalIgnoreCase))
            throw new InstallDestinationException(InstallDestinationFailure.MachineDirectoryForUserPackage, path,
                "A user-scoped package cannot target a machine installation directory.");
    }

    internal static void Prepare(string root, string productId, bool createIfMissing)
    {
        if (!root.Equals(Destination(productId), StringComparison.OrdinalIgnoreCase))
            throw new IOException("A machine package must use its fixed Program Files directory.");
        PrepareContainer(Path.GetDirectoryName(root)!, createIfMissing);
    }

    internal static string PrepareSharedDriverStore()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!Path.IsPathFullyQualified(programFiles) || !Directory.Exists(programFiles))
            throw new IOException("Windows did not provide the Program Files directory.");
        // The underscore cannot occur in a product ID.
        string container = Path.Combine(programFiles, "RelaxPack._DriverStore");
        PrepareContainer(container, createIfMissing: true, allowApplicationReaders: false);
        return container;
    }

    private static void PrepareContainer(string container, bool createIfMissing, bool allowApplicationReaders = true)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Machine scope requires an administrator token.");
        if (!Trusted(identity.Owner))
            throw new UnauthorizedAccessException("The elevated token must assign new objects to Administrators or SYSTEM.");

        string programFiles = Path.GetDirectoryName(container)!;
        Paths.NoLinks(container);
        ValidateSecurity(new DirectoryInfo(programFiles).GetAccessControl());
        if (!Directory.Exists(container))
        {
            if (!createIfMissing)
                throw new IOException("The machine installation container does not exist.");
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(Administrators);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            foreach (var sid in new[] { Administrators, SystemAccount })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit,
                    PropagationFlags.None, AccessControlType.Allow));
            if (allowApplicationReaders)
                foreach (var readOnlySid in new[] { WellKnownSidType.BuiltinUsersSid, WellKnownSidType.LocalServiceSid })
                    security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(readOnlySid, null),
                        FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(container).Create(security);
        }

        var pending = new Stack<string>();
        pending.Push(container);
        while (pending.TryPop(out string? directory))
        {
            Paths.NoLinks(directory);
            ValidateSecurity(new DirectoryInfo(directory).GetAccessControl());
            foreach (string member in Directory.EnumerateFileSystemEntries(directory))
            {
                Paths.NoLinks(member);
                if (Directory.Exists(member))
                    pending.Push(member);
                else
                    ValidateSecurity(new FileInfo(member).GetAccessControl());
            }
        }
    }

    private static bool Trusted(IdentityReference? sid) => sid == Administrators || sid == SystemAccount || sid == TrustedInstaller;

    private static void ValidateSecurity(FileSystemSecurity security)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        if (descriptor.DiscretionaryAcl is null || !Trusted(security.GetOwner(typeof(SecurityIdentifier)))
            || rules.Cast<FileSystemAccessRule>().Any(rule => rule.AccessControlType == AccessControlType.Allow
                && !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)
                && (rule.FileSystemRights & Mutation) != 0 && !Trusted(rule.IdentityReference)))
            throw new UnauthorizedAccessException("Windows permissions for the machine installation are not protected against non-administrator writes.");
    }
}
