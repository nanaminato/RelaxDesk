using System.Security.Cryptography;
using RelaxPack.Core;

namespace RelaxPack.Bootstrapper;

internal static class InstalledApp
{
    public static RegistryString[] Prepare(Stream uninstallerImage, Manifest manifest, string root)
    {
        bool machine = manifest.Scope == "machine";
        string cache = machine ? Path.Combine(Path.GetDirectoryName(root)!, "Uninstallers") : UserCache();
        if (Contains(root, cache) || Contains(cache, root))
            throw new IOException("Choose an installation directory outside the RelaxPack uninstaller cache.");
        Paths.NoLinks(cache);
        Directory.CreateDirectory(cache);
        string temporary = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            string hash;
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                uninstallerImage.Position = 0;
                uninstallerImage.CopyTo(output);
                output.Position = 0;
                hash = Convert.ToHexStringLower(SHA256.HashData(output));
                output.Flush(flushToDisk: true);
            }
            string engine = Path.Combine(cache, hash + ".exe");
            Paths.NoLinks(engine);
            try { File.Move(temporary, engine); }
            catch (IOException) when (File.Exists(engine))
            {
                Paths.NoLinks(engine);
                using var existing = File.OpenRead(engine);
                if (Convert.ToHexStringLower(SHA256.HashData(existing)) != hash)
                    throw new InvalidDataException("The cached uninstaller was modified.");
            }

            string key = "Software/Microsoft/Windows/CurrentVersion/Uninstall/RelaxPack." + manifest.Product.Id;
            string arguments = machine ? $"--uninstall-machine-receipt --product-id {manifest.Product.Id}"
                : $"--uninstall-receipt --product-id {manifest.Product.Id} --directory \"{root}\"";
            return
            [
                new(key, "DisplayName", manifest.Product.Name),
                new(key, "DisplayVersion", manifest.Product.Version),
                new(key, "Publisher", manifest.Product.Publisher),
                new(key, "InstallLocation", root),
                new(key, "UninstallString", $"\"{engine}\" {arguments} --gui"),
                new(key, "QuietUninstallString", $"\"{engine}\" {arguments} --silent"),
                .. manifest.InstalledAppIcon is { } icon
                    ? new RegistryString[] { new(key, "DisplayIcon", $"\"{Paths.Under(root, icon)}\",0") } : []
            ];
        }
        finally { File.Delete(temporary); }
    }

    private static string UserCache()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local))
            throw new IOException("Windows did not provide a local application data directory.");
        return Path.Combine(local, "RelaxPack", "Uninstallers");
    }

    private static bool Contains(string parent, string child)
    {
        string relative = Path.GetRelativePath(parent, child);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
