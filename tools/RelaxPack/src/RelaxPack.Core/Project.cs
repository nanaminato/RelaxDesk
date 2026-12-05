using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RelaxPack.Core;

public sealed record Product(string Id, string Name, string Version, string Publisher);
public sealed record Source(string Directory, string Destination = "", string[]? Include = null, string[]? Exclude = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Component = null)
{
    public static Source FromDirectory(string directory, string projectPath)
    {
        directory = Path.GetFullPath(directory);
        projectPath = Path.GetFullPath(projectPath);
        string source = Path.GetRelativePath(Path.GetDirectoryName(projectPath)!, directory);
        string relativeProject = Path.GetRelativePath(directory, projectPath);
        bool projectInPayload = !Path.IsPathRooted(relativeProject) && relativeProject != ".."
            && !relativeProject.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        return new Source(source, Exclude: projectInPayload ? [relativeProject.Replace('\\', '/')] : null);
    }
}
public sealed record InstallComponent(string Id, string Name, bool Default = false);
public sealed record ComponentText(string Component, string Language, string Name, string Description);
public sealed record Shortcut(string Name, string Location, string Target,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Group = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Component = null)
{
    public static void Validate(Shortcut[]? shortcuts, IReadOnlySet<string>? components = null)
    {
        if (shortcuts is null)
            return;
        if (shortcuts.Length > 32)
            throw ProjectValidation.Error("$.shortcuts", "Configure at most 32 shortcuts.");
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < shortcuts.Length; index++)
        {
            var shortcut = shortcuts[index];
            string field = $"$.shortcuts[{index}]";
            if (shortcut is null)
                throw ProjectValidation.Error(field, "Supply a shortcut object or remove this entry.");
            bool validDestination;
            try
            {
                validDestination = IsDestination(shortcut.Name, shortcut.Location, shortcut.Group);
            }
            catch (InvalidDataException error)
            {
                throw ProjectValidation.Error(field, error.Message);
            }
            if (!validDestination)
                throw ProjectValidation.Error(field, "Choose desktop or startMenu and use a single Windows filename for the name and optional Start menu group.");
            if (!destinations.Add($"{shortcut.Location}/{shortcut.Group}/{shortcut.Name}"))
                throw ProjectValidation.Error(field + ".name", "Choose a unique shortcut name at this location.");
            try
            {
                Paths.ValidatePayloadPath(shortcut.Target);
            }
            catch (InvalidDataException error)
            {
                throw ProjectValidation.Error(field + ".target", error.Message);
            }
            if (shortcut.Component is not null && (components is null || !components.Contains(shortcut.Component)))
                throw ProjectValidation.Error(field + ".component", "Choose a declared component ID or omit the component.");
            if (!Path.GetExtension(shortcut.Target).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw ProjectValidation.Error(field + ".target", "Choose a packaged .exe for the shortcut.");
        }
    }

    public static bool IsDestination(string name, string location, string? group = null)
    {
        if (name is not { Length: > 0 and <= 100 } || name.Contains('/') || location is not ("desktop" or "startMenu"))
            return false;
        Paths.ValidateRelative(name);
        if (group is not null)
        {
            if (location != "startMenu" || group.Length is < 1 or > 100 || group.Contains('/')
                || group.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                return false;
            Paths.ValidateRelative(group);
        }
        return true;
    }
}
public sealed record OwnedShortcut(string Name, string Location, byte[] Contents,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Group = null);
public sealed record Project(int SchemaVersion, Product Product, Source[] Sources, bool PortableZip = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RuntimeRequirement[]? RuntimeRequirements = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LicenseText[]? Licenses = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstallerBranding[]? Branding = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Icon = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstallComponent[]? Components = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ComponentText[]? ComponentTranslations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InstallDirectory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Shortcut[]? Shortcuts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegistryString[]? Registry = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UserEnvironmentVariable[]? EnvironmentVariables = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstallAction[]? Actions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Scope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstallService[]? Services = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Compression = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RegisterInstalledApp = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstallerCatalog[]? InstallerCatalogs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InstalledAppIcon = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LaunchAfterInstall = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstallDriver[]? Drivers = null)
{
    public void Validate()
    {
        if (SchemaVersion != 1)
            throw ProjectValidation.Error("$.schemaVersion", "$.schemaVersion must be 1.");
        if (Compression is not (null or "optimal" or "fastest" or "smallestSize" or "solidBrotli" or "solidBrotliDedup" or "none"))
            throw ProjectValidation.Error("$.compression", "$.compression must be optimal, fastest, smallestSize, solidBrotli, solidBrotliDedup, or none.");
        if (Product is null)
            throw ProjectValidation.Error("$.product", "$.product must contain id, name, version and publisher.");
        if (!Paths.IsProductId(Product.Id))
            throw ProjectValidation.Error("$.product.id", "$.product.id must be 1–80 ASCII letters, digits, dots, or hyphens.");
        if (string.IsNullOrWhiteSpace(Product.Name))
            throw ProjectValidation.Error("$.product.name", "$.product.name is required.");
        if (string.IsNullOrWhiteSpace(Product.Publisher))
            throw ProjectValidation.Error("$.product.publisher", "$.product.publisher is required.");
        if (!Paths.IsVersion(Product.Version))
            throw ProjectValidation.Error("$.product.version", "$.product.version must have 2–4 numeric parts.");
        RelaxPack.Core.InstallDirectory.ValidateScope(Scope, InstallDirectory, Product.Id,
            Shortcuts is { Length: > 0 } || Registry is { Length: > 0 }
            || EnvironmentVariables is { Length: > 0 } || Actions is { Length: > 0 });
        ValidateInstalledAppIcon(InstalledAppIcon, RegisterInstalledApp);
        ValidateLaunchAfterInstall(LaunchAfterInstall, Scope);
        RegistryString.Validate(Registry);
        UserEnvironmentVariable.Validate(EnvironmentVariables);
        InstallAction.Validate(Actions);
        InstallService.Validate(Services, Product.Id, Scope);
        if (Sources is null || Sources.Length == 0)
            throw ProjectValidation.Error("$.sources", "$.sources must contain at least one file source.");
        LicenseText.Validate(Licenses);
        InstallerBranding.Validate(Branding);
        InstallerCatalog.Validate(InstallerCatalogs);
        var components = ValidateComponents(Components);
        InstallDriver.Validate(Drivers, Scope, components);
        RuntimeRequirement.Validate(RuntimeRequirements, components);
        Shortcut.Validate(Shortcuts, components);
        ValidateComponentTranslations(ComponentTranslations, components);
        if (Icon is not null && (Path.IsPathRooted(Icon)
            || !Path.GetExtension(Icon).Equals(".ico", StringComparison.OrdinalIgnoreCase)))
            throw ProjectValidation.Error("$.icon", "$.icon must be a project-relative .ico file.");
        for (int index = 0; index < Sources.Length; index++)
        {
            Source source = Sources[index];
            if (source is null || string.IsNullOrWhiteSpace(source.Directory) || Path.IsPathRooted(source.Directory))
                throw ProjectValidation.Error($"$.sources[{index}].directory", $"$.sources[{index}].directory must be relative to the project.");
            if (source.Destination != "")
            {
                try
                {
                    Paths.ValidateRelative(source.Destination);
                }
                catch (InvalidDataException error)
                {
                    throw ProjectValidation.Error($"$.sources[{index}].destination", error.Message);
                }
            }
            if (source.Component is not null && !components.Contains(source.Component))
                throw ProjectValidation.Error($"$.sources[{index}].component", $"$.sources[{index}].component refers to an unknown component.");
            ValidatePatterns(source.Include, $"$.sources[{index}].include");
            ValidatePatterns(source.Exclude, $"$.sources[{index}].exclude");
        }
    }

    private static void ValidatePatterns(string[]? patterns, string path)
    {
        if (patterns is null)
            return;
        for (int index = 0; index < patterns.Length; index++)
        {
            string pattern = patterns[index];
            if (string.IsNullOrWhiteSpace(pattern) || pattern.Contains('\\') || pattern.Contains(':'))
                throw ProjectValidation.Error($"{path}[{index}]", "Use a nonempty relative pattern with forward slashes.");
        }
    }

    internal static void ValidateLaunchAfterInstall(string? executable, string? scope)
    {
        if (executable is null) return;
        Paths.ValidatePayloadPath(executable);
        if (scope == "machine" || !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw ProjectValidation.Error("$.launchAfterInstall", "Choose a packaged .exe for a user-scope installation.");
    }

    internal static void ValidateInstalledAppIcon(string? icon, bool register)
    {
        if (icon is null) return;
        Paths.ValidatePayloadPath(icon);
        if (!register || !(Path.GetExtension(icon).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(icon).Equals(".ico", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("$.installedAppIcon requires registerInstalledApp and a packaged .exe or .ico.");
    }

    internal static HashSet<string> ValidateComponents(InstallComponent[]? components)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var component in components ?? [])
        {
            string field = $"$.components[{ids.Count}]";
            if (component is null)
                throw ProjectValidation.Error(field, "Supply a component object or remove this entry.");
            if (!Paths.IsProductId(component.Id) || !ids.Add(component.Id))
                throw ProjectValidation.Error(field + ".id", "Choose a unique component ID using letters, digits, dots, or hyphens.");
            if (string.IsNullOrWhiteSpace(component.Name) || component.Name.Any(char.IsControl))
                throw ProjectValidation.Error(field + ".name", "Enter a component name without control characters.");
        }
        return ids;
    }

    internal static void ValidateComponentTranslations(ComponentText[]? translations, HashSet<string> componentIds)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in translations ?? [])
            if (entry is null || !componentIds.Contains(entry.Component) || !Paths.IsLanguageTag(entry.Language)
                || string.IsNullOrWhiteSpace(entry.Name) || entry.Name.Length > 100 || entry.Name.Any(char.IsControl)
                || string.IsNullOrWhiteSpace(entry.Description) || entry.Description.Length > 500 || entry.Description.Any(char.IsControl)
                || !keys.Add($"{entry.Component}/{entry.Language}"))
                throw ProjectValidation.Error($"$.componentTranslations[{keys.Count}]", "Choose a declared component and a unique language for it, and supply a single-line name and description.");
    }
}

public sealed record PayloadFile(string Path, long Bytes, string Sha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Component = null);
public sealed record InstalledDriverDevice(string DriverId, string InstanceId);

public sealed record Manifest(int Format, Product Product, PayloadFile[] Files,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RuntimeRequirement[]? RuntimeRequirements = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LicenseText[]? Licenses = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstallerBranding[]? Branding = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstallComponent[]? Components = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? SelectedComponents = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ComponentText[]? ComponentTranslations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InstallDirectory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Shortcut[]? Shortcuts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OwnedShortcut[]? OwnedShortcuts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegistryString[]? Registry = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegistryString[]? OwnedRegistry = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UserEnvironmentVariable[]? EnvironmentVariables = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstallAction[]? Actions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Scope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstallService[]? Services = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RegisterInstalledApp = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstallerCatalog[]? InstallerCatalogs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InstalledAppIcon = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LaunchAfterInstall = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstallDriver[]? Drivers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DriverValidationOnly = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DriverStoreDeployment = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DriverDeviceDeployment = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SharedDriverClaims = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DriverUpgradeRecovery = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstalledDriverDevice[]? DriverDeviceInstances = null);

public sealed record InstallerBranding(string Language, string Title, string Description)
{
    public static void Validate(InstallerBranding[]? branding)
    {
        if (branding is null)
            return;
        var languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < branding.Length; index++)
        {
            var entry = branding[index];
            string field = $"$.branding[{index}]";
            if (entry is null)
                throw ProjectValidation.Error(field, "Supply a branding entry or remove it.");
            if (!Paths.IsLanguageTag(entry.Language) || !languages.Add(entry.Language))
                throw ProjectValidation.Error(field + ".language", "Use a unique language tag.");
            if (string.IsNullOrWhiteSpace(entry.Title) || entry.Title.Length > 100 || entry.Title.Any(char.IsControl))
                throw ProjectValidation.Error(field + ".title", "Enter a single-line title of up to 100 characters.");
            if (string.IsNullOrWhiteSpace(entry.Description) || entry.Description.Length > 500 || entry.Description.Any(char.IsControl))
                throw ProjectValidation.Error(field + ".description", "Enter a single-line description of up to 500 characters.");
        }
        if (!languages.Contains("en-US"))
            throw ProjectValidation.Error("$.branding", "Add an en-US branding entry as fallback.");
    }
}

public sealed record LicenseText(string Language, string Text)
{
    public static void Validate(LicenseText[]? licenses)
    {
        if (licenses is null)
            return;
        var languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var license in licenses)
        {
            if (license is null || !Paths.IsLanguageTag(license.Language)
                || string.IsNullOrWhiteSpace(license.Text) || license.Text.Length > 64 * 1024
                || license.Text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
                || !languages.Add(license.Language))
                throw ProjectValidation.Error($"$.licenses[{languages.Count}]", "Use a unique language tag and nonempty plain text up to 64 Ki characters.");
        }
        if (!languages.Contains("en-US"))
            throw ProjectValidation.Error("$.licenses", "Add an en-US license entry as fallback.");
    }
}

public sealed record RuntimeRequirement(string Framework, string MinimumVersion, string Architecture,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ExactVersion = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RollForward = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Component = null)
{
    private static readonly string[] Policies = ["Disable", "LatestPatch", "Minor", "LatestMinor", "Major", "LatestMajor"];

    public static string? CanonicalPolicy(string? policy) =>
        Policies.FirstOrDefault(value => value.Equals(policy, StringComparison.OrdinalIgnoreCase));

    public bool Accepts(Version installed)
    {
        if (installed.Build < 0 || installed.Revision != -1)
            return false;
        var minimum = Version.Parse(MinimumVersion);
        if (ExactVersion)
            return installed == minimum;
        return installed >= minimum && (RollForward switch
        {
            "Major" or "LatestMajor" => true,
            "Minor" or "LatestMinor" => installed.Major == minimum.Major,
            _ => installed.Major == minimum.Major && installed.Minor == minimum.Minor
        });
    }

    public static RuntimeRequirement[] ForSelection(RuntimeRequirement[]? requirements, IReadOnlySet<string> selected) =>
        (requirements ?? []).Where(item => item.Component is null || selected.Contains(item.Component))
            .Select(item => item with { Component = null }).Distinct().ToArray();

    public static void Validate(RuntimeRequirement[]? requirements, IReadOnlySet<string>? components = null)
    {
        var seen = new HashSet<RuntimeRequirement>();
        foreach (var requirement in requirements ?? [])
        {
            string field = $"$.runtimeRequirements[{seen.Count}]";
            if (requirement is null)
                throw ProjectValidation.Error(field, "Supply a runtime requirement object or remove this entry.");
            if (requirement.Framework is not ("Microsoft.NETCore.App" or "Microsoft.WindowsDesktop.App" or "Microsoft.AspNetCore.App"))
                throw ProjectValidation.Error(field + ".framework", "Choose Microsoft.NETCore.App, Microsoft.WindowsDesktop.App, or Microsoft.AspNetCore.App.");
            if (requirement.Architecture is not ("x64" or "x86" or "arm64"))
                throw ProjectValidation.Error(field + ".architecture", "Choose x64, x86, or arm64.");
            if (requirement.Component is { } component && components?.Contains(component) != true)
                throw ProjectValidation.Error(field + ".component", "Choose an existing component or omit this field.");
            if (!Paths.IsVersion(requirement.MinimumVersion) || requirement.MinimumVersion.Count(c => c == '.') != 2)
                throw ProjectValidation.Error(field + ".minimumVersion", "Use a runtime version in major.minor.patch form.");
            if (requirement.RollForward is not (null or "Minor" or "LatestMinor" or "Major" or "LatestMajor")
                || (requirement.ExactVersion && requirement.RollForward is not null))
                throw ProjectValidation.Error(field + ".rollForward",
                    "Choose Minor, LatestMinor, Major, or LatestMajor, or omit rollForward. Do not combine it with exactVersion.");
            var canonical = requirement.Component is null
                ? requirement : requirement with { Component = requirement.Component.ToUpperInvariant() };
            if (!seen.Add(canonical))
                throw ProjectValidation.Error(field, "Remove the duplicate runtime requirement.");
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(Project))]
[JsonSerializable(typeof(Manifest))]
[JsonSerializable(typeof(PayloadFile[]))]
[JsonSerializable(typeof(CommandResult))]
public partial class PackJson : JsonSerializerContext;

public sealed record BuildArtifact(string Path, long Bytes, string Sha256);
public sealed record JsonDiagnostic(string? Path, long? Line, long? ByteColumn);
public sealed record CommandWarning(string Code, string Path);

public sealed record CommandResult(string Code, string Message, string[]? Artifacts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BuildArtifact[]? ArtifactDetails = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonDiagnostic? Diagnostic = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CommandWarning[]? Warnings = null);

public static partial class Paths
{
    internal static bool IsLanguageTag(string? tag) => tag is { Length: > 0 and <= 35 }
        && tag.Split('-').All(part => part.Length != 0 && part.All(char.IsAsciiLetterOrDigit));

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9.-]{0,79}\\z")]
    private static partial Regex ProductIdPattern();

    [GeneratedRegex("^[0-9]+(?:\\.[0-9]+){1,3}\\z")]
    private static partial Regex VersionPattern();

    public const string ReceiptName = ".relaxpack.json";

    public static bool IsProductId(string? id) => id is not null && ProductIdPattern().IsMatch(id)
        && IsSegment(id);

    public static bool IsVersion(string? value) => value is not null && VersionPattern().IsMatch(value)
        && Version.TryParse(value, out _);

    public static void ValidateRelative(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Split('/').Any(segment => !IsSegment(segment)))
            throw new InvalidDataException($"Invalid relative Windows path: {path}");
    }

    private static bool IsSegment(string segment)
    {
        if (segment.Length is 0 or > 255 || segment.EndsWith('.') || segment.EndsWith(' ')
            || segment.IndexOfAny(['\\', ':', '<', '>', '"', '|', '?', '*']) >= 0
            || segment.Any(char.IsControl))
            return false;
        string stem = segment.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            && !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal)
                || stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]));
    }

    public static string Under(string root, string relative)
    {
        ValidateRelative(relative);
        return Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    public static void ValidatePayloadPath(string? path)
    {
        ValidateRelative(path);
        if (path!.Split('/')[0].Equals(ReceiptName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Reserved installation path: {path}");
    }

    public static void NoLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"Reparse point is forbidden: {current}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
