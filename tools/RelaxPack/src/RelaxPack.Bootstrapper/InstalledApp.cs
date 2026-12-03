using System.Globalization;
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
        string engine = CacheImage(uninstallerImage, cache);
        string key = InstalledAppRegistration.Key(manifest.Product.Id);
        const long maxEstimatedBytes = uint.MaxValue * 1024L;
        long bytes = 0;
        foreach (var file in manifest.Files)
            bytes += Math.Min(file.Bytes, maxEstimatedBytes - bytes);
        long estimatedSize = (bytes + 1023) / 1024;
        string arguments = machine ? $"--uninstall-machine-receipt --product-id {manifest.Product.Id}"
            : $"--uninstall-receipt --product-id {manifest.Product.Id} --directory \"{root}\"";
        return
        [
            new(key, "DisplayName", manifest.Product.Name),
            new(key, "DisplayVersion", manifest.Product.Version),
            new(key, "Publisher", manifest.Product.Publisher),
            new(key, "InstallLocation", root),
            new(key, "EstimatedSize", estimatedSize.ToString(CultureInfo.InvariantCulture), Dword: true),
            new(key, "UninstallString", $"\"{engine}\" {arguments} --gui"),
            new(key, "QuietUninstallString", $"\"{engine}\" {arguments} --silent"),
            .. manifest.InstalledAppIcon is { } icon
                ? new RegistryString[] { new(key, "DisplayIcon", $"\"{Paths.Under(root, icon)}\",0") } : []
        ];
    }

    private static string CacheImage(Stream image, string cache)
    {
        image.Position = 0;
        byte[] hash = SHA256.HashData(image);
        string engine = Path.Combine(cache, Convert.ToHexStringLower(hash) + ".exe");
        Paths.NoLinks(engine);
        if (File.Exists(engine))
        {
            VerifyImage(engine, hash);
            return engine;
        }

        string temporary = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".tmp");
        bool ownsTemporary = false;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemporary = true;
                image.Position = 0;
                image.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            VerifyImage(temporary, hash);
            Paths.NoLinks(engine);
            try
            {
                File.Move(temporary, engine);
                ownsTemporary = false;
            }
            catch (IOException) when (File.Exists(engine)) { VerifyImage(engine, hash); }
            return engine;
        }
        finally
        {
            if (ownsTemporary)
                File.Delete(temporary);
        }
    }

    private static void VerifyImage(string engine, byte[] hash)
    {
        Paths.NoLinks(engine);
        using var existing = File.OpenRead(engine);
        if (!SHA256.HashData(existing).AsSpan().SequenceEqual(hash))
            throw new InvalidDataException("The cached uninstaller was modified.");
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
