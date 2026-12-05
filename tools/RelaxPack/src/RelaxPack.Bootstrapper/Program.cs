using RelaxPack.Core;
using RelaxPack.Bootstrapper;
using RelaxPack.Localization;
using RelaxPack.Windows;
using System.Globalization;
using System.Diagnostics;
using System.ComponentModel;

var catalog = new Catalog();
bool showDialogs = false;
string dialogTitle = "RelaxPack";
try
{
    if (args is ["--version"])
    {
        Console.WriteLine("RelaxPack Bootstrapper 0.1.10");
        return 0;
    }

    string operation = "install";
    string? directory = null;
    string? language = null;
    string? languageFile = null;
    string? logPath = null;
    string? productId = null;
    bool receiptUninstall = false;
    bool machineReceipt = false;
    bool silent = false;
    bool gui = false;
    bool preview = false;
    bool acceptLicense = false;
    bool allowActions = false;
    bool registerApp = false;
    string[]? components = null;
    for (int index = 0; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--directory" when index + 1 < args.Length && directory is null:
                directory = args[++index];
                break;
            case "--language" when index + 1 < args.Length && language is null:
                language = args[++index];
                catalog = new Catalog(language);
                break;
            case "--language-file" when index + 1 < args.Length && languageFile is null:
                languageFile = args[++index];
                break;
            case "--log" when index + 1 < args.Length && logPath is null:
                logPath = args[++index];
                break;
            case "--uninstall" when operation == "install":
                operation = "uninstall";
                break;
            case "--uninstall-receipt" when operation == "install":
                operation = "uninstall";
                receiptUninstall = true;
                break;
            case "--uninstall-machine-receipt" when operation == "install":
                operation = "uninstall";
                machineReceipt = receiptUninstall = true;
                break;
            case "--product-id" when index + 1 < args.Length && productId is null:
                productId = args[++index];
                break;
            case "--repair" when operation == "install":
                operation = "repair";
                break;
            case "--silent" when !silent:
                silent = true;
                break;
            case "--gui" when !gui:
                gui = true;
                break;
            case "--preview" when !preview:
                preview = true;
                break;
            case "--accept-license" when !acceptLicense:
                acceptLicense = true;
                break;
            case "--allow-actions" when !allowActions:
                allowActions = true;
                break;
            case "--register-app" when !registerApp:
                registerApp = true;
                break;
            case "--components" when index + 1 < args.Length && components is null:
                string list = args[++index];
                components = list == "" ? [] : list.Split(',', StringSplitOptions.TrimEntries);
                break;
            default:
                Console.Error.WriteLine($"""{catalog["setupUsage"]}: Setup.exe [--silent | --gui] [--preview] [--accept-license] [--allow-actions] [--register-app] [--components ID,ID] [--directory PATH] [--repair | --uninstall] [--language TAG] [--language-file FILE] [--log NEW_FILE]""");
                Console.Error.WriteLine($"""{catalog["setupUsage"]}: RelaxPack.Bootstrapper.exe --uninstall-receipt --product-id ID --directory ABSOLUTE_PATH [--silent | --gui]""");
                Console.Error.WriteLine($"""{catalog["setupUsage"]}: RelaxPack.Bootstrapper.exe --uninstall-machine-receipt --product-id ID [--silent | --gui]""");
                return 2;
        }
    }
    if (receiptUninstall ? productId is null || (machineReceipt ? directory is not null || logPath is not null
        || languageFile is not null || (!silent && !gui) : directory is null) : productId is not null)
    {
        Console.Error.WriteLine(catalog["setupReceiptOptions"]);
        return 2;
    }
    if ((silent && gui) || (components is not null && operation != "install"))
    {
        Console.Error.WriteLine(catalog["setupModeOptions"]);
        return 2;
    }
    if (registerApp && (operation == "uninstall" || preview))
    {
        Console.Error.WriteLine(catalog["setupRegistrationOptions"]);
        return 2;
    }
    if (preview && (operation != "install" || logPath is not null))
    {
        Console.Error.WriteLine(catalog["setupPreviewOptions"]);
        return 2;
    }
    showDialogs = OperatingSystem.IsWindows() && !silent && (preview || gui || (args.Length == 0 && !Console.IsInputRedirected));
    if (machineReceipt && OperatingSystem.IsWindows() && !MachineInstall.IsAdministrator())
    {
        if (!Paths.IsProductId(productId))
            throw new InvalidDataException("Invalid product ID.");
        if (silent)
            throw new UnauthorizedAccessException(catalog["machineSilent"]);
        dialogTitle = productId!;
        if (!TextDialog.ConfirmOperation(dialogTitle, catalog["machineUninstallConfirm"], catalog["uninstall"],
                catalog["continueButton"], catalog["cancelButton"]))
            return 5;
        return RelaunchElevated(args);
    }

    using var executable = receiptUninstall ? null : File.OpenRead(Environment.ProcessPath!);
    Stream? uninstallerImage = null;
    using var zip = executable is null ? null : Bundle.Open(executable, out uninstallerImage);
    using var cachedImage = uninstallerImage;
    var manifest = receiptUninstall
        ? machineReceipt ? Installer.ReadMachineUninstallReceipt(productId!)
            : Installer.ReadUserUninstallReceipt(directory!, productId!)
        : Bundle.ReadManifest(zip!);
    bool machine = manifest.Scope == "machine";
    if (machine && (directory is not null || logPath is not null || languageFile is not null))
        throw new InvalidDataException("Machine packages use their fixed Program Files target and built-in language resources.");
    string desiredLanguage = language ?? CultureInfo.CurrentUICulture.Name;
    var builtIn = catalog;
    if (showDialogs && language is null)
    {
        var tags = Catalog.Languages
            .Concat((manifest.InstallerCatalogs ?? []).Select(item => item.Language))
            .Concat((manifest.Branding ?? []).Select(item => item.Language))
            .Concat((manifest.Licenses ?? []).Select(item => item.Language))
            .Concat((manifest.ComponentTranslations ?? []).Select(item => item.Language))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var labels = tags.Select(tag => tag switch
        {
            "en-US" => "English (en-US)",
            "zh-CN" => "简体中文 (zh-CN)",
            "zh-TW" => "繁體中文 (zh-TW)",
            "ja-JP" => "日本語 (ja-JP)",
            _ => tag
        }).ToArray();
        string defaultTag = FindTranslation(tags, tag => tag, desiredLanguage, builtIn.DefaultLanguage)!;
        int selected = TextDialog.ChooseLanguage(manifest.Product.Name, builtIn["selectLanguage"],
            builtIn["continueButton"], builtIn["cancelButton"], labels, Array.IndexOf(tags, defaultTag));
        if (selected < 0)
            return 5;
        language = desiredLanguage = tags[selected];
        builtIn = new Catalog(language);
    }
    var embedded = new Dictionary<string, string>(StringComparer.Ordinal);
    var catalogs = manifest.InstallerCatalogs ?? [];
    foreach (string tag in LanguageFallback(desiredLanguage, builtIn.DefaultLanguage, includeEnglish: false).Reverse())
    {
        var translation = catalogs.FirstOrDefault(item => item.Language.Equals(tag, StringComparison.OrdinalIgnoreCase));
        if (translation is not null)
            foreach (var (key, value) in translation.Messages)
                embedded[key] = value;
    }
    catalog = new Catalog(language, languageFile, embedded);
    if (manifest.DriverValidationOnly && (preview || operation != "install" || registerApp))
        throw new InvalidDataException(catalog["driverValidationUsage"]);
    if (preview && silent)
    {
        ComponentSelection.Resolve(manifest.Components, components);
        return 0;
    }
    var branding = manifest.Branding is { } translations
        ? FindTranslation(translations, item => item.Language, desiredLanguage, catalog.DefaultLanguage)
        : null;
    dialogTitle = branding?.Title ?? manifest.Product.Name;
    if (preview)
        dialogTitle = $"{catalog["previewTitle"]} — {dialogTitle}";
    ComponentText? DescribeComponent(InstallComponent component)
    {
        var entries = (manifest.ComponentTranslations ?? []).Where(item =>
            item.Component.Equals(component.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        return FindTranslation(entries, item => item.Language, desiredLanguage, catalog.DefaultLanguage);
    }
    bool ChooseOptionalComponent(InstallComponent component, bool selected)
    {
        var translation = DescribeComponent(component);
        string label = translation is null ? component.Name : $"{translation.Name}\n{translation.Description}";
        return TextDialog.ChooseComponent(dialogTitle, label, catalog["selectComponent"], catalog["includeComponent"],
            catalog["skipComponent"], catalog["cancelButton"], selected);
    }
    if (machine)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Machine installation requires Windows.");
        directory = MachineInstall.Destination(manifest.Product.Id);
        if (!preview && !MachineInstall.IsAdministrator())
        {
            if (silent)
                throw new UnauthorizedAccessException(catalog["machineSilent"]);
            string permissionMessage = operation == "uninstall" ? "machineUninstallConfirm" : "machineConfirm";
            if (!showDialogs || !TextDialog.ConfirmOperation(dialogTitle, catalog[permissionMessage], catalog["allUsers"],
                    catalog["continueButton"], catalog["cancelButton"]))
                return 5;
            return RelaunchElevated(args, language);
        }
    }
    bool canChooseDirectory = showDialogs && !machine && operation == "install" && directory is null;
    if (directory is null)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local))
            throw new IOException("Windows did not provide a local application data directory. Supply --directory.");
        directory = Paths.Under(local, InstallDirectory.RelativePath(manifest.InstallDirectory, manifest.Product.Id));
    }
    directory = Path.GetFullPath(directory);
    if (operation != "uninstall" && manifest.Licenses is { } licenses)
    {
        string license = FindTranslation(licenses, item => item.Language, desiredLanguage, catalog.DefaultLanguage)!.Text;
        if (silent && !acceptLicense)
        {
            Console.Error.WriteLine(catalog["acceptLicenseSilent"]);
            return 5;
        }
        if (!acceptLicense && showDialogs
            && !TextDialog.ShowLicense(dialogTitle, license, catalog["acceptLicenseGui"], catalog["licenseAcceptButton"], catalog["licenseDeclineButton"]))
            return 5;
        if (!acceptLicense && !showDialogs)
        {
            Console.WriteLine(license);
            Console.Write(catalog["acceptLicenseConsole"] + " ");
            if (!string.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase))
                return 5;
        }
    }
    if (showDialogs)
    {
        if (canChooseDirectory)
        {
            string candidate = directory;
            while (true)
            {
                string? selected = TextDialog.ChooseDirectory(dialogTitle, candidate, catalog["selectDirectory"],
                    catalog["continueButton"], catalog["cancelButton"], catalog["browseParentDirectory"]);
                if (selected is null)
                    return 5;
                candidate = selected;
                if (!Path.IsPathFullyQualified(selected))
                {
                    ShowResult(dialogTitle, catalog, "failed", catalog["requireAbsoluteDirectory"]);
                    continue;
                }
                try
                {
                    directory = Installer.CheckUserDestination(selected);
                    break;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
                    or NotSupportedException or System.Security.SecurityException)
                {
                    ShowResult(dialogTitle, catalog, "failed", DescribeError(catalog, error));
                }
            }
        }
        string? currentVersion = preview ? null : Installer.ReadInstalledVersion(directory, manifest.Product.Id);
        string operationLabel = catalog[preview ? "previewTitle" : operation];
        bool offerMaintenance = false;
        if (operation == "install" && currentVersion is not null)
        {
            int versionOrder = Version.Parse(currentVersion).CompareTo(Version.Parse(manifest.Product.Version));
            if (versionOrder > 0)
                throw new InvalidDataException(catalog["downgradeBlocked"]);
            operationLabel = catalog[versionOrder < 0 ? "upgrade" : "reinstall"];
            offerMaintenance = versionOrder == 0 && components is null;
        }
        string shownVersion = operation == "uninstall" ? currentVersion ?? manifest.Product.Version : manifest.Product.Version;
        string summary = $"{manifest.Product.Name} {shownVersion}\n{catalog["publisher"]}: {manifest.Product.Publisher}"
            + $"\n{catalog["scope"]}: {catalog[machine ? "allUsers" : "currentUser"]}\n\n{catalog["selectDirectory"]}:\n{directory}";
        if (currentVersion is not null && operation == "install")
            summary += $"\n\n{catalog["installedVersion"]}: {currentVersion}";
        if (branding is not null)
            summary = $"{branding.Description}\n\n{summary}";
        string confirmLabel = preview ? catalog["continueButton"] : operationLabel;
        if (offerMaintenance)
        {
            string? selectedOperation = TextDialog.ChooseMaintenance(dialogTitle, summary, catalog["chooseMaintenance"],
                catalog["repair"], catalog["reinstall"], catalog["cancelButton"]);
            if (selectedOperation is null)
                return 5;
            operation = selectedOperation;
        }
        else if (!TextDialog.ConfirmOperation(dialogTitle, summary, operationLabel, confirmLabel, catalog["cancelButton"]))
            return 5;
    }
    else if (!silent)
    {
        if (branding is not null)
        {
            Console.WriteLine(branding.Title);
            Console.WriteLine(branding.Description);
        }
        Console.WriteLine($"{catalog[operation]}: {manifest.Product.Name} {manifest.Product.Version}");
        Console.WriteLine(directory);
        Console.Write(catalog["confirm"] + " ");
        if (!string.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase))
            return 5;
    }

    if (preview)
    {
        var available = manifest.Components ?? [];
        var selected = ComponentSelection.Resolve(available, components);
        if (showDialogs)
        {
            if (components is null)
                foreach (var component in available)
                {
                    if (ChooseOptionalComponent(component, selected.Contains(component.Id)))
                        selected.Add(component.Id);
                    else
                        selected.Remove(component.Id);
                }
            var files = manifest.Files.Where(file => file.Component is null || selected.Contains(file.Component))
                .Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int shortcutCount = (manifest.Shortcuts ?? []).Count(shortcut => files.Contains(shortcut.Target)
                && (shortcut.Component is null || selected.Contains(shortcut.Component)));
            string summary = $"{catalog["previewComplete"]}\n\n{catalog["previewFiles"]}: {files.Count}\n{catalog["previewShortcuts"]}: {shortcutCount}";
            foreach (var component in available.Where(component => selected.Contains(component.Id)))
                summary += $"\n• {DescribeComponent(component)?.Name ?? component.Name}";
            if (manifest.LaunchAfterInstall is not null)
                TextDialog.OfferLaunch(dialogTitle, $"{summary}\n\n{catalog["previewLaunchHint"]}", catalog["previewTitle"],
                    catalog["launchInstalled"], catalog["closeButton"]);
            else
                TextDialog.Notify(dialogTitle, catalog["previewTitle"], summary, catalog["closeButton"]);
        }
        return 0;
    }

    using var cancellation = new CancellationTokenSource();
    using var log = OpenLog(logPath, directory, error => Console.Error.WriteLine($"{catalog["logWriteFailed"]}\n{error.Message}"));
    Console.CancelKeyPress += (_, eventData) =>
    {
        eventData.Cancel = true;
        cancellation.Cancel();
    };
    void WriteLog(string message) => log?.WriteLine($"{DateTimeOffset.UtcNow:O} {message}");
    void Log(string message)
    {
        WriteLog(message);
        if (!silent)
            Console.WriteLine(message);
    }

    try
    {
        Log($"{operation} {manifest.Product.Id} {manifest.Product.Version} at {directory}");
        void VerifyRuntime(RuntimeRequirement[] requirements)
        {
            var missing = DotNetRuntime.FindMissing(requirements,
                    useEnvironment: requirements.Length > 0 && !machine
                        && OperatingSystem.IsWindows() && !MachineInstall.IsAdministrator())
                .Select(runtime => $"{runtime.Framework} {runtime.MinimumVersion} ({runtime.Architecture})"
                    + (runtime.ExactVersion ? $" [{catalog["runtimeExact"]}]" : runtime.RollForward is { } policy ? $" [{policy}]" : ""))
                .ToArray();
            if (missing.Length != 0)
                throw new InvalidDataException($"{catalog["runtimeRequired"]}\n{string.Join('\n', missing)}\nhttps://dotnet.microsoft.com/download/dotnet");
        }
        InstallerProgress? progress = null;
        try
        {
            InstallerProgress OpenProgress(int count) => new(dialogTitle, catalog["operationInProgress"], catalog["cancelInProgress"], count);
            if (showDialogs && operation == "uninstall")
                progress = OpenProgress(0);
            Installer.Apply(directory, zip, manifest, operation, Log, cancellation.Token,
                checkCancellation: showDialogs ? () => progress?.PollCancellation() : null,
                beginCommit: showDialogs ? () => progress?.StopForCommit() : null, requestedComponents: components,
                reportTotal: showDialogs ? total => progress = OpenProgress(total) : null,
                chooseComponent: showDialogs ? ChooseOptionalComponent : null,
                authorizeActions: actions =>
                {
                    if (allowActions)
                        return true;
                    if (silent)
                    {
                        WriteLog(catalog["actionsSilent"]);
                        Console.Error.WriteLine(catalog["actionsSilent"]);
                        return false;
                    }
                    string summary = string.Join(Environment.NewLine, actions.Select(action => $"{action.Phase}: {action.Executable}"));
                    string prompt = $"{catalog["confirmActions"]}\n\n{summary}";
                    if (showDialogs)
                        return TextDialog.ConfirmOperation(dialogTitle, summary, catalog["confirmActions"],
                            catalog["allowActionsButton"], catalog["cancelButton"]);
                    Console.WriteLine(prompt);
                    Console.Write(catalog["confirm"] + " ");
                    return string.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase);
                }, registerInstalledApp: operation != "uninstall" && (registerApp || manifest.RegisterInstalledApp)
                    ? (root, installed) => InstalledApp.Prepare(cachedImage!, installed, root)
                    : null, reportBytes: showDialogs ? (copied, total, path) => progress?.ReportBytes(copied, total, path) : null,
                verifyRuntime: VerifyRuntime);
        }
        finally
        {
            progress?.Dispose();
        }
        Log(catalog["complete"]);
        if (showDialogs)
        {
            if (operation == "install" && manifest.LaunchAfterInstall is { } application && OperatingSystem.IsWindows()
                && !MachineInstall.IsAdministrator())
            {
                if (TextDialog.OfferLaunch(dialogTitle, manifest.Product.Name, catalog["complete"],
                    catalog["launchInstalled"], catalog["closeButton"]))
                {
                    try
                    {
                        using var launched = Installer.LaunchInstalledApplication(directory, manifest.Files.Single(file => file.Path == application));
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                        or System.ComponentModel.Win32Exception)
                    {
                        Log(error.Message);
                        ShowResult(dialogTitle, catalog, "launchFailed", error.Message);
                    }
                }
            }
            else
                ShowResult(dialogTitle, catalog, operation, catalog["complete"]);
        }
        WriteLog("RESULT SUCCESS exitCode=0");
    }
    catch (Exception error) when (error is OperationCanceledException || IsOperationFailure(error))
    {
        if (error is OperationCanceledException)
        {
            WriteLog("RESULT CANCELLED exitCode=5");
            WriteLog(catalog["cancel"]);
        }
        else if (error is DriverStoreDeploymentException deployment)
        {
            string result = deployment.Result switch
            {
                DriverDeploymentResult.RebootRequired => "REBOOT_REQUIRED exitCode=3010",
                DriverDeploymentResult.RecoveryRequired => "RECOVERY_REQUIRED exitCode=4",
                _ => "DRIVER_FAILED exitCode=4"
            };
            WriteLog($"RESULT {result} driver={deployment.DriverId}");
            WriteLog(DescribeError(catalog, error));
        }
        else if (error is DriverPackageValidationException validation)
        {
            WriteLog(validation.DriverId is { } driver
                ? $"RESULT DRIVER_VALIDATION_FAILED exitCode=4 driver={driver}"
                : "RESULT DRIVER_VALIDATION_COMPLETE exitCode=4");
            WriteLog(DescribeError(catalog, error));
        }
        else
        {
            WriteLog($"RESULT FAILED exitCode=4 exception={error.GetType().Name} hresult=0x{error.HResult:X8}");
            string details = DescribeError(catalog, error);
            WriteLog(details);
            if (!string.Equals(details, error.Message, StringComparison.Ordinal))
                WriteLog(error.Message);
        }
        throw;
    }
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine(catalog["cancel"]);
    if (showDialogs)
        ShowResult(dialogTitle, catalog, "cancel", "");
    return 5;
}
catch (DriverStoreDeploymentException error) when (error.Result == DriverDeploymentResult.RebootRequired)
{
    string details = DescribeError(catalog, error);
    Console.Error.WriteLine(details);
    if (showDialogs)
        ShowResult(dialogTitle, catalog, "driverRebootRequired", details);
    return 3010;
}
catch (Exception error) when (IsOperationFailure(error))
{
    string details = DescribeError(catalog, error);
    Console.Error.WriteLine($"{catalog["failed"]}: {details}");
    if (showDialogs)
        ShowResult(dialogTitle, catalog, "failed", details);
    return 4;
}

static bool IsOperationFailure(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
    or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException
    or System.Text.Json.JsonException or System.Security.SecurityException;

static string DescribeError(Catalog catalog, Exception error) =>
    error switch
    {
        InstallFileInUseException occupied => $"{catalog["fileInUse"]}\n{occupied.RelativePath}",
        DriverPackageValidationException validation => validation.DriverId is { } driver
            ? $"{catalog["driverValidationFailed"]}\n{driver}\n{validation.InnerException?.Message}"
            : catalog["driverValidationCompleted"],
        DriverStoreDeploymentException deployment => $"{catalog[deployment.Result switch
        {
            DriverDeploymentResult.RebootRequired => "driverRebootRequired",
            DriverDeploymentResult.RecoveryRequired => "driverStoreIncomplete",
            _ => "driverOperationFailed"
        }]}\n{deployment.DriverId}: {deployment.Result}",
        InstallTransactionBusyException busy => $"{catalog["transactionBusy"]}\n{busy.Directory}",
        InstallDiskSpaceException space => $"{catalog["insufficientDiskSpace"]}\n{space.Drive}\n"
            + $"{catalog["requiredDiskBytes"]}: {space.RequiredBytes}\n{catalog["availableDiskBytes"]}: {space.AvailableBytes}",
        InstallDestinationException destination => (destination.Failure switch
        {
            InstallDestinationFailure.LocalFixedDriveRequired => catalog["destinationOnLocalDrive"],
            InstallDestinationFailure.NestedInstallation => catalog["destinationOutsideInstallation"],
            InstallDestinationFailure.MachineDirectoryForUserPackage => catalog["destinationOutsideMachineScope"],
            _ => destination.Message
        }) + $"\n{destination.Destination}",
        RegistryValueConflictException conflict => $"{catalog["registryValueConflict"]}\n{conflict.Hive}/{conflict.Key}\n"
            + (conflict.ValueName.Length == 0 ? catalog["registryDefaultValue"] : conflict.ValueName),
        _ => error.Message
    };

static void ShowResult(string title, Catalog catalog, string heading, string details)
{
    try { TextDialog.Notify(title, catalog[heading], details, catalog["closeButton"]); }
    catch (IOException) { InstallerDialogs.Show(title, $"{catalog[heading]}\n{details}", failed: heading == "failed"); }
}

static T? FindTranslation<T>(T[] entries, Func<T, string> getLanguage, string preferred, string fallback) where T : class
{
    foreach (string tag in LanguageFallback(preferred, fallback))
    {
        var translation = entries.FirstOrDefault(item => getLanguage(item).Equals(tag, StringComparison.OrdinalIgnoreCase));
        if (translation is not null)
            return translation;
    }
    return null;
}

static IEnumerable<string> LanguageFallback(string preferred, string fallback, bool includeEnglish = true)
{
    while (preferred.Length != 0)
    {
        yield return preferred;
        int separator = preferred.LastIndexOf('-');
        if (separator < 0) break;
        preferred = preferred[..separator];
    }
    yield return fallback;
    if (includeEnglish)
        yield return "en-US";
}

static int RelaunchElevated(string[] args, string? selectedLanguage = null)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = true,
        Verb = "runas",
        WorkingDirectory = Environment.SystemDirectory
    };
    if (!args.Contains("--gui", StringComparer.Ordinal))
        start.ArgumentList.Add("--gui");
    foreach (string argument in args)
        start.ArgumentList.Add(argument);
    if (selectedLanguage is not null && !args.Contains("--language", StringComparer.Ordinal))
    {
        start.ArgumentList.Add("--language");
        start.ArgumentList.Add(selectedLanguage);
    }
    try
    {
        using var child = Process.Start(start) ?? throw new IOException("Windows did not start the elevated installer.");
        child.WaitForExit();
        return child.ExitCode;
    }
    catch (Win32Exception error) when (error.NativeErrorCode == 1223)
    {
        return 5;
    }
}

static DeploymentLog? OpenLog(string? path, string directory, Action<Exception> reportFailure)
{
    if (path is null)
        return null;
    path = Path.GetFullPath(path);
    string relative = Path.GetRelativePath(directory, path);
    if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        throw new IOException("Write the log outside the installation directory.");
    Paths.NoLinks(path);
    var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
    return new DeploymentLog(writer, reportFailure);
}
