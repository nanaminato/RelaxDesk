using RelaxPack.Core;
using System.Security.Cryptography;
using System.Text;

namespace RelaxPack.Windows;

public sealed record InstalledDriverObservation(InstallDriver Package, string? InstanceId, string? DevicePhase,
    bool? RebootPending, DriverDeviceInspection? Device, string? PublishedInf, string? StoreDiagnostic);

internal sealed class DriverStoreProductDeployment(string container, Action<string> log)
{
    internal InstalledDriverObservation[] Inspect(string root, Manifest receipt)
    {
        var observations = new List<InstalledDriverObservation>();
        foreach (var driver in receipt.Drivers ?? [])
        {
            var journal = driver.Mode == "store" ? null : DeviceDeployment(driver).Read();
            if (journal is not null && !MatchesDeclaration(driver, journal.Target))
                throw new InvalidDataException("The device journal does not match its installed driver declaration.");
            string? instance = receipt.DriverDeviceInstances?.SingleOrDefault(item =>
                item.DriverId.Equals(driver.Id, StringComparison.OrdinalIgnoreCase))?.InstanceId;
            if (journal is not null)
            {
                VerifyPinnedTarget(receipt, driver.Id, journal.Target.InstanceId);
                instance = journal.Target.InstanceId;
            }
            var device = instance is null ? null : WindowsDriverDeviceQuery.Inspect(instance);
            bool? rebootPending = journal?.Phase is DriverDevicePhase.ApplyReboot or DriverDevicePhase.UpgradeReboot or DriverDevicePhase.RemoveReboot
                ? new NativeDriverDevices(driver.HardwareId!).BootId == journal.Boot : null;

            string? published = null;
            string? storeDiagnostic = null;
            try
            {
                var package = DriverPackagePreflight.Inspect(root, driver, requireIsolatedDirectory: true);
                published = new NativeDriverStore().Find(NativeDriverStore.Identify(package))?.PublishedInf;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                storeDiagnostic = "DRIVER_STORE_INSPECTION_FAILED";
            }
            observations.Add(new(driver, instance, journal?.Phase.ToString(), rebootPending, device, published, storeDiagnostic));
        }
        return observations.ToArray();
    }

    public InstalledDriverDevice[]? VerifyDevices(Manifest desired, Manifest? prior)
    {
        var targets = new List<InstalledDriverDevice>();
        foreach (var driver in desired.Drivers ?? [])
            if (driver.Mode != "store")
            {
                string instance = ResolveDeviceInstance(desired.Product.Id, driver, beforeCommit: true);
                VerifyPinnedTarget(prior, driver.Id, instance);
                targets.Add(new(driver.Id, instance));
            }
        var result = targets.Count == 0 ? null : targets.ToArray();
        ValidateDeviceInstances(desired with { DriverDeviceInstances = result });
        return result;
    }

    internal static void ValidateDeviceInstances(Manifest receipt)
    {
        if (receipt.DriverDeviceInstances is not { } targets)
            return;
        var declarations = (receipt.Drivers ?? []).Where(item => item.Mode != "store")
            .ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        var instances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!receipt.DriverDeviceDeployment || targets.Length == 0 || targets.Length != declarations.Count)
            throw new InvalidDataException("Invalid driver device selections in the installation receipt.");
        foreach (var target in targets)
            if (target?.DriverId is null || !declarations.Remove(target.DriverId, out var driver)
                || target.InstanceId is not { Length: > 0 and <= 200 } instance || instance.Any(char.IsControl)
                || instance.Split('\\') is not [{ Length: > 0 }, { Length: > 0 }, { Length: > 0 }]
                || !instances.Add(instance) || (driver.Mode == "root" &&
                    !instance.Equals(RootInstanceId(receipt.Product.Id, driver), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Invalid driver device selections in the installation receipt.");
    }

    internal static void VerifyPinnedTarget(Manifest? receipt, string driverId, string observedInstance)
    {
        var selection = receipt?.DriverDeviceInstances?.SingleOrDefault(item =>
            item.DriverId.Equals(driverId, StringComparison.OrdinalIgnoreCase));
        if (selection is not null && !selection.InstanceId.Equals(observedInstance, StringComparison.OrdinalIgnoreCase))
            throw new DriverStoreDeploymentException(driverId, DriverDeploymentResult.RecoveryRequired);
    }

    public void VerifyUpgrade(string appRoot, Manifest? prior, string staging, Manifest desired)
    {
        if (prior?.Drivers is not { Length: > 0 } oldDrivers)
            return;
        var next = (desired.Drivers ?? []).ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var old in oldDrivers)
        {
            if (!next.TryGetValue(old.Id, out var current)
                || old.Inf != current.Inf || old.Catalog != current.Catalog || old.Architecture != current.Architecture
                || old.Mode != current.Mode || !string.Equals(old.HardwareId, current.HardwareId, StringComparison.OrdinalIgnoreCase)
                || !old.Members.SequenceEqual(current.Members, StringComparer.OrdinalIgnoreCase))
                throw new DriverStoreDeploymentException(old.Id, DriverDeploymentResult.RecoveryRequired);
            if (SamePayload(prior, desired, old))
                continue;
            if (!prior.SharedDriverClaims || !desired.DriverUpgradeRecovery || HasLegacyJournal(old)
                || Version.Parse(desired.Product.Version) <= Version.Parse(prior.Product.Version)
                || (old.Mode != "store" && DeviceDeployment(old).RecordedTarget() is null))
                throw new DriverStoreDeploymentException(old.Id, DriverDeploymentResult.RecoveryRequired);
            var previousPackage = DriverPackagePreflight.Inspect(appRoot, old, requireIsolatedDirectory: true);
            var nextPackage = DriverPackagePreflight.Inspect(staging, current, requireIsolatedDirectory: true);
            if (Version.Parse(nextPackage.Inf.Version) <= Version.Parse(previousPackage.Inf.Version))
                throw new DriverStoreDeploymentException(old.Id, DriverDeploymentResult.Failed);
        }
    }

    private static bool SamePayload(Manifest prior, Manifest desired, InstallDriver driver)
    {
        var before = prior.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var after = desired.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        return driver.PayloadPaths(0).All(entry => before.TryGetValue(entry.Path, out var first)
            && after.TryGetValue(entry.Path, out var second) && first.Sha256 == second.Sha256 && first.Bytes == second.Bytes);
    }

    public void Publish(string appRoot, Manifest? installed, string? backupRoot = null, Manifest? prior = null)
    {
        foreach (var driver in installed?.Drivers ?? [])
        {
            var inspected = DriverPackagePreflight.Inspect(appRoot, driver, requireIsolatedDirectory: true);
            var native = new NativeDriverStore(inspected);
            var identity = NativeDriverStore.Identify(inspected);
            string? deviceInstance = driver.Mode == "store" ? null : ResolveDeviceInstance(installed!.Product.Id, driver);
            if (deviceInstance is not null)
                VerifyPinnedTarget(installed, driver.Id, deviceInstance);
            var claim = new DriverStoreClaim(installed!.Product.Id, driver.Id, deviceInstance);
            var previous = prior?.Drivers?.SingleOrDefault(item => item.Id.Equals(driver.Id, StringComparison.OrdinalIgnoreCase));
            DriverStoreIdentity? superseded = previous is not null && !SamePayload(prior!, installed, previous)
                ? NativeDriverStore.Identify(DriverPackagePreflight.Inspect(backupRoot!, previous, requireIsolatedDirectory: true))
                : null;
            if (superseded is not null && (!installed.DriverUpgradeRecovery
                || !prior!.SharedDriverClaims || HasLegacyJournal(driver)))
                throw new DriverStoreDeploymentException(driver.Id, DriverDeploymentResult.RecoveryRequired);
            var result = HasLegacyJournal(driver)
                ? new DriverDeployment(native, Journal(driver)).Install(identity, inspected.Inf.Inf)
                : SharedStore(inspected).Acquire(claim, identity, inspected.Inf.Inf);
            RequireComplete(driver.Id, result);
            if (driver.Mode != "store")
            {
                var published = native.Find(identity)
                    ?? throw new DriverStoreDeploymentException(driver.Id, DriverDeploymentResult.RecoveryRequired);
                var binding = new DriverDeviceBinding(published.PublishedInf, identity.Version);
                if (superseded is not null)
                {
                    var deployment = DeviceDeployment(driver);
                    var target = new DriverDeviceTarget(deviceInstance!, driver.HardwareId!, binding, driver.Mode == "root");
                    Func<DriverDeploymentResult>? switchBinding = deployment.IsConfirmed(target)
                        ? null : () => deployment.Upgrade(target);
                    RequireComplete(driver.Id, SharedStore().Release(claim, superseded, switchBinding));
                    continue;
                }
                PublishDevice(driver, deviceInstance!, binding);
            }
            if (superseded is not null)
                RequireComplete(driver.Id, SharedStore().Release(claim, superseded));
        }
    }

    public void Remove(string appRoot, Manifest? installed)
    {
        foreach (var driver in installed?.Drivers ?? [])
        {
            Func<DriverDeploymentResult>? removeDevice = null;
            if (driver.Mode != "store")
            {
                var deployment = DeviceDeployment(driver);
                var recorded = deployment.RecordedTarget();
                if (recorded is not null && !MatchesDeclaration(driver, recorded))
                    throw new DriverStoreDeploymentException(driver.Id, DriverDeploymentResult.RecoveryRequired);
                if (recorded is not null)
                {
                    VerifyPinnedTarget(installed, driver.Id, recorded.InstanceId);
                    removeDevice = deployment.Remove;
                }
            }
            DriverDeploymentResult result;
            if (HasLegacyJournal(driver))
            {
                if (removeDevice is not null)
                    RequireComplete(driver.Id, removeDevice());
                result = new DriverDeployment(new NativeDriverStore(), Journal(driver)).Uninstall();
            }
            else
            {
                var inspected = DriverPackagePreflight.Inspect(appRoot, driver, requireIsolatedDirectory: true);
                result = SharedStore().Release(new(installed!.Product.Id, driver.Id), NativeDriverStore.Identify(inspected), removeDevice);
            }
            RequireComplete(driver.Id, result);
        }
    }

    private string ResolveDeviceInstance(string productId, InstallDriver driver, bool beforeCommit = false)
    {
        string hardwareId = driver.HardwareId!;
        var target = DeviceDeployment(driver).RecordedTarget();
        if (target is not null)
        {
            if (!MatchesDeclaration(driver, target))
                throw new DriverStoreDeploymentException(driver.Id, DriverDeploymentResult.RecoveryRequired);
            return target.InstanceId;
        }
        string? instance = SelectUnrecordedTarget(productId, driver, WindowsDriverDeviceQuery.Find(hardwareId),
            WindowsDriverDeviceQuery.Inspect);
        return instance ?? throw new DriverStoreDeploymentException(driver.Id,
            beforeCommit ? DriverDeploymentResult.Failed : DriverDeploymentResult.RecoveryRequired);
    }

    internal static string? SelectUnrecordedTarget(string productId, InstallDriver driver, DriverDeviceInspection[] matches,
        Func<string, DriverDeviceInspection?> inspect)
    {
        if (driver.Mode == "root")
        {
            if (matches.Length != 0)
                return null;
            string instance = RootInstanceId(productId, driver);
            return inspect(instance) is null ? instance : null;
        }
        return matches is [{ Started: not null } candidate] ? candidate.InstanceId : null;
    }

    private static string RootInstanceId(string productId, InstallDriver driver)
    {
        byte[] name = Encoding.UTF8.GetBytes(productId.ToUpperInvariant() + "\0" + driver.Id.ToUpperInvariant());
        var suffix = Convert.ToHexString(SHA256.HashData(name).AsSpan(0, 12));
        return $"{driver.HardwareId}\\{suffix}";
    }

    private void PublishDevice(InstallDriver driver, string instance, DriverDeviceBinding binding)
    {
        var deployment = DeviceDeployment(driver);
        var target = deployment.RecordedTarget() ?? new(instance, driver.HardwareId!, binding, driver.Mode == "root");
        if (target.Binding != binding)
            throw new DriverStoreDeploymentException(driver.Id, DriverDeploymentResult.RecoveryRequired);
        RequireComplete(driver.Id, deployment.Apply(target));
    }

    private DriverDeviceDeployment DeviceDeployment(InstallDriver driver) =>
        new(new NativeDriverDevices(driver.HardwareId!), Path.Combine(container, $"device-driver-{driver.Id}.json"));

    private static bool MatchesDeclaration(InstallDriver driver, DriverDeviceTarget target) =>
        (driver.Mode == "root") == target.CreateRoot
        && string.Equals(driver.HardwareId, target.HardwareId, StringComparison.OrdinalIgnoreCase);

    private string Journal(InstallDriver driver) => Path.Combine(container, $"driver-{driver.Id}.json");

    private bool HasLegacyJournal(InstallDriver driver)
    {
        string journal = Journal(driver);
        Paths.NoLinks(journal);
        return File.Exists(journal);
    }

    private static SharedDriverStoreDeployment SharedStore(DriverPackageInspection? inspected = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        return new(MachineInstall.PrepareSharedDriverStore(), exclusive =>
            new NativeDriverStore(inspected, exclusive ? _ => true : null));
    }

    private void RequireComplete(string id, DriverDeploymentResult result)
    {
        log($"DRIVER {id} {result}");
        if (result is not (DriverDeploymentResult.Success or DriverDeploymentResult.AlreadyInstalled))
            throw new DriverStoreDeploymentException(id, result);
    }
}

public sealed class DriverStoreDeploymentException(string driverId, DriverDeploymentResult result)
    : IOException($"Driver Store operation for {driverId}: {result}.")
{
    public string DriverId { get; } = driverId;
    public DriverDeploymentResult Result { get; } = result;
}
