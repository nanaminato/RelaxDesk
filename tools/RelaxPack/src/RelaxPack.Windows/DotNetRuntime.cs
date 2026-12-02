using System.Runtime.InteropServices;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public static class DotNetRuntime
{
    public static void Check(IEnumerable<RuntimeRequirement>? requirements)
    {
        foreach (var requirement in requirements ?? [])
        {
            string? root = GetStandardRoot(requirement.Architecture);
            if (root is null || !IsInstalled(root, requirement))
                throw new InvalidDataException(
                    $"Install {requirement.Framework} {requirement.MinimumVersion} or a newer patch in the same release ({requirement.Architecture}), then retry. https://dotnet.microsoft.com/download/dotnet");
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
        var required = Version.Parse(requirement.MinimumVersion);
        foreach (string directory in Directory.EnumerateDirectories(shared))
            if (Version.TryParse(Path.GetFileName(directory), out var version)
                && version.Major == required.Major && version.Minor == required.Minor && version.Build >= required.Build
                && version.Revision == -1
                && File.Exists(Path.Combine(directory, requirement.Framework + ".deps.json")))
                return true;
        return false;
    }
}
