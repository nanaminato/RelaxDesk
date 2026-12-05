using System.Text.Json.Serialization;

namespace RelaxPack.Core;

public sealed record InstallDriver(string Id, string Inf, string Catalog, string Architecture, string Mode, string[] Members,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HardwareId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Component = null)
{
    public static void ValidateManifestMode(Manifest manifest)
    {
        bool includesDrivers = manifest.Drivers is { Length: > 0 };
        if ((manifest.DriverValidationOnly || manifest.DriverStoreDeployment) != includesDrivers
            || (manifest.SharedDriverClaims && !manifest.DriverStoreDeployment)
            || (manifest.DriverUpgradeRecovery && !manifest.SharedDriverClaims)
            || (manifest.DriverValidationOnly && (manifest.DriverStoreDeployment || manifest.RegisterInstalledApp))
            || manifest.DriverDeviceDeployment != (manifest.DriverStoreDeployment &&
                manifest.Drivers?.Any(driver => driver.Mode != "store") == true))
            throw ProjectValidation.Error("$.drivers", "Driver declarations do not match the requested package mode.");
    }

    public static void Validate(InstallDriver[]? drivers, string? scope, IReadOnlySet<string> components)
    {
        if (drivers is not { Length: > 0 })
            return;
        if (scope != "machine")
            throw ProjectValidation.Error("$.scope", "Select machine scope for driver packages.");
        if (drivers.Length > 16)
            throw ProjectValidation.Error("$.drivers", "Configure at most 16 driver packages.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hardware = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packageFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < drivers.Length; index++)
        {
            var driver = drivers[index];
            string field = $"$.drivers[{index}]";
            if (driver is null)
                throw ProjectValidation.Error(field, "Supply a driver object.");
            if (!Paths.IsProductId(driver.Id) || !ids.Add(driver.Id))
                throw ProjectValidation.Error(field + ".id", "Use a unique stable driver ID.");
            CheckPath(driver.Inf, field + ".inf", ".inf");
            CheckPath(driver.Catalog, field + ".catalog", ".cat");
            if (!string.Equals(DirectoryOf(driver.Inf), DirectoryOf(driver.Catalog), StringComparison.OrdinalIgnoreCase))
                throw ProjectValidation.Error(field + ".catalog", "Place the catalog in the INF directory.");
            if (driver.Architecture is not ("x64" or "arm64"))
                throw ProjectValidation.Error(field + ".architecture", "Choose x64 or arm64.");
            if (driver.Mode is not ("store" or "pnp" or "root"))
                throw ProjectValidation.Error(field + ".mode", "Choose store, pnp, or root.");
            if (driver.Component is { } component && !components.Contains(component))
                throw ProjectValidation.Error(field + ".component", "Choose a declared component or omit it.");
            if (driver.Mode == "store" ? driver.HardwareId is not null
                : !IsHardwareId(driver.HardwareId, driver.Mode == "root") || !hardware.Add(driver.HardwareId!))
                throw ProjectValidation.Error(field + ".hardwareId", "Supply a unique hardware ID for pnp or root mode, or omit it for store mode.");
            if (driver.Members is not { Length: > 0 and <= 512 })
                throw ProjectValidation.Error(field + ".members", "List 1 to 512 files relative to the INF, including a SYS.");

            for (int memberIndex = 0; memberIndex < driver.Members.Length; memberIndex++)
            {
                string member = driver.Members[memberIndex];
                string memberField = field + $".members[{memberIndex}]";
                CheckPath(member, memberField);
                string extension = Path.GetExtension(member);
                if (extension.Equals(".cat", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".inf", StringComparison.OrdinalIgnoreCase))
                    throw ProjectValidation.Error(memberField, "Declare the INF and catalog separately.");
            }
            if (!driver.Members.Any(path => Path.GetExtension(path).Equals(".sys", StringComparison.OrdinalIgnoreCase)))
                throw ProjectValidation.Error(field + ".members", "Include at least one SYS.");
            foreach (var (path, inputField) in driver.PayloadPaths(index))
                if (!packageFiles.Add(path))
                    throw ProjectValidation.Error(inputField, "A driver payload path may appear only once.");
        }
    }

    public IEnumerable<(string Path, string Field)> PayloadPaths(int index)
    {
        string field = $"$.drivers[{index}]";
        yield return (Inf, field + ".inf");
        yield return (Catalog, field + ".catalog");
        string directory = DirectoryOf(Inf);
        for (int member = 0; member < Members.Length; member++)
            yield return (directory + Members[member], field + $".members[{member}]");
    }

    private static string DirectoryOf(string path) => path[..(path.LastIndexOf('/') + 1)];

    private static void CheckPath(string path, string field, string? extension = null)
    {
        try { Paths.ValidatePayloadPath(path); }
        catch (InvalidDataException error) { throw ProjectValidation.Error(field, error.Message); }
        if (extension is not null && !Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw ProjectValidation.Error(field, $"Choose a {extension} payload file.");
    }

    private static bool IsHardwareId(string? id, bool root) =>
        id is { Length: > 0 and <= 200 } && id.Contains('\\')
        && id.Split('\\').All(part => part.Length > 0
            && part.All(value => char.IsAsciiLetterOrDigit(value) || value is '_' or '-' or '&' or '.' or '+'))
        && id.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase) == root;
}
