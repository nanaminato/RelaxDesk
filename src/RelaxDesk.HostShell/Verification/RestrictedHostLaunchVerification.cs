using System.Diagnostics;
using System.IO;
using System.Text.Json;
using RelaxDesk.HostShell.Hosting;
using RelaxDesk.Windows.Input;

namespace RelaxDesk.HostShell.Verification;

internal static class RestrictedHostLaunchVerification
{
    public static int RunContracts(string executable)
    {
        int checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new IOException($"RestrictedHostLaunch contract failed ({checks + 1}): {message}");
            checks++;
        }

        const string localAdminSid = "S-1-5-21-518898542-3752080965-3168045265-500";
        const string domainAdminSid = "S-1-5-21-123456789-987654321-111111111-500";
        const string elevatedAdminSid = "S-1-5-21-518898542-3752080965-3168045265-1001";
        var high = new WindowsInputToken(Elevated: true, UiAccess: false, IntegrityRid: 0x3000);
        var medium = new WindowsInputToken(Elevated: false, UiAccess: false, IntegrityRid: 0x2000);
        var uiAccess = new WindowsInputToken(Elevated: true, UiAccess: true, IntegrityRid: 0x3000);
        var system = new WindowsInputToken(Elevated: true, UiAccess: false, IntegrityRid: 0x4000);

        Check(RestrictedHostLaunch.ShouldLaunchRestricted(high, localAdminSid, inAdministrators: true), "Local built-in Administrator should launch restricted");
        Check(RestrictedHostLaunch.ShouldLaunchRestricted(high, domainAdminSid, inAdministrators: true), "Domain built-in Administrator should launch restricted");
        Check(RestrictedHostLaunch.ShouldLaunchRestricted(high, elevatedAdminSid, inAdministrators: true), "Elevated interactive Administrator should launch restricted");
        Check(!RestrictedHostLaunch.ShouldLaunchRestricted(medium, localAdminSid, inAdministrators: false), "Ordinary medium token must not launch restricted");
        Check(!RestrictedHostLaunch.ShouldLaunchRestricted(uiAccess, localAdminSid, inAdministrators: true), "UIAccess token must not launch restricted");
        Check(!RestrictedHostLaunch.ShouldLaunchRestricted(system, "S-1-5-18", inAdministrators: true), "LocalSystem must not launch restricted");
        Check(!RestrictedHostLaunch.ShouldLaunchRestricted(high, "S-1-5-19", inAdministrators: true), "LocalService must not launch restricted");
        Check(!RestrictedHostLaunch.ShouldLaunchRestricted(high, elevatedAdminSid, inAdministrators: false), "Non-administrator must not launch restricted");

        Check(RestrictedHostLaunch.BuildDefaultDaclSddl(localAdminSid, "S-1-5-5-0-42") ==
            $"D:(A;;GA;;;{localAdminSid})(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGX;;;S-1-5-5-0-42)",
            "Default DACL SDDL with logon SID");
        Check(RestrictedHostLaunch.BuildDefaultDaclSddl(localAdminSid, null) ==
            $"D:(A;;GA;;;{localAdminSid})(A;;GA;;;SY)(A;;GA;;;BA)",
            "Default DACL SDDL without logon SID");
        foreach (var bad in new (string Owner, string? Logon)[]
            { ("S-1-5-18", null), (localAdminSid, "S-1-1-0"), (localAdminSid, "S-1-5-32-544") })
        {
            bool rejected = false;
            try { _ = RestrictedHostLaunch.BuildDefaultDaclSddl(bad.Owner, bad.Logon); }
            catch (IOException) { rejected = true; }
            Check(rejected, $"Invalid default DACL input rejected ({bad.Owner}, {bad.Logon})");
        }

        Check(RestrictedHostLaunch.Quote("plain") == "\"plain\"", "Quote plain");
        Check(RestrictedHostLaunch.Quote(@"a ""b"" c\") == "\"a \\\"b\\\" c\\\\\"", "Quote escapes");

        if (RestrictedHostLaunch.Required())
        {
            string fullExecutable = Path.GetFullPath(executable);
            using var current = Process.GetCurrentProcess();
            var (exit, stdout, stderr) = RunRestrictedChild(fullExecutable, "--input-token-diagnose");
            Check(exit == 0, $"Restricted Host --input-token-diagnose failed: exit=0x{exit:X8} stderr={stderr}");
            Check(stdout.Contains("ordinary_input_token=allowed", StringComparison.Ordinal), "Restricted Host token allowed");
            Check(stdout.Split('\n').Any(line => line.TrimEnd() == $"input_token_session={current.SessionId}"), "Restricted Host stays in caller session");

            var (diagExit, diagOut, diagErr) = RunRestrictedChild(fullExecutable, "--admin-input-diagnose");
            Check(diagExit is 0 or 2, $"Restricted Host --admin-input-diagnose crashed: exit=0x{diagExit:X8} stderr={diagErr}");
            using var json = JsonDocument.Parse(diagOut);
            var root = json.RootElement;
            var token = root.GetProperty("inputToken");
            Check(root.GetProperty("ordinaryCoordinator").GetBoolean(), "Restricted Host recognized as ordinaryCoordinator");
            Check(!token.GetProperty("Elevated").GetBoolean() && !token.GetProperty("UiAccess").GetBoolean() &&
                token.GetProperty("IntegrityRid").GetInt32() == 0x2000, "Restricted Host token is medium-integrity non-elevated");
            Console.WriteLine($"PASS {checks} restricted Administrator Host launch contracts (including real restricted child process)");
        }
        else
        {
            Console.WriteLine($"PASS {checks} restricted Administrator Host launch policy contracts (real restricted launch skipped: current token is not elevated)");
        }
        return 0;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunRestrictedChild(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable);
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        var launch = RestrictedHostLaunch.Start(start, requireInteractiveDesktop: false);
        using var child = launch.Process;
        using var input = launch.Input;
        using var output = launch.Output;
        using var error = launch.Error;
        var stdout = output.ReadToEndAsync();
        var stderr = error.ReadToEndAsync();
        if (!child.WaitForExit(15_000))
        {
            child.Kill();
            throw new IOException("Restricted Host child timed out.");
        }
        return (child.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    public static int Run(string executable, string result)
    {
        using var log = new StreamWriter(new FileStream(result, FileMode.CreateNew, FileAccess.Write));
        if (!RestrictedHostLaunch.Required())
        {
            log.WriteLine("SKIP: run this probe from an elevated Windows Administrator session.");
            return 2;
        }

        try
        {
            var start = new ProcessStartInfo(Path.GetFullPath(executable));
            start.ArgumentList.Add("--restricted-host-desktop-diagnose");
            var launch = RestrictedHostLaunch.Start(start);
            using var child = launch.Process;
            using var input = launch.Input;
            using var output = launch.Output;
            using var error = launch.Error;
            var stdout = output.ReadToEndAsync();
            var stderr = error.ReadToEndAsync();
            if (!child.WaitForExit(10_000))
            {
                child.Kill();
                throw new IOException("Restricted Host token check timed out.");
            }

            string observed = stdout.GetAwaiter().GetResult();
            string diagnostics = stderr.GetAwaiter().GetResult();
            log.WriteLine(observed);
            log.WriteLine(diagnostics);
            using var current = Process.GetCurrentProcess();
            if (child.ExitCode != 0 ||
                !observed.Contains("ordinary_input_token=allowed", StringComparison.Ordinal) ||
                !observed.Split('\n').Any(line => line.TrimEnd() == $"input_token_session={current.SessionId}"))
                throw new IOException("Restricted Host did not use an ordinary token in the caller's session.");
            log.WriteLine("PASS: same Windows session, active Default desktop, ordinary Host token, and redirected output.");
            return 0;
        }
        catch (Exception error)
        {
            log.WriteLine(error);
            return 1;
        }
    }
}
