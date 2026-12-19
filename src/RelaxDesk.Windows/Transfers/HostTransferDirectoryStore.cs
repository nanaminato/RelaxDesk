using System.Runtime.InteropServices;
using System.Text.Json;

namespace RelaxDesk.Windows.Transfers;

public sealed record HostTransferDirectorySettings(string? Directory = null);

public sealed class HostTransferDirectoryStore(string path)
{
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(in Guid rfid, uint flags, nint token, out nint path);

    public static HostTransferDirectoryStore CurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "host-transfer-directory.json"));

    public static string DefaultDirectory()
    {
        string? downloads = TryGetDownloadsDirectory();
        if (!string.IsNullOrWhiteSpace(downloads))
            return Path.Combine(downloads, "RelaxDesk");
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
            return Path.Combine(profile, "Downloads", "RelaxDesk");
        return FallbackDirectory();
    }

    public static string FallbackDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "Transfers");

    public static void ValidateDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidDataException("Transfer directory cannot be empty.");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory.Trim()));
        if (!Path.IsPathFullyQualified(full) || full.StartsWith("\\", StringComparison.Ordinal))
            throw new IOException("Transfer directory must be a local path.");
        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new IOException("Transfer directory must be on a local drive.");
        if (Directory.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Transfer directory cannot be a symbolic link or junction.");
    }

    public string? LoadCustomDirectory()
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 4096) throw new InvalidDataException("Host transfer directory settings file is too large.");
            var settings = JsonSerializer.Deserialize<HostTransferDirectorySettings>(stream);
            if (string.IsNullOrWhiteSpace(settings?.Directory)) return null;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.Directory.Trim()));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void SaveCustomDirectory(string? directory)
    {
        string? normalized = null;
        if (!string.IsNullOrWhiteSpace(directory))
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory.Trim()));
            ValidateDirectory(normalized);
            Directory.CreateDirectory(normalized);
            _ = new WindowsFileRoot(normalized);
        }

        string parent = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(parent);
        string temporary = Path.Combine(parent, $"host-transfer-directory-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new HostTransferDirectorySettings(normalized)));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public string ResolveEffectiveDirectory()
    {
        string? custom = null;
        try { custom = LoadCustomDirectory(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }

        if (!string.IsNullOrWhiteSpace(custom))
        {
            try
            {
                ValidateDirectory(custom);
                Directory.CreateDirectory(custom);
                _ = new WindowsFileRoot(custom);
                return custom;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }

        string preferred = DefaultDirectory();
        try
        {
            ValidateDirectory(preferred);
            Directory.CreateDirectory(preferred);
            _ = new WindowsFileRoot(preferred);
            return preferred;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            string fallback = FallbackDirectory();
            Directory.CreateDirectory(fallback);
            _ = new WindowsFileRoot(fallback);
            return fallback;
        }
    }

    private static string? TryGetDownloadsDirectory()
    {
        nint pointer = 0;
        try
        {
            if (SHGetKnownFolderPath(FolderIdDownloads, 0, 0, out pointer) != 0 || pointer == 0)
                return null;
            return Marshal.PtrToStringUni(pointer);
        }
        catch { return null; }
        finally
        {
            if (pointer != 0) Marshal.FreeCoTaskMem(pointer);
        }
    }
}
