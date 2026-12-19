using Android.Content;
using Android.Graphics;

namespace RelaxDesk.Mobile;

/// <summary>
/// Persists compact desktop preview thumbnails per saved computer, mirroring the desktop Viewer's
/// device-thumbnails cache. Controlled by the user's SaveThumbnails preference.
/// </summary>
internal static class DeviceThumbnailStore
{
    const string PrefsName = "relaxdesk_settings_v1";
    const string KeySaveThumbnails = "save_thumbnails";
    const string DirectoryName = "device-thumbnails";
    const int MaxWidth = 480;
    const int MaxHeight = 270;
    const int JpegQuality = 82;

    static readonly object Sync = new();

    public static bool IsEnabled(Context context)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        return prefs?.GetBoolean(KeySaveThumbnails, true) ?? true;
    }

    public static void SetEnabled(Context context, bool enabled)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutBoolean(KeySaveThumbnails, enabled);
        editor?.Apply();
    }

    public static Bitmap? Load(Context context, Guid deviceId)
    {
        if (deviceId == Guid.Empty || !IsEnabled(context)) return null;
        string path = FilePath(context, deviceId);
        if (!File.Exists(path)) return null;
        try
        {
            return BitmapFactory.DecodeFile(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Java.Lang.OutOfMemoryError)
        {
            return null;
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
            foreach (string file in Directory.EnumerateFiles(dir, "*.tmp"))
            {
                TryDelete(file);
            }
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
