using System.Diagnostics;
using System.IO;
using System.Text.Json;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Connection;
using Microsoft.Win32;
using System.Security.Principal;
using RelaxDesk.Session.Broker;
using RelaxDesk.Session.Deployment;

namespace RelaxDesk.HostShell.Services;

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
    Task<int> ConfigureAccess(string host, BootAccess access, Guid? previousId) => throw new NotSupportedException();
    bool HasLogonStart() => false;
    void RemoveLogonStart() { }
    Task<int> SetLockedConsoleAccess(string host, string? device, string? pin) => throw new NotSupportedException();
}

internal sealed class ServiceSetupBackend : IServiceSetupBackend
{
    // Capture the ordinary user's SID before ShellExecute can ask for another
    // administrator account. Never substitute the elevated helper's identity.
    private readonly string _owner=CurrentOwner();
    private static string CurrentOwner(){using var identity=WindowsIdentity.GetCurrent();return identity.User!.Value;}
    public Task<ServiceSetupPlan> Prepare(string host,bool uninstall,bool? automatic)=>Task.Run(()=>
    {
        string package=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(host))!,".."));
        string version=MachineServiceSetup.ValidatePackage(package);
        return new ServiceSetupPlan(package,_owner,version,uninstall,automatic);
    });
    public async Task<int> Run(ServiceSetupPlan plan)
    {
        using var child=await OnSta(()=>Process.Start(plan.StartInfo())??throw new IOException("Service setup process did not start"));
        // Do not kill a privileged transaction or abandon its process handle.
        // UAC can be cancelled by the operator before it starts.
        await child.WaitForExitAsync();return child.ExitCode;
    }
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "RelaxDesk.Host.SignIn";
    private static string LogonCommand => $"\"{Path.Combine(AppContext.BaseDirectory, "RelaxDesk.HostShell.exe")}\" --logon --service-agent";

    public bool HasLogonStart()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunName) is string command && command.Equals(LogonCommand, StringComparison.OrdinalIgnoreCase);
    }

    public void RemoveLogonStart()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
        if (key?.GetValue(RunName) is string command && command.Equals(LogonCommand, StringComparison.OrdinalIgnoreCase))
            key.DeleteValue(RunName, false);
    }

    public async Task<int> ConfigureAccess(string host, BootAccess profile, Guid? previousId)
    {
        var plan = await Prepare(host, false, true);
        var (access, envelope) = await Task.Run(() => BootAccess.Create(profile,
            PasswordLoginSettings.Read() ?? throw new IOException("Login required"), WindowsDeviceKey.OpenDirectoryHost));
        var grant = Guid.NewGuid();
        using var pipe = LocalAgentPipe.CreateAdminServer(grant, _owner);
        var info = new ProcessStartInfo(plan.Helper) { UseShellExecute = true, Verb = "runas",
            WorkingDirectory = plan.Package, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var argument in new[] { "--enable-signin", grant.ToString("N"), _owner }) info.ArgumentList.Add(argument);
        using var child = await OnSta(() => Process.Start(info) ?? throw new IOException("Service setup failed"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await pipe.WaitForConnectionAsync(deadline.Token);
        if (await Wire.Read(pipe, deadline.Token, 2048) != new Packet("enrollment-ready")) throw new IOException();
        LocalAgentPipe.AuthenticateAdminWorker(pipe, child.Id, plan.Helper);
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (LogonCommand.Length > 260 || !File.Exists(Path.Combine(AppContext.BaseDirectory, "RelaxDesk.HostShell.exe")))
            throw new IOException("Invalid logon command");
        var previous = key.GetValue(RunName);
        if (previous is not null && !HasLogonStart()) throw new IOException("Startup entry conflict");
        if (profile.Restore) key.SetValue(RunName, LogonCommand);
        bool applied = false;
        try
        {
            await Wire.Write(pipe, new("signin-enrollment", Text: JsonSerializer.Serialize(access), Data: envelope, Origin: previousId?.ToString("N")), deadline.Token);
            await child.WaitForExitAsync();
            applied = child.ExitCode == 0;
            if (applied && !profile.Restore) RemoveLogonStart();
            return child.ExitCode;
        }
        finally { if (!applied && previous is null) RemoveLogonStart(); }
    }

    public async Task<int> SetLockedConsoleAccess(string host, string? device, string? pin)
    {
        var plan = await Prepare(host, false, null);
        var info = new ProcessStartInfo(plan.Helper) { UseShellExecute = true, Verb = "runas", WorkingDirectory = plan.Package, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (string argument in new[] { "--set-locked-console-access", "--owner-sid", plan.Owner, device is null ? "disable" : "enable" })
            info.ArgumentList.Add(argument);
        if (device is not null)
        {
            info.ArgumentList.Add("--device"); info.ArgumentList.Add(device);
        }
        if (device is not null)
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
        var status = MachineServiceSetup.Inspect(_owner);
        if (!status.Installed || status.PendingDelete) return status;
        status = status with { WorkerDeployment = ServiceDeploymentTrust.InspectElevatedInput(_owner) };
        try { return MachineServiceSetup.InspectLockedConsoleAccess(_owner, status); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return status; }
    });
    public Task<SessionAgentClient> Connect(CancellationToken ct)=>SessionAgentClient.Connect(ct);
}
