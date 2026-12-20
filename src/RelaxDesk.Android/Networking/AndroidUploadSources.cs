using Android.Content;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Mobile.Media;
using Uri = Android.Net.Uri;

namespace RelaxDesk.Mobile;

internal sealed class AndroidUploadSources(Context app) : IUploadSources
{
    static readonly Lazy<AndroidUploadSources> instance = new(() => new(global::Android.App.Application.Context));
    public static AndroidUploadSources Instance => instance.Value;
    public static FileTransferManager Jobs => Instance.jobs.Value;
    static string DirectoryPath(Context app) => Path.Combine(app.NoBackupFilesDir!.AbsolutePath, "uploads");
    readonly Lazy<FileTransferManager> jobs = new(() =>
    {
        var manager = new FileTransferManager(DirectoryPath(app), Instance, new AndroidDownloads(app));
        var active = manager.Snapshot().Where(j => !j.Download && j.State is not (TransferState.Completed or TransferState.Cancelled or TransferState.Cancelling))
            .Select(j => j.Id.ToString("N")).ToHashSet();
        foreach (string path in Directory.EnumerateFiles(DirectoryPath(app), "*.stage*"))
            if (path.EndsWith(".tmp", StringComparison.Ordinal) || !active.Contains(Path.GetFileNameWithoutExtension(path)))
                File.Delete(path);
        return manager;
    });

    public void Enqueue(string host, Uri uri)
    {
        var resolver = app.ContentResolver!;
        try { resolver.TakePersistableUriPermission(uri, ActivityFlags.GrantReadUriPermission); }
        catch (Java.Lang.Exception) { } // Providers without grants must be copied into private storage.
        var name = TransferPaths.SanitizeFileName(ResolveDisplayName(resolver, uri), $"file-{Guid.NewGuid():N}");
        Jobs.Enqueue(host, uri.ToString()!, name);
    }

    string Stage(TransferJob job) => Path.Combine(DirectoryPath(app), job.Id.ToString("N") + ".stage");
    public Task<UploadSource> Open(TransferJob job, CancellationToken token)
    {
        var resolver = app.ContentResolver!;
        var uri = Uri.Parse(job.Source)!;
        bool persistent = resolver.PersistedUriPermissions?.Any(p => p.IsReadPermission && uri.Equals(p.Uri)) == true;
        return OpenSeekableUploadSourceAsync(resolver, uri, DirectoryPath(app), Stage(job), persistent, token);
    }

    public void Release(TransferJob job, bool releaseGrant)
    {
        File.Delete(Stage(job));
        if (!releaseGrant) return;
        try { app.ContentResolver!.ReleasePersistableUriPermission(Uri.Parse(job.Source)!, ActivityFlags.GrantReadUriPermission); }
        catch (Java.Lang.Exception) { }
    }

    static string ResolveDisplayName(ContentResolver resolver, global::Android.Net.Uri uri)
    {
        try
        {
            using var cursor = resolver.Query(uri, ["_display_name"], null, null, null);
            if (cursor?.MoveToFirst() == true && cursor.GetString(0) is { Length: > 0 } name)
                return name;
        }
        catch (Java.Lang.Exception) { }
        return uri.LastPathSegment ?? "";
    }

    static async Task<UploadSource> OpenSeekableUploadSourceAsync(
        ContentResolver resolver, global::Android.Net.Uri uri, string cache, string saved, bool persistent, CancellationToken ct)
    {
        if (File.Exists(saved)) return new UploadSource(File.OpenRead(saved));
        var afd = !persistent ? null : resolver.OpenAssetFileDescriptor(uri, "r");
        if (afd != null)
        {
            try
            {
                if (afd.StartOffset == 0 && afd.Length is >= 0 and <= TransferLimits.MaximumFileBytes &&
                    afd.ParcelFileDescriptor is { } pfd && pfd.Fd >= 0)
                {
                    var handle = new SafeFileHandle((nint)pfd.Fd, ownsHandle: false);
                    var direct = new FileStream(handle, FileAccess.Read, 65536, isAsync: false);
                    try
                    {
                        if (direct.CanSeek && direct.Length == afd.Length)
                        {
                            direct.Position = 0;
                            var result = new UploadSource(direct, afd);
                            afd = null;
                            return result;
                        }
                    }
                    catch (Exception error) when (error is IOException or NotSupportedException) { }
                    direct.Dispose();
                }
            }
            catch (Exception error) when (error is IOException or NotSupportedException or Java.Lang.Exception) { }
            finally { afd?.Dispose(); }
        }

        // Fallback for virtual or pipe content providers that are not directly seekable.
        using var source = resolver.OpenInputStream(uri) ?? throw new IOException();
        var file = new FileStream(saved + ".tmp", FileMode.Create,
            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous);
        try
        {
            byte[] buffer = new byte[65536];
            using var space = new global::Android.OS.StatFs(cache);
            long nextCheck = 0;
            int count;
            while ((count = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (file.Length + count > TransferLimits.MaximumFileBytes) throw new IOException();
                if (file.Length >= nextCheck)
                {
                    space.Restat(cache);
                    if (space.AvailableBytes < TransferLimits.MinimumFreeBytes + 4194304) throw new TransferRejectedException("disk-full");
                    nextCheck = file.Length + 4194304;
                }
                await file.WriteAsync(buffer.AsMemory(0, count), ct);
            }
            file.Flush(true);
            await file.DisposeAsync();
            File.Move(saved + ".tmp", saved);
            return new UploadSource(File.OpenRead(saved));
        }
        catch
        {
            await file.DisposeAsync();
            File.Delete(saved + ".tmp");
            throw;
        }
    }
}
