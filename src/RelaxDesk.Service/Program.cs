using RelaxDesk.Core;
using RelaxDesk.Service.Hosting;
using RelaxDesk.Service.Rdp;
using RelaxDesk.Service.Setup;
using RelaxDesk.Session.Broker;
using RelaxDesk.Session.Deployment;
using RelaxDesk.Session.Rdp;

switch (args)
{
    case ["--update-installed-service"]:
    case ["--update-installed-service", "--owner-sid", _]:
        try { Environment.ExitCode = await SetupCommands.UpdateInstalledService(args); }
        catch (Exception error)
        {
            Console.Error.WriteLine($"service_update_failed type={error.GetType().Name} hresult=0x{error.HResult:X8}");
            Environment.ExitCode = 1;
        }
        return;
    case ["--signin-listener", var link, var parent] when Guid.TryParseExact(link, "N", out var channel) &&
        int.TryParse(parent, out int brokerPid):
        try { await SignInListener.Run(channel, brokerPid); }
        catch (Exception) { Environment.ExitCode = 1; }
        return;
    case ["--enable-signin", var enrollment, var account] when Guid.TryParseExact(enrollment, "N", out var grant):
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var connection = await LocalAgentPipe.ConnectAdmin(grant, deadline.Token);
            await RelaxDesk.Core.Protocol.Wire.Write(connection, new("enrollment-ready"), deadline.Token);
            var message = await RelaxDesk.Core.Protocol.Wire.Read(connection, deadline.Token, 32768);
            if (message.Kind != "signin-enrollment" || message.Data is null ||
                System.Text.Json.JsonSerializer.Deserialize<BootAccess>(message.Text!) is not { Valid: true } boot)
                throw new InvalidDataException();
            account = LocalAgentPipe.CanonicalUser(account);
            Guid? previousId = message.Origin is null ? null : Guid.ParseExact(message.Origin, "N");
            bool install = MachineServiceSetup.RequiresBootSetup(account);
            if (!SetupResultDialog.ConfirmSignIn(boot, account, install)) { Environment.ExitCode = 1223; return; }
            if (install)
            {
                string package = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
                await MachineServiceSetup.Install(package, account, true, true, false, CancellationToken.None);
            }
            MachineServiceSetup.EnableBoot(account, boot, message.Data, previousId);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"signin_setup_failed type={error.GetType().Name}");
            Environment.ExitCode = 1;
        }
        return;
    case ["--version"]:
        Console.WriteLine(BuildIdentity.Display);return;
    case ["--dump-sessions"]:
        try { Console.WriteLine(WindowsSessionTable.Describe(WindowsSessionTable.ReadSnapshot())); }
        catch (Exception error) { Console.Error.WriteLine($"session_dump_failed type={error.GetType().Name} hresult=0x{error.HResult:X8}"); Environment.ExitCode = 1; }
        return;
}

switch (args.Length)
{
    case > 0 when args[0] == "--rdp-loopback-probe":
        Environment.ExitCode = await RdpLoopbackProbe.Run(args[1..]);
        return;
    case > 0 when args[0] == "--rdp-attach-watch":
        try { Environment.ExitCode = await RdpAttachWatch.Run(args[1..]); }
        catch (Exception error) { Console.Error.WriteLine($"attach_watch_failed type={error.GetType().Name} message={error.Message}"); Environment.ExitCode = 1; }
        return;
}

switch (args)
{
    case ["--set-locked-console-access", "--owner-sid", var pinnedOwner, "enable",
        "--device", var deviceFingerprint, "--tls-pin", var tlsPin]:
        try
        {
            MachineServiceSetup.SetLockedConsoleAccess(pinnedOwner, true, deviceFingerprint, tlsPin);
            Console.WriteLine("locked_console_policy=enable");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"locked_console_policy_failed type={error.GetType().Name} reason={error.Message}");
            Environment.ExitCode = 1;
        }
        return;
    case ["--set-locked-console-access", "--owner-sid", var accessOwner, "disable"]:
        try
        {
            MachineServiceSetup.SetLockedConsoleAccess(accessOwner, false);
            Console.WriteLine("locked_console_policy=disable");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"locked_console_policy_failed type={error.GetType().Name} reason={error.Message}");
            Environment.ExitCode = 1;
        }
        return;
}

if(args.Length>0&&args[0] is "--install-service" or "--uninstall-service")
{
    try{await SetupCommands.Run(args);}
    catch(Exception error){Console.Error.WriteLine($"service_setup_failed error_type={error.GetType().Name} reason={error.Message}");Environment.ExitCode=1;if(args.Contains("--show-result",StringComparer.Ordinal)||args.Contains("--show-issues",StringComparer.Ordinal))SetupResultDialog.Failure(error);}
    return;
}
switch (args)
{
    case ["--service","--owner-sid",var user]:
        try{NativeService.Run(LocalAgentPipe.CanonicalUser(user));}
        catch(Exception error){Console.Error.WriteLine($"broker_start_failed error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");Environment.ExitCode=1;}
        return;
    case ["--pipe-contract-server",var pipe,"--owner-sid",var owner]:
    {
        if(pipe==LocalAgentPipe.Name){Console.Error.WriteLine("Contract server requires a test pipe");Environment.ExitCode=1;return;}
        try
        {
            var broker=new SessionBrokerServer(owner,pipe,Console.WriteLine);
            _=Task.Run(async()=>{try{while(await Console.In.ReadLineAsync() is {} command){if(command=="STOP")break;if(command.StartsWith("INVALIDATE ",StringComparison.Ordinal)&&uint.TryParse(command[11..],out uint session))broker.InvalidateSession(session);}}finally{broker.RequestStop();}});
            await broker.Run(CancellationToken.None,()=>Console.WriteLine("BROKER_READY"));
        }
        catch(Exception error){Console.Error.WriteLine($"broker_contract_failed error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");Environment.ExitCode=1;}
        return;
    }
    default:
        Console.WriteLine("RelaxDesk broker: --install-service --package <bundle> --owner-sid <user SID> [--automatic|--manual] [--start] [--what-if]; --uninstall-service --owner-sid <user SID> [--what-if]. Changes require explicit administrator elevation. No desktop permission or firewall change.");
        Environment.ExitCode=2;
        break;
}
