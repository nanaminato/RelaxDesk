using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using RelaxDesk.Mobile.Media;
using RelaxDesk.Core.Transfers;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    const int UploadRequest = 4821;
    string? pendingUpload;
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

        ActionRow(Resource.Drawable.ic_fluent_add_24, "share_upload", target.CanUpload && pendingUpload == null, () =>
        {
            if (!target.CanUpload || pendingUpload != null) { ShareMessage("unavailable"); return; }
            using var picker = new Intent(Intent.ActionOpenDocument);
            picker.AddCategory(Intent.CategoryOpenable);
            picker.SetType("*/*");
            picker.PutExtra(Intent.ExtraAllowMultiple, true);
            picker.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
            pendingUpload = target.Host;
            if (!target.SupportsDurableUpload) ShareMessage("legacy");
            StartActivityForResult(picker, UploadRequest);
        });

        ActionRow(Resource.Drawable.ic_fluent_swap_horiz_24, "tasks_title", true, () => StartActivity(typeof(FileTasksActivity)));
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

    UploadProgressOverlay ShowUploadBanner(string fileName, Guid id)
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
            AndroidUploadSources.Jobs.Cancel(id);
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

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != UploadRequest) return;
        string? host = pendingUpload;
        pendingUpload = null;
        if (resultCode != Result.Ok || host == null) return;
        try
        {
            foreach (var uri in ExtractSelectedUris(data)) AndroidUploadSources.Instance.Enqueue(host, uri);
        }
        catch (Exception error) when (error is IOException or Java.Lang.Exception or UnauthorizedAccessException)
        {
            ShareMessage("failed");
        }
    }

    UploadProgressOverlay? overlay;
    Guid bannerId;
    int progressVersion;
    void WatchUploads()
    {
        int version = ++progressVersion;
        long displayed = -1;
        void Tick()
        {
            if (version != progressVersion || IsDestroyed || !foreground || IsFinishing) return;
            if (session?.Transfers is { } target)
            {
                var jobs = AndroidUploadSources.Jobs;
                if (displayed != jobs.Revision)
                {
                    displayed = jobs.Revision;
                    var all = jobs.Snapshot().Where(j => j.Host == target.Host).ToArray();
                    var job = all.FirstOrDefault(j => j.State == UploadState.Running)
                        ?? all.FirstOrDefault(j => j.State == UploadState.Queued)
                        ?? all.LastOrDefault(j => j.Id == bannerId);
                    if (job != null) RenderJob(job, all.Count(j => j.State == UploadState.Completed));
                }
            }
            uiHandler?.PostDelayed(Tick, 150);
        }
        Tick();
    }

    void RenderJob(UploadJob job, int count)
    {
        if (job.State is not (UploadState.Running or UploadState.Queued or UploadState.Completed))
        {
            if (job.State == UploadState.Failed)
                ShareMessage(job.Reason switch
                {
                    "exists" => "failed_exists", "disk-full" => "failed_disk_full",
                    "access-denied" => "failed_access", "resume-unavailable" => "legacy", _ => "failed"
                });
            DismissUploadBanner();
            overlay = null;
            bannerId = default;
            return;
        }
        if (overlay == null || bannerId != job.Id)
        {
            overlay = ShowUploadBanner(job.Path, job.Id);
            bannerId = job.Id;
        }
        bool done = job.State == UploadState.Completed;
        double fraction = done ? 1 : job.Length <= 0 ? 0 : Math.Clamp((double)job.Confirmed / job.Length, 0, 1);
        FluentMotion.AnimateProgress(overlay.Bar, (int)Math.Round(fraction * 1000));
        overlay.PercentView.Text = $"{fraction:P0}";
        if (job.Length >= 0)
            overlay.DetailView.Text = $"{job.Confirmed / 1048576d:0.0} / {job.Length / 1048576d:0.0} MiB · {job.Speed / 1048576d:0.0} MiB/s";
        if (!done) return;
        overlay.Bar.ProgressTintList = ColorStateList.ValueOf(overlay.Palette.SuccessSubtleText);
        overlay.IconTile.Background = AndroidTheme.MakeRounded(overlay.Palette.SuccessSubtleBg, Dp(10));
        overlay.IconView.SetImageResource(Resource.Drawable.ic_fluent_check_circle_24);
        overlay.IconView.ImageTintList = ColorStateList.ValueOf(overlay.Palette.SuccessSubtleText);
        overlay.PercentView.SetTextColor(overlay.Palette.SuccessSubtleText);
        overlay.DetailView.Text = count > 1 ? AndroidStrings.Format("share_done_batch", count) : AndroidStrings.Get("share_done");
        overlay.CancelButton.Visibility = ViewStates.Gone;
        DismissUploadBanner(delayMs: 1400);
        overlay = null;
        bannerId = default;
    }
}
