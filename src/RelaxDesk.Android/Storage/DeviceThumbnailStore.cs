using Android.Content;
using Android.Graphics;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Mobile;

/// <summary>
/// Persists compact desktop preview thumbnails per saved computer, supporting Host wallpaper sync,
/// automatic session capture, manual capture, or disabled mode.
/// </summary>
internal static class DeviceThumbnailStore
{
    const string PrefsName = "relaxdesk_settings_v1";
    const string KeySaveThumbnails = "save_thumbnails";
    const string KeyThumbnailMode = "thumbnail_source_mode";
    const string DirectoryName = "device-thumbnails";
    const int MaxWidth = WallpaperThumbnailProtocol.MaxWidth;
    const int MaxHeight = WallpaperThumbnailProtocol.MaxHeight;
    const int JpegQuality = 82;

    static readonly object Sync = new();

    public static ThumbnailSourceMode GetMode(Context context)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        if (prefs is null) return ThumbnailSourceMode.Wallpaper;
        if (prefs.Contains(KeyThumbnailMode))
        {
            var mode = (ThumbnailSourceMode)prefs.GetInt(KeyThumbnailMode, (int)ThumbnailSourceMode.Wallpaper);
            if (Enum.IsDefined(mode)) return mode;
        }
        return prefs.GetBoolean(KeySaveThumbnails, true)
            ? ThumbnailSourceMode.Wallpaper
            : ThumbnailSourceMode.Off;
    }

    public static void SetMode(Context context, ThumbnailSourceMode mode)
    {
        if (!Enum.IsDefined(mode)) mode = ThumbnailSourceMode.Wallpaper;
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutInt(KeyThumbnailMode, (int)mode);
        editor?.PutBoolean(KeySaveThumbnails, mode != ThumbnailSourceMode.Off);
        editor?.Apply();
    }

    public static bool IsEnabled(Context context) => GetMode(context) != ThumbnailSourceMode.Off;

    public static string? ReadWallpaperHash(Context context, Guid deviceId)
    {
        if (deviceId == Guid.Empty || !IsEnabled(context)) return null;
        string jpg = FilePath(context, deviceId);
        string hashPath = HashPath(context, deviceId);
        lock (Sync)
        {
            if (!File.Exists(jpg) || !File.Exists(hashPath)) return null;
            try
            {
                string hash = File.ReadAllText(hashPath).Trim();
                return WallpaperThumbnailProtocol.IsValidSha256(hash) ? hash : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    public static bool TryGetThumbnailFile(Context context, Guid deviceId, out string path, out long lastWriteTicks)
    {
        path = "";
        lastWriteTicks = 0;
        if (deviceId == Guid.Empty || !IsEnabled(context)) return false;
        string candidate = FilePath(context, deviceId);
        if (!File.Exists(candidate)) return false;
        try
        {
            lastWriteTicks = File.GetLastWriteTimeUtc(candidate).Ticks;
            path = candidate;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static Bitmap? DecodeFile(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            return BitmapFactory.DecodeFile(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Java.Lang.OutOfMemoryError)
        {
            return null;
        }
    }

    public static Bitmap? Load(Context context, Guid deviceId)
    {
        if (deviceId == Guid.Empty || !IsEnabled(context)) return null;
        return DecodeFile(FilePath(context, deviceId));
    }

    public static void SaveJpeg(Context context, Guid deviceId, byte[] jpeg, string sha256)
    {
        if (deviceId == Guid.Empty || !IsEnabled(context) ||
            jpeg.Length is < 4 or > WallpaperThumbnailProtocol.MaxBytes ||
            !WallpaperThumbnailProtocol.IsValidSha256(sha256))
            return;
        try
        {
            string dir = DirectoryPath(context);
            string target = FilePath(context, deviceId);
            string hashTarget = HashPath(context, deviceId);
            string temp = target + ".tmp";
            lock (Sync)
            {
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(temp, jpeg);
                File.Move(temp, target, overwrite: true);
                File.WriteAllText(hashTarget, sha256);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Warn("RelaxDesk", $"wallpaper_thumbnail_save_failed error={error.GetType().Name}");
        }
    }

    /// <summary>
    /// Scales the captured bitmap down to thumbnail dimensions and saves it atomically as JPEG.
    /// Does not dispose <paramref name="source"/>; caller owns its lifetime.
    /// </summary>
    public static void Save(Context context, Guid deviceId, Bitmap source)
    {
        if (deviceId == Guid.Empty || !IsEnabled(context) || source.IsRecycled || source.Width <= 0 || source.Height <= 0)
            return;

        double scale = Math.Min(1d, Math.Min((double)MaxWidth / source.Width, (double)MaxHeight / source.Height));
        int targetWidth = Math.Max(1, (int)Math.Round(source.Width * scale));
        int targetHeight = Math.Max(1, (int)Math.Round(source.Height * scale));
        Bitmap? scaled = null;
        try
        {
            Bitmap toEncode = source;
            if (targetWidth != source.Width || targetHeight != source.Height)
            {
                scaled = Bitmap.CreateScaledBitmap(source, targetWidth, targetHeight, filter: true);
                if (scaled is not null) toEncode = scaled;
            }

            string dir = DirectoryPath(context);
            string target = FilePath(context, deviceId);
            string hashTarget = HashPath(context, deviceId);
            string temp = target + ".tmp";
            lock (Sync)
            {
                Directory.CreateDirectory(dir);
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    if (!toEncode.Compress(Bitmap.CompressFormat.Jpeg!, JpegQuality, stream))
                    {
                        TryDelete(temp);
                        return;
                    }
                }
                File.Move(temp, target, overwrite: true);
                TryDelete(hashTarget);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Java.Lang.OutOfMemoryError)
        {
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Warn("RelaxDesk", $"thumbnail_save_failed error={error.GetType().Name}");
        }
        finally
        {
            scaled?.Dispose();
        }
    }

    public static void Delete(Context context, Guid deviceId)
    {
        if (deviceId == Guid.Empty) return;
        lock (Sync)
        {
            TryDelete(FilePath(context, deviceId));
            TryDelete(HashPath(context, deviceId));
        }
    }

    public static int ClearAll(Context context)
    {
        string dir = DirectoryPath(context);
        int removed = 0;
        lock (Sync)
        {
            if (!Directory.Exists(dir)) return 0;
            foreach (string file in Directory.EnumerateFiles(dir, "*.jpg"))
            {
                if (TryDelete(file)) removed++;
            }
            foreach (string file in Directory.EnumerateFiles(dir, "*.sha256"))
                TryDelete(file);
            foreach (string file in Directory.EnumerateFiles(dir, "*.tmp"))
                TryDelete(file);
        }
        return removed;
    }

    public static int Count(Context context)
    {
        string dir = DirectoryPath(context);
        lock (Sync)
        {
            return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.jpg").Count() : 0;
        }
    }

    static string DirectoryPath(Context context) =>
        System.IO.Path.Combine(context.FilesDir!.AbsolutePath, DirectoryName);

    static string FilePath(Context context, Guid deviceId) =>
        System.IO.Path.Combine(DirectoryPath(context), $"{deviceId:N}.jpg");

    static string HashPath(Context context, Guid deviceId) =>
        System.IO.Path.Combine(DirectoryPath(context), $"{deviceId:N}.sha256");

    static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
