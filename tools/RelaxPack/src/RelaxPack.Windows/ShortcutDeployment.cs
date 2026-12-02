using RelaxPack.Core;

namespace RelaxPack.Windows;

public sealed record ShortcutFolders(string Desktop, string StartMenu)
{
    internal static ShortcutFolders CurrentUser() => new(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.Programs));
}

internal sealed class ShortcutDeployment(ShortcutFolders folders)
{
    private const int MaxLinkSize = 65536;

    public static OwnedShortcut[]? Stage(string staging, string root, Manifest manifest)
    {
        if (manifest.Shortcuts is null)
            return null;
        var files = manifest.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var owned = new List<OwnedShortcut>();
        string working = Path.Combine(staging, ".shortcut-" + Guid.NewGuid().ToString("N") + ".lnk");
        foreach (var shortcut in manifest.Shortcuts)
        {
            if (!files.TryGetValue(shortcut.Target, out var file))
                continue; // Its optional component was omitted.
            ShellLink.WriteNew(working, Paths.Under(root, file.Path));
            byte[] contents = File.ReadAllBytes(working);
            File.Delete(working);
            if (contents.Length is < 76 or > MaxLinkSize)
                throw new InvalidDataException("Windows generated an unexpected shortcut size.");
            owned.Add(new OwnedShortcut(shortcut.Name, shortcut.Location, contents));
        }
        return owned.ToArray();
    }

    public void Update(OwnedShortcut[]? previous, OwnedShortcut[]? next, bool verifyOnly = false)
    {
        var before = ByPath(previous);
        var after = ByPath(next);
        var changes = new List<(string Path, bool Exists, byte[]? Replacement)>();
        foreach (string path in before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase))
        {
            Paths.NoLinks(path);
            byte[]? old = before.GetValueOrDefault(path);
            byte[]? updated = after.GetValueOrDefault(path);
            bool exists = File.Exists(path);
            if (Directory.Exists(path))
                throw new IOException($"A directory occupies the shortcut location: {path}");
            if (exists)
            {
                using var input = File.OpenRead(path);
                if (input.Length > MaxLinkSize)
                    throw new IOException($"A shortcut is already in use by another application: {path}");
                var bytes = new byte[(int)input.Length];
                input.ReadExactly(bytes);
                bool alreadyDesired = updated is not null && bytes.AsSpan().SequenceEqual(updated);
                if (!verifyOnly && alreadyDesired)
                    continue;
                if (old is null || !bytes.AsSpan().SequenceEqual(old))
                    throw new IOException($"An existing shortcut is unowned or was modified: {path}");
                if (alreadyDesired)
                    continue;
            }
            if (exists || updated is not null)
                changes.Add((path, exists, updated));
        }
        if (verifyOnly)
            return;
        foreach (var change in changes)
        {
            if (change.Replacement is null)
                File.Delete(change.Path);
            else
                Publish(change.Path, change.Exists, change.Replacement);
        }
    }

    private Dictionary<string, byte[]> ByPath(OwnedShortcut[]? entries)
    {
        var paths = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (entries is { Length: > 32 })
            throw new InvalidDataException("Invalid shortcut receipt.");
        foreach (var entry in entries ?? [])
        {
            if (entry is null || !Shortcut.IsDestination(entry.Name, entry.Location)
                || entry.Contents is not { Length: >= 76 and <= MaxLinkSize })
                throw new InvalidDataException("Invalid shortcut receipt.");
            string folder = entry.Location == "desktop" ? folders.Desktop : folders.StartMenu;
            if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
                throw new IOException("The Windows user shortcut folder is unavailable.");
            if (!paths.TryAdd(Path.Combine(folder, entry.Name + ".lnk"), entry.Contents))
                throw new InvalidDataException("Duplicate shortcut path in installation receipt.");
        }
        return paths;
    }

    private static void Publish(string path, bool replace, byte[] contents)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: replace);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
