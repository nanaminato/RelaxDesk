using System.Diagnostics;
using Microsoft.Win32;
using RelaxDesk.Core;
using RelaxDesk.Windows;

internal static class TotpPolicyStoreSmoke
{
    internal static void Run()
    {
        string id = Guid.NewGuid().ToString("N");
        string path = FixturePath(id);
        var clock = new FixtureClock();
        byte[] seed = "12345678901234567890"u8.ToArray();
        int checks = 0;
        void Check(bool result)
        {
            if (!result) throw new InvalidOperationException($"TOTP store check {checks + 1} failed.");
            checks++;
        }
        try
        {
            var store = new WindowsTotpPolicyStore(path, id, clock);
            Check(store.ReadPolicy().Policy == DeviceAdmissionPolicy.LocalApproval);
            Check(!store.Bind(DeviceAdmissionPolicy.TotpForNewDevices, seed, "000000"));
            Check(store.Bind(DeviceAdmissionPolicy.TotpForNewDevices, seed, "287082"));
            var bound = store.ReadPolicy();
            Check(bound.Policy == DeviceAdmissionPolicy.TotpForNewDevices && bound.Revision != Guid.Empty);
            Check(!store.VerifyAndConsume(bound, "287082"));
            clock.Seconds = 1111111109;
            int winners = 0;
            Parallel.For(0, 8, _ =>
            {
                var peer = new WindowsTotpPolicyStore(path, id, clock);
                if (peer.VerifyAndConsume(bound, "081804")) Interlocked.Increment(ref winners);
            });
            Check(winners == 1);
            var reopened = new WindowsTotpPolicyStore(path, id, clock);
            Check(reopened.ReadPolicy() == bound && !reopened.VerifyAndConsume(bound, "081804"));
            Check(!reopened.VerifyAndConsume(bound, "050471"));
            clock.Seconds = 1234567890;
            Check(RunPeer(id, bound.Revision));
            Check(!reopened.VerifyAndConsume(bound, "005924"));
            for (int i = 0; i < 5; i++)
                Check(!reopened.VerifyAndConsume(bound, "000000"));
            clock.Seconds = 1234567920;
            var otp = new OtpNet.Totp(seed);
            string CodeNow() => otp.ComputeTotp(clock.GetUtcNow().UtcDateTime);
            Check(!new WindowsTotpPolicyStore(path, id, clock).VerifyAndConsume(bound, CodeNow()));
            clock.Seconds = 1234568190;
            Check(reopened.VerifyAndConsume(bound, CodeNow()));
            clock.Seconds = 59;
            Check(!reopened.VerifyAndConsume(bound, "287082"));
            store.Disable();
            Check(reopened.ReadPolicy().Policy == DeviceAdmissionPolicy.LocalApproval);
            Check(!store.VerifyAndConsume(bound, "287082"));
            using (var key = Registry.CurrentUser.OpenSubKey(path, true)!)
                key.SetValue("Policy", new byte[] { 1 }, RegistryValueKind.Binary);
            try { _ = reopened.ReadPolicy(); Check(false); }
            catch (System.Security.Cryptography.CryptographicException) { Check(true); }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(seed);
        }
        Console.WriteLine($"PASS {checks} Windows DPAPI TOTP policy checks");
    }

    internal static int ConsumeFromPeer(string id, string revision)
    {
        if (!Guid.TryParseExact(id, "N", out _) || !Guid.TryParseExact(revision, "N", out var version)) return 2;
        var clock = new FixtureClock { Seconds = 1234567890 };
        var store = new WindowsTotpPolicyStore(FixturePath(id), id, clock);
        var state = new TotpPolicySnapshot(DeviceAdmissionPolicy.TotpForNewDevices, version);
        return store.VerifyAndConsume(state, "005924") ? 0 : 1;
    }

    private static string FixturePath(string id) => @"Software\RelaxDesk\AdmissionFixture-" + id;

    private static bool RunPeer(string id, Guid revision)
    {
        string binary = Environment.ProcessPath ?? throw new InvalidOperationException("Process path is unavailable.");
        var start = new ProcessStartInfo(binary) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(binary).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(TotpPolicyStoreSmoke).Assembly.Location);
        start.ArgumentList.Add("--totp-policy-store-peer");
        start.ArgumentList.Add(id);
        start.ArgumentList.Add(revision.ToString("N"));
        using var child = Process.Start(start) ?? throw new InvalidOperationException("TOTP store peer did not start.");
        if (!child.WaitForExit(10_000))
        {
            child.Kill();
            child.WaitForExit();
            return false;
        }
        return child.ExitCode == 0;
    }

    private sealed class FixtureClock : TimeProvider
    {
        public long Seconds { get; set; } = 59;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Seconds);
    }
}
