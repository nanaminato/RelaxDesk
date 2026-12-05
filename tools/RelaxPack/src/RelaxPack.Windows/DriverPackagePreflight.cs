using System.ComponentModel;
using System.Runtime.InteropServices;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public sealed class DriverPackageValidationException(string? driverId = null, Exception? inner = null)
    : IOException(driverId is null ? "Driver validation completed without deployment." : $"Driver validation failed: {driverId}.", inner)
{
    public string? DriverId { get; } = driverId;
}

public static class DriverPackagePreflight
{
    public static void Verify(string staging, IEnumerable<InstallDriver> drivers, bool requireIsolatedDirectory = false)
    {
        foreach (var driver in drivers)
            Inspect(staging, driver, requireIsolatedDirectory);
    }

    internal static DriverPackageInspection Inspect(string staging, InstallDriver driver, bool requireIsolatedDirectory = false)
    {
        try
        {
            if (RuntimeInformation.OSArchitecture != RuntimeInformation.ProcessArchitecture
                || !driver.Architecture.Equals(RuntimeInformation.OSArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
                throw new PlatformNotSupportedException("Use a native Windows installer matching the driver architecture.");
            string inf = Paths.Under(staging, driver.Inf);
            string catalog = Paths.Under(staging, driver.Catalog);
            if (driver.Mode == "store" || requireIsolatedDirectory)
            {
                if (!driver.Inf.Contains('/'))
                    throw new InvalidDataException("Place each driver package in a dedicated payload subdirectory.");
                string directory = Path.GetDirectoryName(inf)!;
                var expected = driver.PayloadPaths(0)
                    .Select(item => Paths.Under(staging, item.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var pending = new Stack<string>();
                pending.Push(directory);
                while (pending.TryPop(out string? current))
                    foreach (string member in Directory.EnumerateFileSystemEntries(current))
                    {
                        Paths.NoLinks(member);
                        if (Directory.Exists(member))
                            pending.Push(member);
                        else if (!expected.Remove(member))
                            throw new InvalidDataException("The driver directory contains an undeclared file.");
                    }
                if (expected.Count != 0)
                    throw new InvalidDataException("The driver directory is missing declared files.");
                WindowsDriverStore.RejectSecondaryInf(inf);
            }
            var inspected = WindowsDriverStore.InspectPackage(inf, driver.Architecture, driver.Members,
                rootHardwareId: driver.Mode == "root" ? driver.HardwareId : null);
            if (!string.Equals(inspected.Inf.Catalog, catalog, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SetupAPI resolved a different catalog than the declared file.");
            return inspected;
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidDataException
            or UnauthorizedAccessException or NotSupportedException)
        {
            throw new DriverPackageValidationException(driver.Id, error);
        }
    }
}
