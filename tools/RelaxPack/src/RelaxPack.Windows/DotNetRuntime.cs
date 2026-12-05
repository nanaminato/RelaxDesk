using System.Runtime.InteropServices;
using System.Reflection.PortableExecutable;
using Microsoft.Win32;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public static class DotNetRuntime
{
    public static IEnumerable<RuntimeRequirement> FindMissing(IEnumerable<RuntimeRequirement>? requirements, bool useEnvironment = false)
        => FindMissing(requirements, useEnvironment, GetRegisteredRoot, GetStandardRoot);

    internal static IEnumerable<RuntimeRequirement> FindMissing(IEnumerable<RuntimeRequirement>? requirements,
        bool useEnvironment, Func<string, string?> registeredRoot, Func<string, string?> standardRoot)
    {
        foreach (var requirement in requirements ?? [])
        {
            string? fallback = standardRoot(requirement.Architecture);
            string? root = fallback is null ? null
                : (useEnvironment ? GetEnvironmentRoot(requirement.Architecture) : null)
                    ?? registeredRoot(requirement.Architecture) ?? fallback;
            if (root is null || !IsInstalled(root, requirement))
                yield return requirement;
        }
    }

    private static string? GetRegisteredRoot(string architecture)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            // The apphost uses the 32-bit registry view for every target architecture.
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var key = hive.OpenSubKey($@"SOFTWARE\dotnet\Setup\InstalledVersions\{architecture}");
            if (key?.GetValue("InstallLocation", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string path
                && Path.IsPathFullyQualified(path) && key.GetValueKind("InstallLocation") == RegistryValueKind.String)
                return path;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // A failed registry read leaves the default apphost location eligible.
        }
        return null;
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
        string fxr = Path.Combine(root, "host", "fxr");
        return Directory.Exists(fxr)
            && Directory.EnumerateDirectories(fxr).Any(directory =>
                HasMachine(Path.Combine(directory, "hostfxr.dll"), RuntimeMachine(architecture)));
    }

    private static Machine RuntimeMachine(string architecture) => architecture switch
    {
        "x86" => Machine.I386,
        "x64" => Machine.Amd64,
        "arm64" => Machine.Arm64,
        _ => Machine.Unknown
    };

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
        try
        {
            string shared = Path.Combine(root, "shared", requirement.Framework);
            if (!Directory.Exists(shared) || !HasMatchingHost(root, requirement.Architecture))
                return false;
            Version? preferred = null;
            string? selected = null;
            bool latest = requirement.RollForward is "LatestMinor" or "LatestMajor";
            foreach (string directory in Directory.EnumerateDirectories(shared))
            {
                if (Version.TryParse(Path.GetFileName(directory), out var version)
                    && requirement.Accepts(version)
                    && File.Exists(Path.Combine(directory, requirement.Framework + ".deps.json"))
                    && (preferred is null || IsPreferred(version, preferred, latest)))
                {
                    preferred = version;
                    selected = directory;
                }
            }
            return selected is not null && HasFrameworkFiles(selected, requirement);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The selected runtime root may disappear or become inaccessible during detection.
        }
        return false;
    }

    private static bool IsPreferred(Version candidate, Version current, bool latest)
    {
        if (latest || (candidate.Major == current.Major && candidate.Minor == current.Minor))
            return candidate > current;
        return candidate < current;
    }

    private static bool HasFrameworkFiles(string directory, RuntimeRequirement requirement)
    {
        string sentinel = requirement.Framework switch
        {
            "Microsoft.NETCore.App" => "System.Private.CoreLib.dll",
            "Microsoft.WindowsDesktop.App" => "WindowsBase.dll",
            "Microsoft.AspNetCore.App" => "Microsoft.AspNetCore.dll",
            _ => throw new InvalidDataException("Unknown .NET shared framework.")
        };
        using var library = File.OpenRead(Path.Combine(directory, sentinel));
        using var image = new PEReader(library);
        try
        {
            if (image.PEHeaders.CorHeader is null)
                return false;
        }
        catch (BadImageFormatException) { return false; }
        if (requirement.Framework != "Microsoft.NETCore.App")
            return true;
        var machine = RuntimeMachine(requirement.Architecture);
        return HasMachine(Path.Combine(directory, "coreclr.dll"), machine)
            && HasMachine(Path.Combine(directory, "hostpolicy.dll"), machine);
    }
}
