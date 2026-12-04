using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using RelaxPack.Core;

namespace RelaxPack.Compiler;

public sealed record PlannedFile(string Source, string Destination, string? Component = null);
public sealed record InspectedPackage(string Path, long Bytes, string Sha256, bool HasCertificateTable, Manifest Manifest,
    string EngineArchitecture = "unknown");

public sealed class PackageDigestMismatchException(string expected, string actual)
    : IOException($"Installer SHA-256 mismatch. Expected {expected}, received {actual}.")
{
    public string Expected { get; } = expected;
    public string Actual { get; } = actual;
}

public static class PackageCompiler
{
    public static InspectedPackage Inspect(string path) => Inspect(path, null);

    public static InspectedPackage Inspect(string path, string? expectedSha256)
    {
        path = Path.GetFullPath(path);
        Paths.NoLinks(path);
        using var input = File.OpenRead(path);
        string? digest = null;
        if (expectedSha256 is not null)
        {
            if (expectedSha256.Length != 64 || !expectedSha256.All(Uri.IsHexDigit))
                throw new ArgumentException("Expected SHA-256 must contain exactly 64 hexadecimal digits.", nameof(expectedSha256));
            digest = Convert.ToHexStringLower(SHA256.HashData(input));
            if (!digest.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new PackageDigestMismatchException(expectedSha256, digest);
        }
        bool hasCertificateTable = Bundle.GetPayloadEnd(input, out Machine machine) < input.Length;
        string architecture = machine switch
        {
            Machine.Amd64 => "x64",
            Machine.Arm64 => "arm64",
            Machine.I386 => "x86",
            _ => "unknown"
        };
        using var archive = Bundle.Open(input);
        var manifest = Bundle.ReadManifest(archive);
        var buffer = new byte[128 * 1024];
        foreach (var file in manifest.Files)
        {
            using var contents = archive.GetEntry("files/" + file.Path)!.Open();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long remaining = file.Bytes;
            while (remaining > 0)
            {
                int count = contents.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                if (count == 0)
                    break;
                hash.AppendData(buffer, 0, count);
                remaining -= count;
            }
            if (remaining != 0 || contents.ReadByte() != -1
                || !Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Payload verification failed: {file.Path}");
        }
        input.Position = 0;
        return new InspectedPackage(path, input.Length, digest ?? Convert.ToHexStringLower(SHA256.HashData(input)),
            hasCertificateTable, manifest, architecture);
    }

    public static Project Load(string path)
    {
        using var input = File.OpenRead(path);
        return Load(input);
    }

    public static Project Load(Stream input)
    {
        var project = JsonSerializer.Deserialize(input, PackJson.Default.Project)
            ?? throw new InvalidDataException("Project JSON must contain an object.");
        project.Validate();
        return project;
    }

    public static PlannedFile[] Plan(Project project, string projectPath)
    {
        project.Validate();
        string projectDirectory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var files = new SortedDictionary<string, PlannedFile>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int sourceIndex = 0; sourceIndex < project.Sources.Length; sourceIndex++)
        {
            var source = project.Sources[sourceIndex];
            string sourcePath = $"$.sources[{sourceIndex}]";
            string root = Path.GetFullPath(source.Directory, projectDirectory);
            FileAttributes sourceAttributes;
            try { sourceAttributes = File.GetAttributes(root); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                throw ProjectValidation.Error(sourcePath + ".directory",
                    $"Source directory does not exist: {root}. Update the path or publish the application before packaging.");
            }
            if (!sourceAttributes.HasFlag(FileAttributes.Directory))
                throw ProjectValidation.Error(sourcePath + ".directory",
                    $"Source path is a file: {root}. Specify the directory containing the files to package.");
            var include = (source.Include ?? []).Select(CompileGlob).ToArray();
            var exclude = (source.Exclude ?? []).Select(CompileGlob).ToArray();
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.TryPop(out string? directory))
            {
                Paths.NoLinks(directory);
                foreach (var item in Directory.EnumerateFileSystemEntries(directory))
                {
                    Paths.NoLinks(item);
                    if (Directory.Exists(item))
                    {
                        pending.Push(item);
                        continue;
                    }

                    string relative = Path.GetRelativePath(root, item).Replace('\\', '/');
                    if ((include.Length != 0 && !include.Any(glob => glob.IsMatch(relative)))
                        || exclude.Any(glob => glob.IsMatch(relative)))
                        continue;
                    string destination = source.Destination.Length == 0 ? relative : $"{source.Destination}/{relative}";
                    try { Paths.ValidatePayloadPath(destination); }
                    catch (InvalidDataException error)
                    {
                        throw ProjectValidation.Error(sourcePath, $"{error.Message} Change the destination or exclude this file from the source.");
                    }
                    if (!files.TryAdd(destination, new PlannedFile(item, destination, source.Component)) || directories.Contains(destination))
                        throw ProjectValidation.Error(sourcePath, $"Conflicting destination: {destination}. Use a different destination or exclude the overlapping file.");
                    for (int index = destination.IndexOf('/'); index >= 0; index = destination.IndexOf('/', index + 1))
                    {
                        string parent = destination[..index];
                        if (files.ContainsKey(parent))
                            throw ProjectValidation.Error(sourcePath, $"Destination is both a file and a directory: {parent}. Change the destination or exclude the overlapping file.");
                        if (directories.TryGetValue(parent, out string? existingParent) && existingParent != parent)
                            throw ProjectValidation.Error(sourcePath,
                                $"Directory destinations differ only by case: {existingParent} and {parent}. Use identical casing in every source mapping.");
                        directories.Add(parent);
                    }
                }
            }
        }
        if (files.Count == 0)
            throw ProjectValidation.Error("$.sources", "No files matched. Check source directories and filters.");
        if (!files.Values.Any(file => file.Component is null))
            throw ProjectValidation.Error("$.sources", "At least one file must be assigned to the base installation. Leave component unset for a source containing required files.");
        if (project.LaunchAfterInstall is { } launch && (!files.TryGetValue(launch, out var launchFile)
            || launchFile.Component is not null || launchFile.Destination != launch))
            throw ProjectValidation.Error("$.launchAfterInstall", "Launch target must match a required base file destination, including its casing.");
        if (project.InstalledAppIcon is { } icon && (!files.TryGetValue(icon, out var iconFile)
            || iconFile.Component is not null || iconFile.Destination != icon))
            throw ProjectValidation.Error("$.installedAppIcon", "$.installedAppIcon must match a required base file destination, including its casing.");
        var shortcuts = project.Shortcuts ?? [];
        for (int index = 0; index < shortcuts.Length; index++)
        {
            var shortcut = shortcuts[index];
            if (!files.ContainsKey(shortcut.Target))
                throw ProjectValidation.Error($"$.shortcuts[{index}].target",
                    $"Shortcut target is missing from the package: {shortcut.Target}. Use a packaged executable destination.");
        }
        var actions = project.Actions ?? [];
        for (int index = 0; index < actions.Length; index++)
        {
            var action = actions[index];
            if (!files.TryGetValue(action.Executable, out var executable) || executable.Component is not null)
                throw ProjectValidation.Error($"$.actions[{index}].executable",
                    $"Action executable must be in the required base files: {action.Executable}. Check the file mapping and its component.");
        }
        var services = project.Services ?? [];
        for (int index = 0; index < services.Length; index++)
        {
            var service = services[index];
            if (!files.TryGetValue(service.Executable, out var serviceFile) || serviceFile.Component is not null)
                throw ProjectValidation.Error($"$.services[{index}].executable",
                    $"Service executable must be in the required base files: {service.Executable}. Check the file mapping and its component.");
        }
        var drivers = project.Drivers ?? [];
        for (int index = 0; index < drivers.Length; index++)
            foreach (var (path, field) in drivers[index].PayloadPaths(index))
                if (!files.TryGetValue(path, out var driverFile)
                    || !string.Equals(driverFile.Component, drivers[index].Component, StringComparison.OrdinalIgnoreCase))
                    throw ProjectValidation.Error(field, $"Driver file must be mapped to the same component as its declaration: {path}.");
        return files.Values.ToArray();
    }

    private static Regex CompileGlob(string glob)
    {
        string pattern = Regex.Escape(glob).Replace(@"\*\*/", "(?:.*/)?")
            .Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        return new Regex($@"\A{pattern}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }

    public static string[] Compile(Project project, string projectPath, string enginePath, string outputPath,
        AuthenticodeOptions? signing = null) => CompileWithArtifacts(project, projectPath, enginePath, outputPath, signing)
        .Select(artifact => artifact.Path).ToArray();

    public static BuildArtifact[] CompileWithArtifacts(Project project, string projectPath, string enginePath, string outputPath,
        AuthenticodeOptions? signing = null, bool driverValidationOnly = false, bool driverStoreDeployment = false,
        bool driverDeviceDeployment = false)
    {
        var plan = Plan(project, projectPath);
        if ((project.Drivers is { Length: > 0 }) != (driverValidationOnly || driverStoreDeployment || driverDeviceDeployment)
            || (driverValidationOnly && (driverStoreDeployment || driverDeviceDeployment))
            || (driverStoreDeployment && driverDeviceDeployment))
            throw ProjectValidation.Error("$.drivers", "Driver projects require one explicit validation, store or device deployment option.");
        driverStoreDeployment |= driverDeviceDeployment;
        if (driverValidationOnly || driverStoreDeployment)
        {
            Paths.NoLinks(enginePath);
            var version = FileVersionInfo.GetVersionInfo(enginePath);
            var required = driverStoreDeployment ? new Version(0, 1, 7) : new Version(0, 1, 3);
            if (version.ProductName != "RelaxPack.Bootstrapper" ||
                new Version(version.FileMajorPart, version.FileMinorPart, version.FileBuildPart) < required)
                throw ProjectValidation.Error("$.drivers", $"A driver package requires RelaxPack Bootstrapper {required} or later.");
            if (driverStoreDeployment && project.Drivers!.Any(driver => driver.Mode != "store") != driverDeviceDeployment)
                throw ProjectValidation.Error("$.drivers", "Choose store deployment for store drivers or device deployment for PnP and ROOT drivers.");
            if (signing is not null || project.PortableZip || project.RegisterInstalledApp)
                throw ProjectValidation.Error("$.drivers", "Turn off signing, portable ZIP output and Installed Apps registration for experimental driver packages.");
            using var image = File.OpenRead(enginePath);
            Bundle.GetPayloadEnd(image, out Machine machine);
            string? architecture = machine switch { Machine.Amd64 => "x64", Machine.Arm64 => "arm64", _ => null };
            if (project.Drivers!.Any(driver => driver.Architecture != architecture))
                throw ProjectValidation.Error("$.drivers", "Each driver must match the bootstrapper architecture.");
        }
        var compression = project.Compression switch
        {
            "fastest" => CompressionLevel.Fastest,
            "smallestSize" => CompressionLevel.SmallestSize,
            "none" => CompressionLevel.NoCompression,
            _ => CompressionLevel.Optimal
        };
        enginePath = Path.GetFullPath(enginePath);
        outputPath = Path.GetFullPath(outputPath);
        Paths.NoLinks(enginePath);
        Paths.NoLinks(outputPath);
        if (Directory.Exists(outputPath) || File.Exists(outputPath))
            throw new IOException("Output directory already exists. Choose a new directory.");
        foreach (var source in project.Sources)
        {
            string sourceRoot = Path.GetFullPath(source.Directory, Path.GetDirectoryName(Path.GetFullPath(projectPath))!);
            string relative = Path.GetRelativePath(sourceRoot, outputPath);
            if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                throw new IOException("Output directory must be outside each source directory.");
        }

        string staging = outputPath + ".tmp-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            string baseName = $"{project.Product.Id}-{project.Product.Version}";
            string installer = baseName + (driverValidationOnly ? "-DriverValidation.exe" : "-Setup.exe");
            string portable = baseName + "-portable.zip";
            string setupPath = Path.Combine(staging, installer);
            using (var engine = File.OpenRead(enginePath))
            using (var output = new FileStream(setupPath, FileMode.CreateNew))
            {
                if (Bundle.GetPayloadEnd(engine) != engine.Length)
                    throw new InvalidDataException("Use an unsigned bootstrapper. Sign the complete setup after bundling.");
                engine.Position = 0;
                engine.CopyTo(output);
            }
            var registry = project.Registry ?? [];
            var requiredEngine = registry.Any(entry => entry.ExpandString) ? (Type: "REG_EXPAND_SZ", Version: new Version(0, 1, 2))
                : registry.Any(entry => entry.Qword) ? (Type: "REG_QWORD", Version: new Version(0, 1, 1))
                : default;
            if (requiredEngine.Version is { } minimumVersion)
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(setupPath);
                var version = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
                if (info.ProductName != "RelaxPack.Bootstrapper" || version < minimumVersion)
                    throw ProjectValidation.Error("$.registry", $"{requiredEngine.Type} requires RelaxPack Bootstrapper {minimumVersion} or later. Publish a current engine and retry the build.");
            }
            string payload = Path.Combine(staging, "payload.tmp");
            Manifest manifest;
            using (var zip = ZipFile.Open(payload, ZipArchiveMode.Create))
            {
                manifest = new Manifest(1, project.Product, WriteFiles(zip, plan, "files/", compression), project.RuntimeRequirements,
                    project.Licenses, project.Branding, project.Components, ComponentTranslations: project.ComponentTranslations,
                    InstallDirectory: project.InstallDirectory, Shortcuts: project.Shortcuts, Registry: project.Registry,
                    EnvironmentVariables: project.EnvironmentVariables, Actions: project.Actions, Scope: project.Scope,
                    Services: project.Services, RegisterInstalledApp: project.RegisterInstalledApp,
                    InstallerCatalogs: project.InstallerCatalogs, InstalledAppIcon: project.InstalledAppIcon,
                    LaunchAfterInstall: project.LaunchAfterInstall, Drivers: project.Drivers, DriverValidationOnly: driverValidationOnly,
                    DriverStoreDeployment: driverStoreDeployment, DriverDeviceDeployment: driverDeviceDeployment,
                    SharedDriverClaims: driverStoreDeployment, DriverUpgradeRecovery: driverStoreDeployment);
                using var entry = CreateEntry(zip, Bundle.ManifestName).Open();
                JsonSerializer.Serialize(entry, manifest, PackJson.Default.Manifest);
            }

            if (project.Icon is not null)
                ExecutableIcon.Embed(setupPath, Path.GetFullPath(project.Icon, Path.GetDirectoryName(Path.GetFullPath(projectPath))!));
            using (var output = new FileStream(setupPath, FileMode.Append))
            using (var zip = File.OpenRead(payload))
                Bundle.Append(output, zip);
            string? signedChecksum = null;
            if (signing is not null)
            {
                signing.Sign(setupPath);
                var signed = Inspect(setupPath);
                if (!signed.HasCertificateTable)
                    throw new InvalidDataException("SignTool did not append a PE certificate table.");
                if (signed.Manifest.Format != manifest.Format || signed.Manifest.Product != manifest.Product
                    || !signed.Manifest.Files.SequenceEqual(manifest.Files)
                    || !(signed.Manifest.RuntimeRequirements ?? []).SequenceEqual(manifest.RuntimeRequirements ?? [])
                    || !(signed.Manifest.Licenses ?? []).SequenceEqual(manifest.Licenses ?? [])
                    || !(signed.Manifest.Branding ?? []).SequenceEqual(manifest.Branding ?? [])
                    || !(signed.Manifest.Components ?? []).SequenceEqual(manifest.Components ?? [])
                    || !(signed.Manifest.ComponentTranslations ?? []).SequenceEqual(manifest.ComponentTranslations ?? [])
                    || signed.Manifest.InstallDirectory != manifest.InstallDirectory
                    || signed.Manifest.Scope != manifest.Scope
                    || signed.Manifest.RegisterInstalledApp != manifest.RegisterInstalledApp
                    || signed.Manifest.InstalledAppIcon != manifest.InstalledAppIcon
                    || signed.Manifest.LaunchAfterInstall != manifest.LaunchAfterInstall
                    || !CatalogsMatch(signed.Manifest.InstallerCatalogs, manifest.InstallerCatalogs)
                    || !(signed.Manifest.Services ?? []).SequenceEqual(manifest.Services ?? [])
                    || !(signed.Manifest.Shortcuts ?? []).SequenceEqual(manifest.Shortcuts ?? [])
                    || !(signed.Manifest.Registry ?? []).SequenceEqual(manifest.Registry ?? [])
                    || !(signed.Manifest.EnvironmentVariables ?? []).SequenceEqual(manifest.EnvironmentVariables ?? [])
                    || !ActionsMatch(signed.Manifest.Actions, manifest.Actions)
                    || signed.Manifest.SelectedComponents is not null)
                    throw new InvalidDataException("The installer manifest changed during signing.");
                signedChecksum = signed.Sha256;
            }
            var artifacts = new List<string> { installer };
            if (project.PortableZip)
            {
                using var inputZip = ZipFile.OpenRead(payload);
                using var portableZip = ZipFile.Open(Path.Combine(staging, portable), ZipArchiveMode.Create);
                foreach (var file in inputZip.Entries.Where(entry => entry.FullName.StartsWith("files/", StringComparison.Ordinal)))
                {
                    using var input = file.Open();
                    using var output = CreateEntry(portableZip, file.FullName[6..], compression).Open();
                    input.CopyTo(output);
                }
                artifacts.Add(portable);
            }
            File.Delete(payload);
            string checksums = "SHA256SUMS.txt";
            BuildArtifact Describe(string name)
            {
                using var stream = File.OpenRead(Path.Combine(staging, name));
                if (name == installer && signedChecksum is not null)
                    return new(Path.Combine(outputPath, name), stream.Length, signedChecksum);
                return new(Path.Combine(outputPath, name), stream.Length, Convert.ToHexStringLower(SHA256.HashData(stream)));
            }
            var details = artifacts.Select(Describe).ToArray();
            File.WriteAllLines(Path.Combine(staging, checksums), details.Select(item => $"{item.Sha256} *{Path.GetFileName(item.Path)}"));
            var checksumArtifact = Describe(checksums);
            Directory.Move(staging, outputPath);
            return [.. details, checksumArtifact];
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static bool CatalogsMatch(InstallerCatalog[]? left, InstallerCatalog[]? right) =>
        (left?.Length ?? 0) == (right?.Length ?? 0) && (left ?? []).Zip(right ?? []).All(pair =>
            pair.First.Language == pair.Second.Language && pair.First.Messages.SequenceEqual(pair.Second.Messages));

    private static bool ActionsMatch(InstallAction[]? left, InstallAction[]? right) =>
        (left ?? []).Length == (right ?? []).Length
        && (left ?? []).Zip(right ?? []).All(pair =>
            (pair.First with { Arguments = null }) == (pair.Second with { Arguments = null })
            && (pair.First.Arguments ?? []).SequenceEqual(pair.Second.Arguments ?? []));

    private static PayloadFile[] WriteFiles(ZipArchive zip, PlannedFile[] plan, string prefix, CompressionLevel compression)
    {
        var result = new List<PayloadFile>(plan.Length);
        var buffer = new byte[128 * 1024];
        foreach (var file in plan)
        {
            Paths.NoLinks(file.Source);
            using var input = File.OpenRead(file.Source);
            using var entry = CreateEntry(zip, prefix + file.Destination, compression).Open();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int count;
            long length = 0;
            while ((count = input.Read(buffer)) != 0)
            {
                entry.Write(buffer, 0, count);
                hash.AppendData(buffer, 0, count);
                length += count;
            }
            result.Add(new PayloadFile(file.Destination, length, Convert.ToHexStringLower(hash.GetHashAndReset()), file.Component));
        }
        return result.ToArray();
    }

    private static ZipArchiveEntry CreateEntry(ZipArchive zip, string name, CompressionLevel compression = CompressionLevel.Optimal)
    {
        var entry = zip.CreateEntry(name, compression);
        entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return entry;
    }
}
