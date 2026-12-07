using System.Net;
using System.Text.Json;
using Microsoft.Win32;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Host;

internal static class PhysicalMotionHostFixture
{
    public static async Task Run(bool verifySessionLimits = false)
    {
        WindowsInputPrivilege.EnsureOrdinaryProcess();
        WindowsSessionAccess.EnsureAllowed();

        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(verifySessionLimits ? 90 : 55));
        string? configuration = await Console.In.ReadLineAsync(lifetime.Token);
        if (configuration is not { Length: > 0 and <= 1024 } ||
            JsonSerializer.Deserialize<PasswordVerifier>(configuration) is not { IsValid: true } verifier)
            throw new InvalidDataException("Missing motion fixture password verifier");

        using var mediaRuntime = MediaFoundationLifetime.TryStart();
        using var identity = new HostMediaIdentity();
        using var shell = new ShellBridge(lifetime);
        await using var diagnostics = HostSessionLog.Lifetime;
        var folder = Directory.CreateTempSubdirectory("relaxdesk-motion-host-");
        string fixtureId = Guid.NewGuid().ToString("N");
        string policyPath = @"Software\RelaxDesk\AdmissionFixture-" + fixtureId;
        try
        {
            var trust = new DeviceTrustStore(Path.Combine(folder.FullName, "trust.json"));
            var fixturePolicy = new WindowsTotpPolicyStore(policyPath, fixtureId, TimeProvider.System);
            var display = new WindowsDisplaySelection((string?)null);
            var host = new HostAdmission(identity, shell, verifier, "dxgi", null, null, display.Device, lifetime.Token, trust,
                maximumSessionDuration: verifySessionLimits ? HostSessionDuration.Resolve(HostSessionDuration.Variable, 0) : null,
                idleSessionDuration: verifySessionLimits ? HostSessionDuration.Resolve(HostSessionDuration.IdleVariable, 0) : null,
                totpPolicyStore: fixturePolicy);
            await host.Run(IPAddress.Loopback, 0, automatic: false, lifetime);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(policyPath, throwOnMissingSubKey: false); }
            finally { folder.Delete(); }
        }
    }
}
