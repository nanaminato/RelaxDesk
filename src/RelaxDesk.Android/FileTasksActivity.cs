using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.OS;
using Android.Views;
using Android.Widget;
using RelaxDesk.Mobile.Media;
using Orientation = Android.Widget.Orientation;
using Layout = Android.Widget.LinearLayout.LayoutParams;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

[Activity(Exported = false, Theme = "@style/Theme.RelaxDesk",
    ConfigurationChanges = global::Android.Content.PM.ConfigChanges.Orientation | global::Android.Content.PM.ConfigChanges.ScreenSize |
        global::Android.Content.PM.ConfigChanges.SmallestScreenSize | global::Android.Content.PM.ConfigChanges.ScreenLayout |
        global::Android.Content.PM.ConfigChanges.UiMode)]
public sealed class FileTasksActivity : Activity
{
    readonly Handler main = new(Looper.MainLooper!);
    readonly Dictionary<Guid, (TextView Info, ProgressBar? Bar)> progress = [];
    ThemePalette colors;
    LinearLayout list = null!, filters = null!;
    ScrollView scroll = null!;
    View sessionButton = null!;
    TransferPicker picker = null!;
    CancellationTokenSource? preview;
    TransferJob[] previous = [];
    IncomingOffer[] incoming = [];
    Guid? sessionId;
    long revision = -1;
    int generation, filter;
    int Dp(int value) => FluentUi.Dp(this, value);
    static string T(string key) => AndroidStrings.Get("tasks_" + key);

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        AndroidStrings.Init(this);
        AndroidTheme.Init(this);
        colors = AndroidTheme.GetPalette(this);
        picker = new(this);
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        page.SetBackgroundColor(colors.PageBackground);
        page.SetOnApplyWindowInsetsListener(new MainActivity.InsetsListener((top, bottom, left, right) =>
            page.SetPadding(left, top, right, bottom)));
        var header = Row();
        header.SetPadding(Dp(6), Dp(6), Dp(10), Dp(6));
        var back = FluentUi.IconButton(this, colors, Resource.Drawable.ic_fluent_arrow_left_24, AndroidStrings.Get("settings_back"));
        back.Click += (_, _) => Finish();
        header.AddView(back);
        var title = FluentUi.Text(this, T("title"), 22, colors.PrimaryText, true);
        title.SetSingleLine(true);
        title.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        header.AddView(title, new Layout(0, -2, 1) { LeftMargin = Dp(6) });
        sessionButton = FluentUi.IconButton(this, colors, Resource.Drawable.ic_fluent_desktop_24, T("return"), colors.AccentSubtleText);
        sessionButton.Click += (_, _) =>
        {
            if (RemoteSessionManager.Current is { } current) { StartActivity(current.Launch); Finish(); }
        };
        header.AddView(sessionButton);
        page.AddView(header);
        int width = Math.Min(Dp(760), Math.Max(1, Resources!.DisplayMetrics!.WidthPixels - Dp(32)));
        filters = Row();
        filters.SetPadding(Dp(4), Dp(4), Dp(4), Dp(4));
        filters.Background = AndroidTheme.MakeRounded(colors.CardBackground, Dp(12), colors.CardStroke, Dp(1));
        page.AddView(filters, new Layout(width, -2) { Gravity = GravityFlags.CenterHorizontal, BottomMargin = Dp(6) });
        scroll = FluentUi.CreateScrollView(this, fillViewport: true, padBottomDp: 18);
        list = new LinearLayout(this) { Orientation = Orientation.Vertical };
        scroll.AddView(list, new FrameLayout.LayoutParams(width, -2) { Gravity = GravityFlags.CenterHorizontal });
        page.AddView(scroll, new Layout(-1, 0, 1));
        SetContentView(page);
        AndroidTheme.ApplyWindowChrome(this);
        page.RequestApplyInsets();
        RenderFilters();
    }

    LinearLayout Row()
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        return row;
    }

    void RenderFilters()
    {
        filters.RemoveAllViews();
        string[] keys = ["all", "download", "upload"];
        for (int i = 0; i < keys.Length; i++)
        {
            int index = i;
            bool active = filter == i;
            var tab = FluentUi.Text(this, T(keys[i]), 14, active ? colors.AccentSubtleText : colors.SecondaryText, active);
            tab.Selected = active;
            tab.Gravity = GravityFlags.Center;
            tab.Background = AndroidTheme.MakeInteractive(active ? colors.AccentSubtleBg : colors.CardBackground,
                Dp(9), colors.RippleColor);
            tab.Click += (_, _) =>
            {
                filter = index;
                RenderFilters();
                Refresh(force: true);
                scroll.ScrollTo(0, 0);
            };
            filters.AddView(tab, new Layout(0, Dp(44), 1));
        }
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        colors = AndroidTheme.GetPalette(this);
        AndroidTheme.ApplyWindowChrome(this);
        RenderFilters();
        Refresh(force: true);
    }

    protected override void OnStart()
    {
        base.OnStart();
        int current = ++generation;
        void Tick()
        {
            if (current != generation || IsDestroyed || IsFinishing) return;
            Refresh();
            main.PostDelayed(Tick, 500);
        }
        Refresh(force: true);
        main.PostDelayed(Tick, 500);
    }

    protected override void OnStop()
    {
        ++generation;
        preview?.Cancel();
        picker.Dismiss();
        base.OnStop();
    }

    void Refresh(bool force = false)
    {
        var jobs = AndroidUploadSources.Jobs;
        var owner = RemoteSessionManager.Current;
        var offers = owner?.Transfers?.Incoming() ?? [];
        force |= sessionId != owner?.SessionId || !incoming.SequenceEqual(offers);
        if (!force && jobs.Revision == revision) return;
        revision = jobs.Revision;
        var snapshot = jobs.Snapshot();
        if (force || !previous.Select(j => (j.Id, j.State, j.Reason))
            .SequenceEqual(snapshot.Select(j => (j.Id, j.State, j.Reason))))
        {
            sessionId = owner?.SessionId;
            incoming = offers;
            Render(jobs, owner, snapshot);
        }
        foreach (var job in snapshot)
        {
            if (!progress.TryGetValue(job.Id, out var views)) continue;
            bool completed = job.State == TransferState.Completed;
            string info = job.Length < 0 ? "" : completed ? Size(job.Length) : $"{Size(job.Confirmed)} / {Size(job.Length)}";
            if (job.Speed > 0 && job.State == TransferState.Running) info += $"  ·  {Size((long)job.Speed)}/s";
            if (views.Bar != null && job.Length > 0)
            {
                double ratio = Math.Clamp((double)job.Confirmed / job.Length, 0, 1);
                FluentMotion.AnimateProgress(views.Bar, (int)Math.Round(ratio * 1000));
                info += $"  ·  {ratio:P0}";
            }
            string direction = T(job.Download ? "download" : "upload");
            views.Info.Text = info.Length == 0 ? direction : $"{direction}  ·  {info}";
        }
        previous = snapshot;
    }

    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1048576 => $"{bytes / 1024d:0.0} KiB",
        < 1073741824 => $"{bytes / 1048576d:0.00} MiB",
        _ => $"{bytes / 1073741824d:0.00} GiB"
    };

    void OpenDownload(string location, bool share)
    {
        try
        {
            var uri = global::Android.Net.Uri.Parse(location)!;
            if (uri.Scheme != "content" || uri.Authority != "media") throw new IOException();
            var mime = ContentResolver!.GetType(uri) ?? "application/octet-stream";
            var intent = new Intent(share ? Intent.ActionSend : Intent.ActionView);
            if (share)
            {
                intent.SetType(mime);
                intent.PutExtra(Intent.ExtraStream, uri);
                intent.ClipData = ClipData.NewRawUri("", uri);
            }
            else intent.SetDataAndType(uri, mime);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission);
            StartActivity(share ? Intent.CreateChooser(intent, AndroidStrings.Get("tasks_share")) : intent);
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or IOException)
        { Toast.MakeText(this, AndroidStrings.Get("tasks_open_failed"), ToastLength.Short)?.Show(); }
    }

    LinearLayout Card()
    {
        var card = FluentUi.Card(this, colors, 14, 16, 14);
        list.AddView(card, new Layout(-1, -2) { TopMargin = Dp(8) });
        return card;
    }

    void AddButton(LinearLayout row, string action, Action callback, bool primary = false)
    {
        var button = FluentUi.Button(this, colors, T(action), primary, heightDp: 38, textSp: 13);
        button.Click += (_, _) =>
        {
            try { callback(); }
            catch (IOException) { Toast.MakeText(this, AndroidStrings.Get("share_failed"), ToastLength.Short)?.Show(); }
        };
        row.AddView(button, new Layout(-2, -2) { LeftMargin = row.ChildCount == 0 ? 0 : Dp(8) });
    }

    async Task Review(SessionTransfers target, IncomingOffer offer, View actions)
    {
        if (preview != null) return;
        int current = generation;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(target.Token);
        preview = pending;
        pending.CancelAfter(TimeSpan.FromSeconds(30));
        actions.Alpha = 0.45f;
        try
        {
            var selection = await Task.Run(() => target.Review(offer, pending.Token), pending.Token);
            if (current == generation && RemoteSessionManager.Current?.Transfers == target && target.Incoming().Contains(offer))
                picker.Show(target, selection, offer);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.OperationCanceledException or
            ObjectDisposedException or UnauthorizedAccessException or Java.Lang.Exception)
        {
            if (current == generation) Toast.MakeText(this, T(target.Incoming().Contains(offer) ?
                "sent_error" : "expired_offer"), ToastLength.Short)?.Show();
        }
        finally { preview = null; actions.Alpha = 1; }
    }

    void Render(FileTransferManager jobs, RemoteSessionManager? owner, TransferJob[] snapshot)
    {
        list.RemoveAllViews();
        progress.Clear();
        sessionButton.Visibility = owner == null ? ViewStates.Gone : ViewStates.Visible;
        if (filter != 2 && owner?.Transfers is { } target)
        {
            foreach (var offer in incoming.Reverse())
            {
                var card = Card();
                card.Background = AndroidTheme.MakeRounded(colors.AccentSubtleBg, Dp(14));
                var row = Row();
                row.AddView(FluentUi.IconTile(this, colors, Resource.Drawable.ic_fluent_desktop_24, 40, 22, colors.CardBackground));
                row.AddView(FluentUi.Text(this, AndroidStrings.Format("tasks_incoming", offer.Count), 16, colors.PrimaryText, true),
                    new Layout(0, -2, 1) { LeftMargin = Dp(12) });
                card.AddView(row);
                var actions = Row();
                actions.SetGravity(GravityFlags.End);
                AddButton(actions, "decline", () => { target.Dismiss(offer); Refresh(); });
                AddButton(actions, "review", () => _ = Review(target, offer, actions), true);
                if (Resources!.Configuration!.ScreenWidthDp >= 560) row.AddView(actions);
                else card.AddView(actions, new Layout(-1, -2) { TopMargin = Dp(8) });
            }
        }
        var filtered = snapshot.Where(job => filter == 0 || job.Download == (filter == 1)).ToArray();
        foreach (bool active in new[] { true, false })
        {
            var group = filtered.Where(job => (job.Pending || job.State == TransferState.Paused ||
                job.State == TransferState.Failed && CanRetry(job)) == active).ToArray();
            if (group.Length == 0) continue;
            if (!active) Array.Reverse(group);
            list.AddView(FluentUi.SectionLabel(this, colors, $"{T(active ? "active" : "history")}  ·  {group.Length}"));
            foreach (var job in group) RenderJob(jobs, job);
        }
        if (list.ChildCount == 0)
        {
            list.SetGravity(GravityFlags.Center);
            list.AddView(FluentUi.IconTile(this, colors, Resource.Drawable.ic_fluent_swap_horiz_24, 64, 30));
            list.AddView(FluentUi.Text(this, T("empty"), 16, colors.SecondaryText, true),
                new Layout(-2, -2) { TopMargin = Dp(16) });
        }
        else list.SetGravity(GravityFlags.Top);
    }

    static bool CanRetry(TransferJob job) => !job.Download || job.Durable &&
        job.Reason is not ("resume-unavailable" or "source-changed" or "access-denied" or "invalid-data");

    void RenderJob(FileTransferManager jobs, TransferJob job)
    {
        var card = Card();
        var row = Row();
        bool done = job.State == TransferState.Completed;
        bool paused = job.State is TransferState.Paused or TransferState.Waiting;
        var (bg, fg) = job.State switch
        {
            TransferState.Completed => (colors.SuccessSubtleBg, colors.SuccessSubtleText),
            TransferState.Failed => (colors.DangerSubtleBg, colors.DangerSubtleText),
            TransferState.Cancelled => (colors.ButtonNeutralBg, colors.SecondaryText),
            _ when paused => (colors.WarningSubtleBg, colors.WarningSubtleText),
            _ => (colors.AccentSubtleBg, colors.AccentSubtleText)
        };
        int icon = job.Folder ? Resource.Drawable.ic_folder_24 : job.Download ? Resource.Drawable.ic_download_24 : Resource.Drawable.ic_upload_24;
        row.AddView(FluentUi.IconTile(this, colors, icon, 40, 21));
        var labels = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var name = FluentUi.Text(this, job.Path, 16, colors.PrimaryText, true);
        name.LongClick += (_, _) => Toast.MakeText(this, job.Path + " · " + job.Host[..Math.Min(job.Host.Length, 10)], ToastLength.Long)?.Show();
        name.SetSingleLine(true);
        name.Ellipsize = global::Android.Text.TextUtils.TruncateAt.Middle;
        labels.AddView(name);
        var info = FluentUi.Text(this, "", 13, colors.SecondaryText);
        labels.AddView(info, new Layout(-1, -2) { TopMargin = Dp(4) });
        row.AddView(labels, new Layout(0, -2, 1) { LeftMargin = Dp(12), RightMargin = Dp(8) });
        row.AddView(FluentUi.Chip(this, T(job.State.ToString()), bg, fg));
        card.AddView(row);

        ProgressBar? bar = null;
        if (job.State is TransferState.Running or TransferState.Paused or TransferState.Waiting)
        {
            bar = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
            {
                Max = 1000, Indeterminate = job.Length < 0 && !paused,
                ProgressTintList = ColorStateList.ValueOf(fg),
                ProgressBackgroundTintList = ColorStateList.ValueOf(colors.CardStroke)
            };
            card.AddView(bar, new Layout(-1, Dp(6)) { TopMargin = Dp(12) });
        }
        progress[job.Id] = (info, bar);

        string? caption = done && job.Download
            ? AndroidStrings.Get("share_saved") + (job.Folder ? "/" + job.Path : "")
            : Failure(job);
        if (caption != null)
            card.AddView(FluentUi.Text(this, caption, 13, job.State == TransferState.Failed ? fg : colors.SecondaryText),
                new Layout(-1, -2) { TopMargin = Dp(10) });

        var actions = Row();
        actions.SetGravity(GravityFlags.End);
        if (done && job.Download && job.LocalUri is { } uri)
        {
            AddButton(actions, "share", () => OpenDownload(uri, true));
            AddButton(actions, "open", () => OpenDownload(uri, false), true);
        }
        else if (!done && job.State is not (TransferState.Cancelled or TransferState.Cancelling) &&
            (job.Pending || CanRetry(job)))
        {
            AddButton(actions, "cancel", () => jobs.Cancel(job.Id));
            if (CanRetry(job))
            {
                if (job.Pending) AddButton(actions, "pause", () => jobs.Pause(job.Id));
                else AddButton(actions, "resume", () =>
                {
                    if (RemoteSessionManager.Current?.HostIdentity != job.Host)
                        Toast.MakeText(this, T("connect"), ToastLength.Short)?.Show();
                    else jobs.Resume(job.Id);
                }, true);
            }
        }
        if (actions.ChildCount != 0)
        {
            if (Resources!.Configuration!.ScreenWidthDp >= 680)
                row.AddView(actions, new Layout(-2, -2) { LeftMargin = Dp(16) });
            else card.AddView(actions, new Layout(-1, -2) { TopMargin = Dp(10) });
        }
    }

    static string? Failure(TransferJob job)
    {
        string? key = job.Download && job.State == TransferState.Failed ? job.Reason switch
        {
            "disk-full" => "share_no_space", "invalid-data" => "share_integrity",
            "access-denied" when job.FromBrowser => "share_browse_failure",
            _ when job.FromBrowser => "share_browse_changed",
            _ when job.FromSendTo => "tasks_sent_error",
            "source-changed" => "tasks_changed", "expired" or "access-denied" or "resume-unavailable" => "share_expired",
            _ => "share_download_failed"
        } : job.Reason switch
        {
            "restart" or "timeout" => "tasks_" + job.Reason,
            "source-changed" => "tasks_changed", "exists" => "share_failed_exists",
            "disk-full" => "share_failed_disk_full", "access-denied" => "share_failed_access",
            "resume-unavailable" => "share_legacy", _ => null
        };
        return key == null ? null : AndroidStrings.Get(key);
    }
}
