using System.IO;
using System.Text.Json;
using RelaxPack.Core;

namespace RelaxPack.Studio;

internal sealed class RecentProjects(string storePath)
{
    private const int MaxEntries = 10;
    private const int MaxBytes = 128 * 1024;

    public string[] Read()
    {
        Paths.NoLinks(storePath);
        if (!File.Exists(storePath))
            return [];
        using var stream = File.OpenRead(storePath);
        if (stream.Length > MaxBytes)
            return [];
        try
        {
            return (JsonSerializer.Deserialize<string[]>(stream) ?? [])
                .Where(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxEntries).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public void Record(string path)
    {
        path = Path.GetFullPath(path);
        string[] entries = Read().Prepend(path).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxEntries).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
        string temporary = storePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, entries);
            File.Move(temporary, storePath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
