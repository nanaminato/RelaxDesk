using System.Security.Cryptography;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Connection;
using SkiaSharp;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class DesktopLibrary
{
    private readonly string _wallpapers = Path.Combine(directory, "Wallpapers");

    internal ThumbnailSourceMode ThumbnailMode => _store.Load()?.EffectiveThumbnailMode ?? ThumbnailSourceMode.Off;
    internal bool WallpapersEnabled => ThumbnailMode == ThumbnailSourceMode.Wallpaper;

    internal void SetWallpapers(bool enabled) =>
        SetThumbnailMode(enabled ? ThumbnailSourceMode.Wallpaper : ThumbnailSourceMode.Off);

    internal void SetThumbnailMode(ThumbnailSourceMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        Update(collection =>
        {
            collection ??= new(SavedComputerStore.CurrentFormat, []);
            if (mode == ThumbnailSourceMode.Off || mode != collection.EffectiveThumbnailMode)
                foreach (var entry in collection.Entries) DeleteWallpaper(entry.Id);
            return collection with
            {
                SaveThumbnails = mode != ThumbnailSourceMode.Off,
                ThumbnailMode = mode
            };
        }, replaceBackup: true);
    }

    internal void ClearThumbnails()
    {
        lock (WriteGate)
        {
            using var locked = _store.AcquireWriteLock();
            foreach (var entry in Load()) DeleteWallpaper(entry.Id);
        }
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

    internal bool SaveDesktop(Guid id, string pin, ThumbnailSourceMode mode, RelaxDesk.Windows.Media.BitmapThumbnail image)
    {
        if (mode is not (ThumbnailSourceMode.Automatic or ThumbnailSourceMode.Manual)) return false;
        using var bitmap = new SKBitmap(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        System.Runtime.InteropServices.Marshal.Copy(image.Pixels, 0, bitmap.GetPixels(), checked(image.Width * image.Height * 4));
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 78);
        if (encoded is null) return false;
        byte[] bytes = encoded.ToArray();
        return BoundedJpeg(bytes) && SavePreview(id, pin, mode, bytes);
    }

    internal bool SaveWallpaper(Guid id, string pin, byte[] bytes, string digest)
    {
        if (!BoundedJpeg(bytes) || !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), digest,
                StringComparison.OrdinalIgnoreCase)) return false;
        return SavePreview(id, pin, ThumbnailSourceMode.Wallpaper, bytes);
    }

    private bool SavePreview(Guid id, string pin, ThumbnailSourceMode mode, byte[] bytes)
    {
        lock (WriteGate) return WritePreview(id, pin, mode, bytes);
    }

    private bool WritePreview(Guid id, string pin, ThumbnailSourceMode mode, byte[] bytes)
    {
        // Serialize the permission check and rename with opt-out and removal in
        // other instances. Never restore a file from a late session callback.
        using var locked = _store.AcquireWriteLock();
        var records = _store.Load();
        if (records?.EffectiveThumbnailMode != mode ||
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
