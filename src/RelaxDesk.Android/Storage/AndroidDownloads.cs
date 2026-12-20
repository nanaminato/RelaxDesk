using Android.Content;
using Android.Provider;
using Android.Webkit;
using Microsoft.Win32.SafeHandles;
using ParcelFileDescriptor = Android.OS.ParcelFileDescriptor;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Mobile.Media;
using Uri = Android.Net.Uri;

namespace RelaxDesk.Mobile;

internal sealed class AndroidDownloads : IResumableDownloadStore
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

    string Marker(Guid id) => Path.Combine(directory, id.ToString("N") + ".pending");

    public void Recover(IReadOnlySet<Guid> active)
    {
        foreach (string path in Directory.EnumerateFiles(directory, "*.pending"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) && !active.Contains(id))
                Discard(id);
    }

    (int Index, Uri Uri)? ReadMarker(Guid id)
    {
        string path = Marker(id);
        if (!File.Exists(path)) return null;
        var parts = File.ReadAllText(path).Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var index) ||
            !long.TryParse(parts[1], out var row) || row <= 0)
            throw new InvalidDataException("Invalid pending download");
        return (index, ContentUris.WithAppendedId(Collection, row)!);
    }

    public long? PendingLength(Guid id, int index)
    {
        try
        {
            if (ReadMarker(id) is not { } marker || marker.Index != index) return null;
            using var row = resolver.Query(marker.Uri, ["is_pending"], null, null, null);
            if (row?.MoveToFirst() != true || row.GetInt(0) != 1) return null;

            // MediaStore's cached size can lag behind writes to a pending row.
            using var descriptor = resolver.OpenFileDescriptor(marker.Uri, "r");
            if (descriptor == null) return null;
            try { return descriptor.StatSize; }
            finally { descriptor.Close(); }
        }
        catch (Exception error) when (error is Java.Lang.Exception or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Discard(Guid id)
    {
        if (ReadMarker(id) is { } marker) Discard(marker.Uri, Marker(id));
    }

    public void CreateDirectory(string relative)
    {
        // MediaStore creates the parent hierarchy for a pending row. Removing
        // that unpublished row leaves an empty folder without a visible sentinel.
        var uri = Insert(relative + "/RelaxDesk-" + Guid.NewGuid().ToString("N") + ".tmp");
        if (resolver.Delete(uri, "is_pending = 1", null) != 1) throw new IOException("Directory creation failed");
    }

    public IPendingDownload Open(Guid id, int index, string relative, long length)
    {
        string marker = Marker(id);
        var previous = ReadMarker(id);
        if (previous != null && previous.Value.Index != index)
        {
            Discard(id);
            previous = null;
        }
        var uri = previous?.Uri ?? Insert(relative);
        ParcelFileDescriptor? fd = null;
        try
        {
            if (previous == null)
            {
                File.WriteAllText(marker + ".tmp", $"{index}/{ContentUris.ParseId(uri)}");
                File.Move(marker + ".tmp", marker, true);
            }
            using var row = resolver.Query(uri, ["is_pending"], null, null, null);
            if (row?.MoveToFirst() != true || row.GetInt(0) != 1)
                throw new TransferRejectedException("resume-unavailable");
            fd = resolver.OpenFileDescriptor(uri, "rw") ?? throw new IOException("Cannot open pending download");
            CheckSpace(Math.Max(0, length - Math.Max(0, fd.StatSize)));
            var handle = new SafeFileHandle((nint)fd.Fd, ownsHandle: false);
            var stream = new FileStream(handle, FileAccess.ReadWrite, 65536, isAsync: false);
            return new Pending(this, uri, marker, stream, Path.GetFileName(relative), fd);
        }
        catch
        {
            fd?.Close();
            fd?.Dispose();
            if (previous == null) Discard(uri, marker);
            throw;
        }
    }

    void CheckSpace(long length)
    {
        using var space = new global::Android.OS.StatFs(volume);
        if (space.AvailableBytes < length + TransferLimits.MinimumFreeBytes)
            throw new TransferRejectedException("disk-full");
    }

    Uri Insert(string relative)
    {
        if (TransferPaths.Relative(relative) != relative) throw new InvalidDataException("Invalid folder path");
        string name = Path.GetFileName(relative);
        string extension = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        string mime = MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension) ?? "application/octet-stream";
        using var values = new ContentValues();
        values.Put("_display_name", name);
        values.Put("mime_type", mime);
        values.Put("relative_path", "Download/RelaxDesk/" + relative[..(relative.Length - name.Length)]);
        values.Put("is_pending", 1);
        return resolver.Insert(Collection, values) ?? throw new IOException("Cannot create download");
    }

    public IPendingDownload Create(string name, long length)
    {
        CheckSpace(length);
        var uri = Insert(name);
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

    sealed class Pending(AndroidDownloads store, Uri uri, string marker, Stream stream, string name, ParcelFileDescriptor? descriptor = null) : IPendingDownload
    {
        bool published;
        public Stream Output { get; } = stream;

        bool closed;
        void Close()
        {
            if (closed) return;
            closed = true;
            try { Output.Dispose(); }
            finally
            {
                descriptor?.Close();
                descriptor?.Dispose();
            }
        }

        public SavedDownload Publish()
        {
            Close();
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
            try { Close(); }
            finally { if (descriptor == null) store.Discard(uri, marker); }
        }
    }
}
