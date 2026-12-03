using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using RelaxPack.Core;

namespace RelaxPack.DotNet;

public sealed record ProjectInfo(string Path, string AssemblyName, string Product, string Version, string Company,
    string ApplicationIcon, string TargetFramework, string TargetFrameworks, string RuntimeIdentifier, string RuntimeIdentifiers);
public sealed record PublishOptions(string? Framework = null, string? Runtime = null, bool SelfContained = false,
    bool SingleFile = false, bool ReadyToRun = false);

public static class DotNetProject
{
    public static async Task<ProjectInfo[]> InspectAsync(string path)
    {
        path = Path.GetFullPath(path);
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".sln" or ".slnx")
        {
            string result = await ExecuteAsync(["sln", path, "list"], Path.GetDirectoryName(path)!);
            var projects = new List<ProjectInfo>();
            foreach (string line in result.Split('\n', StringSplitOptions.TrimEntries))
                if (line.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    projects.Add(await InspectProjectAsync(Path.GetFullPath(line, Path.GetDirectoryName(path)!)));
            if (projects.Count == 0)
                throw new InvalidDataException("The solution contains no C# projects.");
            return projects.ToArray();
        }

        return [await InspectProjectAsync(path)];
    }

    public static async Task<string> PublishAsync(string path, string output, PublishOptions options)
    {
        path = CheckProjectPath(path);
        output = Path.GetFullPath(output);
        Paths.NoLinks(output);
        if (Directory.Exists(output) || File.Exists(output))
            throw new IOException("Publish output already exists. Choose a new directory.");
        if ((options.SelfContained || options.SingleFile || options.ReadyToRun) && string.IsNullOrWhiteSpace(options.Runtime))
            throw new InvalidDataException("Select a runtime identifier for self-contained, single-file or ReadyToRun publishing.");
        var args = new List<string> { "publish", path, "-c", "Release", "-o", output,
            options.SelfContained ? "--self-contained" : "--no-self-contained",
            $"-p:PublishSingleFile={options.SingleFile}", $"-p:PublishReadyToRun={options.ReadyToRun}" };
        if (options.Framework is not null)
        {
            args.Add("-f");
            args.Add(options.Framework);
        }
        if (options.Runtime is not null)
        {
            args.Add("-r");
            args.Add(options.Runtime);
        }
        return await ExecuteAsync(args, Path.GetDirectoryName(path)!);
    }

    public static Project FromPublish(ProjectInfo info, string projectPath, string publishDirectory)
    {
        if (string.IsNullOrEmpty(info.AssemblyName) || info.AssemblyName.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new InvalidDataException("MSBuild returned an invalid assembly name.");
        publishDirectory = Path.GetFullPath(publishDirectory);
        Paths.NoLinks(publishDirectory);
        if (!Directory.Exists(publishDirectory))
            throw new DirectoryNotFoundException($"Published directory does not exist: {publishDirectory}");
        string? icon = null;
        if (!string.IsNullOrWhiteSpace(info.ApplicationIcon) && !string.IsNullOrWhiteSpace(info.Path))
        {
            string file = Path.GetFullPath(info.ApplicationIcon, Path.GetDirectoryName(Path.GetFullPath(info.Path))!);
            if (Path.GetExtension(file).Equals(".ico", StringComparison.OrdinalIgnoreCase) && File.Exists(file))
                icon = Path.GetRelativePath(Path.GetDirectoryName(Path.GetFullPath(projectPath))!, file);
        }
        string version = info.Version.Split('-', '+')[0];
        var project = new Project(1, new Product(info.AssemblyName, Display(info.Product, info.AssemblyName),
            version, Display(info.Company, info.AssemblyName)), [Source.FromDirectory(publishDirectory, projectPath)],
            RuntimeRequirements: InspectRuntimeRequirements(Path.Combine(publishDirectory, info.AssemblyName + ".exe")), Icon: icon);
        project.Validate();
        return project;
    }

    public static RuntimeRequirement[]? InspectRuntimeRequirements(string executable)
    {
        executable = Path.GetFullPath(executable);
        if (!Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select a Windows .exe apphost for runtime inspection.");
        string configPath = Path.ChangeExtension(executable, ".runtimeconfig.json");
        Paths.NoLinks(configPath);
        Paths.NoLinks(executable);
        if (!File.Exists(configPath) || !File.Exists(executable))
            return null;
        using var file = File.OpenRead(configPath);
        if (file.Length > 1024 * 1024)
            throw new InvalidDataException($"Runtime configuration exceeds 1 MiB: {configPath}");
        using var document = JsonDocument.Parse(file);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("runtimeOptions", out var options)
            || options.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Missing runtimeOptions object in {configPath}.");
        if (options.TryGetProperty("includedFrameworks", out _) || !TryReadRollForward(options, null, out string? globalPolicy))
            return null;

        using var appHostFile = File.OpenRead(executable);
        using var image = new PEReader(appHostFile);
        PEHeaders headers;
        try
        {
            headers = image.PEHeaders;
        }
        catch (BadImageFormatException error)
        {
            throw new InvalidDataException($"Invalid Windows apphost: {executable}", error);
        }
        if (headers.PEHeader is null || headers.CorHeader is not null)
            return null;
        string? architecture = headers.CoffHeader.Machine switch
        {
            Machine.Amd64 => "x64",
            Machine.I386 => "x86",
            Machine.Arm64 => "arm64",
            _ => null
        };
        if (architecture is null)
            return null;

        JsonElement[] frameworks;
        if (options.TryGetProperty("frameworks", out var plural))
        {
            if (plural.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"Invalid frameworks array in {configPath}.");
            frameworks = plural.EnumerateArray().ToArray();
        }
        else if (options.TryGetProperty("framework", out var singular))
            frameworks = [singular];
        else
            return null;

        var requirements = new List<RuntimeRequirement>();
        foreach (var framework in frameworks)
        {
            if (framework.ValueKind != JsonValueKind.Object
                || !framework.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                || !framework.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"Invalid framework declaration in {configPath}.");
            if (!TryReadRollForward(framework, globalPolicy, out string? policy)
                || name.GetString() is not ("Microsoft.NETCore.App" or "Microsoft.WindowsDesktop.App" or "Microsoft.AspNetCore.App")
                || version.GetString()!.Contains('-'))
                return null;
            requirements.Add(new RuntimeRequirement(name.GetString()!, version.GetString()!, architecture,
                ExactVersion: string.Equals(policy, "Disable", StringComparison.OrdinalIgnoreCase)));
        }
        return requirements.Count == 0 ? null : requirements.Distinct().ToArray();
    }

    private static bool TryReadRollForward(JsonElement options, string? inherited, out string? policy)
    {
        policy = inherited;
        if (options.TryGetProperty("applyPatches", out _) || options.TryGetProperty("rollForwardOnNoCandidateFx", out _))
            return false;
        if (!options.TryGetProperty("rollForward", out var configured))
            return true;
        if (configured.ValueKind != JsonValueKind.String)
            return false;
        policy = configured.GetString();
        return string.Equals(policy, "Disable", StringComparison.OrdinalIgnoreCase)
            || string.Equals(policy, "LatestPatch", StringComparison.OrdinalIgnoreCase);
    }

    private static string Display(string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static string CheckProjectPath(string path)
    {
        path = Path.GetFullPath(path);
        if (!Path.GetExtension(path).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select one .csproj for inspection or publishing.");
        return path;
    }

    private static async Task<ProjectInfo> InspectProjectAsync(string path)
    {
        path = CheckProjectPath(path);
        string output = await ExecuteAsync(["msbuild", path, "-nologo",
            "-getProperty:AssemblyName,Product,Version,Company,ApplicationIcon,TargetFramework,TargetFrameworks,RuntimeIdentifier,RuntimeIdentifiers"],
            Path.GetDirectoryName(path)!);
        using var document = JsonDocument.Parse(output);
        var properties = document.RootElement.GetProperty("Properties");
        string Get(string property) => properties.GetProperty(property).GetString() ?? "";
        return new ProjectInfo(path, Get("AssemblyName"), Get("Product"), Get("Version"), Get("Company"),
            Get("ApplicationIcon"), Get("TargetFramework"), Get("TargetFrameworks"), Get("RuntimeIdentifier"), Get("RuntimeIdentifiers"));
    }

    private static async Task<string> ExecuteAsync(IEnumerable<string> arguments, string directory)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Unable to start the .NET SDK.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string output = await stdout;
        string error = await stderr;
        if (process.ExitCode != 0)
            throw new IOException($"dotnet exited with {process.ExitCode}.{Environment.NewLine}{output}{error}");
        return output;
    }
}
