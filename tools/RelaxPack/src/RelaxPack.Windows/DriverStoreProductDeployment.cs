using RelaxPack.Core;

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
            var inspected = DriverPackagePreflight.Inspect(appRoot, driver);
            var native = new NativeDriverStore(inspected);
            var identity = NativeDriverStore.Identify(inspected);
            var result = new DriverDeployment(native, Journal(driver)).Install(identity, inspected.Inf.Inf);
            RequireComplete(driver.Id, result);
        }
    }

    public void Remove(Manifest? installed)
    {
        foreach (var driver in installed?.Drivers ?? [])
        {
            // No product-wide exclusivity registry exists yet. Native removal
            // keeps an owned entry and its receipt until exclusivity is proven.
            var result = new DriverDeployment(new NativeDriverStore(), Journal(driver)).Uninstall();
            RequireComplete(driver.Id, result);
        }
    }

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
