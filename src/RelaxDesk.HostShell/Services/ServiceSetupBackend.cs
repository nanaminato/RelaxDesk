using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using RelaxDesk.Session;

namespace RelaxDesk.HostShell;

internal sealed record ServiceSetupPlan(string Package,string Owner,string Version,bool Uninstall,bool? Automatic,bool OnlyIssues=false)
{
    internal string Helper=>Path.Combine(Package,"Service","RelaxDesk.Service.exe");
    internal ProcessStartInfo StartInfo()
    {
        var info=new ProcessStartInfo(Helper){UseShellExecute=true,Verb="runas",WorkingDirectory=Package,WindowStyle=ProcessWindowStyle.Hidden};
        info.ArgumentList.Add(Uninstall?"--uninstall-service":"--install-service");
        if(!Uninstall){info.ArgumentList.Add("--package");info.ArgumentList.Add(Package);info.ArgumentList.Add("--start");if(Automatic is {} automatic)info.ArgumentList.Add(automatic?"--automatic":"--manual");}
        info.ArgumentList.Add("--owner-sid");info.ArgumentList.Add(Owner);info.ArgumentList.Add(OnlyIssues?"--show-issues":"--show-result");
        return info;
    }
}

internal interface IServiceSetupBackend
{
    Task<ServiceSetupPlan> Prepare(string host,bool uninstall,bool? automatic);
    Task<int> Run(ServiceSetupPlan plan);
    Task<MachineServiceStatus> Inspect();
    Task<SessionAgentClient> Connect(CancellationToken ct);
    Task<int> SetLockedConsoleAccess(string host, string? device, string? pin, bool password = false) => throw new NotSupportedException();
}

internal sealed class ServiceSetupBackend : IServiceSetupBackend
{
    // Capture the ordinary user's SID before ShellExecute can ask for another
    // administrator account. Never substitute the elevated helper's identity.
    readonly string owner=CurrentOwner();
    static string CurrentOwner(){using var identity=WindowsIdentity.GetCurrent();return identity.User!.Value;}
    public Task<ServiceSetupPlan> Prepare(string host,bool uninstall,bool? automatic)=>Task.Run(()=>
    {
        string package=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(host))!,".."));
        string version=MachineServiceSetup.ValidatePackage(package);
        return new ServiceSetupPlan(package,owner,version,uninstall,automatic);
    });
    public async Task<int> Run(ServiceSetupPlan plan)
    {
        using var child=await OnSta(()=>Process.Start(plan.StartInfo())??throw new IOException("Service setup process did not start"));
        // Do not kill a privileged transaction or abandon its process handle.
        // UAC can be cancelled by the operator before it starts.
        await child.WaitForExitAsync();return child.ExitCode;
    }
    public async Task<int> SetLockedConsoleAccess(string host, string? device, string? pin, bool password = false)
    {
        var plan = await Prepare(host, false, null);
        var info = new ProcessStartInfo(plan.Helper) { UseShellExecute = true, Verb = "runas", WorkingDirectory = plan.Package, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (string argument in new[] { "--set-locked-console-access", "--owner-sid", plan.Owner, password ? "enable-password" : device is null ? "disable" : "enable" })
            info.ArgumentList.Add(argument);
        if (device is not null)
        {
            info.ArgumentList.Add("--device"); info.ArgumentList.Add(device);
        }
        if (device is not null || password)
        { info.ArgumentList.Add("--tls-pin"); info.ArgumentList.Add(pin ?? throw new ArgumentNullException(nameof(pin))); }
        using var child = await OnSta(() => Process.Start(info) ?? throw new IOException("Service setup process did not start"));
        await child.WaitForExitAsync();
        return child.ExitCode;
    }
    internal static Task<T> OnSta<T>(Func<T> action)
    {
        var completion=new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{try{completion.SetResult(action());}catch(Exception error){completion.SetException(error);}}){IsBackground=true,Name="RelaxDesk service setup UAC"};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();return completion.Task;
    }
    public Task<MachineServiceStatus> Inspect() => Task.Run(() =>
    {
        var status = MachineServiceSetup.Inspect(owner);
        if (!status.Installed || status.PendingDelete) return status;
        status = status with { WorkerDeployment = ServiceDeploymentTrust.InspectElevatedInput(owner) };
        try { return MachineServiceSetup.InspectLockedConsoleAccess(owner, status); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return status; }
    });
    public Task<SessionAgentClient> Connect(CancellationToken ct)=>SessionAgentClient.Connect(ct);
}
