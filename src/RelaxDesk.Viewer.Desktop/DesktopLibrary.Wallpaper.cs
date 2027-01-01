using System.Security.Cryptography;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Connection;
using SkiaSharp;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class DesktopLibrary
{
    private readonly string _wallpapers = Path.Combine(directory, "Wallpapers");

    internal bool WallpapersEnabled => _store.Load()?.EffectiveThumbnailMode == ThumbnailSourceMode.Wallpaper;

    internal void SetWallpapers(bool enabled)
    {
        _store.Update(collection =>
        {
            collection ??= new(SavedComputerStore.CurrentFormat, []);
            if (!enabled)
                foreach (var entry in collection.Entries) DeleteWallpaper(entry.Id);
            return collection with
            {
                SaveThumbnails = enabled,
                ThumbnailMode = enabled ? ThumbnailSourceMode.Wallpaper : ThumbnailSourceMode.Off
            };
        }, replaceBackup: true);
    }

    private string WallpaperPath(Guid id)
    {
        var path = Path.Combine(_wallpapers, $"{id:N}.jpg");
        SavedComputerStore.Guard(path);
        return path;
    }

    private void DeleteWallpaper(Guid id)
    {
        var path = WallpaperPath(id);
        if (File.Exists(path)) File.Delete(path);
    }

    private static bool BoundedJpeg(byte[] bytes)
    {
        if (bytes.Length is < 4 or > WallpaperThumbnailProtocol.MaxBytes) return false;
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        return codec is { EncodedFormat: SKEncodedImageFormat.Jpeg } &&
            codec.Info.Width is > 0 and <= WallpaperThumbnailProtocol.MaxWidth &&
            codec.Info.Height is > 0 and <= WallpaperThumbnailProtocol.MaxHeight;
    }

    internal byte[]? ReadWallpaper(Guid id)
    {
        var path = WallpaperPath(id);
        if (!File.Exists(path)) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is < 4 or > WallpaperThumbnailProtocol.MaxBytes) return null;
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return BoundedJpeg(bytes) ? bytes : null;
    }

    internal bool SaveWallpaper(Guid id, string pin, byte[] bytes, string digest)
    {
        if (!BoundedJpeg(bytes) || !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), digest,
                StringComparison.OrdinalIgnoreCase)) return false;
        // Serialize the permission check and rename with opt-out and removal in
        // other instances. Never restore a file from a late session callback.
        using var locked = _store.AcquireWriteLock();
        var records = _store.Load();
        if (records?.EffectiveThumbnailMode != ThumbnailSourceMode.Wallpaper ||
            !records.Entries.Any(e => e.Id == id && e.VerifiedHostFingerprint == pin)) return false;
        var target = WallpaperPath(id);
        Directory.CreateDirectory(_wallpapers);
        var pending = WallpaperPath(Guid.NewGuid());
        bool created = false;
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                file.Write(bytes);
            }
            File.Move(pending, target, overwrite: true);
            return true;
        }
        finally { if (created) File.Delete(pending); }
    }
}
