using Android.Content;
using Android.Provider;
using Android.Webkit;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Mobile.Media;
using Uri = Android.Net.Uri;

namespace RelaxDesk.Mobile;

internal sealed class AndroidDownloads : IDownloadStore
{
    readonly ContentResolver resolver;
    readonly string directory;
    readonly string volume;
    static Uri Collection => MediaStore.Downloads.GetContentUri(MediaStore.VolumeExternalPrimary!)!;

    public AndroidDownloads(Context app)
    {
        resolver = app.ContentResolver!;
        volume = app.GetExternalFilesDir(null)?.AbsolutePath ?? app.FilesDir!.AbsolutePath;
        directory = Path.Combine(app.NoBackupFilesDir!.AbsolutePath, "pending-downloads");
        Directory.CreateDirectory(directory);
        // Recover only our own unpublished rows. Never remove a completed download
        // if the process died after publication but before removing its marker.
        foreach (string path in Directory.EnumerateFiles(directory))
            if (long.TryParse(Path.GetFileName(path), out long id) && id > 0)
                Discard(ContentUris.WithAppendedId(Collection, id)!, path);
    }

    void Discard(Uri uri, string marker)
    {
        try
        {
            resolver.Delete(uri, "is_pending = 1", null);
            File.Delete(marker);
        }
        catch (Exception e) when (e is Java.Lang.Exception or IOException or UnauthorizedAccessException) { }
    }

    public IPendingDownload Create(string name, long length)
    {
        using var space = new global::Android.OS.StatFs(volume);
        if (space.AvailableBytes < length + TransferLimits.MinimumFreeBytes)
            throw new TransferRejectedException("disk-full");

        string extension = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        string mime = MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension) ?? "application/octet-stream";
        using var values = new ContentValues();
        values.Put("_display_name", name);
        values.Put("mime_type", mime);
        values.Put("relative_path", "Download/RelaxDesk/");
        values.Put("is_pending", 1);
        var uri = resolver.Insert(Collection, values) ?? throw new IOException("Cannot create download");
        string marker = Path.Combine(directory, ContentUris.ParseId(uri).ToString(System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            File.WriteAllText(marker, "");
            var output = resolver.OpenOutputStream(uri, "w") ?? throw new IOException("Cannot open download");
            return new Pending(this, uri, marker, output, name);
        }
        catch
        {
            Discard(uri, marker);
            throw;
        }
    }

    sealed class Pending(AndroidDownloads store, Uri uri, string marker, Stream stream, string name) : IPendingDownload
    {
        bool published;
        public Stream Output { get; } = stream;

        public SavedDownload Publish()
        {
            Output.Dispose();
            using var values = new ContentValues();
            values.Put("is_pending", 0);
            if (store.resolver.Update(uri, values, null, null) != 1) throw new IOException("Cannot publish download");
            published = true;
            string display = name;
            try
            {
                File.Delete(marker);
                using var cursor = store.resolver.Query(uri, ["_display_name"], null, null, null);
                if (cursor?.MoveToFirst() == true) display = cursor.GetString(0) ?? name;
            }
            catch (Exception e) when (e is Java.Lang.Exception or IOException or UnauthorizedAccessException) { }
            return new(display, uri.ToString()!);
        }

        public void Dispose()
        {
            if (published) return;
            try { Output.Dispose(); }
            finally { store.Discard(uri, marker); }
        }
    }
}
