using Android.App;
using Android.Content;
using Android.OS;
using Android.Widget;
using RelaxDesk.Mobile.Media;
using Orientation = Android.Widget.Orientation;

namespace RelaxDesk.Mobile;

[Activity(Exported = false, Theme = "@android:style/Theme.DeviceDefault.NoActionBar")]
public sealed class FileTasksActivity : Activity
{
    readonly Handler main = new(Looper.MainLooper!);
    LinearLayout list = null!;
    long revision = -1;
    readonly Dictionary<Guid, TextView> statusViews = [];
    TransferJob[] previous = [];
    Guid? sessionId;
    int generation;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        AndroidStrings.Init(this);
        AndroidTheme.Init(this);
        var scroll = new ScrollView(this);
        list = new LinearLayout(this) { Orientation = Orientation.Vertical };
        int space = (int)(Resources!.DisplayMetrics!.Density * 20);
        list.SetPadding(space, space * 3, space, space * 3);
        scroll.SetBackgroundColor(AndroidTheme.GetPalette(this).PageBackground);
        scroll.AddView(list);
        SetContentView(scroll);
    }

    protected override void OnStart()
    {
        base.OnStart();
        int current = ++generation;
        void Refresh()
        {
            if (current != generation || IsDestroyed || IsFinishing) return;
            var jobs = AndroidUploadSources.Jobs;
            var owner = RemoteSessionManager.Current;
            if (jobs.Revision != revision || sessionId != owner?.SessionId)
            {
                revision = jobs.Revision;
                var snapshot = jobs.Snapshot();
                if (list.ChildCount == 0 || sessionId != owner?.SessionId || !previous.Select(j => (j.Id, j.State, j.Reason))
                    .SequenceEqual(snapshot.Select(j => (j.Id, j.State, j.Reason))))
                {
                    sessionId = owner?.SessionId;
                    Render(jobs, owner, snapshot);
                }
                else
                {
                    foreach (var job in snapshot)
                        statusViews[job.Id].Text = Describe(job);
                }
                previous = snapshot;
            }
            main.PostDelayed(Refresh, 600);
        }
        Refresh();
    }

    protected override void OnStop() { ++generation; base.OnStop(); }

    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1048576 => $"{bytes / 1024d:0.0} KiB",
        < 1073741824 => $"{bytes / 1048576d:0.00} MiB",
        _ => $"{bytes / 1073741824d:0.00} GiB"
    };

    static string Describe(TransferJob job)
    {
        string status = AndroidStrings.Get("tasks_" + job.State);
        string info = job.Length < 0 ? "" : $" · {Size(job.Confirmed)} / {Size(job.Length)}";
        if (job.Speed > 0) info += $" · {Size((long)job.Speed)}/s";
        return $"{job.Host[..Math.Min(10, job.Host.Length)]} · {status}{info}";
    }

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

    void Render(FileTransferManager jobs, RemoteSessionManager? owner, TransferJob[] snapshot)
    {
        var palette = AndroidTheme.GetPalette(this);
        list.RemoveAllViews();
        list.AddView(FluentUi.Text(this, AndroidStrings.Get("tasks_title"), 24, palette.PrimaryText, semibold: true));
        void Add(LinearLayout row, string key, Action action)
        {
            var button = new Button(this) { Text = AndroidStrings.Get(key) };
            button.SetAllCaps(false);
            button.SetTextColor(palette.AccentSubtleText);
            button.Background = AndroidTheme.MakeInteractive(palette.AccentSubtleBg, 14, palette.RippleColor);
            button.Click += (_, _) =>
            {
                try { action(); revision = -1; }
                catch (IOException) { Toast.MakeText(this, AndroidStrings.Get("share_failed"), ToastLength.Short)?.Show(); }
            };
            row.AddView(button);
        }
        if (owner != null) Add(list, "tasks_return", () => { StartActivity(owner.Launch); Finish(); });
        statusViews.Clear();
        if (snapshot.Length == 0)
            list.AddView(FluentUi.Text(this, AndroidStrings.Get("tasks_empty"), 16, palette.SecondaryText));
        foreach (var job in snapshot)
        {
            var title = FluentUi.Text(this, (job.Download ? "↓ " : "↑ ") + job.Path + (job.Folder ? "/" : ""), 17, palette.PrimaryText, semibold: true);
            title.SetPadding(0, 36, 0, 6);
            list.AddView(title);
            statusViews[job.Id] = FluentUi.Text(this, Describe(job), 14, palette.SecondaryText);
            list.AddView(statusViews[job.Id]);
            if (job.Download && job.State == TransferState.Completed)
            {
                list.AddView(FluentUi.Text(this, AndroidStrings.Get("share_saved") + (job.Folder ? "/" + job.Path : ""), 14, palette.SecondaryText));
                if (job.LocalUri is not { } uri) continue;
                var actions = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                Add(actions, "tasks_open", () => OpenDownload(uri, false));
                Add(actions, "tasks_share", () => OpenDownload(uri, true));
                list.AddView(actions);
                continue;
            }
            string? reason = job.Download && job.State == TransferState.Failed ? job.Reason switch
            {
                "disk-full" => "share_no_space", "invalid-data" => "share_integrity",
                "access-denied" when job.FromBrowser => "share_browse_failure",
                _ when job.FromBrowser => "share_browse_changed",
                "source-changed" => "tasks_changed", "expired" or "access-denied" or "resume-unavailable" => "share_expired",
                _ => "share_download_failed"
            } : job.Reason switch
            {
                "restart" or "timeout" => "tasks_" + job.Reason,
                "source-changed" => "tasks_changed", "exists" => "share_failed_exists",
                "disk-full" => "share_failed_disk_full", "access-denied" => "share_failed_access",
                "resume-unavailable" => "share_legacy", _ => null
            };
            if (reason != null) list.AddView(FluentUi.Text(this, AndroidStrings.Get(reason), 14, palette.SecondaryText));
            if (job.State is TransferState.Completed or TransferState.Cancelled or TransferState.Cancelling) continue;
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            if (job.Download && (!job.Durable || job.Reason is "resume-unavailable" or "source-changed" or "access-denied" or "invalid-data"))
            {
                if (!job.Pending && !job.Durable) continue;
            }
            else if (job.Pending) Add(row, "tasks_pause", () => jobs.Pause(job.Id));
            else Add(row, "tasks_resume", () =>
            {
                if (owner?.HostIdentity != job.Host)
                    Toast.MakeText(this, AndroidStrings.Get("tasks_connect"), ToastLength.Short)?.Show();
                else jobs.Resume(job.Id);
            });
            Add(row, "tasks_cancel", () => jobs.Cancel(job.Id));
            list.AddView(row);
        }
    }
}
