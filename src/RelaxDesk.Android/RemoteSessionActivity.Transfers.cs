using Android.App;
using Android.Content;
using Android.Widget;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Transfers;
using System.Diagnostics;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    const int UploadRequest = 4821;
    SessionTransfers? pendingUpload;
    CancellationTokenSource? activeUploadCts;

    void ShareMessage(string key) => Toast.MakeText(this, AndroidStrings.Get("share_" + key), ToastLength.Short)?.Show();

    void ShowShareMenu()
    {
        if (session?.Transfers is not { } target) return;
        string[] items = ["send", "receive", "upload"];
        AndroidTheme.CreateDialogBuilder(this).SetTitle(AndroidStrings.Get("share_menu"))!
            .SetItems(items.Select(k => AndroidStrings.Get("share_" + k)).ToArray(), (_, args) =>
            {
                if (session?.Transfers != target || !foreground) return;
                try
                {
                    if (args.Which == 2)
                    {
                        if (!target.CanUpload || pendingUpload != null || activeUploadCts != null) { ShareMessage("unavailable"); return; }
                        using var picker = new Intent(Intent.ActionOpenDocument);
                        picker.AddCategory(Intent.CategoryOpenable);
                        picker.SetType("*/*");
                        pendingUpload = target;
                        StartActivityForResult(picker, UploadRequest);
                        return;
                    }
                    if (GetSystemService(ClipboardService) is not ClipboardManager clipboard || !target.CanCopy)
                    { ShareMessage("unavailable"); return; }
                    if (args.Which == 0)
                    {
                        var clip = clipboard.PrimaryClip;
                        ShareMessage(clip is { ItemCount: > 0 } && target.Send(clip.GetItemAt(0)?.Text) ? "queued" : "unavailable");
                    }
                    else if (target.Received is { Length: > 0 } value)
                    {
                        clipboard.PrimaryClip = ClipData.NewPlainText("RelaxDesk", value);
                        ShareMessage("copied");
                    }
                    else ShareMessage("unavailable");
                }
                catch (Java.Lang.Exception) { pendingUpload = null; ShareMessage("unavailable"); }
            })!.Show();
    }

    protected override async void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != UploadRequest) return;
        var target = pendingUpload;
        pendingUpload = null;
        if (target == null || resultCode != Result.Ok || data?.Data is not { Scheme: "content" } uri) return;
        if (session?.Transfers != target || !target.CanUpload || activeUploadCts != null) { ShareMessage("unavailable"); return; }

        var uploadCts = CancellationTokenSource.CreateLinkedTokenSource(target.Token);
        activeUploadCts = uploadCts;
        bool userCancelled = false;

        var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
        int pad = (int)(20 * Resources!.DisplayMetrics!.Density);
        layout.SetPadding(pad, pad / 2, pad, pad / 2);
        var statusText = new TextView(this) { Text = AndroidStrings.Get("share_preparing") };
        var progressBar = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Indeterminate = true,
            Max = 100
        };
        layout.AddView(statusText);
        layout.AddView(progressBar);

        var progressDialog = AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("share_uploading"))!
            .SetView(layout)!
            .SetCancelable(false)!
            .SetNegativeButton(AndroidStrings.Get("share_cancel"), (_, _) =>
            {
                userCancelled = true;
                uploadCts.Cancel();
            })!
            .Show();

        try
        {
            var resolver = ContentResolver!;
            string cache = CacheDir!.AbsolutePath;
            long lastUiUpdate = 0;

            await Task.Run(async () =>
            {
                string rawName = ResolveDisplayName(resolver, uri);
                string safeName = TransferPaths.SanitizeFileName(rawName, $"file-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}");
                RunOnUiThread(() => progressDialog?.SetTitle(safeName));

                await using var opened = await OpenSeekableUploadSourceAsync(resolver, uri, cache, uploadCts.Token);
                await target.Upload(safeName, opened.Stream, progress =>
                {
                    long now = Stopwatch.GetTimestamp();
                    if (progress.Completed < progress.Total &&
                        Stopwatch.GetElapsedTime(lastUiUpdate, now).TotalMilliseconds < 180)
                        return;
                    lastUiUpdate = now;
                    int percent = progress.Total > 0 ? (int)Math.Clamp(progress.Completed * 100L / progress.Total, 0, 100) : 100;
                    string text = $"{percent}% · {FormatTransferSpeed(progress.BytesPerSecond)}";
                    RunOnUiThread(() =>
                    {
                        if (progressDialog?.IsShowing != true) return;
                        progressBar.Indeterminate = false;
                        progressBar.Progress = percent;
                        statusText.Text = text;
                    });
                }, uploadCts.Token);
            }, uploadCts.Token);

            if (session?.Transfers == target) ShareMessage("done");
        }
        catch (OperationCanceledException) when (userCancelled)
        {
            if (session?.Transfers == target) ShareMessage("cancelled");
        }
        catch (Exception) when (target.Token.IsCancellationRequested) { }
        catch (TransferRejectedException rejected)
        {
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Warn("RelaxDesk", $"file_upload_rejected code={rejected.Code}");
            if (session?.Transfers == target)
                ShareMessage(rejected.Code switch
                {
                    "exists" => "failed_exists",
                    "cancelled" => "cancelled",
                    "disk-full" => "failed_disk_full",
                    "access-denied" => "failed_access",
                    _ => "failed"
                });
        }
        catch (Exception error)
        {
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Warn("RelaxDesk", $"file_upload_failed type={error.GetType().Name}");
            if (session?.Transfers == target) ShareMessage("failed");
        }
        finally
        {
            progressDialog?.Dismiss();
            if (ReferenceEquals(activeUploadCts, uploadCts)) activeUploadCts = null;
            uploadCts.Dispose();
        }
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

    sealed class OpenedUploadSource(Stream stream, IDisposable? owner) : IAsyncDisposable
    {
        public Stream Stream { get; } = stream;
        public async ValueTask DisposeAsync()
        {
            try { await Stream.DisposeAsync(); }
            finally { owner?.Dispose(); }
        }
    }

    static async Task<OpenedUploadSource> OpenSeekableUploadSourceAsync(
        ContentResolver resolver, global::Android.Net.Uri uri, string cache, CancellationToken ct)
    {
        var afd = resolver.OpenAssetFileDescriptor(uri, "r");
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
                            var result = new OpenedUploadSource(direct, afd);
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
        var file = new FileStream(Path.Combine(cache, Path.GetRandomFileName()), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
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
                    if (space.AvailableBytes < TransferLimits.MinimumFreeBytes + 4194304) throw new IOException();
                    nextCheck = file.Length + 4194304;
                }
                await file.WriteAsync(buffer.AsMemory(0, count), ct);
            }
            file.Position = 0;
            return new OpenedUploadSource(file, null);
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    static string FormatTransferSpeed(double bytesPerSecond) => bytesPerSecond switch
    {
        >= 1024 * 1024 => $"{bytesPerSecond / (1024 * 1024):F1} MB/s",
        >= 1024 => $"{bytesPerSecond / 1024:F0} KB/s",
        _ => $"{Math.Max(0, bytesPerSecond):F0} B/s"
    };
}
