using System.Runtime.InteropServices;
using System.Reflection.PortableExecutable;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public static class DotNetRuntime
{
    public static IEnumerable<RuntimeRequirement> FindMissing(IEnumerable<RuntimeRequirement>? requirements, bool useEnvironment = false)
    {
        foreach (var requirement in requirements ?? [])
        {
            string? root = GetStandardRoot(requirement.Architecture);
            if (root is not null && useEnvironment && GetEnvironmentRoot(requirement.Architecture) is { } customRoot)
            {
                if (!HasMatchingHost(customRoot, requirement.Architecture) || !IsInstalled(customRoot, requirement))
                    yield return requirement;
            }
            else if (root is null || !IsInstalled(root, requirement))
                yield return requirement;
        }
    }

    private static string? GetEnvironmentRoot(string architecture)
    {
        string[] names = architecture == "x86" && Environment.Is64BitOperatingSystem
            ? ["DOTNET_ROOT_X86", "DOTNET_ROOT(x86)", "DOTNET_ROOT"]
            : [$"DOTNET_ROOT_{architecture.ToUpperInvariant()}", "DOTNET_ROOT"];
        foreach (string variable in names)
        {
            string? path = Environment.GetEnvironmentVariable(variable);
            if (path is not null && Path.IsPathFullyQualified(path) && Directory.Exists(path))
                return path;
        }
        return null;
    }

    private static bool HasMatchingHost(string root, string architecture)
    {
        var machine = architecture switch
        {
            "x86" => Machine.I386,
            "x64" => Machine.Amd64,
            "arm64" => Machine.Arm64,
            _ => Machine.Unknown
        };
        string fxr = Path.Combine(root, "host", "fxr");
        return HasMachine(Path.Combine(root, "dotnet.exe"), machine) && Directory.Exists(fxr)
            && Directory.EnumerateDirectories(fxr).Any(directory => HasMachine(Path.Combine(directory, "hostfxr.dll"), machine));
    }

    private static bool HasMachine(string path, Machine machine)
    {
        try
        {
            using var executable = File.OpenRead(path);
            using var reader = new PEReader(executable);
            return reader.PEHeaders.CoffHeader.Machine == machine;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }

    private static string? GetStandardRoot(string architecture)
    {
        var machine = RuntimeInformation.OSArchitecture;
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (architecture == "x86")
            programFiles = Environment.GetFolderPath(machine == Architecture.X86
                ? Environment.SpecialFolder.ProgramFiles : Environment.SpecialFolder.ProgramFilesX86);
        else if (architecture == "arm64" ? machine != Architecture.Arm64 : machine is not (Architecture.Arm64 or Architecture.X64))
            return null;
        if (string.IsNullOrEmpty(programFiles))
            return null;
        string root = Path.Combine(programFiles, "dotnet");
        return machine == Architecture.Arm64 && architecture == "x64" ? Path.Combine(root, "x64") : root;
    }

    private static bool IsInstalled(string root, RuntimeRequirement requirement)
    {
        string shared = Path.Combine(root, "shared", requirement.Framework);
        if (!File.Exists(Path.Combine(root, "dotnet.exe")) || !Directory.Exists(shared))
            return false;
        foreach (string directory in Directory.EnumerateDirectories(shared))
            if (Version.TryParse(Path.GetFileName(directory), out var version)
                && requirement.Accepts(version)
                && File.Exists(Path.Combine(directory, requirement.Framework + ".deps.json")))
                return true;
        return false;
    }
}
