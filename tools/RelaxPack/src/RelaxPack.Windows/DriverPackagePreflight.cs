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
    public static void Verify(string staging, IEnumerable<InstallDriver> drivers)
    {
        foreach (var driver in drivers)
        {
            try
            {
                if (RuntimeInformation.OSArchitecture != RuntimeInformation.ProcessArchitecture
                    || !driver.Architecture.Equals(RuntimeInformation.OSArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
                    throw new PlatformNotSupportedException("Use a native Windows installer matching the driver architecture.");
                string inf = Paths.Under(staging, driver.Inf);
                string catalog = Paths.Under(staging, driver.Catalog);
                var inspected = WindowsDriverStore.InspectPackage(inf, driver.Architecture, driver.Members);
                if (!string.Equals(inspected.Inf.Catalog, catalog, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SetupAPI resolved a different catalog than the declared file.");
            }
            catch (Exception error) when (error is Win32Exception or IOException or InvalidDataException
                or UnauthorizedAccessException or NotSupportedException)
            {
                throw new DriverPackageValidationException(driver.Id, error);
            }
        }
    }
}
