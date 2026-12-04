using RelaxPack.Core;
using System.Security.Cryptography;
using System.Text;

namespace RelaxPack.Windows;

internal sealed class DriverStoreProductDeployment(string container, Action<string> log)
{
    public static void RequireCompatibleUpgrade(Manifest? prior, Manifest desired)
    {
        if (prior?.Drivers is not { Length: > 0 } oldDrivers)
            return;
        var next = (desired.Drivers ?? []).ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var old in oldDrivers)
        {
            if (!next.TryGetValue(old.Id, out var current)
                || old.Inf != current.Inf || old.Catalog != current.Catalog || old.Architecture != current.Architecture
                || old.Mode != current.Mode || !string.Equals(old.HardwareId, current.HardwareId, StringComparison.OrdinalIgnoreCase)
                || !old.Members.SequenceEqual(current.Members, StringComparer.OrdinalIgnoreCase)
                || !SamePayload(prior, desired, old))
                throw new DriverStoreDeploymentException(old.Id, DriverDeploymentResult.RecoveryRequired);
        }
    }

    private static bool SamePayload(Manifest prior, Manifest desired, InstallDriver driver)
    {
        var before = prior.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var after = desired.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        return driver.PayloadPaths(0).All(entry => before.TryGetValue(entry.Path, out var first)
            && after.TryGetValue(entry.Path, out var second) && first.Sha256 == second.Sha256 && first.Bytes == second.Bytes);
    }

    public void Publish(string appRoot, Manifest? installed)
    {
        foreach (var driver in installed?.Drivers ?? [])
        {
            var inspected = DriverPackagePreflight.Inspect(appRoot, driver, requireIsolatedDirectory: true);
            var native = new NativeDriverStore(inspected);
            var identity = NativeDriverStore.Identify(inspected);
            var result = new DriverDeployment(native, Journal(driver)).Install(identity, inspected.Inf.Inf);
            RequireComplete(driver.Id, result);
            if (driver.Mode != "store")
            {
                var published = native.Find(identity)
                    ?? throw new DriverStoreDeploymentException(driver.Id, DriverDeploymentResult.RecoveryRequired);
                PublishDevice(installed!.Product.Id, driver, new(published.PublishedInf, identity.Version));
            }
        }
    }

    public void Remove(Manifest? installed)
    {
        foreach (var driver in installed?.Drivers ?? [])
        {
            if (driver.Mode != "store")
            {
                var deployment = DeviceDeployment(driver);
                var recorded = deployment.RecordedTarget();
                if (recorded is not null && !MatchesDeclaration(driver, recorded))
                    throw new DriverStoreDeploymentException(driver.Id, DriverDeploymentResult.RecoveryRequired);
                RequireComplete(driver.Id, deployment.Remove());
            }
            // No product-wide exclusivity registry exists yet. Native removal
            // keeps an owned entry and its receipt until exclusivity is proven.
            var result = new DriverDeployment(new NativeDriverStore(), Journal(driver)).Uninstall();
            RequireComplete(driver.Id, result);
        }
    }

    private void PublishDevice(string productId, InstallDriver driver, DriverDeviceBinding binding)
    {
        string hardwareId = driver.HardwareId!;
        var deployment = DeviceDeployment(driver);
        var target = deployment.RecordedTarget();
        if (target is not null)
        {
            if (!MatchesDeclaration(driver, target) || target.Binding != binding)
                throw new DriverStoreDeploymentException(driver.Id, DriverDeploymentResult.RecoveryRequired);
        }
        else if (driver.Mode == "root")
        {
            byte[] name = Encoding.UTF8.GetBytes(productId.ToUpperInvariant() + "\0" + driver.Id.ToUpperInvariant());
            var suffix = Convert.ToHexString(SHA256.HashData(name).AsSpan(0, 12));
            target = new($"{hardwareId}\\{suffix}", hardwareId, binding, true);
        }
        else
        {
            var matches = WindowsDriverDeviceQuery.Find(hardwareId);
            if (matches is not [{ } candidate] || candidate.Started is null)
                throw new DriverStoreDeploymentException(driver.Id, DriverDeploymentResult.RecoveryRequired);
            target = new(candidate.InstanceId, hardwareId, binding, false);
        }
        RequireComplete(driver.Id, deployment.Apply(target));
    }

    private DriverDeviceDeployment DeviceDeployment(InstallDriver driver) =>
        new(new NativeDriverDevices(driver.HardwareId!), Path.Combine(container, $"device-driver-{driver.Id}.json"));

    private static bool MatchesDeclaration(InstallDriver driver, DriverDeviceTarget target) =>
        (driver.Mode == "root") == target.CreateRoot
        && string.Equals(driver.HardwareId, target.HardwareId, StringComparison.OrdinalIgnoreCase);

    private string Journal(InstallDriver driver) => Path.Combine(container, $"driver-{driver.Id}.json");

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
