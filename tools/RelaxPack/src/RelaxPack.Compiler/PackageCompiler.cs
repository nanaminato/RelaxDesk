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
        Bundle.ReadFiles(archive, manifest.Format, manifest.Files, (file, contents) =>
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long remaining = file.Bytes;
            while (remaining > 0)
            {
                int count = Bundle.ReadPayload(contents, buffer.AsSpan(0, (int)Math.Min(remaining, buffer.Length)));
                if (count == 0)
                    break;
                hash.AppendData(buffer, 0, count);
                remaining -= count;
            }
            if (remaining != 0
                || !Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Payload verification failed: {file.Path}");
        }, (_, _) => { }); // Each reused file has the length and digest of its verified owner.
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
        {
            var driver = drivers[index];
            int separator = driver.Inf.LastIndexOf('/');
            if (separator < 0)
                throw ProjectValidation.Error($"$.drivers[{index}].inf", "Place each driver package in a dedicated payload subdirectory.");
            string directory = driver.Inf[..(separator + 1)];
            var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, field) in driver.PayloadPaths(index))
            {
                if (!files.TryGetValue(path, out var driverFile)
                    || !string.Equals(driverFile.Component, driver.Component, StringComparison.OrdinalIgnoreCase))
                    throw ProjectValidation.Error(field, $"Driver file must be mapped to the same component as its declaration: {path}.");
                expected.Add(path);
            }
            string? extra = files.Keys.FirstOrDefault(path =>
                path.StartsWith(directory, StringComparison.OrdinalIgnoreCase) && !expected.Contains(path));
            if (extra is not null)
                throw ProjectValidation.Error($"$.drivers[{index}].inf", $"Move the undeclared file out of the driver directory: {extra}.");
        }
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
            var required = driverDeviceDeployment ? new Version(0, 1, 8)
                : driverStoreDeployment ? new Version(0, 1, 7) : new Version(0, 1, 3);
            if (version.ProductName != "RelaxPack.Bootstrapper" ||
                new Version(version.FileMajorPart, version.FileMinorPart, version.FileBuildPart) < required)
                throw ProjectValidation.Error("$.drivers", $"A driver package requires RelaxPack Bootstrapper {required} or later.");
            if (driverStoreDeployment && project.Drivers!.Any(driver => driver.Mode != "store") != driverDeviceDeployment)
                throw ProjectValidation.Error("$.drivers", "Choose store deployment for store drivers or device deployment for PnP and ROOT drivers.");
            if (project.PortableZip)
                throw ProjectValidation.Error("$.portableZip", "Driver packages require Setup and cannot be published as a portable ZIP.");
            if (driverValidationOnly && project.RegisterInstalledApp)
                throw ProjectValidation.Error("$.registerInstalledApp", "A driver validation package cannot register an installed application.");
            using var image = File.OpenRead(enginePath);
            Bundle.GetPayloadEnd(image, out Machine machine);
            string? architecture = machine switch { Machine.Amd64 => "x64", Machine.Arm64 => "arm64", _ => null };
            if (project.Drivers!.Any(driver => driver.Architecture != architecture))
                throw ProjectValidation.Error("$.drivers", "Each driver must match the bootstrapper architecture.");
        }
        int format = project.Compression switch
        {
            "solidBrotliDedup" => Bundle.DeduplicatedSolidFormat,
            "solidBrotli" => Bundle.SolidFormat,
            _ => 1
        };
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
            if (format == Bundle.DeduplicatedSolidFormat)
                requiredEngine = (Type: "Deduplicated solid Brotli", Version: new Version(0, 1, 10));
            else if (format == Bundle.SolidFormat)
                requiredEngine = (Type: "Solid Brotli", Version: new Version(0, 1, 9));
            if (requiredEngine.Version is { } minimumVersion)
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(setupPath);
                var version = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
                if (info.ProductName != "RelaxPack.Bootstrapper" || version < minimumVersion)
                    throw ProjectValidation.Error(format == 1 ? "$.registry" : "$.compression", $"{requiredEngine.Type} requires RelaxPack Bootstrapper {minimumVersion} or later. Publish a current engine and retry the build.");
            }
            string payload = Path.Combine(staging, "payload.tmp");
            Manifest manifest;
            using (var zip = ZipFile.Open(payload, ZipArchiveMode.Create))
            {
                using var dedupPortable = project.PortableZip && format == Bundle.DeduplicatedSolidFormat
                    ? ZipFile.Open(Path.Combine(staging, portable), ZipArchiveMode.Create)
                    : null;
                manifest = new Manifest(format, project.Product,
                    WriteFiles(zip, plan, compression, format, dedupPortable), project.RuntimeRequirements,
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
                var expectedManifest = JsonSerializer.SerializeToUtf8Bytes(manifest, PackJson.Default.Manifest);
                var signedManifest = JsonSerializer.SerializeToUtf8Bytes(signed.Manifest, PackJson.Default.Manifest);
                if (!expectedManifest.AsSpan().SequenceEqual(signedManifest))
                    throw new InvalidDataException("The installer manifest changed during signing.");
                signedChecksum = signed.Sha256;
            }
            var artifacts = new List<string> { installer };
            if (project.PortableZip && format != Bundle.DeduplicatedSolidFormat)
            {
                using var inputZip = ZipFile.OpenRead(payload);
                using var portableZip = ZipFile.Open(Path.Combine(staging, portable), ZipArchiveMode.Create);
                var buffer = new byte[128 * 1024];
                Bundle.ReadFiles(inputZip, manifest.Format, manifest.Files, (file, input) =>
                {
                    using var output = CreateEntry(portableZip, file.Path, compression).Open();
                    long remaining = file.Bytes;
                    while (remaining > 0)
                    {
                        int count = Bundle.ReadPayload(input, buffer.AsSpan(0, (int)Math.Min(remaining, buffer.Length)));
                        if (count == 0)
                            throw new InvalidDataException("Package entry was shorter than its manifest.");
                        output.Write(buffer, 0, count);
                        remaining -= count;
                    }
                }, (_, _) => throw new InvalidDataException("Unexpected deduplicated portable payload."));
            }
            if (project.PortableZip)
                artifacts.Add(portable);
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

    private static PayloadFile[] WriteFiles(ZipArchive zip, PlannedFile[] plan, CompressionLevel compression,
        int format, ZipArchive? dedupPortable)
    {
        var result = new List<PayloadFile>(plan.Length);
        var buffer = new byte[128 * 1024];
        if (format is Bundle.SolidFormat or Bundle.DeduplicatedSolidFormat)
        {
            foreach (var group in plan.GroupBy(file => Bundle.SolidEntryName(file.Component), StringComparer.Ordinal))
            {
                using var entry = CreateEntry(zip, group.Key, CompressionLevel.NoCompression).Open();
                using var encoder = new BrotliStream(entry, new BrotliCompressionOptions { Quality = 5 });
                if (format == Bundle.DeduplicatedSolidFormat)
                    WriteDeduplicatedGroup(group, encoder, dedupPortable, result, buffer);
                else
                    foreach (var file in group)
                        WriteFile(file, encoder);
            }
        }
        else
        {
            foreach (var file in plan)
            {
                using var entry = CreateEntry(zip, "files/" + file.Destination, compression).Open();
                WriteFile(file, entry);
            }
        }
        return result.ToArray();

        void WriteFile(PlannedFile file, Stream entry)
        {
            Paths.NoLinks(file.Source);
            using var input = File.OpenRead(file.Source);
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
    }

    private static void WriteDeduplicatedGroup(IEnumerable<PlannedFile> group, Stream encoder, ZipArchive? portable,
        List<PayloadFile> result, byte[] buffer)
    {
        var owners = new Dictionary<(long, string), string>();
        byte[] comparison = new byte[buffer.Length];
        foreach (var file in group)
        {
            Paths.NoLinks(file.Source);
            using var input = File.OpenRead(file.Source);
            var item = new PayloadFile(file.Destination, input.Length,
                Convert.ToHexStringLower(SHA256.HashData(input)), file.Component);
            input.Position = 0;
            var key = Bundle.ContentKey(item);
            bool unique = owners.TryAdd(key, file.Source);
            using var portableEntry = portable is not null ? CreateEntry(portable, item.Path).Open() : null;
            if (!unique)
            {
                string ownerPath = owners[key];
                Paths.NoLinks(ownerPath);
                using var owner = File.OpenRead(ownerPath);
                long remaining = item.Bytes;
                while (remaining > 0)
                {
                    int count = (int)Math.Min(remaining, buffer.Length);
                    input.ReadExactly(buffer.AsSpan(0, count));
                    owner.ReadExactly(comparison.AsSpan(0, count));
                    if (!buffer.AsSpan(0, count).SequenceEqual(comparison.AsSpan(0, count)))
                        throw new InvalidDataException($"Duplicate payload content changed: {item.Path}");
                    portableEntry?.Write(buffer, 0, count);
                    remaining -= count;
                }
                if (owner.ReadByte() != -1 || input.ReadByte() != -1)
                    throw new InvalidDataException($"Duplicate payload length changed: {item.Path}");
            }
            else
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long remaining = item.Bytes;
                while (remaining > 0)
                {
                    int count = (int)Math.Min(remaining, buffer.Length);
                    input.ReadExactly(buffer.AsSpan(0, count));
                    encoder.Write(buffer, 0, count);
                    portableEntry?.Write(buffer, 0, count);
                    hash.AppendData(buffer, 0, count);
                    remaining -= count;
                }
                if (input.ReadByte() != -1 || Convert.ToHexStringLower(hash.GetHashAndReset()) != item.Sha256)
                    throw new InvalidDataException($"Payload changed during compression: {item.Path}");
            }
            result.Add(item);
        }
    }

    private static ZipArchiveEntry CreateEntry(ZipArchive zip, string name, CompressionLevel compression = CompressionLevel.Optimal)
    {
        var entry = zip.CreateEntry(name, compression);
        entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return entry;
    }
}
