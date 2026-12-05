using System.Text.Json;
using RelaxPack.Compiler;
using RelaxPack.Core;
using RelaxPack.DotNet;
using RelaxPack.Localization;
using RelaxPack.Windows;

var catalog = new Catalog(Environment.GetEnvironmentVariable("RELAXPACK_LANGUAGE"));
try
{
    string? language = null;
    string? catalogPath = null;
    int index = 0;
    while (index < args.Length && args[index] is "--language" or "--language-file")
    {
        string option = args[index++];
        if (index == args.Length || args[index].StartsWith("--", StringComparison.Ordinal)
            || (option == "--language" ? language is not null : catalogPath is not null))
            return Report(new("USAGE", catalog["cliLanguageOption"]), 2);
        if (option == "--language")
            language = args[index++];
        else
            catalogPath = args[index++];
    }
    if (index != 0)
    {
        args = args[index..];
        catalog = new Catalog(language ?? Environment.GetEnvironmentVariable("RELAXPACK_LANGUAGE"));
        if (catalogPath is not null)
        {
            try { catalog = new Catalog(catalog.DefaultLanguage, catalogPath); }
            catch (Exception error) when (error is JsonException or IOException or InvalidDataException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                return Report(new("INVALID_LANGUAGE_FILE", $"{catalog["cliLanguageFile"]} {error.Message}"), 4);
            }
        }
    }
    string command = args.FirstOrDefault() ?? "help";
    if (args is ["help", var topic])
        return WriteHelp(topic);
    if (args is [var topicCommand, "--help"])
        return WriteHelp(topicCommand);
    switch (command)
    {
        case "help" or "--help" or "-h" when args.Length <= 1:
            return WriteHelp(null);
        case "version" when args.Length == 1:
            return Report(new("OK", "0.1.0"));
        case "schema" when args.Length == 1:
        {
            using var stream = typeof(Program).Assembly.GetManifestResourceStream("relaxpack.schema.json")
                ?? throw new InvalidOperationException("The embedded RelaxPack schema is missing.");
            using var reader = new StreamReader(stream);
            Console.Write(reader.ReadToEnd());
            return 0;
        }
        case "init" when args.Length is 3 or 7 || (args.Length is 5 or 9 && args[^2] == "--entry"):
        {
            string path = Path.GetFullPath(args[1]);
            string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[2]));
            if (!Directory.Exists(directory))
                return MissingSourceDirectory();
            string name = Path.GetFileName(directory);
            if (name.Length == 0) name = "Application";
            var product = args.Length is 7 or 9 ? new Product(args[3], args[4], args[5], args[6])
                : new Product(Paths.IsProductId(name) ? name : "Example.Product", name, "1.0", "Unspecified");
            RuntimeRequirement[]? requirements = null;
            CommandWarning[]? warnings = null;
            if (args.Length is 5 or 9)
            {
                string entry = args[^1].Replace('\\', '/');
                Paths.ValidatePayloadPath(entry);
                string executable = Path.Combine(directory, entry);
                Paths.NoLinks(executable);
                if (!File.Exists(executable))
                    return Report(new("ENTRY_NOT_FOUND", $"""{catalog["cliEntryNotFound"]} {executable}"""), 4);
                var inspection = DotNetArtifacts.InspectDeployment(executable);
                if (inspection.RuntimeRequirements is { Length: > 0 } inferred)
                    requirements = inferred;
                if (inspection.Diagnostic is { } diagnostic)
                    warnings = [new(diagnostic, entry)];
            }
            var project = new Project(1, product, [Source.FromDirectory(directory, path)], RuntimeRequirements: requirements);
            project.Validate();
            using var output = new FileStream(path, FileMode.CreateNew);
            JsonSerializer.Serialize(output, project, PackJson.Default.Project);
            return Report(new("OK", catalog["created"], [path], Warnings: warnings));
        }
        case "inspect" when args is [_, "--package", _] or [_, "--package", _, "--sha256", _]:
        {
            string? expected = args.Length == 5 ? args[4] : null;
            if (expected is not null && (expected.Length != 64 || !expected.All(Uri.IsHexDigit)))
                return Report(new("USAGE", catalog["cliInvalidPackageDigest"]), 2);
            Console.WriteLine(JsonSerializer.Serialize(PackageCompiler.Inspect(args[2], expected),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
            return 0;
        }
        case "inspect" when args is [_, "--driver-installation" or "--driver-device" or "--driver-hardware", _]:
            try
            {
                object? observation = args[1] switch
                {
                    "--driver-installation" => Installer.InspectMachineDrivers(args[2]),
                    "--driver-device" => WindowsDriverDeviceQuery.Inspect(args[2]),
                    _ => WindowsDriverDeviceQuery.Find(args[2])
                };
                Console.WriteLine(JsonSerializer.Serialize(observation,
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
                return 0;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or NotSupportedException
                or UnauthorizedAccessException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
            {
                if (args[1] == "--driver-installation")
                    return Report(new("DRIVER_INSTALLATION_INSPECTION_FAILED", catalog["cliDriverInstallationFailed"]), 4);
                return Report(new("DRIVER_DEVICE_INSPECTION_FAILED", catalog["cliDriverDeviceFailed"]), 4);
            }
        case "inspect" when args is [_, "--driver-inf", _]:
        case "inspect" when args is [_, "--driver-package" or "--driver-store", _, "x64" or "arm64", _, ..]:
        case "inspect" when args is [_, "--driver-root-package", _, "x64" or "arm64", _, _, ..]:
            try
            {
                object result;
                if (args[1] == "--driver-inf")
                    result = WindowsDriverStore.InspectInf(args[2]);
                else
                {
                    bool root = args[1] == "--driver-root-package";
                    var package = WindowsDriverStore.InspectPackage(args[2], args[3],
                        root ? args[5..] : args[4..], rootHardwareId: root ? args[4] : null);
                    if (args[1] == "--driver-store")
                    {
                        var identity = NativeDriverStore.Identify(package);
                        var entry = new NativeDriverStore().Find(identity);
                        result = new { identity, publishedInf = entry?.PublishedInf };
                    }
                    else
                        result = package;
                }
                Console.WriteLine(JsonSerializer.Serialize(result,
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
                return 0;
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidDataException
                or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                string detail = error is System.ComponentModel.Win32Exception windows
                    ? $" (0x{unchecked((uint)windows.NativeErrorCode):X8})" : "";
                return args[1] switch
                {
                    "--driver-inf" => Report(new("DRIVER_INF_INVALID", catalog["cliDriverInfInvalid"] + detail), 4),
                    "--driver-store" => Report(new("DRIVER_STORE_INSPECTION_FAILED", catalog["cliDriverStoreFailed"] + detail), 4),
                    _ => Report(new("DRIVER_PACKAGE_INVALID", catalog["cliDriverPackageInvalid"] + detail), 4)
                };
            }
        case "inspect" when args is [_, "--deployment", _]:
            Console.WriteLine(JsonSerializer.Serialize(DotNetArtifacts.InspectDeployment(args[2]),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
            return 0;
        case "inspect" when args is [_, "--runtime-requirements", _]:
            if (!File.Exists(args[2]))
                throw new FileNotFoundException("Windows apphost was not found.", args[2]);
            Console.WriteLine(JsonSerializer.Serialize(DotNetArtifacts.InspectRuntimeRequirements(args[2]),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
            return 0;
        case "publish" or "init-dotnet":
        case "inspect" when args is [_, "--trusted", ..]:
            return Report(new("USAGE", "Build the application separately. Use init PROJECT DIRECTORY [--entry EXE] to package its output."), 2);
        case "capabilities" when args.Length == 1:
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                contractVersion = 1,
                projectSchemaVersion = 1,
                commands = Usage(),
                bundledBootstrapperDiscovery = true
            }));
            return 0;
        case "validate" when args.Length == 2:
            PackageCompiler.Plan(PackageCompiler.Load(args[1]), args[1]);
            return Report(new("OK", catalog["ready"]));
        case "plan" when args is [_, "--deployment", _] or [_, "--deployment", _, "--components", _]:
        {
            string[]? components = args.Length == 3 ? null : args[4] == "" ? [] : args[4].Split(',', StringSplitOptions.TrimEntries);
            var plan = DeploymentPlan.Create(PackageCompiler.Load(args[2]), args[2], components);
            Console.WriteLine(JsonSerializer.Serialize(plan,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
            return 0;
        }
        case "plan" when args.Length == 2:
            Console.WriteLine(JsonSerializer.Serialize(PackageCompiler.Plan(PackageCompiler.Load(args[1]), args[1]),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
            return 0;
        case "compile" when args.Length >= 3:
        {
            bool explicitEngine = args.Length >= 4 && !args[3].StartsWith("--", StringComparison.Ordinal);
            int optionIndex = explicitEngine ? 4 : 3;
            string[] options = args[optionIndex..];
            static bool IsDriverOption(string option) =>
                option is "--driver-validation-only" or "--driver-store-deployment" or "--driver-device-deployment";
            string? driverOption = null;
            if (options.Length != 0 && IsDriverOption(options[0]))
            {
                driverOption = options[0];
                options = options[1..];
            }
            else if (options.Length != 0 && IsDriverOption(options[^1]))
            {
                driverOption = options[^1];
                options = options[..^1];
            }
            AuthenticodeOptions? signing = null;
            if (options is ["--sign-tool", var tool, "--certificate", var certificate, ..]
                && (options.Length == 4 || options is [_, _, _, _, "--timestamp", _]))
                signing = new(tool, certificate, options.Length == 6 ? options[5] : null);
            else if (options.Length != 0)
                return Report(new("USAGE", catalog["cliUsage"]), 2);

            string? engine = explicitEngine ? args[2] : FindBundledEngine();
            if (engine is null)
                return Report(new("ENGINE_NOT_FOUND", "Install the complete RelaxPack bundle or supply ENGINE explicitly."), 4);
            var artifacts = PackageCompiler.CompileWithArtifacts(PackageCompiler.Load(args[1]), args[1], engine, args[optionIndex - 1],
                signing, driverOption == "--driver-validation-only", driverOption == "--driver-store-deployment",
                driverOption == "--driver-device-deployment");
            return Report(new("OK", catalog["built"], artifacts.Select(artifact => artifact.Path).ToArray(), artifacts));
        }
        default:
            return Report(new("USAGE", catalog["cliUsage"]), 2);
    }
}
catch (JsonException error)
{
    var location = new JsonDiagnostic(error.Path, error.LineNumber + 1, error.BytePositionInLine + 1);
    return Report(new("INVALID_PROJECT", error.Message, Diagnostic: location), 3);
}
catch (InvalidDataException error)
{
    string? path = ProjectValidation.FieldPath(error);
    return Report(new("INVALID_PROJECT", error.Message, Diagnostic: path is null ? null : new(path, null, null)), 3);
}
catch (PackageDigestMismatchException error)
{
    return Report(new("PACKAGE_SHA256_MISMATCH", $"{catalog["cliPackageDigestMismatch"]} {error.Expected} / {error.Actual}"), 4);
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
{
    return Report(new("IO_ERROR", error.Message), 4);
}

int MissingSourceDirectory() =>
    Report(new("SOURCE_DIRECTORY_NOT_FOUND", catalog["cliSourceDirectoryNotFound"],
        Diagnostic: new("$.sources[0].directory", null, null)), 4);

int WriteHelp(string? command)
{
    string[] usage = Usage();
    var lines = command is null ? usage
        : usage.Where(line => line == command || line.StartsWith(command + " ", StringComparison.Ordinal)).ToArray();
    if (lines.Length == 0)
        return Report(new("USAGE", catalog["cliUsage"]), 2);
    Console.WriteLine(catalog["cliHelp"]);
    Console.WriteLine("relaxpack [--language TAG] [--language-file PATH] COMMAND");
    Console.WriteLine(catalog["cliHelpTopic"]);
    foreach (string line in lines)
        Console.WriteLine("  " + line);
    return 0;
}

static string? FindBundledEngine()
{
    const string file = "RelaxPack.Bootstrapper.exe";
    string directory = AppContext.BaseDirectory;
    return new[]
    {
        Path.Combine(directory, file),
        Path.GetFullPath(Path.Combine(directory, "..", "engine", file))
    }.FirstOrDefault(File.Exists);
}

static string[] Usage() =>
    [
        "init PROJECT DIRECTORY [ID NAME VERSION PUBLISHER] [--entry EXE]",
        "inspect --package SETUP [--sha256 HEX]",
        "inspect --runtime-requirements EXE",
        "inspect --deployment EXE",
        "inspect --driver-inf INF",
        "inspect --driver-device INSTANCE_ID",
        "inspect --driver-installation PRODUCT_ID",
        "inspect --driver-hardware HARDWARE_ID",
        "inspect --driver-package INF x64|arm64 MEMBER [MEMBER ...]",
        "inspect --driver-root-package INF x64|arm64 HARDWARE_ID MEMBER [MEMBER ...]",
        "inspect --driver-store INF x64|arm64 MEMBER [MEMBER ...]",
        "validate PROJECT",
        "plan PROJECT",
        "plan --deployment PROJECT [--components ID,ID]",
        "compile PROJECT [ENGINE] OUTPUT [--sign-tool PATH --certificate THUMBPRINT [--timestamp URL]]",
        "compile PROJECT [ENGINE] OUTPUT --driver-validation-only [--sign-tool EXE --certificate THUMBPRINT [--timestamp URL]]",
        "compile PROJECT [ENGINE] OUTPUT --driver-store-deployment [--sign-tool EXE --certificate THUMBPRINT [--timestamp URL]]",
        "compile PROJECT [ENGINE] OUTPUT --driver-device-deployment [--sign-tool EXE --certificate THUMBPRINT [--timestamp URL]]",
        "capabilities",
        "schema",
        "version"
    ];

static int Report(CommandResult result, int exitCode = 0)
{
    var writer = exitCode == 0 ? Console.Out : Console.Error;
    writer.WriteLine(JsonSerializer.Serialize(result, PackJson.Default.CommandResult));
    return exitCode;
}
