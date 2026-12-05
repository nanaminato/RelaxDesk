using RelaxPack.Core;
using System.Text.Json.Serialization;

namespace RelaxPack.Compiler;

public sealed record PlannedOperation(string Id, string[] AppliesTo, string RequiredAccess, string FailureBehavior);
public sealed record PlannedAction(InstallAction Action, string RequiredAccess, string FailureBehavior);
public sealed record PlannedInstalledApp(string RegistryHive, string RegistryKey, string? IconDestination);
public sealed record PlannedRegistryTarget(string Hive, string Key, string Name, string ValueType);
public sealed record PlannedDriver(InstallDriver Package, string RequiredAccess, string Status, string[] Effects);

public sealed record DeploymentPlan(int FormatVersion, Product Product, string Scope, string DirectoryTemplate,
    string ResolvedRelativeDirectory, string[] SelectedComponents, RuntimeRequirement[] RuntimeRequirements,
    bool RequiresLicenseAcceptance, PlannedFile[] Files, Shortcut[] Shortcuts, RegistryString[] Registry,
    UserEnvironmentVariable[] EnvironmentVariables, PlannedAction[] ExternalActions, InstallService[] Services, PlannedOperation[] Operations,
    PlannedInstalledApp? InstalledApp = null, string? LaunchAfterInstall = null, long PayloadBytes = 0)
{
    public PlannedRegistryTarget[] RegistryTargets { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlannedDriver[]? Drivers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CompilationBlocker { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DriverCompileOption { get; init; }

    public static DeploymentPlan Create(Project project, string projectPath, string[]? components = null)
    {
        var files = PackageCompiler.Plan(project, projectPath);
        var selected = ComponentSelection.Resolve(project.Components, components);
        var requirements = RuntimeRequirement.ForSelection(project.RuntimeRequirements, selected);
        var deployed = files.Where(file => file.Component is null || selected.Contains(file.Component)).ToArray();
        var configuredDrivers = project.Drivers ?? [];
        var drivers = configuredDrivers.Where(driver => driver.Component is null || selected.Contains(driver.Component)).ToArray();
        bool changesDevice = configuredDrivers.Any(driver => driver.Mode != "store");
        long payloadBytes;
        try { payloadBytes = deployed.Sum(file => new FileInfo(file.Source).Length); }
        catch (OverflowException)
        {
            throw ProjectValidation.Error("$.sources", "Selected payload exceeds the supported size. Split the files into smaller packages.");
        }
        var destinations = deployed.Select(file => file.Destination).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shortcuts = (project.Shortcuts ?? []).Where(item => destinations.Contains(item.Target)
            && (item.Component is null || selected.Contains(item.Component))).ToArray();
        bool machine = project.Scope == "machine";
        string directory = machine ? InstallDirectory.MachineDefault : project.InstallDirectory ?? InstallDirectory.Default;
        return new DeploymentPlan(1, project.Product, machine ? "machine" : "user", directory,
            machine ? $"RelaxPack.{project.Product.Id}/App" : InstallDirectory.RelativePath(directory, project.Product.Id),
            (project.Components ?? []).Where(component => selected.Contains(component.Id)).Select(component => component.Id).ToArray(),
            requirements, project.Licenses is not null,
            deployed, shortcuts, project.Registry ?? [], project.EnvironmentVariables ?? [],
            (project.Actions ?? []).Select(action => new PlannedAction(action, "execute-with-setup-token",
                action.Phase is "preInstall" or "preUninstall" ? "abort-before-file-commit" : "report-after-file-commit")).ToArray(),
            project.Services ?? [],
            [
                new("verify-package", ["install", "upgrade", "repair", "uninstall"], "read-package", "abort-before-transaction"),
                .. PreflightOperations(project, machine),
                new("acquire-transaction-lock", ["install", "upgrade", "repair", "uninstall"],
                    "exclusive-write-access-to-install-parent", "abort-if-another-transaction-holds-the-lock"),
                new("recover-interrupted-transaction", ["install", "upgrade", "repair", "uninstall"],
                    "read-and-write-owned-installation-state", "restore-verified-backup-or-resume-uninstall-cleanup"),
                new("verify-installed-files", ["upgrade", "repair", "uninstall"], "read-and-probe-owned-files", "abort-before-replacement"),
                .. requirements.Length > 0 ? new PlannedOperation[]
                {
                    new("verify-dotnet-runtime", ["install", "upgrade", "repair"],
                        "read-dotnet-runtime-directories", "abort-before-staging")
                } : [],
                .. ActionConsentOperations(project.Actions),
                new("check-staging-space", ["install", "upgrade", "repair"], "read-destination-volume", "abort-before-staging"),
                new("stage-and-verify", ["install", "upgrade", "repair"], "write-install-parent", "discard-staging"),
                .. drivers.Length > 0 ? new PlannedOperation[]
                {
                    new("verify-driver-packages", ["install", "upgrade", "repair"], "read-protected-staging-and-windows-catalog-trust",
                        "abort-before-replacement")
                } : [],
                .. drivers.Any(driver => driver.Mode != "store") ? new PlannedOperation[]
                {
                    new("verify-driver-device-targets", ["install", "upgrade", "repair"], "read-windows-device-state",
                        "abort-before-replacement")
                } : [],
                new("replace-installation", ["upgrade", "repair"], "rename-in-install-parent", "restore-backup-if-replacement-fails"),
                new("publish-new-installation", ["install"], "rename-in-install-parent", "discard-staging"),
                .. drivers.Length > 0 ? new PlannedOperation[]
                {
                    new("remove-driver-deployments", ["uninstall"], "administrator-token",
                        "retain-maintenance-files-and-driver-recovery-records-until-confirmed")
                } : [],
                new("remove-installation", ["uninstall"], "rename-in-install-parent", "resume-verified-cleanup-after-rename"),
                .. IntegrationOperations(project, shortcuts.Length != 0),
                .. drivers.Length > 0 ? new PlannedOperation[]
                {
                    new("publish-driver-deployments", ["install", "upgrade", "repair"], "administrator-token",
                        "retain-driver-recovery-records-and-any-backup-if-not-confirmed")
                } : [],
                .. project.RegisterInstalledApp ? new PlannedOperation[]
                {
                    new("register-installed-app", ["install", "upgrade", "repair", "uninstall"],
                        machine ? "write-machine-registry-and-program-files" : "write-current-user-registry-and-local-app-data",
                        "reconcile-owned-registry-values-on-retry")
                } : [],
                .. project.LaunchAfterInstall is not null ? new PlannedOperation[]
                {
                    new("offer-launch", ["install", "upgrade"], "graphical-non-elevated-user-confirmation",
                        "report-launch-error-and-retain-installed-application")
                } : []
            ], project.RegisterInstalledApp
                ? new PlannedInstalledApp(machine ? "HKLM" : "HKCU", InstalledAppRegistration.Key(project.Product.Id), project.InstalledAppIcon)
                : null, project.LaunchAfterInstall, payloadBytes)
        {
            Drivers = configuredDrivers.Length == 0 ? null : drivers.Select(driver =>
                new PlannedDriver(driver, "administrator-token",
                    driver.Mode == "store" ? "requires-explicit-store-deployment" : "requires-explicit-device-deployment",
                    driver.Mode switch
                    {
                        "root" => ["stage-driver-store", "create-and-bind-owned-root-device", "remove-owned-root-device-on-uninstall",
                            "release-owned-store-claim-on-uninstall"],
                        "pnp" => ["stage-driver-store", "bind-matching-device-instance", "restore-prior-binding-on-uninstall",
                            "release-owned-store-claim-on-uninstall"],
                        _ => ["stage-driver-store", "release-owned-store-claim-on-uninstall"]
                    })).ToArray(),
            CompilationBlocker = configuredDrivers.Length > 0 ? "DRIVER_DEPLOYMENT_UNAVAILABLE" : null,
            DriverCompileOption = configuredDrivers.Length == 0 ? null
                : changesDevice ? "--driver-device-deployment" : "--driver-store-deployment",
            RegistryTargets =
            [
                .. (project.Registry ?? []).Select(entry => new PlannedRegistryTarget("HKCU", entry.Key, entry.Name, entry switch
                {
                    { ExpandString: true } => "REG_EXPAND_SZ",
                    { Qword: true } => "REG_QWORD",
                    { Dword: true } => "REG_DWORD",
                    _ => "REG_SZ"
                })),
                .. (project.EnvironmentVariables ?? []).Select(entry => new PlannedRegistryTarget("HKCU", "Environment", entry.Name, "REG_SZ"))
            ]
        };
    }

    private static IEnumerable<PlannedOperation> ActionConsentOperations(InstallAction[]? actions)
    {
        if (actions is not { Length: > 0 })
            yield break;
        var operations = new List<string>();
        if (actions.Any(action => action.Phase is "preInstall" or "postInstall"))
            operations.AddRange(["install", "upgrade"]);
        if (actions.Any(action => action.Phase is "preUninstall" or "postUninstall"))
            operations.Add("uninstall");
        yield return new("authorize-external-actions", operations.ToArray(),
            "interactive-consent-or-silent-allow-actions-option", "cancel-before-file-commit");
    }

    private static IEnumerable<PlannedOperation> PreflightOperations(Project project, bool machine)
    {
        if (machine)
            yield return new("authorize-machine-installation", ["install", "upgrade", "repair", "uninstall"],
                "administrator-token-via-uac-or-pre-elevated-silent-process", "abort-before-transaction");
        if (project.Licenses is not null)
            yield return new("accept-license", ["install", "upgrade", "repair"],
                "interactive-consent-or-silent-accept-license-option", "cancel-before-transaction");
    }

    private static IEnumerable<PlannedOperation> IntegrationOperations(Project project, bool hasSelectedShortcuts)
    {
        string[] lifecycle = ["install", "upgrade", "repair", "uninstall"];
        const string recoverOwnedState = "revert-owned-state-on-upgrade-failure-or-reconcile-on-retry";
        if (hasSelectedShortcuts)
            yield return new("reconcile-shortcuts", lifecycle, "write-current-user-shell-folders", recoverOwnedState);
        if (project.Registry is { Length: > 0 })
            yield return new("reconcile-registry", lifecycle, "write-current-user-software-registry", recoverOwnedState);
        if (project.EnvironmentVariables is { Length: > 0 })
            yield return new("reconcile-environment", lifecycle, "write-current-user-environment-registry", recoverOwnedState);
        if (project.Services is { Length: > 0 })
            yield return new("reconcile-services", lifecycle, "administer-local-service-control-manager", recoverOwnedState);
    }
}
