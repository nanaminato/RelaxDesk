using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using RelaxPack.Compiler;
using RelaxPack.Core;
using RelaxPack.DotNet;
using RelaxPack.Localization;

namespace RelaxPack.Studio;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<SourceRow> sources = [];
    private readonly ObservableCollection<LicenseRow> licenses = [];
    private readonly ObservableCollection<BrandingRow> branding = [];
    private string projectPath = Path.Combine(Environment.CurrentDirectory, "project.json");
    private string? projectFileHash;
    private bool readingJson;
    private string? savedJson;
    private string? savedForm;
    private bool previewInProgress;
    private (string Project, string Requested, string Actual)? latestBuildOutput;
    private readonly RecentProjects? recent;
    private readonly StudioPreferences? preferences;
    private bool initializedLanguage;
    private string interfaceLanguage = "en-US";
    private readonly ObservableCollection<ComponentRow> components = [];
    private readonly ObservableCollection<ShortcutRow> shortcuts = [];
    private readonly ObservableCollection<RegistryRow> registry = [];
    private readonly ObservableCollection<EnvironmentRow> environment = [];
    private readonly ObservableCollection<ActionRow> actions = [];
    private readonly ObservableCollection<ServiceRow> services = [];
    private readonly ObservableCollection<ComponentTranslationRow> componentTranslations = [];
    private readonly Dictionary<DataGridColumn, string> columnLabels = [];
    private readonly ObservableCollection<InstallerMessageRow> installerMessages = [];
    private readonly ObservableCollection<RuntimeRow> runtimes = [];

    public MainWindow()
    {
        InitializeComponent();
        string bundledEngine = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "engine", "RelaxPack.Bootstrapper.exe"));
        if (File.Exists(bundledEngine))
            Engine.Text = bundledEngine;
        DataGrid[] grids = [Sources, Licenses, Branding, Components, ComponentTranslations, InstallerMessages, Shortcuts,
            RegistryEntries, EnvironmentEntries, InstallActions, ServiceEntries, Runtimes];
        foreach (var column in grids.SelectMany(grid => grid.Columns))
            columnLabels.Add(column, (string)column.Header);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (Path.IsPathFullyQualified(local))
        {
            string settings = Path.Combine(local, "RelaxPack", "Studio");
            recent = new RecentProjects(Path.Combine(settings, "recent.json"));
            preferences = new StudioPreferences(Path.Combine(settings, "language.txt"));
            Output.Text = Path.Combine(local, "RelaxPack", "Builds");
        }
        Sources.ItemsSource = sources;
        Licenses.ItemsSource = licenses;
        Branding.ItemsSource = branding;
        Components.ItemsSource = components;
        Shortcuts.ItemsSource = shortcuts;
        RegistryEntries.ItemsSource = registry;
        RegistryType.ItemsSource = new RegistryTypeOption[]
        {
            new(RegistryValueKind.String, "REG_SZ"),
            new(RegistryValueKind.ExpandString, "REG_EXPAND_SZ"),
            new(RegistryValueKind.DWord, "REG_DWORD"),
            new(RegistryValueKind.QWord, "REG_QWORD")
        };
        EnvironmentEntries.ItemsSource = environment;
        InstallActions.ItemsSource = actions;
        ServiceEntries.ItemsSource = services;
        ComponentTranslations.ItemsSource = componentTranslations;
        InstallerMessages.ItemsSource = installerMessages;
        RuntimeFramework.ItemsSource = new[] { "Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App", "Microsoft.AspNetCore.App" };
        RuntimeArchitecture.ItemsSource = new[] { "x64", "x86", "arm64" };
        RuntimePolicy.ItemsSource = new[] { "LatestPatch", "Disable", "Minor", "LatestMinor", "Major", "LatestMajor" };
        Runtimes.ItemsSource = runtimes;
        Reset();
        LoadInterfaceLanguage();
    }

    private void Reset()
    {
        projectPath = Path.Combine(Environment.CurrentDirectory, "project.json");
        projectFileHash = null;
        ProjectLocation.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "StudioUnsaved");
        LoadCleanProject(new Project(1, new("Example.Product", "My App", "1.0", "My Company"), []));
    }

    private void ChangeInterfaceLanguage(object sender, SelectionChangedEventArgs args)
    {
        if (sender is not ComboBox { SelectedItem: ComboBoxItem item })
            return;
        string? selection = item.Tag as string;
        interfaceLanguage = new Catalog(selection).DefaultLanguage;
        int languageIndex = Array.IndexOf(Catalog.Languages.ToArray(), interfaceLanguage);
        foreach (var (key, messages) in StudioStrings.Messages)
            Resources[key] = messages[languageIndex];
        foreach (var (column, key) in columnLabels)
            column.Header = Resources[key];
        if (initializedLanguage)
        {
            try { preferences?.SaveLanguage(selection); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Log.Text += Environment.NewLine + Text("StudioLanguagePreferenceFailure", error.Message);
            }
        }
    }

    private void LoadInterfaceLanguage()
    {
        string? language = Environment.GetEnvironmentVariable("RELAXPACK_LANGUAGE");
        string? preferenceError = null;
        if (string.IsNullOrWhiteSpace(language))
        {
            try { language = preferences?.ReadLanguage(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                preferenceError = error.Message;
            }
        }
        InterfaceLanguage.SelectedIndex = string.IsNullOrWhiteSpace(language) ? 0
            : Array.IndexOf(Catalog.Languages.ToArray(), new Catalog(language).DefaultLanguage) + 1;
        initializedLanguage = true;
        if (preferenceError is not null)
            Log.Text += Environment.NewLine + Text("StudioLanguagePreferenceFailure", preferenceError);
    }

    private string Text(string key, params object[] values)
    {
        string message = (string)Resources[key];
        return values.Length == 0 ? message : string.Format(message, values);
    }

    private void LoadForm(Project project)
    {
        installerMessages.Clear();
        foreach (var entry in project.InstallerCatalogs ?? [])
            foreach (var (key, message) in entry.Messages)
                installerMessages.Add(new InstallerMessageRow { Language = entry.Language, Key = key, Message = message });
        services.Clear();
        foreach (var entry in project.Services ?? [])
            services.Add(new ServiceRow { Name = entry.Name, DisplayName = entry.DisplayName, Executable = entry.Executable,
                AutomaticStart = entry.AutomaticStart });
        actions.Clear();
        foreach (var entry in project.Actions ?? [])
            actions.Add(new ActionRow
            {
                Phase = entry.Phase, Executable = entry.Executable,
                Arguments = JsonSerializer.Serialize(entry.Arguments ?? []), TimeoutSeconds = entry.TimeoutSeconds
            });
        environment.Clear();
        foreach (var entry in project.EnvironmentVariables ?? [])
            environment.Add(new EnvironmentRow { Name = entry.Name, Value = entry.Value });
        registry.Clear();
        foreach (var entry in project.Registry ?? [])
            registry.Add(new RegistryRow
            {
                Key = entry.Key, Name = entry.Name, Value = entry.Value,
                Type = entry switch
                {
                    { ExpandString: true } => RegistryValueKind.ExpandString,
                    { Qword: true } => RegistryValueKind.QWord,
                    { Dword: true } => RegistryValueKind.DWord,
                    _ => RegistryValueKind.String
                }
            });
        shortcuts.Clear();
        foreach (var entry in project.Shortcuts ?? [])
            shortcuts.Add(new ShortcutRow { Name = entry.Name, Location = entry.Location, Target = entry.Target,
                Group = entry.Group ?? "", Component = entry.Component ?? "" });
        InstallDirectoryTemplate.Text = project.Scope == "machine" ? "" : project.InstallDirectory ?? "";
        SetupScope.SelectedIndex = project.Scope == "machine" ? 1 : 0;
        componentTranslations.Clear();
        foreach (var entry in project.ComponentTranslations ?? [])
            componentTranslations.Add(new ComponentTranslationRow
            {
                Component = entry.Component, Language = entry.Language, Name = entry.Name, Description = entry.Description
            });
        components.Clear();
        foreach (var component in project.Components ?? [])
            components.Add(new ComponentRow { Id = component.Id, Name = component.Name, Default = component.Default });
        licenses.Clear();
        foreach (var license in project.Licenses ?? [])
            licenses.Add(new LicenseRow { Language = license.Language, Text = license.Text });
        branding.Clear();
        InstallerIcon.Text = project.Icon ?? "";
        foreach (var entry in project.Branding ?? [])
            branding.Add(new BrandingRow { Language = entry.Language, Title = entry.Title, Description = entry.Description });
        ProductId.Text = project.Product.Id;
        ProductName.Text = project.Product.Name;
        ProductVersion.Text = project.Product.Version;
        Publisher.Text = project.Product.Publisher;
        PortableZip.IsChecked = project.PortableZip;
        RegisterInstalledApp.IsChecked = project.RegisterInstalledApp;
        InstalledAppIcon.Text = project.InstalledAppIcon ?? "";
        LaunchAfterInstall.Text = project.LaunchAfterInstall ?? "";
        PayloadCompression.SelectedValue = project.Compression ?? "optimal";
        runtimes.Clear();
        foreach (var requirement in project.RuntimeRequirements ?? [])
            runtimes.Add(new RuntimeRow
            {
                Framework = requirement.Framework,
                MinimumVersion = requirement.MinimumVersion,
                Architecture = requirement.Architecture,
                Policy = requirement.ExactVersion ? "Disable" : requirement.RollForward ?? "LatestPatch"
            });
        sources.Clear();
        foreach (var source in project.Sources)
            sources.Add(new SourceRow
            {
                Directory = source.Directory,
                Destination = source.Destination,
                Component = source.Component ?? "",
                Include = string.Join('\n', source.Include ?? []),
                Exclude = string.Join('\n', source.Exclude ?? [])
            });
        RawJson.Text = Serialize(project);
    }

    private Project ReadForm()
    {
        Sources.CommitEdit(DataGridEditingUnit.Cell, true);
        Sources.CommitEdit(DataGridEditingUnit.Row, true);
        Licenses.CommitEdit(DataGridEditingUnit.Cell, true);
        Licenses.CommitEdit(DataGridEditingUnit.Row, true);
        Branding.CommitEdit(DataGridEditingUnit.Cell, true);
        Branding.CommitEdit(DataGridEditingUnit.Row, true);
        Components.CommitEdit(DataGridEditingUnit.Cell, true);
        Components.CommitEdit(DataGridEditingUnit.Row, true);
        Shortcuts.CommitEdit(DataGridEditingUnit.Cell, true);
        Shortcuts.CommitEdit(DataGridEditingUnit.Row, true);
        RegistryEntries.CommitEdit(DataGridEditingUnit.Cell, true);
        RegistryEntries.CommitEdit(DataGridEditingUnit.Row, true);
        EnvironmentEntries.CommitEdit(DataGridEditingUnit.Cell, true);
        EnvironmentEntries.CommitEdit(DataGridEditingUnit.Row, true);
        InstallActions.CommitEdit(DataGridEditingUnit.Cell, true);
        InstallActions.CommitEdit(DataGridEditingUnit.Row, true);
        ServiceEntries.CommitEdit(DataGridEditingUnit.Cell, true);
        ServiceEntries.CommitEdit(DataGridEditingUnit.Row, true);
        ComponentTranslations.CommitEdit(DataGridEditingUnit.Cell, true);
        ComponentTranslations.CommitEdit(DataGridEditingUnit.Row, true);
        InstallerMessages.CommitEdit(DataGridEditingUnit.Cell, true);
        InstallerMessages.CommitEdit(DataGridEditingUnit.Row, true);
        Runtimes.CommitEdit(DataGridEditingUnit.Cell, true);
        Runtimes.CommitEdit(DataGridEditingUnit.Row, true);
        bool machineScope = SetupScope.SelectedIndex == 1;
        return new Project(1, new(ProductId.Text, ProductName.Text, ProductVersion.Text, Publisher.Text),
            sources.Select(row => new Source(row.Directory, row.Destination, ParseGlobs(row.Include), ParseGlobs(row.Exclude),
                string.IsNullOrWhiteSpace(row.Component) ? null : row.Component.Trim())).ToArray(),
            PortableZip.IsChecked == true, ReadRuntimes(), licenses.Count == 0 ? null
                : licenses.Select(row => new LicenseText(row.Language.Trim(), row.Text)).ToArray(),
            branding.Count == 0 ? null
                : branding.Select(row => new InstallerBranding(row.Language.Trim(), row.Title, row.Description)).ToArray(),
            string.IsNullOrWhiteSpace(InstallerIcon.Text) ? null : InstallerIcon.Text.Trim(),
            components.Count == 0 ? null : components.Select(row => new InstallComponent(row.Id.Trim(), row.Name, row.Default)).ToArray(),
            componentTranslations.Count == 0 ? null : componentTranslations.Select(row =>
                new ComponentText(row.Component.Trim(), row.Language.Trim(), row.Name, row.Description)).ToArray(),
            machineScope ? InstallDirectory.MachineDefault
                : string.IsNullOrWhiteSpace(InstallDirectoryTemplate.Text) ? null : InstallDirectoryTemplate.Text.Trim(),
            shortcuts.Count == 0 ? null : shortcuts.Select(row => new Shortcut(row.Name.Trim(), row.Location.Trim(), row.Target.Trim(),
                string.IsNullOrWhiteSpace(row.Group) ? null : row.Group.Trim(),
                string.IsNullOrWhiteSpace(row.Component) ? null : row.Component.Trim())).ToArray(),
            registry.Count == 0 ? null : registry.Select(row => new RegistryString(row.Key.Trim(), row.Name, row.Value,
                Dword: row.Type == RegistryValueKind.DWord, Qword: row.Type == RegistryValueKind.QWord,
                ExpandString: row.Type == RegistryValueKind.ExpandString)).ToArray(),
            environment.Count == 0 ? null : environment.Select(row => new UserEnvironmentVariable(row.Name.Trim(), row.Value)).ToArray(),
            actions.Count == 0 ? null : actions.Select(row => new InstallAction(row.Phase.Trim(), row.Executable.Trim(),
                JsonSerializer.Deserialize<string[]>(row.Arguments), row.TimeoutSeconds)).ToArray(),
            machineScope ? "machine" : null,
            services.Count == 0 ? null : services.Select(row => new InstallService(row.Name.Trim(), row.DisplayName, row.Executable.Trim(),
                row.AutomaticStart)).ToArray(),
            PayloadCompression.SelectedIndex > 0 ? (string)PayloadCompression.SelectedValue : null,
            RegisterInstalledApp.IsChecked == true, ReadInstallerCatalogs(),
            string.IsNullOrWhiteSpace(InstalledAppIcon.Text) ? null : InstalledAppIcon.Text.Trim(),
            string.IsNullOrWhiteSpace(LaunchAfterInstall.Text) ? null : LaunchAfterInstall.Text.Trim());
    }

    private InstallerCatalog[]? ReadInstallerCatalogs()
    {
        if (installerMessages.Count == 0)
            return null;
        return installerMessages.GroupBy(row => row.Language.Trim(), StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            var messages = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in group)
                if (!messages.TryAdd(row.Key.Trim(), row.Message))
                    throw new InvalidDataException(Text("StudioDuplicateMessage", group.Key, row.Key));
            return new InstallerCatalog(group.Key, messages);
        }).ToArray();
    }

    private RuntimeRequirement[]? ReadRuntimes() => runtimes.Count == 0 ? null : runtimes.Select(row =>
        new RuntimeRequirement(row.Framework, row.MinimumVersion.Trim(), row.Architecture, row.Policy == "Disable",
            row.Policy is "Disable" or "LatestPatch" ? null : row.Policy)).ToArray();

    private void AddRuntime(object sender, RoutedEventArgs args)
    {
        var row = new RuntimeRow();
        runtimes.Add(row);
        Runtimes.SelectedItem = row;
        Runtimes.ScrollIntoView(row);
    }

    private void RemoveRuntime(object sender, RoutedEventArgs args)
    {
        if (Runtimes.SelectedItem is RuntimeRow row)
            runtimes.Remove(row);
    }

    public sealed class RuntimeRow
    {
        public string Framework { get; set; } = "Microsoft.NETCore.App";
        public string MinimumVersion { get; set; } = "";
        public string Architecture { get; set; } = "x64";
        public string Policy { get; set; } = "LatestPatch";
    }

    private static string[]? ParseGlobs(string text)
    {
        var values = text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return values.Length == 0 ? null : values;
    }

    private Project ReadCurrent(bool allowIncomplete = false)
    {
        if (!readingJson)
            return ReadForm();
        var project = JsonSerializer.Deserialize(RawJson.Text, PackJson.Default.Project)
            ?? throw new InvalidDataException(Text("StudioJsonProject"));
        if (allowIncomplete)
        {
            if (project.SchemaVersion != 1 || project.Product is null || project.Sources is null
                || project.Sources.Any(source => source is null) || project.Components?.Any(component => component is null) == true
                || project.ComponentTranslations?.Any(entry => entry is null) == true)
                throw new InvalidDataException(Text("StudioFormInvalid"));
            if (project.Scope == "machine" && project.InstallDirectory is not (null or InstallDirectory.MachineDefault))
                throw ProjectValidation.Error("$.installDirectory", Text("StudioFixedInstallDirError", InstallDirectory.MachineDefault));
            RuntimeRequirement.Validate(project.RuntimeRequirements);
            LicenseText.Validate(project.Licenses);
            InstallerBranding.Validate(project.Branding);
            InstallerCatalog.Validate(project.InstallerCatalogs);
            Shortcut.Validate(project.Shortcuts, project.Components?.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase));
            RegistryString.Validate(project.Registry);
            UserEnvironmentVariable.Validate(project.EnvironmentVariables);
            InstallAction.Validate(project.Actions);
            InstallService.Validate(project.Services, project.Product.Id, project.Scope);
        }
        else
            project.Validate();
        return project;
    }

    private static string Serialize(Project project) => JsonSerializer.Serialize(project, PackJson.Default.Project);

    private void ChangePage(object sender, SelectionChangedEventArgs args)
    {
        if (!IsInitialized || args.Source != Pages)
            return;
        bool showJson = Pages.SelectedItem == JsonPage;
        if (showJson == readingJson)
            return;
        if (!showJson)
        {
            try
            {
                LoadForm(ReadCurrent(allowIncomplete: true));
                readingJson = false;
            }
            catch (Exception error)
            {
                ShowError(error);
                Pages.SelectedItem = JsonPage;
            }
        }
        else
        {
            try
            {
                RawJson.Text = Serialize(ReadForm());
                readingJson = true;
            }
            catch (Exception error) when (error is InvalidDataException or JsonException)
            {
                ShowError(error);
                Pages.SelectedItem = ProductPage;
            }
        }
    }

    private void NewProject(object sender, RoutedEventArgs args)
    {
        if (ConfirmReplace())
            Reset();
    }

    private void LoadCleanProject(Project project)
    {
        LoadForm(project);
        savedJson = Serialize(project);
        savedForm = Serialize(ReadForm());
    }

    private bool ConfirmReplace()
    {
        try
        {
            string current = Serialize(ReadCurrent(allowIncomplete: true));
            if (current == savedForm || (readingJson && current == savedJson))
                return true;
        }
        catch (Exception error) when (error is InvalidDataException or JsonException) { }
        var choice = MessageBox.Show(this, Text("StudioReplace"), "RelaxPack Studio", MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (choice == MessageBoxResult.No)
            return true;
        if (choice != MessageBoxResult.Yes)
            return false;
        try { return SaveCurrentProject(); }
        catch (Exception error)
        {
            ShowError(error);
            return false;
        }
    }

    private void OpenProject(object sender, RoutedEventArgs args) => Attempt(() =>
    {
        var file = new OpenFileDialog { Filter = "RelaxPack JSON|*.json" };
        if (file.ShowDialog(this) != true || !ConfirmReplace())
            return;
        LoadProjectFile(file.FileName);
    });

    internal void OpenStartupProject(string[] arguments) => Attempt(() =>
    {
        if (arguments is not [var path] || string.IsNullOrWhiteSpace(path))
            throw new ArgumentException(Text("StudioStartupUsage"));
        LoadProjectFile(Path.GetFullPath(path));
    });

    private void LoadProjectFile(string path)
    {
        using var input = File.OpenRead(path);
        var project = PackageCompiler.Load(input);
        input.Position = 0;
        SetProjectPath(path, Convert.ToHexString(SHA256.HashData(input)));
        LoadCleanProject(project);
        Remember(path);
    }

    private void OpenRecentMenu(object sender, RoutedEventArgs args) => Attempt(() =>
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (string path in recent?.Read() ?? [])
        {
            var item = new MenuItem { Header = new TextBlock { Text = Path.GetFileName(path) }, ToolTip = path };
            System.Windows.Automation.AutomationProperties.SetName(item, path);
            item.Click += (_, _) => Attempt(() =>
            {
                if (ConfirmReplace())
                    LoadProjectFile(path);
            });
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = Resources["StudioRecentEmpty"], IsEnabled = false });
        menu.IsOpen = true;
    });

    private void Remember(string path)
    {
        try { recent?.Record(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.Text += Environment.NewLine + Text("StudioRecentFailure", error.Message);
        }
    }

    private void SaveProject(object sender, RoutedEventArgs args) => Attempt(() => SaveCurrentProject());
    private void SaveProjectAs(object sender, RoutedEventArgs args) => Attempt(() => SaveCurrentProject(saveAs: true));

    private bool SaveCurrentProject(bool saveAs = false)
    {
        var project = ReadCurrent();
        project.Validate();
        string destination = projectPath;
        if (saveAs || projectFileHash is null)
        {
            var file = new SaveFileDialog { Filter = "RelaxPack JSON|*.json", FileName = Path.GetFileName(projectPath),
                InitialDirectory = Path.GetDirectoryName(projectPath) };
            if (file.ShowDialog(this) != true)
                return false;
            destination = file.FileName;
        }
        destination = Path.GetFullPath(destination);
        string destinationDirectory = Path.GetDirectoryName(destination)!;
        var rebased = project.Sources.Select(source =>
        {
            string original = Path.GetFullPath(source.Directory, Path.GetDirectoryName(projectPath)!);
            var mapping = Source.FromDirectory(original, destination);
            if (Path.IsPathRooted(mapping.Directory))
                throw new InvalidDataException(Text("StudioSaveSameVolume", original));
            var exclusions = source.Exclude;
            if (mapping.Exclude is [var projectFile]
                && !(exclusions ?? []).Contains(projectFile, StringComparer.OrdinalIgnoreCase))
                exclusions = [.. exclusions ?? [], projectFile];
            return source with { Directory = mapping.Directory, Exclude = exclusions };
        }).ToArray();
        string? icon = project.Icon is null ? null : RebaseProjectPath(destinationDirectory,
            Path.GetFullPath(project.Icon, Path.GetDirectoryName(projectPath)!));
        project = project with { Sources = rebased, Icon = icon };
        project.Validate();
        Paths.NoLinks(destination);
        string temporary = Path.Combine(destinationDirectory, $".relaxpack-save-{Guid.NewGuid():N}.tmp");
        bool temporaryCreated = false;
        string savedHash;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                temporaryCreated = true;
                JsonSerializer.Serialize(stream, project, PackJson.Default.Project);
                stream.Flush(flushToDisk: true);
                stream.Position = 0;
                savedHash = Convert.ToHexString(SHA256.HashData(stream));
            }
            if (projectFileHash is { } originalHash && destination.Equals(projectPath, StringComparison.OrdinalIgnoreCase))
            {
                using var current = File.OpenRead(destination);
                if (Convert.ToHexString(SHA256.HashData(current)) != originalHash)
                    throw new IOException(Text("StudioProjectChanged", destination));
            }
            File.Move(temporary, destination, overwrite: true);
            temporaryCreated = false;
        }
        finally { if (temporaryCreated) File.Delete(temporary); }
        SetProjectPath(destination, savedHash);
        LoadCleanProject(project);
        Log.Text = Text("StudioSaved", destination);
        Remember(destination);
        return true;
    }

    private string RebaseProjectPath(string destinationDirectory, string original)
    {
        string relative = Path.GetRelativePath(destinationDirectory, original);
        if (Path.IsPathRooted(relative))
            throw new InvalidDataException(Text("StudioSaveSameVolume", original));
        return relative;
    }

    private void SetProjectPath(string path, string hash)
    {
        projectPath = path;
        projectFileHash = hash;
        ProjectLocation.Text = path;
    }

    private string? PickFolder(string title)
    {
        var folder = new OpenFolderDialog { Title = title };
        return folder.ShowDialog(this) == true ? folder.FolderName : null;
    }

    private void ImportFolder(object sender, RoutedEventArgs args) => Attempt(() =>
    {
        string? folder = PickFolder(Text("StudioPickPublished"));
        if (folder is null || !ConfirmReplace())
            return;
        string name = Path.GetFileName(folder);
        string id = Paths.IsProductId(name) ? name : "Example.Product";
        projectPath = Path.Combine(Path.GetDirectoryName(folder)!, "project.json");
        projectFileHash = null;
        ProjectLocation.SetResourceReference(TextBlock.TextProperty, "StudioUnsaved");
        LoadForm(new Project(1, new(id, name, "1.0", "My Company"), [new Source(name)]));
        savedJson = savedForm = null;
    });

    private async void ImportDotNet(object sender, RoutedEventArgs args) => await ImportDotNetAsync(publish: false);

    private async void PublishDotNet(object sender, RoutedEventArgs args) => await ImportDotNetAsync(publish: true);

    private async Task ImportDotNetAsync(bool publish)
    {
        var file = new OpenFileDialog { Filter = $"{Text("StudioDotNetFiles")}|*.csproj;*.sln;*.slnx" };
        if (file.ShowDialog(this) != true
            || MessageBox.Show(this, Text(publish ? "StudioTrustPublish" : "StudioTrustMsBuild"), "RelaxPack Studio",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        ImportDotNetButton.IsEnabled = PublishDotNetButton.IsEnabled = false;
        try
        {
            var projects = await DotNetProject.InspectAsync(file.FileName);
            var info = projects.Length == 1 ? projects[0] : ChooseDotNetProject(projects, Path.GetDirectoryName(file.FileName)!);
            if (info is null)
                return;
            string? folder;
            string? publishLog = null;
            string framework = info.TargetFramework;
            if (publish)
            {
                var options = ChoosePublishOptions(info);
                if (options is null)
                    return;
                string? parent = PickFolder(Text("StudioPublishParent"));
                if (parent is null)
                    return;
                folder = Path.Combine(parent, $"publish-{Guid.NewGuid():N}");
                Log.Text = Text("StudioPublishing");
                publishLog = await DotNetProject.PublishAsync(info.Path, folder, options);
                framework = options.Framework ?? framework;
            }
            else
                folder = PickFolder(Text("StudioPickPublishOutput"));
            if (folder is null || !ConfirmReplace())
                return;
            string path = Path.Combine(Path.GetDirectoryName(folder)!, "project.json");
            var project = DotNetProject.FromPublish(info, path, folder);
            projectPath = path;
            projectFileHash = null;
            ProjectLocation.SetResourceReference(TextBlock.TextProperty, "StudioUnsaved");
            LoadForm(project);
            savedJson = savedForm = null;
            Log.Text = Text("StudioImported", info.AssemblyName, framework);
            if (publishLog is not null)
                Log.AppendText(Environment.NewLine + publishLog);
        }
        catch (Exception error) { ShowError(error); }
        finally { ImportDotNetButton.IsEnabled = PublishDotNetButton.IsEnabled = true; }
    }

    private PublishOptions? ChoosePublishOptions(ProjectInfo info)
    {
        string[] frameworks = info.TargetFrameworks.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (frameworks.Length == 0)
            frameworks = [info.TargetFramework];
        string[] runtimes = ["win-x64", "win-arm64", "win-x86"];
        var framework = new ComboBox { ItemsSource = frameworks, SelectedIndex = 0 };
        var runtime = new ComboBox { ItemsSource = runtimes, SelectedIndex = Math.Max(0, Array.IndexOf(runtimes, info.RuntimeIdentifier)) };
        var selfContained = new CheckBox { Content = Text("StudioSelfContained") };
        var singleFile = new CheckBox { Content = Text("StudioSingleFile") };
        var readyToRun = new CheckBox { Content = "ReadyToRun" };
        var dialog = new Window
        {
            Owner = this, Title = Text("StudioPublishDotNet"), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height, Width = 440, ResizeMode = ResizeMode.NoResize
        };
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var confirm = new Button { Content = Text("StudioContinue"), IsDefault = true, Padding = new Thickness(12, 5, 12, 5) };
        confirm.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(confirm);
        buttons.Children.Add(new Button
        {
            Content = Text("StudioCancel"), IsCancel = true,
            Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 5, 12, 5)
        });
        var layout = new StackPanel { Margin = new Thickness(16) };
        layout.Children.Add(new Label { Content = Text("StudioTargetFramework"), Target = framework });
        layout.Children.Add(framework);
        layout.Children.Add(new Label { Content = Text("StudioTargetRuntime"), Target = runtime });
        layout.Children.Add(runtime);
        foreach (var option in new[] { selfContained, singleFile, readyToRun })
        {
            option.Margin = new Thickness(0, 8, 0, 0);
            layout.Children.Add(option);
        }
        layout.Children.Add(buttons);
        dialog.Content = layout;
        if (dialog.ShowDialog() != true)
            return null;
        string? selectedFramework = framework.SelectedItem as string;
        return new PublishOptions(string.IsNullOrWhiteSpace(selectedFramework) ? null : selectedFramework,
            (string)runtime.SelectedItem, selfContained.IsChecked == true, singleFile.IsChecked == true, readyToRun.IsChecked == true);
    }

    private ProjectInfo? ChooseDotNetProject(ProjectInfo[] projects, string solutionDirectory)
    {
        var dialog = new Window
        {
            Owner = this, Title = Text("StudioChooseDotNet"), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 620, Height = 350, MinWidth = 450, MinHeight = 280
        };
        var list = new ListBox
        {
            ItemsSource = projects.Select(project => Path.GetRelativePath(solutionDirectory, project.Path)).ToArray(),
            SelectedIndex = 0
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var select = new Button { Content = Text("StudioSelectProject"), IsDefault = true, Padding = new Thickness(12, 5, 12, 5) };
        select.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(select);
        buttons.Children.Add(new Button
        {
            Content = Text("StudioCancel"), IsCancel = true,
            Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 5, 12, 5)
        });
        var layout = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        buttons.Margin = new Thickness(0, 12, 0, 0);
        layout.Children.Add(buttons);
        layout.Children.Add(list);
        dialog.Content = layout;
        return dialog.ShowDialog() == true && list.SelectedIndex >= 0 ? projects[list.SelectedIndex] : null;
    }
    private void AddSource(object sender, RoutedEventArgs args) => Attempt(() =>
    {
        string? folder = PickFolder(Text("StudioPickSource"));
        if (folder is not null)
        {
            string relative = Path.GetRelativePath(Path.GetDirectoryName(projectPath)!, folder);
            if (Path.IsPathRooted(relative))
                throw new IOException(Text("StudioSourceDrive"));
            sources.Add(new SourceRow { Directory = relative });
        }
    });

    private void RemoveSource(object sender, RoutedEventArgs args)
    {
        if (Sources.SelectedItem is SourceRow source)
            sources.Remove(source);
    }

    private void BrowseEngine(object sender, RoutedEventArgs args)
    {
        var file = new OpenFileDialog { Filter = "Published Bootstrapper|*.exe" };
        if (file.ShowDialog(this) == true)
            Engine.Text = file.FileName;
    }

    private void BrowseInstallerIcon(object sender, RoutedEventArgs args) => Attempt(() =>
    {
        string directory = Path.GetDirectoryName(projectPath)!;
        var file = new OpenFileDialog
        {
            Title = Text("StudioBrowseIcon"),
            Filter = $"{Text("StudioIconFiles")} (*.ico)|*.ico",
            InitialDirectory = directory
        };
        if (file.ShowDialog(this) == true)
            InstallerIcon.Text = RebaseProjectPath(directory, file.FileName);
    });

    private void BrowseOutput(object sender, RoutedEventArgs args) => Attempt(() =>
    {
        string? folder = PickFolder(Text("StudioOutputDir"));
        if (folder is not null)
            Output.Text = folder;
    });

    private string ResolveOutputDirectory() =>
        Path.GetFullPath(Output.Text.Trim(), Path.GetDirectoryName(projectPath)!);

    private void PreviewPlan(object sender, RoutedEventArgs args) => Attempt(() =>
    {
        var plan = DeploymentPlan.Create(ReadCurrent(), projectPath);
        const int filePreviewLimit = 100;
        var lines = new List<string>
        {
            Text("StudioPlanSummary", plan.DirectoryTemplate, plan.Files.Length),
            Text("StudioPlanPayloadBytes", plan.PayloadBytes),
            Text("StudioPlanOperations")
        };
        var catalog = new Catalog(interfaceLanguage);
        string Describe(string key) => Resources[$"StudioPlan.{key}"] as string ?? key;
        foreach (var operation in plan.Operations)
        {
            string phases = string.Join(", ", operation.AppliesTo.Select(phase => catalog[phase]));
            lines.Add($"• {Describe(operation.Id)} ({phases})\n  {Describe(operation.RequiredAccess)} → {Describe(operation.FailureBehavior)}");
        }
        if (plan.RegistryTargets.Length != 0)
        {
            lines.Add("");
            lines.Add(Text("StudioPlanRegistryTargets"));
            lines.AddRange(plan.RegistryTargets.Select(target => $"• {target.Hive}/{target.Key}  "
                + $"{(target.Name.Length == 0 ? catalog["registryDefaultValue"] : target.Name)}  ({target.ValueType})"));
        }
        lines.Add("");
        lines.Add(Text("StudioPlanFiles", Math.Min(filePreviewLimit, plan.Files.Length), plan.Files.Length));
        lines.AddRange(plan.Files.Take(filePreviewLimit).Select(file => $"{file.Destination}  ←  {file.Source}"));
        Log.Text = string.Join(Environment.NewLine, lines);
    });

    private async void Build(object sender, RoutedEventArgs args)
    {
        BuildButton.IsEnabled = false;
        PreviewButton.IsEnabled = false;
        try
        {
            var project = ReadCurrent();
            if (string.IsNullOrWhiteSpace(Engine.Text) || string.IsNullOrWhiteSpace(Output.Text))
                throw new InvalidDataException(Text("StudioNeedEngine"));
            string path = projectPath;
            string engine = Engine.Text;
            string requestedOutput = ResolveOutputDirectory();
            string output = Directory.Exists(requestedOutput)
                ? Path.Combine(requestedOutput, $"build-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}")
                : requestedOutput;
            string signTool = SignTool.Text.Trim();
            string certificate = Certificate.Text.Trim();
            string timestamp = Timestamp.Text.Trim();
            if ((signTool.Length == 0 && (certificate.Length != 0 || timestamp.Length != 0))
                || (signTool.Length != 0 && certificate.Length == 0))
                throw new InvalidDataException(Text("StudioNeedSigning"));
            var signing = signTool.Length == 0 ? null
                : new AuthenticodeOptions(signTool, certificate, timestamp.Length == 0 ? null : timestamp);
            Log.Text = Text("StudioBuilding");
            var files = await Task.Run(() => PackageCompiler.Compile(project, path, engine, output, signing));
            latestBuildOutput = (path, requestedOutput, output);
            Log.Text = string.Join(Environment.NewLine, files);
        }
        catch (Exception error) { ShowError(error); }
        finally { BuildButton.IsEnabled = PreviewButton.IsEnabled = true; }
    }

    private async void PreviewSetup(object sender, RoutedEventArgs args)
    {
        BuildButton.IsEnabled = PreviewButton.IsEnabled = false;
        previewInProgress = true;
        string output = Path.Combine(Path.GetTempPath(), "RelaxPack-preview-" + Guid.NewGuid().ToString("N"));
        string[] artifacts = [];
        try
        {
            if (string.IsNullOrWhiteSpace(Engine.Text))
                throw new InvalidDataException(Text("StudioPreviewEngine"));
            var project = ReadCurrent() with { PortableZip = false };
            string path = projectPath;
            string engine = Engine.Text;
            string language = interfaceLanguage;
            Log.Text = Text("StudioBuilding");
            artifacts = await Task.Run(() => PackageCompiler.Compile(project, path, engine, output));
            string setup = artifacts.Single(file => file.EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase));
            var start = new ProcessStartInfo(setup) { UseShellExecute = false };
            foreach (string argument in new[] { "--preview", "--gui", "--language", language })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new IOException(Text("StudioPreviewFailed", "?"));
            await process.WaitForExitAsync();
            Log.Text = process.ExitCode switch
            {
                0 => Text("StudioPreviewComplete"),
                5 => Text("StudioPreviewCancelled"),
                _ => Text("StudioPreviewFailed", process.ExitCode)
            };
        }
        catch (Exception error) { ShowError(error); }
        finally
        {
            Attempt(() =>
            {
                if (artifacts.Length == 0) return;
                Paths.NoLinks(output);
                foreach (string artifact in artifacts)
                    File.Delete(artifact);
                Directory.Delete(output);
            });
            previewInProgress = false;
            BuildButton.IsEnabled = PreviewButton.IsEnabled = true;
        }
    }

    protected override void OnClosing(CancelEventArgs args)
    {
        base.OnClosing(args);
        if (previewInProgress)
        {
            args.Cancel = true;
            Log.Text = Text("StudioClosePreview");
        }
        else if (!args.Cancel && !ConfirmReplace())
            args.Cancel = true;
    }

    private void OpenOutput(object sender, RoutedEventArgs args) => Attempt(() =>
    {
        if (string.IsNullOrWhiteSpace(Output.Text))
            throw new IOException(Text("StudioNeedOutput"));
        string output = ResolveOutputDirectory();
        if (latestBuildOutput is { } latest && latest.Project.Equals(projectPath, StringComparison.OrdinalIgnoreCase)
            && latest.Requested.Equals(output, StringComparison.OrdinalIgnoreCase) && Directory.Exists(latest.Actual))
            output = latest.Actual;
        if (!Directory.Exists(output))
            throw new IOException(Text("StudioNeedOutput"));
        Process.Start(new ProcessStartInfo(output) { UseShellExecute = true });
    });

    private void Attempt(Action action)
    {
        try { action(); }
        catch (Exception error) { ShowError(error); }
    }

    private void ShowError(Exception error)
    {
        string? path = error switch
        {
            JsonException json => json.Path,
            InvalidDataException project => ProjectValidation.FieldPath(project),
            _ => null
        };
        string? location = error is JsonException { LineNumber: long line, BytePositionInLine: long column }
            ? Text("StudioJsonErrorLocation", path ?? "$", line + 1, column + 1)
            : path;
        Log.Text = location is null ? error.Message : $"{location}{Environment.NewLine}{error.Message}";
    }

    public sealed class ServiceRow
    {
        public bool AutomaticStart { get; set; }
        public string Name { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Executable { get; set; } = "";
    }

    public sealed class ActionRow
    {
        public string Phase { get; set; } = "preInstall";
        public string Executable { get; set; } = "";
        public string Arguments { get; set; } = "[]";
        public int TimeoutSeconds { get; set; } = 60;
    }

    public sealed class EnvironmentRow
    {
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
    }

    public sealed record RegistryTypeOption(RegistryValueKind Kind, string Label);

    public sealed class RegistryRow
    {
        public RegistryValueKind Type { get; set; } = RegistryValueKind.String;
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
    }

    public sealed class ShortcutRow
    {
        public string Component { get; set; } = "";
        public string Group { get; set; } = "";
        public string Name { get; set; } = "";
        public string Location { get; set; } = "startMenu";
        public string Target { get; set; } = "";
    }

    public sealed class ComponentTranslationRow
    {
        public string Component { get; set; } = "";
        public string Language { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
    }

    public sealed class InstallerMessageRow
    {
        public string Language { get; set; } = "";
        public string Key { get; set; } = "";
        public string Message { get; set; } = "";
    }

    public sealed class ComponentRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Default { get; set; }
    }

    public sealed class BrandingRow
    {
        public string Language { get; set; } = "";
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
    }

    public sealed class LicenseRow
    {
        public string Language { get; set; } = "";
        public string Text { get; set; } = "";
    }

    public sealed class SourceRow
    {
        public string Directory { get; set; } = "";
        public string Destination { get; set; } = "";
        public string Component { get; set; } = "";
        public string Include { get; set; } = "";
        public string Exclude { get; set; } = "";
    }
}
