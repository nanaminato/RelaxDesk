using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public sealed record DriverInstallationObservation(string ProductId, string? Version, string State, bool HasBackup,
    InstalledDriverObservation[] Drivers);

public static class Installer
{
    public static DriverInstallationObservation InspectMachineDrivers(string productId)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows is required.");
        string root = MachineInstall.Destination(productId);
        string container = Path.GetDirectoryName(root)!;
        Paths.NoLinks(container);
        if (!Directory.Exists(container))
            return new DriverInstallationObservation(productId, null, "not-installed", false, []);
        MachineInstall.Prepare(root, productId, createIfMissing: false);
        string backup = root + ".relaxpack-backup";
        string removal = root + ".relaxpack-removal";
        bool hasBackup = Directory.Exists(backup);
        if (Directory.Exists(removal) && (Directory.Exists(root) || hasBackup))
            throw new IOException("Conflicting installation state. Preserve the directories and inspect them before retrying.");
        string location = Directory.Exists(root) ? root
            : Directory.Exists(removal) ? removal
            : hasBackup ? backup : root;
        string state = location == backup ? "backup-only" : location == removal ? "uninstall-cleanup" : "installed";
        var receipt = ReadReceipt(location, productId);
        if (receipt is null)
            return new DriverInstallationObservation(productId, null, "not-installed", hasBackup, []);
        if (receipt.Scope != "machine" || receipt.DriverValidationOnly)
            throw new InvalidDataException("Invalid machine driver installation receipt.");
        InstallDriver.ValidateManifestMode(receipt);
        InstallDriver.Validate(receipt.Drivers, receipt.Scope,
            (receipt.Components ?? []).Select(component => component.Id).ToHashSet(StringComparer.OrdinalIgnoreCase));
        DriverStoreProductDeployment.ValidateDeviceInstances(receipt);
        var drivers = new DriverStoreProductDeployment(container, _ => { }).Inspect(location, receipt);
        return new DriverInstallationObservation(receipt.Product.Id, receipt.Product.Version, state, hasBackup, drivers);
    }

    public static System.Diagnostics.Process LaunchInstalledApplication(string root, PayloadFile file)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Launching the installed application requires Windows.");
        if (MachineInstall.IsAdministrator())
            throw new UnauthorizedAccessException("Launch the installed application from a non-elevated session.");
        string executable = Paths.Under(root, file.Path);
        Paths.NoLinks(executable);
        Verify(executable, file);
        var start = new System.Diagnostics.ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        return System.Diagnostics.Process.Start(start)
            ?? throw new IOException($"Could not start {file.Path}.");
    }

    public static Manifest ReadUserUninstallReceipt(string root, string productId)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows is required.");
        if (!Paths.IsProductId(productId) || !Path.IsPathFullyQualified(root))
            throw new InvalidDataException("Specify a valid product ID and an absolute installation directory.");
        if (MachineInstall.IsAdministrator())
            throw new UnauthorizedAccessException("Run receipt-based user uninstall without elevation.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        MachineInstall.PreventUserScopeOverlap(root);
        ValidateLocalDestination(root);
        return ReadUninstallReceipt(root, productId, machine: false);
    }

    public static string CheckUserDestination(string directory)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows is required.");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        MachineInstall.PreventUserScopeOverlap(root);
        ValidateLocalDestination(root);
        Paths.NoLinks(root);
        CheckNestedDestination(root);
        return root;
    }

    public static Manifest ReadMachineUninstallReceipt(string productId)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows is required.");
        string root = MachineInstall.Destination(productId);
        MachineInstall.Prepare(root, productId, createIfMissing: false);
        return ReadUninstallReceipt(root, productId, machine: true);
    }

    private static Manifest ReadUninstallReceipt(string root, string productId, bool machine)
    {
        string removal = root + ".relaxpack-removal";
        string backup = root + ".relaxpack-backup";
        Paths.NoLinks(root);
        Paths.NoLinks(removal);
        Paths.NoLinks(backup);
        if (Directory.Exists(removal) && (Directory.Exists(root) || Directory.Exists(backup)))
            throw new IOException("Conflicting installation state. Preserve the directories and inspect them before retrying.");
        var receipt = ReadInstallation(root, productId, allowMissing: false)
            ?? ReadPendingInstallation(removal, productId)
            ?? ReadInstallation(backup, productId, allowMissing: false)
            ?? throw new IOException("The product is not installed at this location.");
        if (machine ? receipt.Scope != "machine" : receipt.Scope is not (null or "user"))
            throw new InvalidDataException("The installation receipt does not match the requested scope.");
        return receipt;
    }

    public static void Apply(string root, ZipArchive? zip, Manifest manifest, string operation, Action<string> log,
        CancellationToken cancellationToken = default, Action<int, string>? reportProgress = null,
        Action? checkCancellation = null, Action? beginCommit = null, string[]? requestedComponents = null,
        Action<int>? reportTotal = null, Func<InstallComponent, bool, bool>? chooseComponent = null,
        ShortcutFolders? shortcutFolders = null, IUserRegistry? userRegistry = null,
        Func<InstallAction[], bool>? authorizeActions = null,
        Func<string, Manifest, RegistryString[]>? registerInstalledApp = null,
        Action<long, long, string>? reportBytes = null,
        Action<RuntimeRequirement[]>? verifyRuntime = null)
    {
        if (operation is not ("install" or "repair" or "uninstall"))
            throw new ArgumentException("Unrecognized installation operation.", nameof(operation));
        if (operation != "uninstall")
            ArgumentNullException.ThrowIfNull(zip);
        if (requestedComponents is not null && operation != "install")
            throw new InvalidDataException("Use --components only for install or upgrade.");
        HashSet<string>? explicitSelection = requestedComponents is null ? null
            : ComponentSelection.Resolve(manifest.Components, requestedComponents);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows is required.");

        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        bool machine = InstallDirectory.ValidateScope(manifest.Scope, manifest.InstallDirectory, manifest.Product.Id,
            manifest.Shortcuts is { Length: > 0 } || manifest.Registry is { Length: > 0 }
            || manifest.EnvironmentVariables is { Length: > 0 } || manifest.Actions is { Length: > 0 });
        InstallService.Validate(manifest.Services, manifest.Product.Id, manifest.Scope);
        InstallDriver.Validate(manifest.Drivers, manifest.Scope,
            (manifest.Components ?? []).Select(component => component.Id).ToHashSet(StringComparer.OrdinalIgnoreCase));
        InstallDriver.ValidateManifestMode(manifest);
        if (manifest.DriverValidationOnly && (operation != "install" || registerInstalledApp is not null))
            throw new InvalidDataException("Driver validation packages cannot maintain or register an installation.");
        if (machine)
            MachineInstall.Prepare(root, manifest.Product.Id, createIfMissing: operation == "install");
        else
            MachineInstall.PreventUserScopeOverlap(root);
        var drive = ValidateLocalDestination(root);
        string parent = Path.GetDirectoryName(root)!;
        Paths.NoLinks(root);
        if (operation == "install")
            CheckNestedDestination(root);
        Directory.CreateDirectory(parent);
        string lockPath = root + ".relaxpack-lock";
        Paths.NoLinks(lockPath);
        using var transaction = AcquireTransactionLock(root, lockPath);
        Paths.NoLinks(root);
        string backup = root + ".relaxpack-backup";
        Paths.NoLinks(backup);
        string removal = root + ".relaxpack-removal";
        Paths.NoLinks(removal);
        if (manifest.DriverValidationOnly && new[] { root, backup, removal }.Any(Directory.Exists))
            throw new InvalidDataException("Driver validation requires an unused product installation location.");
        if (machine)
            foreach (string directory in new[] { root, backup, removal }.Where(Directory.Exists))
            {
                var receipt = ReadPendingInstallation(directory, manifest.Product.Id);
                if (receipt is not null && (receipt.Scope != "machine"
                    || receipt.OwnedShortcuts is { Length: > 0 } || receipt.Actions is { Length: > 0 }))
                    throw new InvalidDataException("An existing receipt is incompatible with machine scope.");
            }
        var shortcuts = new ShortcutDeployment(shortcutFolders ?? ShortcutFolders.CurrentUser());
        var registry = machine
            ? new RegistryDeployment(new WindowsRegistry(machine: true), manifest.Product.Id)
            : new RegistryDeployment(userRegistry ?? new WindowsRegistry(machine: false));
        var services = machine ? new ServiceDeployment(new WindowsServiceRegistry(), root, manifest.Product.Id) : null;
        var driverStore = machine ? new DriverStoreProductDeployment(parent, log) : null;
        bool resumedUninstall = Directory.Exists(removal);
        if (resumedUninstall)
        {
            if (Directory.Exists(root) || Directory.Exists(backup))
                throw new IOException("Conflicting installation state. Preserve the directories and inspect them before retrying.");
            var interrupted = ReadPendingInstallation(removal, manifest.Product.Id);
            shortcuts.Update(interrupted?.OwnedShortcuts, null);
            registry.Update(interrupted?.OwnedRegistry, null);
            services?.Update(interrupted?.Services, null);
            RemoveBackup(removal, manifest.Product.Id);
            log("Finished cleaning up an interrupted uninstall.");
            if (operation == "uninstall")
                return;
        }
        Recover(root, backup, manifest.Product.Id, operation == "repair", shortcuts, registry, services, driverStore, log);

        var old = ReadInstallation(root, manifest.Product.Id, allowMissing: operation == "repair");
        if (old is null && operation != "install")
            throw new IOException("The product is not installed at this location.");
        if (old is not null && operation == "repair" && old.Product.Version != manifest.Product.Version)
            throw new IOException("Repair requires the installed version's Setup.exe.");
        if (old is not null && operation == "install" && Version.Parse(old.Product.Version) > Version.Parse(manifest.Product.Version))
            throw new IOException("Downgrade is not supported.");
        if (old is not null)
            CheckReplaceableFiles(root, old);
        var declaredActions = operation == "uninstall" ? old?.Actions : manifest.Actions;
        InstallAction.Validate(declaredActions);
        var applicable = (declaredActions ?? []).Where(action => operation switch
        {
            "install" => action.Phase is "preInstall" or "postInstall",
            "uninstall" => action.Phase is "preUninstall" or "postUninstall",
            _ => false
        }).ToArray();
        if (applicable.Length > 0 && authorizeActions?.Invoke(applicable) != true)
            throw new OperationCanceledException("Package actions were not authorized.");

        cancellationToken.ThrowIfCancellationRequested();
        checkCancellation?.Invoke();
        if (operation == "uninstall")
        {
            shortcuts.Update(old?.OwnedShortcuts, null, verifyOnly: true);
            registry.Update(old?.OwnedRegistry, null, verifyOnly: true);
            services?.Update(old?.Services, null, verifyOnly: true);
            ActionRunner.Run(old!, "preUninstall", root, log, cancellationToken);
            if (applicable.Any(action => action.Phase == "preUninstall"))
                ReadInstallation(root, manifest.Product.Id, allowMissing: false);
            beginCommit?.Invoke();
            driverStore?.Remove(root, old);
            // The rename is the commit. The distinct destination makes any
            // interrupted cleanup distinguishable from an interrupted upgrade.
            log("Committing uninstall.");
            MoveForCommit(root, removal, manifest.Product.Id, false, "uninstall", log);
            log("Uninstall committed; removing owned integrations and files.");
            shortcuts.Update(old?.OwnedShortcuts, null);
            registry.Update(old?.OwnedRegistry, null);
            services?.Update(old?.Services, null);
            try { ActionRunner.Run(old!, "postUninstall", removal, log, CancellationToken.None); }
            finally { RemoveBackup(removal, manifest.Product.Id); }
            log("Uninstalled.");
            return;
        }

        var available = manifest.Components ?? [];
        var enabled = explicitSelection ?? ComponentSelection.Resolve(available, null, old?.SelectedComponents);
        if (operation == "install" && requestedComponents is null && chooseComponent is not null)
            foreach (var component in available)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (chooseComponent(component, enabled.Contains(component.Id)))
                    enabled.Add(component.Id);
                else
                    enabled.Remove(component.Id);
            }
        string[] selected = available.Where(component => enabled.Contains(component.Id)).Select(component => component.Id).ToArray();
        verifyRuntime?.Invoke(RuntimeRequirement.ForSelection(manifest.RuntimeRequirements, enabled));
        var deployed = manifest with
        {
            Format = 1,
            Files = manifest.Files.Where(file => file.Component is null || enabled.Contains(file.Component)).ToArray(),
            Shortcuts = manifest.Shortcuts?.Where(item => item.Component is null || enabled.Contains(item.Component)).ToArray(),
            SelectedComponents = available.Length == 0 ? null : selected,
            OwnedRegistry = RegistryDeployment.Resolve(manifest.Registry, manifest.EnvironmentVariables, root),
            Drivers = manifest.Drivers?.Where(driver => driver.Component is null || enabled.Contains(driver.Component)).ToArray()
        };
        deployed = deployed with
        {
            DriverStoreDeployment = manifest.DriverStoreDeployment && deployed.Drivers is { Length: > 0 },
            DriverDeviceDeployment = manifest.DriverDeviceDeployment && deployed.Drivers?.Any(driver => driver.Mode != "store") == true,
            SharedDriverClaims = manifest.SharedDriverClaims && deployed.Drivers is { Length: > 0 },
            DriverUpgradeRecovery = manifest.DriverUpgradeRecovery && deployed.Drivers is { Length: > 0 }
        };
        if (deployed.Drivers is { Length: 0 })
            deployed = deployed with { Drivers = null };
        long totalBytes;
        try { totalBytes = deployed.Files.Sum(file => file.Bytes); }
        catch (OverflowException error) { throw new InvalidDataException("Package size exceeds the supported range.", error); }
        long availableBytes = drive.AvailableFreeSpace;
        if (totalBytes > availableBytes)
            throw new InstallDiskSpaceException(drive.Name, totalBytes, availableBytes);
        if (registerInstalledApp is not null)
        {
            if (!machine && MachineInstall.IsAdministrator())
                throw new UnauthorizedAccessException("Current-user app registration requires a non-elevated user installation.");
            deployed = deployed with { OwnedRegistry = [.. deployed.OwnedRegistry ?? [], .. registerInstalledApp(root, deployed)] };
        }
        registry.Update(old?.OwnedRegistry, deployed.OwnedRegistry, verifyOnly: true);
        services?.Update(old?.Services, deployed.Services, verifyOnly: true);
        reportTotal?.Invoke(deployed.Files.Length);
        long copiedBytes = 0;

        string staging = root + ".relaxpack-stage-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        bool discardStaging = true;
        try
        {
            int completed = 0;
            Bundle.ReadFiles(zip!, manifest.Format, deployed.Files, StageFile, (file, owner) =>
            {
                using var input = File.OpenRead(Paths.Under(staging, owner.Path));
                StageFile(file, input);
            });

            void StageFile(PayloadFile file, Stream input)
            {
                cancellationToken.ThrowIfCancellationRequested();
                checkCancellation?.Invoke();
                string target = Paths.Under(staging, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using (var output = new FileStream(target, FileMode.CreateNew))
                    CopyPayload(input, output, file, cancellationToken, checkCancellation, reportBytes, totalBytes, ref copiedBytes);
                Verify(target, file);
                log($"Verified {file.Path}");
                reportProgress?.Invoke(++completed, file.Path);
            }
            if (manifest.DriverValidationOnly)
            {
                DriverPackagePreflight.Verify(staging, deployed.Drivers ?? [], requireIsolatedDirectory: true);
                throw new DriverPackageValidationException();
            }
            if (deployed.Drivers is { Length: > 0 } selectedDrivers)
                DriverPackagePreflight.Verify(staging, selectedDrivers, requireIsolatedDirectory: true);
            driverStore?.VerifyUpgrade(root, old, staging, deployed);
            deployed = deployed with
            {
                DriverDeviceInstances = driverStore?.VerifyDevices(deployed, old),
                OwnedShortcuts = ShortcutDeployment.Stage(staging, root, deployed)
            };
            shortcuts.Update(old?.OwnedShortcuts, deployed.OwnedShortcuts, verifyOnly: true);
            using (var receipt = new FileStream(Path.Combine(staging, Paths.ReceiptName), FileMode.CreateNew))
            {
                JsonSerializer.Serialize(receipt, deployed, PackJson.Default.Manifest);
                receipt.Flush(flushToDisk: true);
            }

            if (operation == "install" && applicable.Any(action => action.Phase == "preInstall"))
            {
                ActionRunner.Run(deployed, "preInstall", staging, log, cancellationToken);
                ReadInstallation(staging, manifest.Product.Id, allowMissing: false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            checkCancellation?.Invoke();
            if (old is not null)
                CheckReplaceableFiles(root, old);
            shortcuts.Update(old?.OwnedShortcuts, deployed.OwnedShortcuts, verifyOnly: true);
            registry.Update(old?.OwnedRegistry, deployed.OwnedRegistry, verifyOnly: true);
            services?.Update(old?.Services, deployed.Services, verifyOnly: true);
            beginCommit?.Invoke();
            if (old is not null)
                MoveForCommit(root, backup, manifest.Product.Id, operation == "repair", "backup", log);
            try
            {
                MoveForCommit(staging, root, manifest.Product.Id, false, "publish", log);
            }
            catch (Exception publishError) when (old is not null)
            {
                try { MoveForCommit(backup, root, manifest.Product.Id, operation == "repair", "restore", log); }
                catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException
                    or InvalidDataException or System.Security.SecurityException)
                {
                    discardStaging = false;
                    throw new IOException($"Publishing the verified installation failed: {publishError.Message} "
                        + $"The backup could not be restored: {restoreError.Message} Preserve the transaction directories and retry.",
                        new AggregateException(publishError, restoreError));
                }
                throw;
            }
            try
            {
                shortcuts.Update(old?.OwnedShortcuts, deployed.OwnedShortcuts);
                registry.Update(old?.OwnedRegistry, deployed.OwnedRegistry);
                services?.Update(old?.Services, deployed.Services);
            }
            catch (Exception integrationError) when (integrationError is IOException or UnauthorizedAccessException
                or InvalidDataException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
            {
                try
                {
                    services?.Update(deployed.Services, old?.Services);
                    registry.Update(deployed.OwnedRegistry, old?.OwnedRegistry);
                    shortcuts.Update(deployed.OwnedShortcuts, old?.OwnedShortcuts);
                    discardStaging = false;
                    MoveForCommit(root, staging, manifest.Product.Id, false, "rollback", log);
                    if (old is not null)
                        MoveForCommit(backup, root, manifest.Product.Id, operation == "repair", "restore", log);
                    RemoveBackup(staging, manifest.Product.Id);
                    log("Restored installation state after a Windows integration failure.");
                }
                catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException
                    or InvalidDataException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
                {
                    throw new IOException($"Windows integration failed: {integrationError.Message} "
                        + $"Rollback could not finish: {rollbackError.Message} Preserve the transaction directories and retry.",
                        new AggregateException(integrationError, rollbackError));
                }
                throw;
            }
            // Once driver publication starts, file rollback alone cannot unwind
            // Windows state. Keep the published receipt and any previous tree.
            driverStore?.Publish(root, deployed, backup, old);
            try
            {
                if (operation == "install")
                    ActionRunner.Run(deployed, "postInstall", root, log, CancellationToken.None);
            }
            finally
            {
                if (old is not null)
                    RemoveBackup(backup, manifest.Product.Id);
            }
            log($"Installed {manifest.Product.Name} {manifest.Product.Version} in {root}");
        }
        finally
        {
            if (discardStaging && Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static void MoveForCommit(string source, string destination, string productId, bool allowMissingFiles,
        string phase, Action<string> log)
    {
        const int retryLimit = 4;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && attempt < retryLimit
                && error is (IOException or UnauthorizedAccessException)
                && error.HResult is (unchecked((int)0x80070005) or unchecked((int)0x80070020) or unchecked((int)0x80070021)))
            {
                log($"Windows deferred the {phase} rename (0x{error.HResult:X8}); retry {attempt + 1} of {retryLimit}.");
                Thread.Sleep(250);
                Paths.NoLinks(destination);
                if (ReadInstallation(source, productId, allowMissingFiles) is null)
                    throw new IOException($"The source disappeared before the {phase} rename: {source}", error);
            }
        }
    }

    private static DriveInfo ValidateLocalDestination(string root)
    {
        var drive = new DriveInfo(Path.GetPathRoot(root)!);
        if (drive.DriveType != DriveType.Fixed || root.Length <= drive.Name.Length)
            throw new InstallDestinationException(InstallDestinationFailure.LocalFixedDriveRequired, root,
                "Choose a non-root directory on a local fixed drive.");
        Paths.ValidateRelative(root[drive.Name.Length..].Replace(Path.DirectorySeparatorChar, '/'));
        return drive;
    }

    private static void CheckNestedDestination(string root)
    {
        if (Path.Exists(Path.Combine(root, Paths.ReceiptName))
            || Path.Exists(Path.Combine(root + ".relaxpack-backup", Paths.ReceiptName)))
            return;
        for (string? ancestor = Path.GetDirectoryName(root); ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
            if (Path.Exists(Path.Combine(ancestor, Paths.ReceiptName)))
                throw new InstallDestinationException(InstallDestinationFailure.NestedInstallation, root,
                    "Choose an installation directory outside an existing RelaxPack installation.");
    }

    private static FileStream AcquireTransactionLock(string root, string lockPath)
    {
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 1, FileOptions.DeleteOnClose);
        }
        catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
        {
            throw new InstallTransactionBusyException(root, error);
        }
    }

    private static void CheckReplaceableFiles(string root, Manifest installed)
    {
        foreach (var file in installed.Files)
        {
            string path = Paths.Under(root, file.Path);
            if (!File.Exists(path))
                continue;
            Paths.NoLinks(path);
            try
            {
                // A read probe can succeed while Windows maps an executable image.
                using var probe = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            }
            catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
            {
                throw new InstallFileInUseException(file.Path, error);
            }
            catch (IOException error)
            {
                throw new IOException($"Cannot replace {file.Path}. {error.Message}", error);
            }
        }
    }

    private static void Recover(string root, string backup, string id, bool allowMissing, ShortcutDeployment shortcuts,
        RegistryDeployment registry, ServiceDeployment? services, DriverStoreProductDeployment? drivers, Action<string> log)
    {
        if (!Directory.Exists(backup))
            return;
        if (!Directory.Exists(root))
        {
            if (ReadInstallation(backup, id, allowMissing) is null)
                throw new IOException("The recovery backup disappeared before restoration.");
            MoveForCommit(backup, root, id, allowMissing, "recover", log);
            log("Restored previous installation after interruption.");
            return;
        }

        var active = ReadInstallation(root, id, allowMissing);
        var prior = ReadPendingInstallation(backup, id);
        shortcuts.Update(prior?.OwnedShortcuts, active?.OwnedShortcuts);
        registry.Update(prior?.OwnedRegistry, active?.OwnedRegistry);
        services?.Update(prior?.Services, active?.Services);
        drivers?.Publish(root, active, backup, prior);
        RemoveBackup(backup, id);
        log("Finished cleaning up the previous transaction.");
    }

    private static Manifest? ReadPendingInstallation(string directory, string id) =>
        Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any()
            ? ReadInstallation(directory, id, allowMissing: true)
            : null;

    private static void RemoveBackup(string backup, string id)
    {
        if (!Directory.EnumerateFileSystemEntries(backup).Any())
        {
            Directory.Delete(backup);
            return;
        }
        var receipt = ReadInstallation(backup, id, allowMissing: true)!;
        foreach (var file in receipt.Files)
        {
            string path = Paths.Under(backup, file.Path);
            if (File.Exists(path))
                File.Delete(path);
            for (string parent = Path.GetDirectoryName(path)!;
                 !parent.Equals(backup, StringComparison.OrdinalIgnoreCase) && Directory.Exists(parent)
                 && !Directory.EnumerateFileSystemEntries(parent).Any();
                 parent = Path.GetDirectoryName(parent)!)
                Directory.Delete(parent);
        }
        File.Delete(Path.Combine(backup, Paths.ReceiptName));
        Directory.Delete(backup);
    }

    public static string? ReadInstalledVersion(string root, string productId)
    {
        Paths.NoLinks(root);
        return ReadReceipt(root, productId)?.Product.Version;
    }

    private static Manifest? ReadReceipt(string root, string id)
    {
        if (!Directory.Exists(root))
            return null;
        string path = Path.Combine(root, Paths.ReceiptName);
        Paths.NoLinks(path);
        if (!File.Exists(path))
            throw new IOException("Installation directory has no RelaxPack ownership receipt. Choose an unused directory.");
        Manifest receipt;
        using (var input = File.OpenRead(path))
        {
            if (input.Length > 16 * 1024 * 1024)
                throw new InvalidDataException("Installation receipt is too large.");
            receipt = JsonSerializer.Deserialize(input, PackJson.Default.Manifest)
                ?? throw new InvalidDataException("Installation receipt is empty.");
        }
        if (receipt.Format != 1 || receipt.Product is null || !id.Equals(receipt.Product.Id, StringComparison.OrdinalIgnoreCase)
            || !Paths.IsVersion(receipt.Product.Version) || receipt.Files is not { Length: > 0 })
            throw new InvalidDataException("Installation receipt does not belong to this product.");
        return receipt;
    }

    private static Manifest? ReadInstallation(string root, string id, bool allowMissing)
    {
        var receipt = ReadReceipt(root, id);
        if (receipt is null)
            return null;
        InstallerCatalog.Validate(receipt.InstallerCatalogs);
        InstallService.Validate(receipt.Services, id, receipt.Scope);
        if (receipt.DriverValidationOnly)
            throw new InvalidDataException("Invalid driver installation receipt.");
        InstallDriver.ValidateManifestMode(receipt);
        if (receipt.Drivers is { Length: > 0 } drivers)
        {
            InstallDriver.Validate(drivers, receipt.Scope,
                (receipt.Components ?? []).Select(component => component.Id).ToHashSet(StringComparer.OrdinalIgnoreCase));
            var files = receipt.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
            foreach (var driver in drivers)
                foreach (var (file, _) in driver.PayloadPaths(0))
                    if (!files.TryGetValue(file, out var payload)
                        || !string.Equals(payload.Component, driver.Component, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("A driver file is missing from its installation receipt component.");
        }
        DriverStoreProductDeployment.ValidateDeviceInstances(receipt);
        foreach (var service in receipt.Services ?? [])
            if (!receipt.Files.Any(file => file?.Component is null && string.Equals(file?.Path, service.Executable, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Service executable is missing from the installation receipt.");

        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Paths.ReceiptName };
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in receipt.Files)
        {
            if (file is null || file.Bytes < 0 || file.Sha256 is not { Length: 64 } || !file.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid installation receipt file record.");
            Paths.ValidatePayloadPath(file.Path);
            string target = Paths.Under(root, file.Path);
            if (!expected.Add(file.Path))
                throw new InvalidDataException("Duplicate receipt entry.");
            for (int index = file.Path.IndexOf('/'); index >= 0; index = file.Path.IndexOf('/', index + 1))
                parents.Add(file.Path[..index]);
            Paths.NoLinks(target);
            if (!allowMissing || File.Exists(target))
                Verify(target, file);
        }

        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            foreach (string member in Directory.EnumerateFileSystemEntries(directory))
            {
                Paths.NoLinks(member);
                string relative = Path.GetRelativePath(root, member).Replace('\\', '/');
                if (Directory.Exists(member) && parents.Contains(relative))
                    pending.Push(member);
                else if (!File.Exists(member) || !expected.Contains(relative))
                    throw new IOException($"Preserved unowned path: {member}. Move it outside the install directory and retry.");
            }
        }
        return receipt;
    }

    private static void CopyPayload(Stream input, Stream output, PayloadFile file, CancellationToken cancellationToken,
        Action? checkCancellation, Action<long, long, string>? reportBytes, long totalBytes, ref long copiedBytes)
    {
        long remaining = file.Bytes;
        Span<byte> buffer = stackalloc byte[16 * 1024];
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            checkCancellation?.Invoke();
            int read = Bundle.ReadPayload(input, buffer[..(int)Math.Min(remaining, buffer.Length)]);
            if (read == 0)
                throw new InvalidDataException("Package entry was shorter than its manifest.");
            output.Write(buffer[..read]);
            remaining -= read;
            if (reportBytes is not null)
            {
                copiedBytes += read;
                reportBytes(copiedBytes, totalBytes, file.Path);
            }
        }
    }

    internal static void Verify(string path, PayloadFile file)
    {
        using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length != file.Bytes || !Convert.ToHexStringLower(SHA256.HashData(input)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"File has changed: {path}");
    }
}
