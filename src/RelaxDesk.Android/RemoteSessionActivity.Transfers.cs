using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Transfers;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    const int UploadRequest = 4821;
    SessionTransfers? pendingUpload;
    CancellationTokenSource? activeUploadCts;
    View? activeUploadBanner;

    void ShareMessage(string key) => Toast.MakeText(this, AndroidStrings.Get("share_" + key), ToastLength.Short)?.Show();

    void ShowShareMenu()
    {
        if (session?.Transfers is not { } target || IsFinishing || IsDestroyed) return;
        ResetTouchInput();
        var palette = AndroidTheme.GetPalette(this);
        var sheet = FluentUi.CreateBottomSheet(this, palette, AndroidStrings.Get("share_menu"), insetBottom,
            out var body, out var sheetCard);

        void ActionRow(int iconRes, string titleKey, bool enabled, Action onClick)
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal, Clickable = enabled, Focusable = enabled };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(Dp(6), Dp(8), Dp(6), Dp(8));
            row.SetMinimumHeight(Dp(56));
            row.Alpha = enabled ? 1f : 0.45f;
            row.Background = AndroidTheme.MakeInteractive(Color.Transparent, Dp(10), palette.RippleColor);
            row.AddView(FluentUi.IconTile(this, palette, iconRes, 38, 20),
                new LinearLayout.LayoutParams(Dp(38), Dp(38)) { RightMargin = Dp(12) });
            row.AddView(FluentUi.Text(this, AndroidStrings.Get(titleKey), 15.5f, palette.PrimaryText, semibold: true),
                new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            row.AddView(FluentUi.Icon(this, Resource.Drawable.ic_fluent_chevron_right_24, palette.SecondaryText, 20),
                new LinearLayout.LayoutParams(Dp(20), Dp(20)));
            if (enabled)
            {
                row.Click += (_, _) =>
                {
                    sheet.Dismiss();
                    if (session?.Transfers != target || !foreground) return;
                    try { onClick(); }
                    catch (Java.Lang.Exception) { pendingUpload = null; ShareMessage("unavailable"); }
                };
            }
            body.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        }

        ActionRow(Resource.Drawable.ic_fluent_copy_24, "share_send", target.CanCopy, () =>
        {
            if (GetSystemService(ClipboardService) is not ClipboardManager clipboard || !target.CanCopy)
            { ShareMessage("unavailable"); return; }
            var clip = clipboard.PrimaryClip;
            ShareMessage(clip is { ItemCount: > 0 } && target.Send(clip.GetItemAt(0)?.Text) ? "queued" : "unavailable");
        });

        ActionRow(Resource.Drawable.ic_fluent_swap_horiz_24, "share_receive", target.CanCopy && target.Received is { Length: > 0 }, () =>
        {
            if (GetSystemService(ClipboardService) is not ClipboardManager clipboard || !target.CanCopy || target.Received is not { Length: > 0 } value)
            { ShareMessage("unavailable"); return; }
            clipboard.PrimaryClip = ClipData.NewPlainText("RelaxDesk", value);
            ShareMessage("copied");
        });

        ActionRow(Resource.Drawable.ic_fluent_add_24, "share_upload", target.CanUpload && pendingUpload == null && activeUploadCts == null, () =>
        {
            if (!target.CanUpload || pendingUpload != null || activeUploadCts != null) { ShareMessage("unavailable"); return; }
            using var picker = new Intent(Intent.ActionOpenDocument);
            picker.AddCategory(Intent.CategoryOpenable);
            picker.SetType("*/*");
            picker.PutExtra(Intent.ExtraAllowMultiple, true);
            pendingUpload = target;
            StartActivityForResult(picker, UploadRequest);
        });

        FluentUi.ShowBottomSheet(this, sheet, sheetCard);
    }

    sealed class UploadProgressOverlay(
        View root,
        FrameLayout iconTile,
        ImageView iconView,
        TextView titleView,
        TextView percentView,
        TextView detailView,
        ProgressBar bar,
        ImageButton cancelButton,
        ThemePalette palette)
    {
        public View Root { get; } = root;
        public FrameLayout IconTile { get; } = iconTile;
        public ImageView IconView { get; } = iconView;
        public TextView TitleView { get; } = titleView;
        public TextView PercentView { get; } = percentView;
        public TextView DetailView { get; } = detailView;
        public ProgressBar Bar { get; } = bar;
        public ImageButton CancelButton { get; } = cancelButton;
        public ThemePalette Palette { get; } = palette;
    }

    UploadProgressOverlay ShowUploadBanner(string fileName, CancellationTokenSource uploadCts)
    {
        DismissUploadBanner(immediate: true);
        var palette = AndroidTheme.GetPalette(this);
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.Background = AndroidTheme.MakeRounded(palette.CardBackground, Dp(14), palette.CardStroke, Dp(1));
        card.Elevation = Dp(8);
        card.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));

        var top = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        top.SetGravity(GravityFlags.CenterVertical);

        var iconTile = new FrameLayout(this);
        iconTile.Background = AndroidTheme.MakeRounded(palette.AccentSubtleBg, Dp(10));
        var iconView = FluentUi.Icon(this, Resource.Drawable.ic_fluent_swap_horiz_24, palette.AccentSubtleText, 18);
        iconTile.AddView(iconView, new FrameLayout.LayoutParams(Dp(18), Dp(18)) { Gravity = GravityFlags.Center });
        top.AddView(iconTile, new LinearLayout.LayoutParams(Dp(34), Dp(34)) { RightMargin = Dp(10) });

        var infoStack = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var title = FluentUi.Text(this, fileName, 14f, palette.PrimaryText, semibold: true);
        title.SetSingleLine(true);
        title.Ellipsize = global::Android.Text.TextUtils.TruncateAt.Middle;
        var detail = FluentUi.Text(this, AndroidStrings.Format("share_started", fileName), 12f, palette.SecondaryText);
        detail.SetSingleLine(true);
        infoStack.AddView(title);
        infoStack.AddView(detail);
        top.AddView(infoStack, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        var percent = FluentUi.Chip(this, "0%", palette.AccentSubtleBg, palette.AccentSubtleText);
        top.AddView(percent, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = Dp(8)
        });

        var cancelBtn = FluentUi.IconButton(this, palette, Resource.Drawable.ic_fluent_dismiss_24,
            AndroidStrings.Get("cancel"), palette.SecondaryText, 34);
        cancelBtn.Click += (_, _) =>
        {
            cancelBtn.Enabled = false;
            try { uploadCts.Cancel(); } catch (ObjectDisposedException) { }
        };
        top.AddView(cancelBtn, new LinearLayout.LayoutParams(Dp(34), Dp(34)) { LeftMargin = Dp(4) });
        card.AddView(top);

        var bar = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Max = 1000,
            Progress = 0,
            Indeterminate = false
        };
        bar.ProgressTintList = ColorStateList.ValueOf(palette.AccentBg);
        bar.ProgressBackgroundTintList = ColorStateList.ValueOf(palette.CardStroke);
        card.AddView(bar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(6)) { TopMargin = Dp(10) });

        int maxWidth = Math.Min(Math.Max(1, Resources!.DisplayMetrics!.WidthPixels - Dp(24) - insetLeft - insetRight), Dp(420));
        var lp = new FrameLayout.LayoutParams(maxWidth, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Bottom | GravityFlags.CenterHorizontal,
            BottomMargin = Dp(16) + insetBottom,
            LeftMargin = Dp(12) + insetLeft,
            RightMargin = Dp(12) + insetRight
        };
        (sessionRoot as ViewGroup)?.AddView(card, lp);
        activeUploadBanner = card;
        FluentMotion.AnimateEntrance(card, offsetDp: 18f, durationMs: FluentMotion.NormalMs);
        return new UploadProgressOverlay(card, iconTile, iconView, title, percent, detail, bar, cancelBtn, palette);
    }

    void DismissUploadBanner(bool immediate = false, long delayMs = 0)
    {
        var banner = activeUploadBanner;
        if (banner is null) return;
        void Remove()
        {
            if (ReferenceEquals(activeUploadBanner, banner)) activeUploadBanner = null;
            if (banner.Parent is ViewGroup parent) parent.RemoveView(banner);
        }
        if (immediate)
        {
            Remove();
            return;
        }
        void StartFade()
        {
            if (IsDestroyed || !ReferenceEquals(activeUploadBanner, banner)) return;
            FluentMotion.AnimateFadeOut(banner, FluentMotion.FastMs, Remove);
        }
        if (delayMs > 0) uiHandler?.PostDelayed(StartFade, delayMs);
        else StartFade();
    }

    static List<global::Android.Net.Uri> ExtractSelectedUris(Intent? data)
    {
        var uris = new List<global::Android.Net.Uri>();
        if (data?.ClipData is { ItemCount: > 0 } clip)
        {
            for (int i = 0; i < clip.ItemCount; i++)
            {
                if (clip.GetItemAt(i)?.Uri is { Scheme: "content" } itemUri)
                    uris.Add(itemUri);
            }
        }
        else if (data?.Data is { Scheme: "content" } singleUri)
        {
            uris.Add(singleUri);
        }
        return uris;
    }

    protected override async void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != UploadRequest) return;
        var target = pendingUpload;
        pendingUpload = null;
        if (target == null || resultCode != Result.Ok) return;
        var uris = ExtractSelectedUris(data);
        if (uris.Count == 0) return;
        if (session?.Transfers != target || !target.CanUpload || activeUploadCts != null) { ShareMessage("unavailable"); return; }

        var uploadCts = CancellationTokenSource.CreateLinkedTokenSource(target.Token);
        activeUploadCts = uploadCts;
        UploadProgressOverlay? overlay = null;
        int totalFiles = uris.Count;
        int uploadedCount = 0;

        try
        {
            var resolver = ContentResolver!;
            string cache = CacheDir!.AbsolutePath;
            string firstRawName = ResolveDisplayName(resolver, uris[0]);
            string firstSafeName = TransferPaths.SanitizeFileName(firstRawName, $"file-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}");
            string firstLabel = totalFiles > 1 ? $"(1/{totalFiles}) {firstSafeName}" : firstSafeName;
            overlay = ShowUploadBanner(firstLabel, uploadCts);

            for (int i = 0; i < totalFiles; i++)
            {
                uploadCts.Token.ThrowIfCancellationRequested();
                var uri = uris[i];
                string rawName = i == 0 ? firstRawName : ResolveDisplayName(resolver, uri);
                string safeName = i == 0 ? firstSafeName : TransferPaths.SanitizeFileName(rawName, $"file-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{i + 1}");
                string displayLabel = totalFiles > 1 ? $"({i + 1}/{totalFiles}) {safeName}" : safeName;
                int fileIndex = i;

                if (i > 0 && overlay is not null && !IsFinishing && !IsDestroyed)
                {
                    overlay.TitleView.Text = displayLabel;
                    overlay.DetailView.Text = AndroidStrings.Format("share_started", safeName);
                    overlay.PercentView.Text = "0%";
                    overlay.Bar.Progress = 0;
                }

                long lastUiUpdateMs = 0;
                await Task.Run(async () =>
                {
                    await using var opened = await OpenSeekableUploadSourceAsync(resolver, uri, cache, uploadCts.Token);
                    await target.Upload(safeName, opened.Stream, progress: p =>
                    {
                        long now = SystemClock.ElapsedRealtime();
                        if (p.Completed < p.Total && now - lastUiUpdateMs < 90) return;
                        lastUiUpdateMs = now;
                        RunOnUiThread(() =>
                        {
                            if (IsFinishing || IsDestroyed || overlay is null) return;
                            double fraction = p.Total <= 0 ? 1.0 : Math.Clamp((double)p.Completed / p.Total, 0.0, 1.0);
                            FluentMotion.AnimateProgress(overlay.Bar, (int)Math.Round(fraction * 1000.0));
                            overlay.PercentView.Text = $"{Math.Round(fraction * 100.0):0}%";
                            double mbDone = p.Completed / 1048576.0;
                            double mbTotal = p.Total / 1048576.0;
                            double mbps = p.BytesPerSecond / 1048576.0;
                            string prefix = totalFiles > 1 ? $"{fileIndex + 1}/{totalFiles} · " : "";
                            overlay.DetailView.Text = $"{prefix}{mbDone:0.0} / {mbTotal:0.0} MB · {mbps:0.0} MB/s";
                        });
                    }, uploadCts.Token);
                }, uploadCts.Token);

                uploadedCount++;
            }

            if (session?.Transfers == target)
            {
                string doneText = totalFiles > 1
                    ? AndroidStrings.Format("share_done_batch", uploadedCount)
                    : AndroidStrings.Get("share_done");
                if (overlay is not null)
                {
                    FluentMotion.AnimateProgress(overlay.Bar, 1000);
                    overlay.Bar.ProgressTintList = ColorStateList.ValueOf(overlay.Palette.SuccessSubtleText);
                    overlay.IconTile.Background = AndroidTheme.MakeRounded(overlay.Palette.SuccessSubtleBg, Dp(10));
                    overlay.IconView.SetImageResource(Resource.Drawable.ic_fluent_check_circle_24);
                    overlay.IconView.ImageTintList = ColorStateList.ValueOf(overlay.Palette.SuccessSubtleText);
                    overlay.PercentView.Text = "100%";
                    overlay.PercentView.Background = AndroidTheme.MakeRounded(overlay.Palette.SuccessSubtleBg, Dp(999));
                    overlay.PercentView.SetTextColor(overlay.Palette.SuccessSubtleText);
                    overlay.DetailView.Text = doneText;
                    overlay.CancelButton.Visibility = ViewStates.Gone;
                    DismissUploadBanner(delayMs: 1400);
                }
                else
                {
                    Toast.MakeText(this, doneText, ToastLength.Short)?.Show();
                }
            }
            else
            {
                DismissUploadBanner(immediate: true);
            }
        }
        catch (System.OperationCanceledException)
        {
            DismissUploadBanner(immediate: false);
            if (!target.Token.IsCancellationRequested && session?.Transfers == target) ShareMessage("cancelled");
        }
        catch (Exception) when (target.Token.IsCancellationRequested)
        {
            DismissUploadBanner(immediate: true);
        }
        catch (TransferRejectedException rejected)
        {
            DismissUploadBanner(immediate: false);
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
            DismissUploadBanner(immediate: false);
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Warn("RelaxDesk", $"file_upload_failed type={error.GetType().Name}");
            if (session?.Transfers == target) ShareMessage("failed");
        }
        finally
        {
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
        var file = new FileStream(System.IO.Path.Combine(cache, System.IO.Path.GetRandomFileName()), FileMode.CreateNew,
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
}
