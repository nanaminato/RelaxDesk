using Android.App;
using Android.Content;
using Android.Widget;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    const int UploadRequest = 4821;
    SessionTransfers? pendingUpload;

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
                        if (!target.CanUpload || pendingUpload != null) { ShareMessage("unavailable"); return; }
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
        if (session?.Transfers != target || !target.CanUpload) { ShareMessage("unavailable"); return; }
        try
        {
            var resolver = ContentResolver!;
            string cache = CacheDir!.AbsolutePath;
            await Task.Run(async () =>
            {
                using var cursor = resolver.Query(uri, ["_display_name"], null, null, null);
                if (cursor?.MoveToFirst() != true || cursor.GetString(0) is not { } name) throw new InvalidDataException();
                using var source = resolver.OpenInputStream(uri) ?? throw new IOException();
                // Android content providers may return a pipe. The transfer client needs seekable input.
                await using var file = new FileStream(Path.Combine(cache, Path.GetRandomFileName()), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
                byte[] buffer = new byte[65536];
                using var space = new global::Android.OS.StatFs(cache);
                long nextCheck = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, target.Token)) > 0)
                {
                    if (file.Length + count > TransferLimits.MaximumFileBytes) throw new IOException();
                    if (file.Length >= nextCheck)
                    {
                        space.Restat(cache);
                        if (space.AvailableBytes < TransferLimits.MinimumFreeBytes + 4194304) throw new IOException();
                        nextCheck = file.Length + 4194304;
                    }
                    await file.WriteAsync(buffer.AsMemory(0, count), target.Token);
                }
                file.Position = 0;
                await target.Upload(name, file);
            }, target.Token);
            if (session?.Transfers == target) ShareMessage("done");
        }
        catch (Exception) when (target.Token.IsCancellationRequested) { }
        catch (Exception) { if (session?.Transfers == target) ShareMessage("failed"); }
    }
}
