using System.Text.Json;
using RelaxPack.Compiler;
using RelaxPack.Core;
using RelaxPack.DotNet;
using RelaxPack.Localization;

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
            Console.Write(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "relaxpack.schema.json")));
            return 0;
        case "init" when args.Length is 3 or 7:
        {
            string path = Path.GetFullPath(args[1]);
            string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[2]));
            if (!Directory.Exists(directory))
                return MissingSourceDirectory();
            string name = Path.GetFileName(directory);
            if (name.Length == 0) name = "Application";
            var product = args.Length == 7 ? new Product(args[3], args[4], args[5], args[6])
                : new Product(Paths.IsProductId(name) ? name : "Example.Product", name, "1.0", "Unspecified");
            var project = new Project(1, product, [Source.FromDirectory(directory, path)]);
            project.Validate();
            using var output = new FileStream(path, FileMode.CreateNew);
            JsonSerializer.Serialize(output, project, PackJson.Default.Project);
            return Report(new("OK", catalog["created"], [path]));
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
        case "inspect" when args is [_, "--runtime-requirements", _]:
            if (!File.Exists(args[2]))
                throw new FileNotFoundException("Windows apphost was not found.", args[2]);
            Console.WriteLine(JsonSerializer.Serialize(DotNetProject.InspectRuntimeRequirements(args[2]),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
            return 0;
        case "inspect" when args is [_, "--trusted", _]:
            Console.WriteLine(JsonSerializer.Serialize(await DotNetProject.InspectAsync(args[2]),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
            return 0;
        case "init-dotnet" when args is [_, "--trusted", _, _, _] or [_, "--trusted", _, _, _, "--project", _]:
        {
            string path = Path.GetFullPath(args[2]);
            string input = Path.GetFullPath(args[3]);
            string published = Path.GetFullPath(args[4]);
            if (!Directory.Exists(published))
                return MissingSourceDirectory();
            var projects = await DotNetProject.InspectAsync(input);
            ProjectInfo selected;
            if (args.Length == 7)
            {
                string selection = Path.GetFullPath(args[6], Path.GetDirectoryName(input)!);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                var matches = projects.Where(project => project.Path.Equals(selection, comparison)).ToArray();
                if (matches.Length != 1)
                    return Report(new("USAGE", catalog["cliProjectNotFound"]), 2);
                selected = matches[0];
            }
            else
            {
                if (projects.Length != 1)
                    return Report(new("USAGE", catalog["cliOneProject"]), 2);
                selected = projects[0];
            }
            var project = DotNetProject.FromPublish(selected, path, published);
            using var output = new FileStream(path, FileMode.CreateNew);
            JsonSerializer.Serialize(output, project, PackJson.Default.Project);
            return Report(new("OK", catalog["created"], [path]));
        }
        case "publish" when args.Length >= 6 && args[1] == "--trusted":
        {
            var flags = args[6..].ToHashSet(StringComparer.Ordinal);
            if (flags.Any(flag => flag is not ("--self-contained" or "--single-file" or "--ready-to-run")))
                return Report(new("USAGE", catalog["cliPublishOption"]), 2);
            var options = new PublishOptions(args[4] == "-" ? null : args[4], args[5] == "-" ? null : args[5],
                flags.Contains("--self-contained"), flags.Contains("--single-file"), flags.Contains("--ready-to-run"));
            string log = await DotNetProject.PublishAsync(args[2], args[3], options);
            return Report(new("OK", log, [Path.GetFullPath(args[3])]));
        }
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
        case "compile" when args.Length == 4 || (args.Length is 8 or 10
            && args[4] == "--sign-tool" && args[6] == "--certificate" && (args.Length == 8 || args[8] == "--timestamp")):
        {
            var signing = args.Length == 4 ? null : new AuthenticodeOptions(args[5], args[7], args.Length == 10 ? args[9] : null);
            var artifacts = PackageCompiler.CompileWithArtifacts(PackageCompiler.Load(args[1]), args[1], args[2], args[3], signing);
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
    string[] usage =
    [
        "init PROJECT DIRECTORY [ID NAME VERSION PUBLISHER]",
        "init-dotnet --trusted PROJECT INPUT PUBLISHED [--project PATH]",
        "inspect --package SETUP [--sha256 HEX]",
        "inspect --trusted PATH",
        "inspect --runtime-requirements EXE",
        "validate PROJECT",
        "plan PROJECT",
        "plan --deployment PROJECT [--components ID,ID]",
        "compile PROJECT ENGINE OUTPUT [--sign-tool PATH --certificate THUMBPRINT [--timestamp URL]]",
        "publish --trusted CSPROJ OUTPUT TFM|- RID|- [--self-contained] [--single-file] [--ready-to-run]",
        "schema",
        "version"
    ];
    var lines = command is null ? usage
        : usage.Where(line => line == command || line.StartsWith(command + " ", StringComparison.Ordinal)).ToArray();
    if (lines.Length == 0)
        return Report(new("USAGE", catalog["cliUsage"]), 2);
    Console.WriteLine(catalog["cliHelp"]);
    Console.WriteLine("relaxpack [--language TAG] [--language-file PATH] COMMAND");
    foreach (string line in lines)
        Console.WriteLine("  " + line);
    return 0;
}

static int Report(CommandResult result, int exitCode = 0)
{
    var writer = exitCode == 0 ? Console.Out : Console.Error;
    writer.WriteLine(JsonSerializer.Serialize(result, PackJson.Default.CommandResult));
    return exitCode;
}
