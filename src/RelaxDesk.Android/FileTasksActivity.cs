using Android.App;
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
    UploadJob[] previous = [];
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

    static string Describe(UploadJob job)
    {
        string status = AndroidStrings.Get("tasks_" + job.State);
        string info = job.Length < 0 ? "" : $" · {job.Confirmed / 1048576d:0.00}/{job.Length / 1048576d:0.00} MiB";
        return $"{job.Host[..Math.Min(10, job.Host.Length)]} · {status}{info}";
    }

    void Render(FileTransferManager jobs, RemoteSessionManager? owner, UploadJob[] snapshot)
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
            var title = FluentUi.Text(this, job.Path, 17, palette.PrimaryText, semibold: true);
            title.SetPadding(0, 36, 0, 6);
            list.AddView(title);
            statusViews[job.Id] = FluentUi.Text(this, Describe(job), 14, palette.SecondaryText);
            list.AddView(statusViews[job.Id]);
            string? reason = job.Reason switch
            {
                "restart" or "timeout" => "tasks_" + job.Reason,
                "source-changed" => "tasks_changed", "exists" => "share_failed_exists",
                "disk-full" => "share_failed_disk_full", "access-denied" => "share_failed_access",
                "resume-unavailable" => "share_legacy", _ => null
            };
            if (reason != null) list.AddView(FluentUi.Text(this, AndroidStrings.Get(reason), 14, palette.SecondaryText));
            if (job.State is UploadState.Completed or UploadState.Cancelled or UploadState.Cancelling) continue;
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            if (job.Pending) Add(row, "tasks_pause", () => jobs.Pause(job.Id));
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
