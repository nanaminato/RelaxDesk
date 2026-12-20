using System.Net;
using System.Text.Json;
using Microsoft.Win32;
using RelaxDesk.Core.Connection;
using RelaxDesk.Host.Diagnostics;
using RelaxDesk.Host.Session;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Session;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Host.Verification;

internal static class PhysicalMotionHostFixture
{
    public static Task RunLan(string address, string port, string viewerAddress, bool shortGop)
    {
        if (!IPAddress.TryParse(address, out var bind) || !IsPrivateIPv4(bind) ||
            !IPAddress.TryParse(viewerAddress, out var peer) || !IsPrivateIPv4(peer) || bind.Equals(peer) ||
            !int.TryParse(port, out int number) || number is < 1 or > 65535)
            throw new ArgumentException("LAN motion verification requires distinct private IPv4 addresses and a valid Host port.");

        return Run(endpoint: new IPEndPoint(bind, number), allowedPeer: peer, shortGop: shortGop);
    }

    private static bool IsPrivateIPv4(IPAddress address) => address.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];

    public static async Task Run(bool verifySessionLimits = false, IPEndPoint? endpoint = null, IPAddress? allowedPeer = null,
        bool shortGop = false, bool transfers = false, bool browse = false)
    {
        WindowsInputPrivilege.EnsureOrdinaryProcess();
        WindowsSessionAccess.EnsureAllowed();

        if (transfers && (endpoint != null || allowedPeer != null))
            throw new ArgumentException("Tablet transfer fixture is loopback-only");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(transfers ? 900 : verifySessionLimits ? 90 : 55));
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
            // Separate the upload destination from the ephemeral approval store.
            string? root = transfers ? folder.CreateSubdirectory("uploads").FullName : null;
            await using var resumes = root == null ? null : new FileTransferResumeStore(root, browseScope: browse ? new WindowsFileRoot(root).Scope : null);
            if (root != null) Console.WriteLine("RD_FIXTURE_UPLOADS " + root);
            var host = new HostAdmission(identity, shell, verifier, "dxgi", root, resumes, display.Device, lifetime.Token, trust,
                maximumSessionDuration: verifySessionLimits ? HostSessionDuration.Resolve(HostSessionDuration.Variable, 0) : null,
                idleSessionDuration: verifySessionLimits ? HostSessionDuration.Resolve(HostSessionDuration.IdleVariable, 0) : null,
                totpPolicyStore: fixturePolicy, chromaShortGopFixture: shortGop);
            await host.Run(endpoint?.Address ?? IPAddress.Loopback, endpoint?.Port ?? 0, automatic: false, lifetime, allowedPeer);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(policyPath, throwOnMissingSubKey: false); }
            finally { folder.Delete(recursive: transfers); }
        }
    }
}
