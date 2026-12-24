using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Session.Broker;

[assembly:InternalsVisibleTo("RelaxDesk.Smoke")]
[assembly:InternalsVisibleTo("RelaxDesk.Host")]
namespace RelaxDesk.Session.Deployment;

internal sealed record ServiceFileEntry(string Path,string Sha256,long Bytes);
internal sealed record ServiceRelease(string Id,string Version,ServiceFileEntry[] Files);
internal sealed record ServiceInstallState(int Format,string Owner,string Current,ServiceRelease[] Releases,bool Ready,bool PendingDelete=false,
    bool LockedConsoleEnabled=false, string? LockedConsoleDevice=null, string? LockedConsoleTlsPin=null, BootAccess? Boot=null);

internal sealed class ServiceFilePolicy
{
    internal const string SystemSid="S-1-5-18",AdminsSid="S-1-5-32-544",LocalServiceSid="S-1-5-19";
    private const FileSystemRights WriteRights=FileSystemRights.Write|FileSystemRights.Delete|FileSystemRights.DeleteSubdirectoriesAndFiles|FileSystemRights.ChangePermissions|FileSystemRights.TakeOwnership;
    private readonly string _owner;
    private readonly HashSet<string> _trusted;
    internal string Root{get;}
    internal bool Fixture{get;}
    internal static string MachineRoot=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"RelaxDesk","Broker");
    internal ServiceFilePolicy(string root,bool fixture=false)
    {
        Root=FullPath(root);Fixture=fixture;
        using var identity=WindowsIdentity.GetCurrent();_owner=fixture?identity.User!.Value:AdminsSid;
        _trusted=[SystemSid,AdminsSid,_owner];
        if(!fixture)_trusted.Add(((SecurityIdentifier)new NTAccount(@"NT SERVICE\TrustedInstaller").Translate(typeof(SecurityIdentifier))).Value);
    }
    internal static string FullPath(string path)
    {
        if(string.IsNullOrWhiteSpace(path))throw new SecurityException("Local deployment directory required");
        string full=Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        if(full.StartsWith(@"\\",StringComparison.Ordinal)||full.Equals(Path.GetPathRoot(full)?.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase)||full.Contains('"'))throw new SecurityException("Invalid deployment directory");
        NoReparse(full);return full;
    }
    internal static bool Child(string path,string root)=>path.StartsWith(root.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase);
    internal static void NoReparse(string path)
    {
        for(string? current=path;!string.IsNullOrEmpty(current);current=Path.GetDirectoryName(current))
            if((File.Exists(current)||Directory.Exists(current))&&(File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)throw new SecurityException("Reparse deployment path rejected");
    }
    internal static string Member(string root,string relative)
    {
        if(string.IsNullOrEmpty(relative)||relative.Length>240||relative.Contains('\\')||relative.Contains(':')||relative.StartsWith('/'))throw new InvalidDataException("Invalid deployment member");
        foreach(string part in relative.Split('/'))
        {
            if(part.Length==0||part is "." or ".."||part.EndsWith('.')||part.EndsWith(' ')||part.IndexOfAny(Path.GetInvalidFileNameChars())>=0||System.Text.RegularExpressions.Regex.IsMatch(part,@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])($|\.)",System.Text.RegularExpressions.RegexOptions.IgnoreCase))throw new InvalidDataException("Unsafe deployment member");
        }
        string full=Path.GetFullPath(Path.Combine(root,relative));if(!Child(full,root))throw new SecurityException("Deployment member escapes root");NoReparse(full);return full;
    }
    internal static byte[] ReadMetadata(string path)
    {
        NoReparse(path);using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(file.Length is <2 or >4*1024*1024)throw new InvalidDataException("Deployment metadata size invalid");
        byte[] bytes=new byte[(int)file.Length];file.ReadExactly(bytes);
        return bytes.Length>=3&&bytes[0]==0xef&&bytes[1]==0xbb&&bytes[2]==0xbf?bytes[3..]:bytes;
    }
    internal static string Hash(string path)
    {NoReparse(path);using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);return Convert.ToHexString(SHA256.HashData(file));}
    internal static void ValidateEntry(ServiceFileEntry entry)
    {if(entry.Bytes is <0 or >2L*1024*1024*1024||entry.Sha256.Length!=64||!entry.Sha256.All(char.IsAsciiHexDigit))throw new InvalidDataException("Invalid deployment hash/size");}
    internal static bool Matches(string path,ServiceFileEntry entry)=>File.Exists(path)&&new FileInfo(path).Length==entry.Bytes&&Hash(path).Equals(entry.Sha256,StringComparison.OrdinalIgnoreCase);
    internal void ValidateSecurity(FileSystemSecurity security)
    {
        var descriptor=new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(),0);
        if(descriptor.Owner is not {} sid||!_trusted.Contains(sid.Value)||descriptor.DiscretionaryAcl is null)throw new SecurityException("Deployment owner/DACL is not trusted");
        foreach(GenericAce generic in descriptor.DiscretionaryAcl)
        {
            if(generic is not CommonAce rule||rule.IsCallback)throw new SecurityException("Unsupported deployment ACE");
            if(rule.AceQualifier==AceQualifier.AccessAllowed&&(rule.AceFlags&AceFlags.InheritOnly)==0&&(rule.AccessMask&((int)WriteRights|0x50000000))!=0&&!_trusted.Contains(rule.SecurityIdentifier.Value))throw new SecurityException("Untrusted deployment write permission");
        }
    }
    internal void Check(string path)
    {
        NoReparse(path);
        if(Directory.Exists(path))ValidateSecurity(new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner|AccessControlSections.Access));
        else if(File.Exists(path))ValidateSecurity(new FileInfo(path).GetAccessControl(AccessControlSections.Owner|AccessControlSections.Access));
        else throw new FileNotFoundException("Deployment path missing",path);
    }
    internal void CreateDirectory(string path)
    {
        NoReparse(path);
        if(Directory.Exists(path)){Check(path);return;}
        string parent=Path.GetDirectoryName(path)??throw new SecurityException("Deployment parent missing");Check(parent);
        var security=new DirectorySecurity();security.SetOwner(new SecurityIdentifier(_owner));security.SetAccessRuleProtection(true,false);
        foreach(string sid in _trusted.Where(value=>value==SystemSid||value==AdminsSid||value==_owner))security.AddAccessRule(new(new SecurityIdentifier(sid),FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        security.AddAccessRule(new(new SecurityIdentifier(LocalServiceSid),FileSystemRights.ReadAndExecute,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);Check(path);
    }
    internal void EnsureRoot()
    {
        CheckBoundary();
        string parent=Path.GetDirectoryName(Root)!;
        if(!Directory.Exists(parent))CreateDirectory(parent);else Check(parent);
        CreateDirectory(Root);
    }

    private void CheckBoundary()
    {
        if(Fixture)return;
        if(!Root.Equals(MachineRoot,StringComparison.OrdinalIgnoreCase))throw new SecurityException("Unexpected machine service root");
        Check(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        string parent=Path.GetDirectoryName(Root)!;if(Directory.Exists(parent))Check(parent);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes{public int Length;public nint Descriptor;public int Inherit;}
    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafeFileHandle CreateFile(string name,uint access,uint share,ref SecurityAttributes security,uint disposition,uint flags,nint template);
    internal FileStream CreatePrivateFile(string path)
    {
        NoReparse(path);Check(Path.GetDirectoryName(path)!);
        string extra=Fixture?$"(A;;FA;;;{_owner})":"";
        var descriptor=new RawSecurityDescriptor($"O:{_owner}G:BAD:P(A;;FA;;;SY)(A;;FA;;;BA){extra}");byte[] bytes=new byte[descriptor.BinaryLength];descriptor.GetBinaryForm(bytes,0);
        var pinned=GCHandle.Alloc(bytes,GCHandleType.Pinned);
        try
        {
            var attributes=new SecurityAttributes{Length=Marshal.SizeOf<SecurityAttributes>(),Descriptor=pinned.AddrOfPinnedObject()};
            // Managed directory/ACL APIs already support long paths. This raw
            // Win32 call must use the extended local path form as well. Convert
            // only after the ordinary-path reparse and parent ACL checks above.
            var handle=CreateFile(@"\\?\"+Path.GetFullPath(path),0x40000000,0,ref attributes,1,128,0);
            if(handle.IsInvalid){int error=Marshal.GetLastWin32Error();handle.Dispose();throw new Win32Exception(error);}
            try{return new FileStream(handle,FileAccess.Write);}catch{handle.Dispose();throw;}
        }
        finally{pinned.Free();}
    }
    internal void AllowServiceRead(string path)
    {
        Check(path);var security=new FileInfo(path).GetAccessControl(AccessControlSections.Owner|AccessControlSections.Access);
        security.AddAccessRule(new(new SecurityIdentifier(LocalServiceSid),FileSystemRights.ReadAndExecute,AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);Check(path);
    }
    internal void AllowOwnerParentInspection(string user) => AllowOwnerRead(Path.GetDirectoryName(Root)!, user,
        FileSystemRights.ReadPermissions | FileSystemRights.ReadAttributes | FileSystemRights.Traverse);

    internal void AllowOwnerRead(string path, string user) => AllowOwnerRead(path, user, FileSystemRights.ReadAndExecute);

    private void AllowOwnerRead(string path, string user, FileSystemRights rights)
    {
        Check(path);
        var rule = new FileSystemAccessRule(new SecurityIdentifier(user), rights, AccessControlType.Allow);
        if (Directory.Exists(path))
        {
            var directory = new DirectoryInfo(path);
            var security = directory.GetAccessControl(AccessControlSections.Access);
            security.AddAccessRule(rule);
            directory.SetAccessControl(security);
        }
        else
        {
            var file = new FileInfo(path);
            var security = file.GetAccessControl(AccessControlSections.Access);
            security.AddAccessRule(rule);
            file.SetAccessControl(security);
        }
        Check(path);
    }

    internal IEnumerable<string> Tree(string directory,bool directories=false)
    {
        var pending=new Stack<string>();pending.Push(directory);int count=0;
        while(pending.TryPop(out var current))
            foreach(string path in Directory.EnumerateFileSystemEntries(current))
            {
                if(++count>20000)throw new InvalidDataException("Deployment tree entry cap exceeded");Check(path);
                if(Directory.Exists(path)){pending.Push(path);if(directories)yield return path;}else if(!directories)yield return path;
            }
    }
    internal string ReleasePath(string id)
    {if(!System.Text.RegularExpressions.Regex.IsMatch(id,"^app-[a-f0-9]{32}$",System.Text.RegularExpressions.RegexOptions.CultureInvariant))throw new InvalidDataException("Invalid managed release");string path=Path.Combine(Root,id);NoReparse(path);return path;}
    internal ServiceInstallState? ReadState()
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(Root); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        if ((attributes & FileAttributes.Directory) == 0) throw new SecurityException("Machine deployment root is not a directory");
        CheckBoundary();Check(Root);string path=Path.Combine(Root,"broker-install.json");Check(path);
        var state=JsonSerializer.Deserialize<ServiceInstallState>(ReadMetadata(path))??throw new InvalidDataException("Deployment state missing");
        if(state.Format!=1||LocalAgentPipe.CanonicalUser(state.Owner)!=state.Owner||state.Releases is not {Length:>0 and <=4}||state.Releases.Select(item=>item.Id).Distinct(StringComparer.Ordinal).Count()!=state.Releases.Length||!state.Releases.Any(item=>item.Id==state.Current))throw new InvalidDataException("Invalid deployment state");
        if ((state.LockedConsoleDevice is null) != (state.LockedConsoleTlsPin is null) ||
            state.LockedConsoleDevice is not null && (!state.LockedConsoleEnabled ||
                !ValidFingerprint(state.LockedConsoleDevice) || !ValidFingerprint(state.LockedConsoleTlsPin)))
            throw new InvalidDataException("Invalid locked console device or TLS pin");
        if (state.Boot is { } boot && (!boot.Valid || !state.LockedConsoleEnabled ||
            boot.Device != state.LockedConsoleDevice || boot.Pin != state.LockedConsoleTlsPin))
            throw new InvalidDataException("Invalid boot authorization");
        foreach(var release in state.Releases)
        {
            _=ReleasePath(release.Id);if(release.Files is not {Length:>0 and <=10000}||string.IsNullOrWhiteSpace(release.Version)||release.Version.Length>128)throw new InvalidDataException("Invalid release state");
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);long bytes=0;
            foreach(var entry in release.Files){ValidateEntry(entry);_=Member(ReleasePath(release.Id),entry.Path);if(!names.Add(entry.Path)||(bytes+=entry.Bytes)>8L*1024*1024*1024)throw new InvalidDataException("Duplicate/oversized release state");}
        }
        return state;
    }
    internal static bool ValidFingerprint(string? value) =>
        value is { Length: 64 } && value.All(character => char.IsAsciiDigit(character) || character is >= 'A' and <= 'F');
    internal void WriteState(ServiceInstallState state)
    {
        Check(Root);string target=Path.Combine(Root,"broker-install.json"),temporary=Path.Combine(Root,"state-"+Guid.NewGuid().ToString("N")+".tmp");NoReparse(target);
        try
        {
            using (var file = CreatePrivateFile(temporary)) { JsonSerializer.Serialize(file, state); file.Flush(true); }
            AllowServiceRead(temporary);
            bool workerPresent = state.Releases.Any(release => release.Files.Any(entry => ServicePayload.IsWorkerFile(entry.Path)));
            if (workerPresent) AllowOwnerRead(temporary, state.Owner);
            if (File.Exists(target))
            {
                Check(target);
                File.Replace(temporary, target, null);
                if (workerPresent) AllowOwnerRead(target, state.Owner);
            }
            else File.Move(temporary, target);
        }
        finally{if(File.Exists(temporary)){Check(temporary);File.Delete(temporary);}}
    }
    private string BootFile(Guid id) => Member(Root, $"signin-{id:N}.bin");

    internal void WriteBootSecret(Guid id, byte[] envelope)
    {
        if (envelope.Length is <= 0 or > 16384) throw new InvalidDataException();
        using var file = CreatePrivateFile(BootFile(id));
        file.Write(envelope);
        file.Flush(true);
    }

    internal byte[] ReadBootSecret(Guid id)
    {
        var path = BootFile(id);
        Check(path);
        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        foreach (FileSystemAccessRule ace in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (ace.AccessControlType == AccessControlType.Allow && !_trusted.Contains(ace.IdentityReference.Value))
                throw new SecurityException("Sign-in credentials must be private");
        return File.ReadAllBytes(path);
    }

    internal void RemoveBootSecret(BootAccess? access)
    {
        if (access is null) return;
        var path = BootFile(access.Id);
        if (!File.Exists(path)) return;
        Check(path);
        File.Delete(path);
    }

    internal bool RemoveRelease(ServiceRelease release)
    {
        string directory=ReleasePath(release.Id);if(!Directory.Exists(directory))return true;Check(directory);
        var ownedDirectories=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var entry in release.Files)
        {
            string path=Member(directory,entry.Path);
            for(string? parent=Path.GetDirectoryName(path);parent is not null&&Child(parent,directory);parent=Path.GetDirectoryName(parent))ownedDirectories.Add(parent);
            if(File.Exists(path)){Check(path);if(Matches(path,entry))try{File.Delete(path);}catch(Exception error)when(error is IOException or UnauthorizedAccessException){/* Retain locked/read-only owned content. */}}
        }
        foreach(string path in ownedDirectories.OrderByDescending(item=>item.Length))if(Directory.Exists(path)){Check(path);if(!Directory.EnumerateFileSystemEntries(path).Any())Directory.Delete(path);}
        if(!Directory.EnumerateFileSystemEntries(directory).Any())Directory.Delete(directory);
        return !Directory.Exists(directory);
    }
    internal void ValidateRelease(ServiceRelease release,bool hashes)
    {
        string directory=ReleasePath(release.Id);Check(directory);var actual=Tree(directory).ToArray();
        if(hashes&&actual.Length!=release.Files.Length)throw new InvalidDataException("Unlisted or missing service deployment files");
        foreach(var entry in release.Files){string path=Member(directory,entry.Path);Check(path);if(hashes&&!Matches(path,entry))throw new InvalidDataException("Installed service hash mismatch");}
    }
}

public enum AdminWorkerDeployment { Verified, RepairRequired, AccessDenied }

public static class ServiceDeploymentTrust
{
    public static AdminWorkerDeployment InspectElevatedInput(string owner)
    {
        try
        {
            _ = ResolveElevatedInput(owner);
            return AdminWorkerDeployment.Verified;
        }
        catch (UnauthorizedAccessException) { return AdminWorkerDeployment.AccessDenied; }
        catch (Exception error) when (error is IOException or SecurityException or InvalidDataException)
        { return AdminWorkerDeployment.RepairRequired; }
    }

    public static string ResolveElevatedInput(string owner) =>
        ResolveElevatedInput(new ServiceFilePolicy(ServiceFilePolicy.MachineRoot), owner);

    public static BootAccess? ReadAccess(string owner) =>
        new ServiceFilePolicy(ServiceFilePolicy.MachineRoot).ReadState() is
            { Ready: true, PendingDelete: false } state && state.Owner == owner ? state.Boot : null;

    public static bool SignInEnabled(string owner, bool existingLogon) =>
        ReadAccess(owner) is { SignIn: true } access && (!existingLogon || access.LockScreen) && access.HasActiveDevice();

    public static bool IsLockedConsoleAccessEnabled(string owner) =>
        IsLockedConsoleAccessEnabled(new ServiceFilePolicy(ServiceFilePolicy.MachineRoot), owner);

    internal static bool IsLockedConsoleAccessEnabled(ServiceFilePolicy files, string owner) =>
        files.ReadState() is { Ready: true, PendingDelete: false, LockedConsoleEnabled: true } state &&
        state.Owner == LocalAgentPipe.CanonicalUser(owner) && (state.Boot is null || state.Boot.LockScreen && state.Boot.HasActiveDevice());

    internal static bool ApprovedLockedConsoleDevice(ServiceFilePolicy files, string owner, string fingerprint, string tlsPin) =>
        files.ReadState() is { Ready: true, PendingDelete: false, LockedConsoleEnabled: true } state &&
        state.Owner == owner && state.LockedConsoleTlsPin == tlsPin &&
        (state.Boot is { } access ? access.LockScreen && access.Allows(fingerprint) : state.LockedConsoleDevice == fingerprint);

    internal static bool ApprovedSignInHandoff(ServiceFilePolicy files, string owner, string device, string pin, Guid grant) =>
        files.ReadState() is { Ready: true, PendingDelete: false, LockedConsoleEnabled: true, Boot: { Valid: true } boot } state &&
        state.Owner == owner && boot.Id == grant && boot.Reconnect && boot.Allows(device) && boot.Pin == pin &&
        state.LockedConsoleTlsPin == pin;

    public static bool ApprovedSignInHandoff(string owner, string device, string pin, Guid grant) =>
        ApprovedSignInHandoff(new ServiceFilePolicy(ServiceFilePolicy.MachineRoot), owner, device, pin, grant);

    public static bool ApprovedLockedConsoleDevice(string owner, string fingerprint, string tlsPin) =>
        ApprovedLockedConsoleDevice(new ServiceFilePolicy(ServiceFilePolicy.MachineRoot), owner, fingerprint, tlsPin);

    internal static string ResolveElevatedInput(ServiceFilePolicy files, string owner)
    {
        var state = files.ReadState() ?? throw new SecurityException("Machine deployment missing");
        if (!state.Ready || state.PendingDelete || state.Owner != LocalAgentPipe.CanonicalUser(owner))
            throw new SecurityException("Administrator input deployment is inactive or belongs to another owner");

        var release = state.Releases.Single(item => item.Id == state.Current);
        var registered = release.Files.Where(entry => ServicePayload.IsWorkerFile(entry.Path)).ToArray();
        if (registered.Length == 0)
            throw new SecurityException("Administrator input worker is not registered in the active release");
        string directory = files.ReleasePath(release.Id);
        files.Check(directory);
        string workerDirectory = ServiceFilePolicy.Member(directory, "ElevatedInput");
        files.Check(workerDirectory);
        if (files.Tree(workerDirectory).Count() != registered.Length)
            throw new SecurityException("Administrator input worker installation is incomplete");
        foreach (var entry in registered)
        {
            string path = ServiceFilePolicy.Member(directory, entry.Path);
            files.Check(path);
            if (!ServiceFilePolicy.Matches(path, entry)) throw new SecurityException("Administrator input worker hash mismatch");
        }
        string executable = ServiceFilePolicy.Member(workerDirectory, "RelaxDesk.ElevatedInput.exe");
        files.Check(executable);
        return executable;
    }

    public static void RequireRuntime(string directory,string owner)=>RequireRuntime(new ServiceFilePolicy(ServiceFilePolicy.MachineRoot),directory,owner);
    internal static void RequireRuntime(ServiceFilePolicy files,string directory,string owner)
    {
        string binaryDirectory=ServiceFilePolicy.FullPath(directory);
        if(!string.Equals(Path.GetDirectoryName(binaryDirectory),files.Root,StringComparison.OrdinalIgnoreCase))throw new SecurityException("Service requires its protected machine deployment");
        files.Check(Path.GetDirectoryName(files.Root)!);var state=files.ReadState()??throw new SecurityException("Service installation state missing");
        if(!state.Ready||state.PendingDelete||state.Owner!=owner||!files.ReleasePath(state.Current).Equals(binaryDirectory,StringComparison.OrdinalIgnoreCase))throw new SecurityException("Service deployment is inactive or mismatched");
        files.ValidateRelease(state.Releases.Single(item=>item.Id==state.Current),true);
    }
}
