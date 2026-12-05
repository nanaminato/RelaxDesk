using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxPack.Compiler;
using RelaxPack.Core;

namespace RelaxPack.Studio;

internal static class StudioProjectFile
{
    public static (Project Project, string Hash) Load(string path)
    {
        using var input = File.OpenRead(path);
        var project = PackageCompiler.Load(input);
        input.Position = 0;
        return (project, Convert.ToHexString(SHA256.HashData(input)));
    }

    public static (Project Project, string Hash) Save(Project project, string projectPath, string destination,
        string? projectFileHash, Func<string, string, string> formatMessage)
    {
        string sourceDirectory = Path.GetDirectoryName(projectPath)!;
        string destinationDirectory = Path.GetDirectoryName(destination)!;
        var rebased = project.Sources.Select(source =>
        {
            string original = Path.GetFullPath(source.Directory, sourceDirectory);
            var mapping = Source.FromDirectory(original, destination);
            if (Path.IsPathRooted(mapping.Directory))
                throw new InvalidDataException(formatMessage("StudioSaveSameVolume", original));
            var exclusions = source.Exclude;
            if (mapping.Exclude is [var projectFile]
                && !(exclusions ?? []).Contains(projectFile, StringComparer.OrdinalIgnoreCase))
                exclusions = [.. exclusions ?? [], projectFile];
            return source with { Directory = mapping.Directory, Exclude = exclusions };
        }).ToArray();
        string? icon = project.Icon is null ? null : RebaseProjectPath(destinationDirectory,
            Path.GetFullPath(project.Icon, sourceDirectory), formatMessage);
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
                    throw new IOException(formatMessage("StudioProjectChanged", destination));
            }
            File.Move(temporary, destination, overwrite: true);
            temporaryCreated = false;
        }
        finally { if (temporaryCreated) File.Delete(temporary); }
        return (project, savedHash);
    }

    public static string RebaseProjectPath(string destinationDirectory, string original,
        Func<string, string, string> formatMessage)
    {
        string relative = Path.GetRelativePath(destinationDirectory, original);
        if (Path.IsPathRooted(relative))
            throw new InvalidDataException(formatMessage("StudioSaveSameVolume", original));
        return relative;
    }
}
