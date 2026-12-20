using Android.App;
using Android.Content.Res;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Mobile.Media;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;
using Layout = Android.Widget.LinearLayout.LayoutParams;

namespace RelaxDesk.Mobile;

internal sealed class TransferPicker(Activity host)
{
    Dialog? browserDialog;
    public void Dismiss() => browserDialog?.Dismiss();
    int Dp(int value) => FluentUi.Dp(host, value);
    void ShareMessage(string key) => Toast.MakeText(host, AndroidStrings.Get("share_" + key), ToastLength.Short)?.Show();

    // System back (including gesture navigation) cancels the platform dialog.
    // The explicit close button always dismisses the entire browser.
    sealed class BrowserDialog(Activity owner) : Dialog(owner)
    {
        public Func<bool>? NavigateUp { get; set; }
        public override void Cancel()
        {
            if (NavigateUp?.Invoke() != true) base.Cancel();
        }
    }

    sealed class BrowserRows(Activity activity, ThemePalette palette, IReadOnlyList<TransferEntry> items,
        HashSet<int> selected, Action<int> toggle, Action<string>? open) : BaseAdapter<TransferEntry>
    {
        public override int Count => items.Count;
        public override TransferEntry this[int position] => items[position];
        public override long GetItemId(int position) => position;

        sealed class Row : LinearLayout
        {
            readonly CheckBox check;
            readonly ImageView icon, arrow;
            readonly TextView name, detail;
            int index;

            public Row(Activity owner, ThemePalette colors, BrowserRows adapter) : base(owner)
            {
                Orientation = Orientation.Horizontal;
                SetGravity(GravityFlags.CenterVertical);
                SetPadding(0, FluentUi.Dp(owner, 6), 0, FluentUi.Dp(owner, 6));
                Background = AndroidTheme.MakeInteractive(Color.Transparent, FluentUi.Dp(owner, 8), colors.RippleColor);
                icon = FluentUi.Icon(owner, Resource.Drawable.ic_folder_24, colors.AccentSubtleText, 25);
                AddView(icon, new Layout(FluentUi.Dp(owner, 25), FluentUi.Dp(owner, 25)) { LeftMargin = FluentUi.Dp(owner, 6), RightMargin = FluentUi.Dp(owner, 12) });
                var labels = new LinearLayout(owner) { Orientation = Orientation.Vertical };
                name = FluentUi.Text(owner, "", 15, colors.PrimaryText, semibold: true);
                name.SetSingleLine(true);
                name.Ellipsize = global::Android.Text.TextUtils.TruncateAt.Middle;
                detail = FluentUi.Text(owner, "", 13, colors.SecondaryText);
                detail.SetPadding(0, FluentUi.Dp(owner, 3), 0, 0);
                labels.AddView(name);
                labels.AddView(detail);
                AddView(labels, new Layout(0, ViewGroup.LayoutParams.WrapContent, 1));
                arrow = FluentUi.Icon(owner, Resource.Drawable.ic_fluent_chevron_right_24, colors.SecondaryText, 18);
                AddView(arrow);
                check = new CheckBox(owner) { ButtonTintList = ColorStateList.ValueOf(colors.AccentBg) };
                AddView(check, new Layout(FluentUi.Dp(owner, 48), FluentUi.Dp(owner, 48)));
                check.Click += (_, _) => adapter.Toggle(index);
                Click += (_, _) => adapter.Activate(index);
            }

            public void Bind(int position, TransferEntry item, bool chosen, bool browsing)
            {
                index = position;
                name.Text = System.IO.Path.GetFileName(item.Path);
                detail.Text = item.Directory ? AndroidStrings.Get("share_folder") : FileTasksActivity.Size(item.Length);
                icon.SetImageResource(item.Directory ? Resource.Drawable.ic_folder_24 : Resource.Drawable.ic_document_24);
                arrow.Visibility = browsing && item.Directory ? ViewStates.Visible : ViewStates.Gone;
                check.ContentDescription = name.Text;
                check.Checked = chosen;
            }
        }

        void Toggle(int index) => toggle(index);
        void Activate(int index)
        {
            if (items[index].Directory && open != null) open(items[index].Path);
            else toggle(index);
        }

        public override View GetView(int position, View? convertView, ViewGroup? parent)
        {
            var row = convertView as Row ?? new Row(activity, palette, this);
            row.Bind(position, items[position], selected.Contains(position), open != null);
            return row;
        }
    }

    public void Show(SessionTransfers target, DownloadSelection? preview = null, IncomingOffer? offer = null)
    {
        bool browsing = preview == null;
        if (browserDialog != null || !target.CanDownload || browsing && !target.CanBrowse) return;
        string heading = browsing ? "share_browse" : offer != null ? "tasks_from_pc" : "share_download";
        var colors = AndroidTheme.GetPalette(host);
        var dialog = new BrowserDialog(host);
        dialog.SetCanceledOnTouchOutside(false);
        dialog.RequestWindowFeature((int)WindowFeatures.NoTitle);
        var card = FluentUi.Card(host, colors, 18, 16, 12);
        var header = new LinearLayout(host) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.AddView(FluentUi.Text(host, AndroidStrings.Get(heading), 18, colors.PrimaryText, true),
            new Layout(0, Layout.WrapContent, 1));
        var close = FluentUi.IconButton(host, colors, Resource.Drawable.ic_fluent_dismiss_24, AndroidStrings.Get("cancel"));
        close.Click += (_, _) => dialog.Dismiss();
        header.AddView(close);
        card.AddView(header);

        var nav = new LinearLayout(host) { Orientation = Orientation.Horizontal };
        nav.SetGravity(GravityFlags.CenterVertical);
        nav.Background = AndroidTheme.MakeRounded(colors.AccentSubtleBg, Dp(10));
        var up = FluentUi.IconButton(host, colors, Resource.Drawable.ic_fluent_arrow_left_24, AndroidStrings.Get("share_browse_up"));
        var path = FluentUi.Text(host, "", 14, colors.AccentSubtleText, true);
        path.SetSingleLine(true);
        path.Ellipsize = global::Android.Text.TextUtils.TruncateAt.Start;
        var refresh = FluentUi.IconButton(host, colors, Resource.Drawable.ic_fluent_refresh_24, AndroidStrings.Get("share_browse_refresh"));
        nav.AddView(up);
        nav.AddView(path, new Layout(0, Layout.WrapContent, 1));
        nav.AddView(refresh);
        card.AddView(nav, new Layout(Layout.MatchParent, Layout.WrapContent) { TopMargin = Dp(6), BottomMargin = Dp(6) });

        if (!browsing) nav.Visibility = ViewStates.Gone;
        var list = new ListView(host) { DividerHeight = 0 };
        var status = FluentUi.Text(host, "", 15, colors.SecondaryText);
        status.Gravity = GravityFlags.Center;
        card.AddView(list, new Layout(Layout.MatchParent, 0, 1));
        card.AddView(status, new Layout(Layout.MatchParent, 0, 1));
        card.AddView(FluentUi.Divider(host, colors), new Layout(Layout.MatchParent, Dp(1)));
        var footer = new LinearLayout(host) { Orientation = Orientation.Horizontal };
        footer.SetGravity(GravityFlags.CenterVertical);
        var all = FluentUi.Button(host, colors, "");
        var count = FluentUi.Text(host, "", 13, colors.SecondaryText);
        count.Gravity = GravityFlags.Center;
        var save = FluentUi.Button(host, colors, AndroidStrings.Get(offer == null ? "share_save" : "tasks_receive"), primary: true);
        footer.AddView(all);
        footer.AddView(count, new Layout(0, Layout.WrapContent, 1));
        footer.AddView(save);
        card.AddView(footer, new Layout(Layout.MatchParent, Layout.WrapContent) { TopMargin = Dp(10) });
        var destination = FluentUi.Text(host, AndroidStrings.Get("share_destination"), 12, colors.SecondaryText);
        if (preview?.FolderCount > 0) destination.Text += " · " + AndroidStrings.Get("share_folders");
        destination.Gravity = GravityFlags.Center;
        destination.SetPadding(0, Dp(6), 0, 0);
        card.AddView(destination);

        string directory = "";
        var selected = new HashSet<int>();
        DownloadSelection? selection = null;
        BrowserRows? rows = null;
        bool busy = false;
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(target.Token);
        var token = lifetime.Token;
        bool Visible() => browserDialog == dialog && !host.IsDestroyed && !host.IsFinishing && RemoteSessionManager.Current?.Transfers == target;
        void Update()
        {
            int total = selection?.Files.Count ?? 0;
            up.Enabled = !busy && directory.Length > 0;
            up.Alpha = up.Enabled ? 1 : 0.35f;
            refresh.Enabled = !busy;
            save.Enabled = !busy && selected.Count > 0;
            save.Alpha = save.Enabled ? 1 : 0.45f;
            all.Text = AndroidStrings.Get(selected.Count > 0 ? "share_browse_clear" : "share_browse_all");
            all.Enabled = !busy && total > 0 && (selected.Count > 0 || total <= FileTransferManager.MaximumJobs);
            all.Alpha = all.Enabled ? 1 : 0.45f;
            count.Text = total > 0 ? AndroidStrings.Format("share_browse_count", selected.Count, total) : "";
            list.Visibility = !busy && total > 0 ? ViewStates.Visible : ViewStates.Gone;
            status.Visibility = list.Visibility == ViewStates.Visible ? ViewStates.Gone : ViewStates.Visible;
            if (busy) status.Text = AndroidStrings.Get("share_preparing");
            rows?.NotifyDataSetChanged();
        }

        void Toggle(int index)
        {
            if (busy) return;
            if (!selected.Remove(index))
            {
                if (selected.Count == FileTransferManager.MaximumJobs) ShareMessage("queue_full");
                else selected.Add(index);
            }
            Update();
        }

        async Task Load(string folder)
        {
            if (busy || !Visible()) return;
            busy = true;
            directory = folder;
            selected.Clear();
            selection = null;
            list.Adapter = rows = null;
            path.Text = AndroidStrings.Get("share_browse_root") + (folder.Length == 0 ? "" : " / " + folder.Replace("/", " / "));
            Update();
            try
            {
                var result = await Task.Run(() => target.Browse(folder, token), token);
                if (!Visible() || !target.CanBrowse) return;
                selection = result;
                list.Adapter = rows = new BrowserRows(host, colors, result.Files, selected, Toggle, child => _ = Load(child));
                status.Text = AndroidStrings.Get("share_browse_empty");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ObjectDisposedException or
                System.OperationCanceledException or UnauthorizedAccessException or Java.Lang.Exception)
            {
                if (Visible()) status.Text = AndroidStrings.Get("share_browse_failure");
            }
            finally { busy = false; if (Visible()) Update(); }
        }

        void ParentFolder()
        {
            int slash = directory.LastIndexOf('/');
            _ = Load(slash < 0 ? "" : directory[..slash]);
        }
        up.Click += (_, _) => ParentFolder();
        refresh.Click += (_, _) => _ = Load(directory);
        all.Click += (_, _) =>
        {
            if (selection == null || busy) return;
            if (selected.Count > 0) selected.Clear();
            else selected.UnionWith(Enumerable.Range(0, selection.Files.Count));
            Update();
        };
        save.Click += async (_, _) =>
        {
            if (selection is not { } source || selected.Count == 0 || busy || !Visible()) return;
            busy = true;
            Update();
            try
            {
                if (offer != null && !target.Incoming().Contains(offer)) throw new TransferRejectedException("access-denied");
                var indices = selected.Order().ToArray();
                await Task.Run(() => AndroidUploadSources.Jobs.EnqueueDownloadsAsync(source, indices, token), token);
                if (offer != null) target.Dismiss(offer);
                if (!Visible()) return;
                dialog.Dismiss();
                ShareMessage("queued");
                if (host is not FileTasksActivity) host.StartActivity(typeof(FileTasksActivity));
            }
            catch (TransferRejectedException error) when (error.Code == "busy") { if (Visible()) ShareMessage("queue_full"); }
            catch (Exception error) when (error is IOException or InvalidDataException or ObjectDisposedException or
                System.OperationCanceledException or UnauthorizedAccessException or Java.Lang.Exception)
            {
                if (Visible()) Toast.MakeText(host, AndroidStrings.Get(offer != null ? "tasks_sent_error" :
                    browsing ? "share_browse_changed" : "share_download_failed"), ToastLength.Short)?.Show();
            }
            finally { busy = false; if (Visible()) Update(); }
        };

        dialog.NavigateUp = () =>
        {
            if (directory.Length == 0 || busy) return false;
            ParentFolder();
            return true;
        };
        dialog.SetContentView(card);
        dialog.Window!.SetBackgroundDrawableResource(global::Android.Resource.Color.Transparent);
        var disconnect = target.Token.Register(() => host.RunOnUiThread(() =>
        {
            if (browserDialog == dialog) dialog.Dismiss();
        }));
        dialog.DismissEvent += (_, _) =>
        {
            dialog.NavigateUp = null;
            browserDialog = null;
            disconnect.Dispose();
            lifetime.Cancel();
            lifetime.Dispose();
        };
        dialog.Show();
        browserDialog = dialog;
        var metrics = host.Resources!.DisplayMetrics!;
        int height = preview == null ? 680 : 188 + Math.Min(8, preview.Files.Count) * 64;
        dialog.Window.SetLayout(Math.Min(metrics.WidthPixels - Dp(24), Dp(580)),
            Math.Min(metrics.HeightPixels - Dp(72), Dp(height)));
        if (preview == null) _ = Load("");
        else
        {
            selection = preview;
            if (preview.Files.Count <= FileTransferManager.MaximumJobs) selected.UnionWith(Enumerable.Range(0, preview.Files.Count));
            list.Adapter = rows = new BrowserRows(host, colors, preview.Files, selected, Toggle, null);
            Update();
        }
    }
}
