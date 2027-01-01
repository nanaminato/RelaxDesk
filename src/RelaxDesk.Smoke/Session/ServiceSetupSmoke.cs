using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Session.Deployment;
using RelaxDesk.Smoke.Support;

namespace RelaxDesk.Smoke.Session;

internal static class ServiceSetupSmoke
{
    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafeFileHandle OpenDirectory(string path,uint access,uint share,nint security,uint disposition,uint flags,nint template);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool DeviceIoControl(SafeFileHandle file,uint code,byte[] input,uint length,nint output,uint bytes,out uint returned,nint overlapped);
    internal static void Junction(string path,string target)
    {
        Directory.CreateDirectory(path);using var handle=OpenDirectory(@"\\?\"+Path.GetFullPath(path),0x40000000,0,0,3,0x02200000,0);
        if(handle.IsInvalid)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),"Fixture junction directory unavailable");
        byte[] substitute=Encoding.Unicode.GetBytes(@"\??\"+Path.GetFullPath(target)),printable=Encoding.Unicode.GetBytes(Path.GetFullPath(target));
        byte[] buffer=new byte[16+substitute.Length+2+printable.Length+2];BinaryPrimitives.WriteUInt32LittleEndian(buffer,0xA0000003);BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4),checked((ushort)(buffer.Length-8)));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10),checked((ushort)substitute.Length));BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12),checked((ushort)(substitute.Length+2)));BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14),checked((ushort)printable.Length));
        substitute.CopyTo(buffer,16);printable.CopyTo(buffer,16+substitute.Length+2);
        if(!DeviceIoControl(handle,0x900A4,buffer,(uint)buffer.Length,0,0,out _,0))throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),"Fixture junction unavailable");
    }

    private sealed class FakeServices:IServiceRegistrationStore
    {
        internal ServiceRegistration? Current;
        internal int Writes,Stops,Starts,Creates;
        internal bool HoldDeletion,FailNextStart;
        public ServiceRegistration? Read()=>Current;
        public void Create(string command,string owner){if(Current is not null)throw new IOException("Collision");Creates++;Writes++;Current=new(command,@"NT AUTHORITY\LocalService",16,3,1,BrokerServiceSecurity.Descriptor(owner));}
        private void Expected(ServiceRegistration expected){if(Current is null||Current.Command!=expected.Command||Current.Startup!=expected.Startup)throw new SecurityException("Concurrent fixture modification");}
        public void Configure(ServiceRegistration expected,string command,uint startup){Expected(expected);Writes++;Current=Current! with{Command=command,Startup=startup};}
        public async Task Stop(ServiceRegistration expected,CancellationToken ct){await Task.Yield();Expected(expected);ct.ThrowIfCancellationRequested();Writes++;Stops++;Current=Current! with{State=1};}
        public async Task Start(ServiceRegistration expected,CancellationToken ct){await Task.Yield();Expected(expected);ct.ThrowIfCancellationRequested();Writes++;Starts++;if(FailNextStart){FailNextStart=false;throw new IOException("Injected startup failure");}Current=Current! with{State=4};}
        public void Delete(ServiceRegistration expected){Expected(expected);Writes++;Current=Current! with{PendingDelete=true,State=1};}
        public async Task<bool> WaitDeleted(CancellationToken ct){await Task.Yield();ct.ThrowIfCancellationRequested();if(HoldDeletion)return false;Current=null;return true;}
    }

    private sealed class InputTaskFixture : IAdminInputTaskRegistration
    {
        public HashSet<string> Registered { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Register(string executable, string owner)
        {
            if (!File.Exists(executable) || !Registered.Add(executable)) throw new IOException("Invalid fixture task registration");
        }

        public void Remove(string executable, string owner) => Registered.Remove(executable);
    }

    internal static async Task Run(string application,string output)
    {
        string parent=ServiceFilePolicy.FullPath(output);if(!parent.Contains("\\build\\",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Setup fixture must be in workspace build directory");
        // Exercise native file creation beyond MAX_PATH even in short source
        // build folders, not only when a user extracts a deeply nested bundle.
        string fixture=Path.Combine(parent,"long-path-"+new string('p',120),"machine-setup-"+Guid.NewGuid().ToString("N"));
        using var identity=WindowsIdentity.GetCurrent();string own=identity.User!.Value;
        var acl=new DirectorySecurity();acl.SetOwner(identity.User);acl.SetAccessRuleProtection(true,false);
        foreach(string sid in new[]{own,ServiceFilePolicy.SystemSid,ServiceFilePolicy.AdminsSid})acl.AddAccessRule(new(new SecurityIdentifier(sid),FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        Directory.CreateDirectory(parent);new DirectoryInfo(fixture).Create(acl);
        int count=0;void Check(bool good,[System.Runtime.CompilerServices.CallerLineNumber]int line=0){if(!good)throw new IOException($"Machine setup contract {count+1} failed at line {line}");count++;}
        const string taskStart = "<Task xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Principals><Principal>";
        const string taskEnd = "</Principal></Principals></Task>";
        string userId = $"<UserId>{own}</UserId>";
        Check(AdminInputTask.HasRegisteredOwner(taskStart + userId + taskEnd, own));
        Check(!AdminInputTask.HasRegisteredOwner(taskStart + "<UserId>S-1-5-18</UserId>" + taskEnd, own));
        Check(!AdminInputTask.HasRegisteredOwner(taskStart + userId + "<GroupId>S-1-5-32-544</GroupId>" + taskEnd, own));
        Check(!AdminInputTask.HasRegisteredOwner(taskStart + userId + userId + taskEnd, own));
        string taskAcl = $"O:BAG:BAD:PAI(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;{own})";
        Check(AdminInputTask.HasExpectedPermissions(taskAcl, own));
        Check(AdminInputTask.HasExpectedPermissions($"O:BAG:BAD:P(A;;GRGX;;;{own})(A;;GA;;;BA)(A;;FA;;;SY)", own));
        Check(!AdminInputTask.HasExpectedPermissions(taskAcl.Replace("(A;;FA;;;SY)", "(A;ID;FA;;;SY)"), own));
        Check(!AdminInputTask.HasExpectedPermissions(taskAcl.Replace("(A;;FA;;;SY)", "(A;;FA;;;BA)"), own));
        Check(!AdminInputTask.HasExpectedPermissions(taskAcl.Replace("O:BA", "O:SY"), own));
        Check(!AdminInputTask.HasExpectedPermissions(taskAcl.Replace("D:PAI", "D:AI"), own));
        Check(!AdminInputTask.HasExpectedPermissions(taskAcl.Replace("0x1200a9", "FA"), own));
        Check(!AdminInputTask.HasExpectedPermissions(taskAcl + "(A;;GR;;;WD)", own));
        async Task Reject(Func<Task> action,[System.Runtime.CompilerServices.CallerLineNumber]int line=0){bool rejected=false;try{await action();}catch(Exception error)when(error is IOException or InvalidDataException or SecurityException or UnauthorizedAccessException or ArgumentException or JsonException){rejected=true;}Check(rejected,line);}
        void RejectPolicy(Action action,[System.Runtime.CompilerServices.CallerLineNumber]int line=0){bool rejected=false;try{action();}catch(Exception error)when(error is SecurityException or InvalidDataException){rejected=true;}Check(rejected,line);}
        string serviceFolder=Path.GetDirectoryName(Path.GetFullPath(application))!;
        string Payload(string name,string version)
        {
            string source=Path.Combine(fixture,name);Directory.CreateDirectory(Path.Combine(source,"Service"));Directory.CreateDirectory(Path.Combine(source,"ThirdParty"));
            foreach(string file in new[]{"RelaxDesk.Service.exe","RelaxDesk.Service.dll","RelaxDesk.Service.deps.json","RelaxDesk.Service.runtimeconfig.json","RelaxDesk.Session.dll","RelaxDesk.Core.dll"})File.Copy(Path.Combine(serviceFolder,file),Path.Combine(source,"Service",file));
            // Runtime components are inert IO fixtures, never executed by the simulated SCM.
            foreach(string file in new[]{"coreclr.dll","hostfxr.dll","hostpolicy.dll","System.Private.CoreLib.dll"})File.WriteAllText(Path.Combine(source,"Service",file),"generated runtime stand-in "+file);
            File.WriteAllText(Path.Combine(source,"Service","RelaxDesk.Service.runtimeconfig.json"),JsonSerializer.Serialize(new{runtimeOptions=new{tfm="net11.0",includedFrameworks=new[]{new{name="Microsoft.NETCore.App",version="11.0.0"}}}}));
            File.WriteAllText(Path.Combine(source,"ThirdParty","NOTICE.txt"),"generated notice fixture");
            File.WriteAllText(Path.Combine(source,"package.json"),JsonSerializer.Serialize(new{format=1,version,rid="win-x64",self_contained=true}));
            Manifest(source);return source;
        }
        void Manifest(string source)
        {
            var entries=Directory.EnumerateFiles(source,"*",SearchOption.AllDirectories).Where(file=>Path.GetFileName(file)!="SHA256SUMS.json").Select(file=>new{path=Path.GetRelativePath(source,file).Replace('\\','/'),sha256=ServiceFilePolicy.Hash(file),bytes=new FileInfo(file).Length}).ToArray();
            File.WriteAllText(Path.Combine(source,"SHA256SUMS.json"),JsonSerializer.Serialize(entries));
        }
        string first=Payload("source-one","0.6.0-contract.1"),second=Payload("source-two","0.6.0-contract.2");
        string workerSource = Path.Combine(second, "ElevatedInput");
        Directory.CreateDirectory(workerSource);
        foreach (string member in new[] { "RelaxDesk.ElevatedInput.exe", "RelaxDesk.ElevatedInput.dll",
                     "RelaxDesk.ElevatedInput.runtimeconfig.json", "RelaxDesk.ElevatedInput.deps.json",
                     "RelaxDesk.Core.dll", "RelaxDesk.Session.dll", "RelaxDesk.Windows.dll",
                     "coreclr.dll", "hostfxr.dll", "hostpolicy.dll", "System.Private.CoreLib.dll" })
            File.WriteAllText(Path.Combine(workerSource, member), "inert worker fixture " + member);
        Manifest(second);
        var files=new ServiceFilePolicy(Path.Combine(fixture,"broker 中文 & (Service)"),true);var services=new FakeServices();string fault="";
        var parentReader = new SecurityIdentifier("S-1-5-21-1-2-3-99999");
        files.AllowOwnerParentInspection(parentReader.Value);
        var parentRule = new DirectoryInfo(fixture).GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(true, false, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
            .Single(rule => rule.IdentityReference.Equals(parentReader));
        Check(parentRule.AccessControlType == AccessControlType.Allow && parentRule.InheritanceFlags == InheritanceFlags.None &&
              parentRule.FileSystemRights == (FileSystemRights.ReadPermissions | FileSystemRights.ReadAttributes |
                                              FileSystemRights.Traverse | FileSystemRights.Synchronize));
        var inputTasks = new InputTaskFixture();
        var setup=new ServiceSetupTransaction(files,services,()=>true,point=>{if(point==fault)throw new IOException("Injected "+point);},inputTasks);
        var plan=await setup.Install(first,own,null,false,true,CancellationToken.None);
        await Reject(() => setup.UpdateExisting(second, own, CancellationToken.None));
        Check(!plan.Changed&&plan.Startup==3&&!plan.Running&&!Directory.Exists(files.Root)&&services.Writes==0);
        await Reject(async()=>await new ServiceSetupTransaction(files,services,()=>false).Install(first,own,null,false,false,CancellationToken.None));Check(services.Writes==0&&!Directory.Exists(files.Root));
        RejectPolicy(()=>ServiceDeploymentTrust.RequireRuntime(fixture,own));
        var allowed=BrokerServiceSecurity.Descriptor(own);BrokerServiceSecurity.Validate(allowed,own);Check(true);
        Check(MachineServiceSetup.ValidatePackage(first)=="0.6.0-contract.1");
        Check(!MachineServiceSetup.Inspect(own,null).Installed);
        string queryCommand="\""+Path.Combine(ServiceFilePolicy.MachineRoot,"app-"+new string('a',32),"RelaxDesk.Service.exe")+"\" --service --owner-sid "+own;
        var queryRegistration=new ServiceRegistration(queryCommand,@"NT AUTHORITY\LocalService",16,3,4,allowed);
        var queried=MachineServiceSetup.Inspect(own,queryRegistration);Check(queried.Installed&&queried.State==4&&queried.Startup==3&&!queried.PendingDelete);
        Check(MachineServiceSetup.Inspect(own,queryRegistration with{State=1,Startup=2}).Startup==2);
        Check(MachineServiceSetup.Inspect(own,queryRegistration with{Account="LocalSystem"}).Installed);
        Check(MachineServiceSetup.Inspect(own,queryRegistration with{Account=@"NT AUTHORITY\SYSTEM"}).Installed);
        Check(MachineServiceSetup.Inspect(own,queryRegistration with{PendingDelete=true}).PendingDelete);
        foreach(var invalidQuery in new[]{queryRegistration with{Command=queryCommand+" --extra"},queryRegistration with{Command=queryCommand.Replace("app-","other-")},queryRegistration with{Account=@"NT AUTHORITY\NetworkService"},queryRegistration with{Type=32},queryRegistration with{Startup=4}})
            RejectPolicy(()=>MachineServiceSetup.Inspect(own,invalidQuery));
        RejectPolicy(()=>MachineServiceSetup.Inspect("S-1-5-21-1-2-3-99999",queryRegistration));
        RejectPolicy(()=>BrokerServiceSecurity.Validate(new($"O:BAG:BAD:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x00020025;;;{own})"),own));
        RejectPolicy(()=>BrokerServiceSecurity.Validate(new($"O:{own}G:BAD:P(A;;GA;;;SY)(A;;GA;;;BA)"),own));
        var production=new ServiceFilePolicy(ServiceFilePolicy.MachineRoot);
        var unsafeFile=new FileSecurity();unsafeFile.SetOwner(identity.User);unsafeFile.SetAccessRuleProtection(true,false);unsafeFile.AddAccessRule(new(identity.User,FileSystemRights.FullControl,AccessControlType.Allow));
        RejectPolicy(()=>production.ValidateSecurity(unsafeFile));
        var unsafeRead=new FileSecurity();unsafeRead.SetOwner(new SecurityIdentifier(ServiceFilePolicy.AdminsSid));unsafeRead.SetAccessRuleProtection(true,false);unsafeRead.AddAccessRule(new(new SecurityIdentifier(ServiceFilePolicy.LocalServiceSid),FileSystemRights.FullControl,AccessControlType.Allow));RejectPolicy(()=>production.ValidateSecurity(unsafeRead));
        var safeRead=new FileSecurity();safeRead.SetOwner(new SecurityIdentifier(ServiceFilePolicy.AdminsSid));safeRead.SetAccessRuleProtection(true,false);safeRead.AddAccessRule(new(new SecurityIdentifier(ServiceFilePolicy.LocalServiceSid),FileSystemRights.ReadAndExecute,AccessControlType.Allow));production.ValidateSecurity(safeRead);Check(true);
        var nullDacl=new FileSecurity();nullDacl.SetSecurityDescriptorSddlForm("O:BAG:BAD:NO_ACCESS_CONTROL");RejectPolicy(()=>production.ValidateSecurity(nullDacl));
        var genericWrite=new FileSecurity();genericWrite.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;;GW;;;BU)");RejectPolicy(()=>production.ValidateSecurity(genericWrite));
        foreach(string failure in new[]{"mid-copy","after-copy","after-state","after-configure","after-commit"})
        {
            fault=failure;await Reject(async()=>await setup.Install(first,own,null,false,false,CancellationToken.None));
            Check(services.Current is null&&!Directory.Exists(files.Root));
        }
        fault="";var installed=await setup.Install(first,own,true,true,false,CancellationToken.None);
        Check(installed.Changed&&installed.Startup==2&&installed.Running&&services.Current?.State==4&&services.Current.Startup==2);
        var initial=files.ReadState()!;files.ValidateRelease(initial.Releases.Single(),true);Check(true);
        Check(files.ReleasePath(initial.Current).Length>260);
        ServiceDeploymentTrust.RequireRuntime(files,files.ReleasePath(initial.Current),own);Check(true);
        RejectPolicy(() => ServiceDeploymentTrust.ResolveElevatedInput(files, own));
        RejectPolicy(()=>ServiceDeploymentTrust.RequireRuntime(files,files.ReleasePath(initial.Current),"S-1-5-21-1-2-3-99999"));
        files.WriteState(initial with{Ready=false});RejectPolicy(()=>ServiceDeploymentTrust.RequireRuntime(files,files.ReleasePath(initial.Current),own));files.WriteState(initial);
        string initialCommand=services.Current!.Command;Check(initialCommand.StartsWith('"')&&initialCommand.EndsWith("--owner-sid "+own,StringComparison.Ordinal));
        Check(initialCommand.Contains(" 中文 & (Service)",StringComparison.Ordinal));
        foreach(string failure in new[]{"mid-copy","after-copy","after-state","after-stop","after-configure","after-commit","after-input-task"})
        {
            int stops=services.Stops,starts=services.Starts;fault=failure;
            await Reject(async()=>await setup.Install(second,own,null,false,false,CancellationToken.None));
            Check(services.Current?.Command==initialCommand&&services.Current.State==4&&files.ReadState()!.Current==initial.Current);
            RejectPolicy(() => ServiceDeploymentTrust.ResolveElevatedInput(files, own));
            Check(inputTasks.Registered.Count == 0);
            Check(Directory.EnumerateDirectories(files.Root).Count()==1);
            if(failure is "mid-copy" or "after-copy" or "after-state")Check(services.Stops==stops&&services.Starts==starts);
        }
        fault="";services.FailNextStart=true;await Reject(async()=>await setup.Install(second,own,null,true,false,CancellationToken.None));
        Check(services.Current?.Command==initialCommand&&services.Current.State==4&&files.ReadState()!.Current==initial.Current);
        int before=services.Writes;
        await Reject(async()=>await setup.Install(second,"S-1-5-21-1-2-3-99999",null,false,false,CancellationToken.None));Check(services.Writes==before);
        var owned=services.Current!;services.Current=owned with{Account=@"NT AUTHORITY\NetworkService"};await Reject(async()=>await setup.Uninstall(own,false,CancellationToken.None));Check(services.Writes==before);services.Current=owned;
        var updated=await setup.Install(second,own,null,false,false,CancellationToken.None);Check(updated.Startup==2&&updated.Running&&files.ReadState()!.Current!=initial.Current&&!Directory.Exists(files.ReleasePath(initial.Current)));
        string protectedWorker = ServiceDeploymentTrust.ResolveElevatedInput(files, own);
        Check(inputTasks.Registered.SetEquals([protectedWorker]));
        Check(protectedWorker == Path.Combine(files.ReleasePath(files.ReadState()!.Current), "ElevatedInput", "RelaxDesk.ElevatedInput.exe"));
        RejectPolicy(() => ServiceDeploymentTrust.ResolveElevatedInput(files, "S-1-5-21-1-2-3-99999"));
        string extraWorker = Path.Combine(Path.GetDirectoryName(protectedWorker)!, "unlisted.dll");
        using (var extra = files.CreatePrivateFile(extraWorker)) extra.WriteByte(1);
        RejectPolicy(() => ServiceDeploymentTrust.ResolveElevatedInput(files, own));
        File.Delete(extraWorker);
        Check(ServiceDeploymentTrust.ResolveElevatedInput(files, own) == protectedWorker);
        Check(!ServiceDeploymentTrust.IsLockedConsoleAccessEnabled(files, own));
        RejectPolicy(() => setup.SetLockedConsoleAccess(own, true, new string('A', 64), new string('B', 64)));
        services.Current = services.Current! with { Account = "LocalSystem" };
        var ordinarySetup = new ServiceSetupTransaction(files, services, () => false);
        await Reject(() => { ordinarySetup.SetLockedConsoleAccess(own, true); return Task.CompletedTask; });
        string device = new('A', 64), tlsPin = new('B', 64);
        RejectPolicy(() => setup.SetLockedConsoleAccess(parentReader.Value, true, device, tlsPin));
        setup.SetLockedConsoleAccess(own, true, device, tlsPin);
        Check(ServiceDeploymentTrust.IsLockedConsoleAccessEnabled(files, own));
        Check(!ServiceDeploymentTrust.IsLockedConsoleAccessEnabled(files, parentReader.Value));
        Check(ServiceDeploymentTrust.ApprovedLockedConsoleDevice(files, own, device, tlsPin));
        Check(!ServiceDeploymentTrust.ApprovedLockedConsoleDevice(files, own, tlsPin, device));
        Check(!ServiceDeploymentTrust.ApprovedLockedConsoleDevice(files, parentReader.Value, device, tlsPin));
        var boot = new BootAccess(Guid.NewGuid(), "auto", 48200, device, tlsPin);
        byte[] secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var envelope = SystemEnvelope.Protect(secret);
        Check(!envelope.SequenceEqual(secret) && SystemEnvelope.Open(envelope).SequenceEqual(secret));
        Check(files.ReadState()!.Boot is null);
        RejectPolicy(() => setup.SetLockedConsoleAccess(own, true, device, tlsPin, boot with { Port = 0 }, envelope));
        RejectPolicy(() => setup.SetLockedConsoleAccess(own, true, device, tlsPin, boot with { Device = tlsPin }, envelope));
        services.Current = services.Current! with { Startup = 3 };
        RejectPolicy(() => setup.SetLockedConsoleAccess(own, true, device, tlsPin, boot, envelope));
        services.Current = services.Current! with { Startup = 2 };
        setup.SetLockedConsoleAccess(own, true, device, tlsPin, boot, envelope);
        Check(ServiceDeploymentTrust.ApprovedSignInHandoff(files, own, device, tlsPin, boot.Id));
        Check(!ServiceDeploymentTrust.ApprovedSignInHandoff(files, parentReader.Value, device, tlsPin, boot.Id));
        Check(!ServiceDeploymentTrust.ApprovedSignInHandoff(files, own, device, tlsPin, Guid.NewGuid()));
        Check(!ServiceDeploymentTrust.ApprovedSignInHandoff(files, own, tlsPin, tlsPin, boot.Id));
        Check(!ServiceDeploymentTrust.ApprovedSignInHandoff(files, own, device, device, boot.Id));
        Check(files.ReadState()!.Boot == boot && files.ReadBootSecret(boot.Id).SequenceEqual(envelope));
        Check(!File.ReadAllText(Path.Combine(files.Root, "broker-install.json")).Contains(Convert.ToBase64String(envelope)));
        string otherDevice = new('C', 64), expired = new('D', 64);
        var group = boot with { Id = Guid.NewGuid(), Devices = [new(device), new(otherDevice, DateTimeOffset.UtcNow.AddDays(1)),
            new(expired, DateTimeOffset.UtcNow.AddDays(-1))] };
        Check(!(group with { Devices = [new(device), new(device)] }).Valid);
        Check(!(group with { Restore = false }).Valid);
        RejectPolicy(() => setup.SetLockedConsoleAccess(own, true, device, tlsPin, group, envelope, Guid.NewGuid()));
        setup.SetLockedConsoleAccess(own, true, device, tlsPin, group, envelope, boot.Id);
        string previousRelease = files.ReadState()!.Current;
        await Reject(() => setup.UpdateExisting(first, own, CancellationToken.None)); // no worker
        await Reject(() => setup.UpdateExisting(second, parentReader.Value, CancellationToken.None));
        services.FailNextStart = true;
        await Reject(() => setup.UpdateExisting(second, own, CancellationToken.None));
        Check(files.ReadState()!.Current == previousRelease && services.Current?.State == 4);
        Check(group.SamePolicy(files.ReadState()!.Boot) && files.ReadBootSecret(group.Id).SequenceEqual(envelope));
        var upgrade = await setup.UpdateExisting(second, own, CancellationToken.None);
        Check(upgrade.Running && upgrade.Startup == 2 && files.ReadState()!.Current != previousRelease);
        Check(files.ReadState()!.Boot?.Id == group.Id && files.ReadBootSecret(group.Id).SequenceEqual(envelope));
        Check(inputTasks.Registered.SetEquals([ServiceDeploymentTrust.ResolveElevatedInput(files, own)]));
        Check(group.SamePolicy(files.ReadState()!.Boot));
        Check(ServiceDeploymentTrust.ApprovedSignInHandoff(files, own, otherDevice, tlsPin, group.Id));
        Check(!ServiceDeploymentTrust.ApprovedSignInHandoff(files, own, expired, tlsPin, group.Id));
        Check(ServiceDeploymentTrust.ApprovedLockedConsoleDevice(files, own, otherDevice, tlsPin));
        Check(!ServiceDeploymentTrust.ApprovedLockedConsoleDevice(files, own, expired, tlsPin));
        string desktopOnly = new('E', 64);
        Check(!ServiceDeploymentTrust.ApprovedLockedConsoleDevice(files, own, desktopOnly, tlsPin));
        Check(!ServiceDeploymentTrust.ApprovedSignInHandoff(files, own, desktopOnly, tlsPin, group.Id));
        Check(!ServiceDeploymentTrust.ApprovedSignInHandoff(files, own, device, tlsPin, boot.Id));
        var reduced = group with { Id = Guid.NewGuid(), Devices = [new(device)], LockScreen = false };
        setup.SetLockedConsoleAccess(own, true, device, tlsPin, reduced, envelope, group.Id);
        Check(!ServiceDeploymentTrust.ApprovedSignInHandoff(files, own, otherDevice, tlsPin, reduced.Id));
        Check(ServiceDeploymentTrust.ApprovedSignInHandoff(files, own, device, tlsPin, reduced.Id));
        Check(!ServiceDeploymentTrust.ApprovedLockedConsoleDevice(files, own, device, tlsPin));
        setup.SetLockedConsoleAccess(own, false);
        Check(!ServiceDeploymentTrust.ApprovedSignInHandoff(files, own, device, tlsPin, boot.Id));
        Check(files.ReadState()!.Boot is null && !Directory.EnumerateFiles(files.Root, "signin-*.bin").Any());
        Check(!ServiceDeploymentTrust.IsLockedConsoleAccessEnabled(files, own));
        Check(!ServiceDeploymentTrust.ApprovedLockedConsoleDevice(files, own, device, tlsPin));
        setup.SetLockedConsoleAccess(own, true, device, tlsPin);
        var manual=await setup.Install(first,own,false,false,false,CancellationToken.None);Check(manual.Startup==3&&services.Current?.Startup==3&&manual.Running);
        Check(inputTasks.Registered.Count == 0);
        RejectPolicy(() => ServiceDeploymentTrust.ResolveElevatedInput(files, own));
        services.Current = services.Current! with { State = 1 };
        var stopped = await setup.UpdateExisting(second, own, CancellationToken.None);
        Check(!stopped.Running && stopped.Startup == 3 && services.Current?.State == 1);
        Check(!ServiceDeploymentTrust.IsLockedConsoleAccessEnabled(files, own));
        var removePlan=await setup.Uninstall(own,true,CancellationToken.None);Check(!removePlan.Changed&&Directory.Exists(files.Root)&&services.Current is not null);
        string junction=Path.Combine(files.ReleasePath(files.ReadState()!.Current),"unowned-junction");
        Junction(junction,first);
        try{before=services.Writes;await Reject(async()=>await setup.Uninstall(own,false,CancellationToken.None));Check(services.Writes==before&&services.Current is not null);}finally{Directory.Delete(junction);}
        services.HoldDeletion=true;var pending=await setup.Uninstall(own,false,CancellationToken.None);
        Check(pending.PendingDelete&&!pending.Changed&&Directory.Exists(files.Root)&&files.ReadState()!.PendingDelete);
        await Reject(async()=>await setup.Install(second,own,null,false,false,CancellationToken.None));
        services.HoldDeletion=false;
        services.Current=null; // SCM finished deleting after the setup process exited.
        before=services.Writes;
        try
        {
            await setup.Install(second,own,null,false,true,CancellationToken.None);
            Check(false);
        }
        catch (IOException error)
        {
            Check(error.Message.Contains("Windows service was deleted", StringComparison.OrdinalIgnoreCase) && services.Writes==before && files.ReadState()!.PendingDelete);
        }
        var removed=await setup.Uninstall(own,false,CancellationToken.None);Check(removed.Changed&&!removed.RetainedFiles&&!Directory.Exists(files.Root)&&services.Current is null);
        await setup.Install(first,own,null,false,false,CancellationToken.None);var retainedState=files.ReadState()!;string active=files.ReleasePath(retainedState.Current);
        string modified=Path.Combine(active,"ThirdParty","NOTICE.txt");File.WriteAllText(modified,"operator edit");string unknown=Path.Combine(active,"operator-empty-folder");Directory.CreateDirectory(unknown);
        RejectPolicy(()=>ServiceDeploymentTrust.RequireRuntime(files,active,own));
        var retained=await setup.Uninstall(own,false,CancellationToken.None);Check(retained.RetainedFiles&&File.ReadAllText(modified)=="operator edit"&&Directory.Exists(unknown)&&services.Current is null);
        File.WriteAllText(modified,"generated notice fixture");Directory.Delete(unknown);removed=await setup.Uninstall(own,false,CancellationToken.None);Check(!removed.RetainedFiles&&!Directory.Exists(files.Root));
        string bad=Payload("bad-source","0.6.0-bad");File.AppendAllText(Path.Combine(bad,"Service","RelaxDesk.Service.dll"),"tampered");
        await Reject(async()=>await setup.Install(bad,own,null,false,false,CancellationToken.None));Check(!Directory.Exists(files.Root));
        var escape=new[]{new{path="../outside",sha256=new string('A',64),bytes=0}};File.WriteAllText(Path.Combine(bad,"SHA256SUMS.json"),JsonSerializer.Serialize(escape));
        await Reject(async()=>await setup.Install(bad,own,null,false,false,CancellationToken.None));Check(services.Current is null);
        string shared=Payload("bad-runtime","0.6.0-bad-runtime");File.WriteAllText(Path.Combine(shared,"Service","RelaxDesk.Service.runtimeconfig.json"),"{\"runtimeOptions\":{\"framework\":{\"name\":\"Microsoft.NETCore.App\",\"version\":\"11.0.0\"}}}");Manifest(shared);
        await Reject(async()=>await setup.Install(shared,own,null,false,false,CancellationToken.None));
        string collision=Payload("bad-mapping","0.6.0-bad-mapping");Directory.CreateDirectory(Path.Combine(collision,"Service","ThirdParty"));File.WriteAllText(Path.Combine(collision,"Service","ThirdParty","NOTICE.txt"),"collision");Manifest(collision);
        await Reject(async()=>await setup.Install(collision,own,null,false,false,CancellationToken.None));
        // Public commands never mutate SCM in these tests: WhatIf, rejected arguments and standard-token denial only.
        async Task<(int Code,string Text)> Cli(params string[] arguments)
        {
            using var child=System.Diagnostics.Process.Start(ChildProcess.Create(application,arguments))??throw new IOException("Service setup CLI launch failed");
            var stdout=child.StandardOutput.ReadToEndAsync();var stderr=child.StandardError.ReadToEndAsync();
            try{await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));return(child.ExitCode,await stdout+await stderr);}
            finally{if(!child.HasExited)child.Kill(true);await child.WaitForExitAsync();}
        }
        var invalid=await Cli("--install-service","--package",first,"--owner-sid",own,"--automatic","--manual","--what-if");Check(invalid.Code!=0&&invalid.Text.Contains("ArgumentException"));
        var overrideRoot=await Cli("--install-service","--package",first,"--owner-sid",own,"--install-root",fixture,"--what-if");Check(overrideRoot.Code!=0&&overrideRoot.Text.Contains("ArgumentException"));
        if(!Directory.Exists(ServiceFilePolicy.MachineRoot)&&new WindowsServiceRegistrationStore().Read() is null)
        {
            var skipped = await Cli("--update-installed-service");
            Check(skipped.Code == 0 && !Directory.Exists(ServiceFilePolicy.MachineRoot));
            var preview=await Cli("--install-service","--package",first,"--owner-sid",own,"--what-if");Check(preview.Code==0&&preview.Text.Contains("\"Changed\":false")&&preview.Text.Contains("\"Startup\":3"));Check(!Directory.Exists(ServiceFilePolicy.MachineRoot));
            var quietPreview=await Cli("--install-service","--package",first,"--owner-sid",own,"--what-if","--show-issues");Check(quietPreview.Code==0&&quietPreview.Text.Contains("\"Changed\":false")&&!Directory.Exists(ServiceFilePolicy.MachineRoot));
        }
        else Console.WriteLine("SKIP public machine preview: an existing machine installation requires its own owner context");
        if(!WindowsServiceRegistrationStore.Administrator)
        {
            var denied=await Cli("--install-service","--package",first,"--owner-sid",own);Check(denied.Code!=0&&denied.Text.Contains("UnauthorizedAccessException"));
        }
        else Console.WriteLine("SKIP standard-token CLI denial: current process is elevated; no actual install attempted");
        Check(WindowsServiceRegistrationStore.AbiSizes.SequenceEqual(new[]{36,64,28}));
        var windowsProbe=new WindowsServiceRegistrationStore().ReadWindowsProbe();
        Check(windowsProbe is not null&&!windowsProbe.PendingDelete&&windowsProbe.Type is 16 or 32&&windowsProbe.State is >=1 and <=7&&windowsProbe.Command.Length>0&&windowsProbe.Account.Length>0&&windowsProbe.Security.Owner is not null);
        Console.WriteLine($"PASS {count} machine service setup/ACL/transaction contracts: real isolated files and ACLs, simulated SCM, defaults/opt-in, rollback, startup failure, ownership, pending deletion, integrity, retained content and complete cleanup; no service registration/elevation/package. fixture={fixture}");
    }
}
