using System.Text.Json;
using System.Diagnostics;
using System.Security.Principal;
using RelaxDesk.Session.Deployment;

namespace RelaxDesk.Service.Setup;

internal static class SetupCommands
{
    internal static async Task<int> UpdateInstalledService(string[] args)
    {
        using var identity = WindowsIdentity.GetCurrent();
        bool elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        bool child = args.Length == 3;
        if (child && !elevated) return 5;
        // Capture the installing user's SID before UAC can switch accounts.
        string owner = child ? args[2] : identity.User!.Value;
        var status = MachineServiceSetup.Inspect(owner);
        if (!status.Installed) return child ? 1 : 0;
        if (status.PendingDelete || status.State is not (1 or 4)) return 1;
        string package = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        if (elevated)
        {
            await MachineServiceSetup.UpdateExisting(package, owner, CancellationToken.None);
            return 0;
        }

        MachineServiceSetup.ValidatePackage(package);
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "RelaxDesk.Service.exe"))
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = package,
            WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { "--update-installed-service", "--owner-sid", owner }
        };
        try
        {
            using var process = Process.Start(start) ?? throw new IOException("Cannot start service update");
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            return 1223;
        }
    }

    internal static async Task Run(string[] args)
    {
        bool install=args[0]=="--install-service";string? package=null,owner=null;bool? automatic=null;bool start=false,whatIf=false,showResult=false,showIssues=false;
        var seen=new HashSet<string>(StringComparer.Ordinal);
        for(int i=1;i<args.Length;i++)
        {
            string option=args[i];if(!seen.Add(option))throw new ArgumentException("Duplicate setup argument");
            switch(option)
            {
                case "--package":if(!install||++i>=args.Length)throw new ArgumentException("Install package directory required");package=args[i];break;
                case "--owner-sid":if(++i>=args.Length)throw new ArgumentException("Explicit user SID required");owner=args[i];break;
                case "--automatic":case "--manual":if(!install||automatic is not null)throw new ArgumentException("Choose one startup policy");automatic=option=="--automatic";break;
                case "--start":if(!install)throw new ArgumentException("Start is an installation option");start=true;break;
                case "--what-if":whatIf=true;break;
                case "--show-result":showResult=true;break;
                case "--show-issues":showIssues=true;break;
                default:throw new ArgumentException("Unknown service setup argument");
            }
        }
        if(owner is null||install&&package is null)throw new ArgumentException("Explicit --owner-sid and installation --package are required");
        if(showResult&&showIssues)throw new ArgumentException("Choose one result display mode");
        using var stop=new CancellationTokenSource();Console.CancelKeyPress+=(_,eventArgs)=>{eventArgs.Cancel=true;stop.Cancel();};
        var result=install?await MachineServiceSetup.Install(package!,owner,automatic,start,whatIf,stop.Token):await MachineServiceSetup.Uninstall(owner,whatIf,stop.Token);
        Console.WriteLine(JsonSerializer.Serialize(result));if(result.PendingDelete)Environment.ExitCode=2;
        if(showResult||showIssues&&(result.PendingDelete||result.RetainedFiles))SetupResultDialog.Show(result,whatIf);
    }
}
