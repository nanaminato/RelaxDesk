using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using Orientation = Android.Widget.Orientation;
using OperationCanceledException = System.OperationCanceledException;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

/// <summary>
/// PC list home screen backed by Resources/layout/activity_main.xml,
/// multi-language strings, Light/Dark/System theme, and responsive grid layout.
/// </summary>
[Activity(
    Label = "RelaxDesk",
    MainLauncher = true,
    Exported = true,
    Theme = "@style/Theme.RelaxDesk",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.UiMode)]
public sealed partial class MainActivity : Activity
{
    View root = null!;
    LinearLayout appBar = null!;
    View appBarDivider = null!;
    TextView mainTitle = null!;
    LinearLayout contentColumn = null!;
    LinearLayout pcListContainer = null!;
    Button btnAddPc = null!;
    ImageButton btnTransfers = null!;
    ImageButton btnMoreMenu = null!;
    TextView txtSectionTitle = null!;

    int insetTop, insetBottom, insetLeft, insetRight;
    int currentColumns = 1;
    bool openingSession;
    bool presenceForeground;
    CancellationTokenSource? presenceScan;
    AndroidDefaultNetworkWatch? presenceNetwork;
    readonly SemaphoreSlim presenceSlots = new(4);
    readonly Dictionary<Guid, (long LastWriteTicks, Bitmap Bitmap)> thumbnailCache = new();
    int thumbnailGeneration;
    const int ScanConnectionQrRequest = 21;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        AndroidStrings.Init(this);
        DiagnosticLogPreference.Load(this);
        AndroidTheme.Init(this);
        SetContentView(Resource.Layout.activity_main);

        root = FindViewById<View>(Resource.Id.main_root)!;
        appBar = FindViewById<LinearLayout>(Resource.Id.main_app_bar)!;
        appBarDivider = FindViewById<View>(Resource.Id.main_app_bar_divider)!;
        mainTitle = FindViewById<TextView>(Resource.Id.main_title)!;
        contentColumn = FindViewById<LinearLayout>(Resource.Id.main_content_column)!;
        pcListContainer = FindViewById<LinearLayout>(Resource.Id.pc_list_container)!;
        btnAddPc = FindViewById<Button>(Resource.Id.btn_add_pc)!;
        btnMoreMenu = FindViewById<ImageButton>(Resource.Id.btn_more_menu)!;
        txtSectionTitle = FindViewById<TextView>(Resource.Id.txt_section_title)!;

        // Android 15+ edge-to-edge: apply system bar & display cutout insets cleanly.
        root.SetOnApplyWindowInsetsListener(new InsetsListener((top, bottom, left, right) =>
        {
            insetTop = top;
            insetBottom = bottom;
            insetLeft = left;
            insetRight = right;
            ApplyResponsiveLayout();
        }));

        btnAddPc.Click += (_, _) => ShowAddComputer();
        btnTransfers = FluentUi.IconButton(this, AndroidTheme.GetPalette(this),
            Resource.Drawable.ic_fluent_swap_horiz_24, AndroidStrings.Get("tasks_title"), AndroidTheme.GetPalette(this).PrimaryText, 42);
        btnTransfers.Click += (_, _) => StartActivity(typeof(FileTasksActivity));
        appBar.AddView(btnTransfers, appBar.IndexOfChild(btnMoreMenu));
        btnMoreMenu.Click += (_, _) => StartActivity(typeof(SettingsActivity));

        ApplyLocalization();
        ApplyTheme();
        ApplyResponsiveLayout();
        RefreshPcList();
    }

    protected override void OnResume()
    {
        base.OnResume();
        presenceForeground = true;
        AndroidDefaultNetworkWatch? watch = null;
        watch = AndroidDefaultNetworkWatch.Start(this, () => true, () => RunOnUiThread(() =>
        {
            if (presenceForeground && ReferenceEquals(presenceNetwork, watch)) RefreshPcList();
        }));
        presenceNetwork = watch;
        openingSession = false;
        AndroidStrings.Init(this);
        AndroidTheme.Init(this);
        ApplyLocalization();
        ApplyTheme();
        ApplyResponsiveLayout();
        RefreshPcList();
    }

    protected override void OnPause()
    {
        presenceForeground = false;
        presenceNetwork?.Dispose();
        presenceNetwork = null;
        presenceScan?.Cancel();
        presenceScan?.Dispose();
        presenceScan = null;
        base.OnPause();
    }

    void DisposeThumbnailCache()
    {
        foreach (var entry in thumbnailCache.Values) entry.Bitmap.Dispose();
        thumbnailCache.Clear();
    }

    void PruneThumbnailCache(IReadOnlyList<SavedHostEntry> hosts)
    {
        if (!DeviceThumbnailStore.IsEnabled(this) || hosts.Count == 0)
        {
            DisposeThumbnailCache();
            return;
        }
        HashSet<Guid> activeIds = new(hosts.Count);
        foreach (var host in hosts)
            if (host.Id != Guid.Empty) activeIds.Add(host.Id);

        List<Guid>? stale = null;
        foreach (var id in thumbnailCache.Keys)
        {
            if (!activeIds.Contains(id))
            {
                stale ??= [];
                stale.Add(id);
            }
        }
        if (stale is not null)
        {
            foreach (var id in stale)
            {
                if (thumbnailCache.Remove(id, out var removed))
                    removed.Bitmap.Dispose();
            }
        }
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        ApplyTheme();
        ApplyResponsiveLayout();
        RefreshPcList();
    }

    void ApplyLocalization()
    {
        btnAddPc.Text = AndroidStrings.Get("add_pc");
        btnTransfers.ContentDescription = AndroidStrings.Get("tasks_title");
        btnMoreMenu.ContentDescription = AndroidStrings.Get("settings_title");
        txtSectionTitle.Text = AndroidStrings.Get("saved_pcs");
    }

    void ApplyTheme()
    {
        var p = AndroidTheme.GetPalette(this);
        AndroidTheme.ApplyWindowChrome(this);

        root.SetBackgroundColor(p.PageBackground);
        appBar.SetBackgroundColor(p.AppBarBackground);
        appBarDivider.SetBackgroundColor(p.AppBarDivider);
        mainTitle.SetTextColor(p.PrimaryText);
        txtSectionTitle.SetTextColor(p.SecondaryText);

        btnAddPc.SetTextColor(p.AccentText);
        btnAddPc.Background = AndroidTheme.MakeInteractive(p.AccentBg, Dp(8), Color.ParseColor("#33FFFFFF"));
        btnAddPc.SetTypeface(Typeface.Default, TypefaceStyle.Bold);

        btnTransfers.ImageTintList = ColorStateList.ValueOf(p.PrimaryText);
        btnTransfers.Background = AndroidTheme.MakeInteractive(Color.Transparent, Dp(21), p.RippleColor);

        btnMoreMenu.ImageTintList = ColorStateList.ValueOf(p.PrimaryText);
        btnMoreMenu.Background = AndroidTheme.MakeInteractive(Color.Transparent, Dp(21), p.RippleColor);
    }

    void ApplyResponsiveLayout()
    {
        var dm = Resources!.DisplayMetrics!;
        float density = Math.Max(1f, dm.Density);
        int safeWidthPx = Math.Max(1, dm.WidthPixels - insetLeft - insetRight);
        float widthDp = safeWidthPx / density;

        bool compact = widthDp < 360f;
        int horizPad = Dp(compact ? 12 : 16);
        int appBarStart = Dp(compact ? 14 : 18);
        int appBarEnd = Dp(compact ? 10 : 12);

        appBar.SetPadding(appBarStart + insetLeft, Dp(8) + insetTop, appBarEnd + insetRight, Dp(8));
        root.SetPadding(0, 0, 0, insetBottom);

        int maxContentWidthPx = Dp(960);
        int targetWidth = safeWidthPx > maxContentWidthPx ? maxContentWidthPx : ViewGroup.LayoutParams.MatchParent;
        var colLp = contentColumn.LayoutParameters ?? new LinearLayout.LayoutParams(targetWidth, ViewGroup.LayoutParams.WrapContent);
        if (colLp.Width != targetWidth)
        {
            colLp.Width = targetWidth;
            contentColumn.LayoutParameters = colLp;
        }

        int sidePad = horizPad + (targetWidth == ViewGroup.LayoutParams.MatchParent ? Math.Max(insetLeft, insetRight) : 0);
        txtSectionTitle.SetPadding(sidePad + Dp(4), Dp(16), sidePad + Dp(4), Dp(8));
        pcListContainer.SetPadding(sidePad, Dp(4), sidePad, Dp(24));

        currentColumns = widthDp >= 1100f ? 3 : widthDp >= 700f ? 2 : 1;
    }

    void ShowAddComputer()
    {
        var builder = AndroidTheme.CreateDialogBuilder(this);
        var context = builder.Context!;
        var palette = AndroidTheme.GetPalette(this);
        var panel = new LinearLayout(context) { Orientation = Orientation.Vertical };
        panel.SetPadding(Dp(16), Dp(14), Dp(16), Dp(6));
        var heading = FluentUi.Text(context, AndroidStrings.Get("dialog_add_pc"), 19, palette.PrimaryText, semibold: true);
        heading.SetPadding(Dp(6), 0, 0, Dp(8));
        panel.AddView(heading);
        AlertDialog? chooser = null;
        void Choice(int iconResource, string key, Action action)
        {
            var row = new LinearLayout(context) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(Dp(4), Dp(8), Dp(4), Dp(8));
            row.SetMinimumHeight(Dp(60));
            row.Background = AndroidTheme.MakeInteractive(Color.Transparent, Dp(10), palette.RippleColor);
            row.AddView(FluentUi.IconTile(context, palette, iconResource, 40, 22),
                new LinearLayout.LayoutParams(Dp(40), Dp(40)) { RightMargin = Dp(12) });
            row.AddView(FluentUi.Text(context, AndroidStrings.Get(key), 15.5f, palette.PrimaryText, semibold: true),
                new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            row.AddView(FluentUi.Icon(context, Resource.Drawable.ic_fluent_chevron_right_24, palette.SecondaryText, 20),
                new LinearLayout.LayoutParams(Dp(20), Dp(20)) { LeftMargin = Dp(6) });
            row.Click += (_, _) =>
            {
                chooser?.Dismiss();
                action();
            };
            panel.AddView(row, new LinearLayout.LayoutParams(-1, -2));
        }
        Choice(Resource.Drawable.ic_fluent_desktop_24, "Directory.UseDirect", () => ShowHostDialog(null));
        Choice(Resource.Drawable.ic_fluent_dns_24, "Directory.ViewerEntry", () => ShowDirectoryDialog());
        Choice(Resource.Drawable.ic_fluent_qr_code_24, "qr_scan",
            () => StartActivityForResult(typeof(ConnectionQrScannerActivity), ScanConnectionQrRequest));
        builder.SetView(panel)!.SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { });
        chooser = builder.Create()!;
        chooser.Show();
        int width = Math.Min(Dp(460), Resources!.DisplayMetrics!.WidthPixels - Dp(24));
        chooser.Window?.SetLayout(Math.Max(1, width), ViewGroup.LayoutParams.WrapContent);
        if (chooser.GetButton((int)DialogButtonType.Negative) is { } cancelButton)
            cancelButton.SetTextColor(palette.AccentBg);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != ScanConnectionQrRequest || resultCode != Result.Ok ||
            ConnectionQr.Parse(data?.GetStringExtra(ConnectionQrScannerActivity.ResultText)) is not { } connection)
            return;

        // The result is delivered before the home activity resumes.
        var labels = connection.Addresses.Select(address => new System.Net.IPEndPoint(
            System.Net.IPAddress.Parse(address), connection.Port).ToString()).ToList();
        int relayIndex = labels.Count;
        if (connection.Relay is { } relay)
            labels.Add(AndroidStrings.Format("Directory.RelaySelected", relay.DeviceId));
        int manualIndex = labels.Count;
        labels.Add(AndroidStrings.Get("qr_manual"));
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("qr_choose_route"))!
            .SetItems(labels.ToArray(), (_, e) =>
            {
                if (e.Which == manualIndex)
                    ShowHostDialog(null, scannedPort: connection.Port, connectAfterSave: true);
                else if (e.Which == relayIndex && connection.Relay is { } route)
                    ShowDirectoryDialog(scanned: route);
                else
                    ShowHostDialog(null, connection.Addresses[e.Which], connection.Port, connectAfterSave: true);
            })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void RefreshPcList()
    {
        presenceScan?.Cancel();
        presenceScan?.Dispose();
        presenceScan = presenceForeground ? new CancellationTokenSource() : null;
        int thumbGen = ++thumbnailGeneration;
        pcListContainer.RemoveAllViews();
        var p = AndroidTheme.GetPalette(this);
        var hosts = ConnectionStore.Load(this);
        PruneThumbnailCache(hosts);
        if (hosts.Count == 0)
        {
            var empty = new LinearLayout(this) { Orientation = Orientation.Vertical };
            empty.SetGravity(GravityFlags.CenterHorizontal);
            empty.SetPadding(Dp(24), Dp(56), Dp(24), Dp(56));
            empty.AddView(FluentUi.IconTile(this, p, Resource.Drawable.ic_fluent_desktop_24, 80, 38));
            var title = FluentUi.Text(this, AndroidStrings.Get("saved_pcs"), 18, p.PrimaryText, semibold: true);
            title.SetPadding(0, Dp(18), 0, 0);
            empty.AddView(title);
            var hint = FluentUi.Text(this, AndroidStrings.Get("empty_hint"), 14, p.SecondaryText);
            hint.Gravity = GravityFlags.Center;
            hint.SetPadding(0, Dp(8), 0, 0);
            empty.AddView(hint);
            pcListContainer.AddView(empty, new LinearLayout.LayoutParams(-1, -2));
            return;
        }

        var inflater = LayoutInflater!;
        int cols = Math.Max(1, currentColumns);
        int gap = Dp(12);

        if (cols == 1)
        {
            foreach (var entry in hosts)
            {
                var card = InflatePcCard(inflater, pcListContainer, entry, p, thumbGen);
                pcListContainer.AddView(card, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = gap });
            }
            return;
        }

        for (int i = 0; i < hosts.Count; i += cols)
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            var rowLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            rowLp.BottomMargin = gap;
            row.LayoutParameters = rowLp;

            for (int c = 0; c < cols; c++)
            {
                int index = i + c;
                if (index < hosts.Count)
                {
                    var card = InflatePcCard(inflater, row, hosts[index], p, thumbGen);
                    var cardLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
                    if (c > 0) cardLp.LeftMargin = gap;
                    card.LayoutParameters = cardLp;
                    row.AddView(card);
                }
                else
                {
                    var spacer = new View(this);
                    var spacerLp = new LinearLayout.LayoutParams(0, 1, 1f);
                    if (c > 0) spacerLp.LeftMargin = gap;
                    spacer.LayoutParameters = spacerLp;
                    row.AddView(spacer);
                }
            }

            pcListContainer.AddView(row);
        }
    }

    View InflatePcCard(LayoutInflater inflater, ViewGroup parent, SavedHostEntry entry, ThemePalette p, int thumbGen)
    {
        var card = inflater.Inflate(Resource.Layout.item_pc_card, parent, false)!;
        card.Background = AndroidTheme.MakeRounded(p.CardBackground, Dp(8), p.CardStroke, Dp(1));
        card.Elevation = p.IsLight ? Dp(1) : 0f;

        var previewFrame = card.FindViewById<FrameLayout>(Resource.Id.card_preview_frame)!;
        previewFrame.SetBackgroundColor(p.AccentSubtleBg);
        var tint = new global::Android.Graphics.Drawables.GradientDrawable(
            global::Android.Graphics.Drawables.GradientDrawable.Orientation.TlBr,
            [0x22FFFFFF, 0x152563EB]);
        previewFrame.AddView(new View(this) { Background = tint }, 0, new FrameLayout.LayoutParams(-1, -1));
        card.Foreground = new global::Android.Graphics.Drawables.RippleDrawable(
            ColorStateList.ValueOf(p.RippleColor), null, AndroidTheme.MakeRounded(Color.White, Dp(8)));

        var badge = card.FindViewById<ImageView>(Resource.Id.card_pc_badge)!;
        badge.ImageTintList = ColorStateList.ValueOf(p.AccentSubtleText);

        var thumbView = card.FindViewById<ImageView>(Resource.Id.card_pc_thumbnail)!;
        thumbView.SetImageDrawable(null);
        thumbView.Visibility = ViewStates.Gone;
        badge.Visibility = ViewStates.Visible;
        if (entry.Id != Guid.Empty && DeviceThumbnailStore.TryGetThumbnailFile(this, entry.Id, out string thumbPath, out long lastWriteTicks))
        {
            if (thumbnailCache.TryGetValue(entry.Id, out var cached) &&
                cached.LastWriteTicks == lastWriteTicks && !cached.Bitmap.IsRecycled)
            {
                thumbView.SetImageBitmap(cached.Bitmap);
                thumbView.Visibility = ViewStates.Visible;
                badge.Visibility = ViewStates.Gone;
            }
            else
            {
                if (thumbnailCache.Remove(entry.Id, out var stale))
                    stale.Bitmap.Dispose();
                _ = LoadCardThumbnailAsync(entry.Id, thumbPath, lastWriteTicks, thumbGen, thumbView, badge);
            }
        }
        else if (entry.Id != Guid.Empty && thumbnailCache.Remove(entry.Id, out var stale))
        {
            stale.Bitmap.Dispose();
        }

        var nameView = card.FindViewById<TextView>(Resource.Id.card_pc_name)!;
        nameView.Text = string.IsNullOrWhiteSpace(entry.Name) ? entry.Host : entry.Name;
        nameView.SetTextColor(p.PrimaryText);

        var routeView = card.FindViewById<TextView>(Resource.Id.card_pc_route)!;
        routeView.Text = entry.Relay?.DeviceId ?? $"{entry.Host}:{entry.Port}";
        routeView.SetTextColor(p.SecondaryText);
        if (entry.Relay is { } relay)
            routeView.ContentDescription = AndroidStrings.Format("Directory.RelaySelected", relay.DeviceId);

        var detailView = card.FindViewById<TextView>(Resource.Id.card_pc_detail)!;
        detailView.Background = AndroidTheme.MakeRounded(Color.ParseColor("#CC162334"), Dp(14));
        SetCardStatus(detailView, thumbView, "Devices.Unknown");
        if (presenceScan is { } scan)
            _ = UpdatePresence(entry, detailView, thumbView, scan.Token);

        var more = card.FindViewById<ImageButton>(Resource.Id.card_btn_edit)!;
        more.ContentDescription = AndroidStrings.Get("more_options");
        more.ImageTintList = ColorStateList.ValueOf(p.SecondaryText);
        more.Background = AndroidTheme.MakeInteractive(Color.Transparent, Dp(24), p.RippleColor);
        more.Click += (_, _) =>
        {
            var menu = new PopupMenu(this, more);
            menu.DismissEvent += (_, _) => menu.Dispose();
            var options = menu.Menu!;
            options.Add(0, 1, 0, AndroidStrings.Get("connect_btn"));
            options.Add(0, 2, 1, AndroidStrings.Get("edit"));
            menu.MenuItemClick += (_, args) =>
            {
                if (args.Item?.ItemId == 1) LaunchSession(entry);
                else if (args.Item?.ItemId == 2)
                {
                    if (entry.Relay is not null) ShowDirectoryDialog(entry);
                    else ShowHostDialog(entry);
                }
            };
            menu.Show();
        };

        card.Click += (_, _) => LaunchSession(entry);
        return card;
    }

    async Task LoadCardThumbnailAsync(Guid deviceId, string path, long lastWriteTicks, int generation,
        ImageView thumbView, ImageView badge)
    {
        var decoded = await Task.Run(() => DeviceThumbnailStore.DecodeFile(path));
        if (decoded is null) return;
        if (IsFinishing || IsDestroyed || generation != thumbnailGeneration)
        {
            decoded.Dispose();
            return;
        }
        if (thumbnailCache.TryGetValue(deviceId, out var existing))
        {
            if (existing.LastWriteTicks == lastWriteTicks && !existing.Bitmap.IsRecycled)
            {
                decoded.Dispose();
                decoded = existing.Bitmap;
            }
            else
            {
                existing.Bitmap.Dispose();
                thumbnailCache[deviceId] = (lastWriteTicks, decoded);
            }
        }
        else
        {
            thumbnailCache[deviceId] = (lastWriteTicks, decoded);
        }
        thumbView.SetImageBitmap(decoded);
        thumbView.Visibility = ViewStates.Visible;
        badge.Visibility = ViewStates.Gone;
    }

    void SetCardStatus(TextView detail, ImageView preview, string key, TimeSpan? roundTrip = null)
    {
        var (label, color) = key switch
        {
            "Devices.DirectOnline" or "Devices.Online" => ("Devices.CardOnline", "#90EE90"),
            "Devices.DirectOffline" or "Devices.Offline" => ("Devices.CardOffline", "#D3D3D3"),
            "Devices.Unverified" => ("Devices.CardUnverified", "#FFD700"),
            "Devices.Checking" => (key, "#87CEFA"),
            _ => (key, "#D3D3D3")
        };
        int size = Dp(7);
        var dot = AndroidTheme.MakeRounded(Color.ParseColor(color), size / 2f);
        dot.SetBounds(0, 0, size, size);
        detail.SetCompoundDrawablesRelative(dot, null, null, null);
        detail.Text = AndroidStrings.Get(label);
        detail.ContentDescription = AndroidStrings.Get(key) +
            (roundTrip is { } rtt ? $" · RTT {rtt.TotalMilliseconds:F1} ms" : "");
        detail.TooltipText = detail.ContentDescription;
        preview.Alpha = key is "Devices.DirectOffline" or "Devices.Offline" ? 0.6f : 1f;
    }

    async Task UpdatePresence(SavedHostEntry entry, TextView detail, ImageView preview, CancellationToken cancellation)
    {
        DeviceRelayTarget[] routes = entry.Relay is { } relay &&
            entry.PathPreference is ConnectionPathPreference.Automatic or ConnectionPathPreference.RelayOnly
            ? [relay, .. entry.AdditionalDirectoryAliases ?? []] : [];
        bool directAllowed = entry.PathPreference != ConnectionPathPreference.RelayOnly &&
            DeviceDirectoryProtocol.IsHash(entry.Fingerprint) && HasLocalNetworkPermission();
        ConnectionEndpoint[] endpoints = !directAllowed ? [] :
            entry.PathPreference == ConnectionPathPreference.SpecifiedDirect
                ? entry.RequiredDirectEndpoint is { } required ? [required] : []
                : entry.Relay is null && ConnectionHistory.TryEndpoint(entry.Host, entry.Port, out var primary)
                    ? [primary, .. entry.AdditionalEndpoints ?? []] : entry.AdditionalEndpoints ?? [];
        if (directAllowed && entry.PathPreference != ConnectionPathPreference.SpecifiedDirect &&
            RecentDirectAddress(entry) is { } discovered && !endpoints.Contains(discovered))
            endpoints = [discovered, .. endpoints];
        if (routes.Length == 0 && endpoints.Length == 0) return;
        SetCardStatus(detail, preview, "Devices.Checking");
        try
        {
            TimeSpan? directRoundTrip = null;
            var direct = ProbeRoutes(endpoints, "Devices.DirectOnline", "Devices.DirectOffline",
                async (endpoint, token) =>
                {
                    var response = await HostStatusProtocol.Probe(endpoint, entry.Fingerprint, token);
                    if (!response.Reachable)
                        throw new System.Security.Authentication.AuthenticationException("Unrecognized Host status reply");
                    directRoundTrip = response.RoundTrip;
                    return true;
                });
            var directory = ProbeRoutes(routes, "Devices.Online", "Devices.Offline", async (route, token) =>
            {
                using var client = new DeviceDirectoryClient(route.Directory) { OpenViewerKey = () => AndroidDeviceKey.OpenViewer(route.Directory) };
                var device = await client.Lookup(route.DeviceId, token);
                return device is null ? false : route.MatchesFingerprint(device.HostFingerprint)
                    ? true : throw new System.Security.Authentication.AuthenticationException("Directory Host fingerprint mismatch");
            });
            await Task.WhenAll(direct, directory);
            string? directResult = await direct;
            string? directoryResult = await directory;
            string result = directResult == "Devices.DirectOnline" ? directResult :
                directoryResult == "Devices.Online" ? directoryResult :
                directResult == "Devices.Unverified" || directoryResult == "Devices.Unverified" ? "Devices.Unverified" :
                directoryResult ?? directResult ?? "Devices.Unknown";
            if (!cancellation.IsCancellationRequested)
                SetCardStatus(detail, preview, result, result == "Devices.DirectOnline" ? directRoundTrip : null);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }

        async Task<string?> ProbeRoutes<T>(T[] candidates, string online, string offline, Func<T, CancellationToken, Task<bool>> probe)
        {
            if (candidates.Length == 0) return null;
            await presenceSlots.WaitAsync(cancellation);
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                budget.CancelAfter(TimeSpan.FromSeconds(3));
                bool unverified = false, unknown = false;
                foreach (var candidate in candidates)
                {
                    if (budget.IsCancellationRequested) { unknown = true; break; }
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                    attempt.CancelAfter(TimeSpan.FromMilliseconds(candidates.Length == 1 ? 3000 : Math.Max(250, 2700 / candidates.Length)));
                    try { if (await probe(candidate, attempt.Token)) return online; }
                    catch (System.Security.Authentication.AuthenticationException)
                    {
                        if (online == "Devices.Online") return "Devices.Unverified";
                        unverified = true;
                    }
                    catch (HttpRequestException error) when (DeviceDirectoryClient.IsAuthenticationFailure(error))
                    { return "Devices.Unverified"; }
                    catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
                        System.Net.Sockets.SocketException or System.Text.Json.JsonException or OperationCanceledException)
                    { unknown |= online == "Devices.Online"; }
                }
                return unverified ? "Devices.Unverified" : unknown ? "Devices.Unknown" : offline;
            }
            finally { presenceSlots.Release(); }
        }
    }

    void LaunchSession(SavedHostEntry entry)
    {
        if (openingSession) return;
        var intent = new Intent(this, typeof(RemoteSessionActivity));
        if (entry.Id != Guid.Empty)
            intent.PutExtra(RemoteSessionActivity.ExtraDeviceId, entry.Id.ToString("D"));
        intent.PutExtra(RemoteSessionActivity.ExtraName, entry.Name);
        intent.PutExtra(RemoteSessionActivity.ExtraUser, entry.Username);
        if (entry.Relay is { } relay)
        {
            intent.PutExtra(RemoteSessionActivity.ExtraRelayOrigin, relay.Directory.Origin.AbsoluteUri);
            intent.PutExtra(RemoteSessionActivity.ExtraRelayNamespace, relay.Directory.ServerId.ToString("D"));
            intent.PutExtra(RemoteSessionActivity.ExtraRelayDevice, relay.DeviceId);
            intent.PutExtra(RemoteSessionActivity.ExtraRelayFingerprint, relay.HostFingerprint);
            if (relay.Directory.CertificateSha256 is { } pin)
                intent.PutExtra(RemoteSessionActivity.ExtraRelayDirectoryFingerprint, pin);
            if (entry.StunHost is { Length: > 0 } stun)
                intent.PutExtra(RemoteSessionActivity.ExtraStunHost, stun);
        }
        else
        {
            intent.PutExtra(RemoteSessionActivity.ExtraHost, entry.Host);
            intent.PutExtra(RemoteSessionActivity.ExtraPort, entry.Port);
        }
        openingSession = true;
        StartActivity(intent);
    }

    void ShowHostDialog(SavedHostEntry? existing, string? scannedAddress = null, int? scannedPort = null,
        bool connectAfterSave = false)
    {
        var builder = AndroidTheme.CreateDialogBuilder(this);
        var dialogCtx = builder.Context!;
        var p = AndroidTheme.GetPalette(this);
        var defaults = existing;
        if (defaults is null && scannedAddress is not null)
            defaults = ConnectionStore.Load(this).FirstOrDefault(saved => saved.Relay is null &&
                saved.Port == scannedPort && string.Equals(saved.Host, scannedAddress, StringComparison.OrdinalIgnoreCase));

        var container = new LinearLayout(dialogCtx) { Orientation = Orientation.Vertical };
        container.SetPadding(Dp(20), Dp(12), Dp(20), Dp(4));

        var nameEdit = AddDialogField(dialogCtx, container, p, AndroidStrings.Get("hint_name"), defaults?.Name ?? "");
        var hostEdit = AddDialogField(dialogCtx, container, p, AndroidStrings.Get("hint_host"), existing?.Host ?? scannedAddress ?? "");
        var portEdit = AddDialogField(dialogCtx, container, p, AndroidStrings.Get("hint_port"), (existing?.Port ?? scannedPort ?? 48200).ToString(), InputTypes.ClassNumber);
        var userEdit = AddDialogField(dialogCtx, container, p, AndroidStrings.Get("hint_user"), defaults?.Username ?? "");
        var extraAddresses = AddAdditionalAddressesField(dialogCtx, container, p, defaults);
        var path = AddPathPreferenceField(dialogCtx, container, p, defaults, withRelay: false);
        if (existing is { Fingerprint.Length: > 0 })
        {
            var resetTrust = new Button(dialogCtx) { Text = AndroidStrings.Get("reset_server_trust") };
            resetTrust.SetAllCaps(false);
            resetTrust.Click += (_, _) =>
            {
                if (existing is not { } saved) return;
                AndroidTheme.CreateDialogBuilder(this)
                    .SetTitle(AndroidStrings.Get("reset_server_trust"))!
                    .SetMessage(AndroidStrings.Get("reset_server_trust_confirm"))!
                    .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
                    .SetPositiveButton(AndroidStrings.Get("reset_server_trust"), (_, _) =>
                    {
                        existing = saved with { Fingerprint = "" };
                        ConnectionStore.SaveOrUpdate(this, existing);
                        resetTrust.Enabled = false;
                        RefreshPcList();
                    })!
                    .Show();
            };
            container.AddView(resetTrust);
        }

        var scroll = FluentUi.CreateScrollView(dialogCtx, padRightDp: 6);
        scroll.AddView(container);

        builder
            .SetTitle(AndroidStrings.Get(existing is null ? "dialog_add_pc" : "dialog_edit_pc"))!
            .SetView(scroll)!
            .SetPositiveButton(AndroidStrings.Get(connectAfterSave ? "qr_save_connect" : "save"), (_, _) => { })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { });

        if (existing is not null)
        {
            builder.SetNeutralButton(AndroidStrings.Get("delete"), (_, _) =>
            {
                try
                {
                    ConnectionStore.Delete(this, existing);
                    PasswordStore.Clear(this, existing.Host, existing.Port, existing.Username);
                    RefreshPcList();
                }
                catch (IOException) { Toast.MakeText(this, AndroidStrings.Get("qr_save_failed"), ToastLength.Long)?.Show(); }
            });
        }

        var dialog = builder.Show()!;
        dialog.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) =>
            {
                string ip = (hostEdit.Text ?? "").Trim();
                if (string.IsNullOrWhiteSpace(ip) || !int.TryParse(portEdit.Text, out int port) || port is < 1 or > 65535)
                {
                    Toast.MakeText(this, AndroidStrings.Get("err_invalid_endpoint"), ToastLength.Long)?.Show();
                    return;
                }
                string user = (userEdit.Text ?? "").Trim();
                if (!PasswordVerifier.ValidUserName(user))
                {
                    Toast.MakeText(this, AndroidStrings.Get("err_invalid_user"), ToastLength.Long)?.Show();
                    return;
                }
                string displayName = (nameEdit.Text ?? "").Trim();
                if (displayName.Length == 0) displayName = ip;
                ConnectionHistory.TryEndpoint(ip, port, out var primary);
                if (!DirectEndpointList.TryParse(extraAddresses.Text ?? "", primary, out var additional))
                {
                    extraAddresses.Error = AndroidStrings.Get("Devices.AdditionalAddressesInvalid");
                    return;
                }
                if (!TryReadPath(path, out var preference, out var required)) return;
                var saved = ConnectionStore.FindDirect(this, ip, port);
                var entry = new SavedHostEntry(displayName, ip, port, saved?.Fingerprint ?? "", user, DateTime.UtcNow.Ticks)
                { AdditionalEndpoints = additional.Length == 0 ? null : additional,
                    AddressPreference = path.Family(), PathPreference = preference, RequiredDirectEndpoint = required };
                try { ConnectionStore.SaveOrUpdate(this, entry, existing); }
                catch (IOException)
                {
                    Toast.MakeText(this, AndroidStrings.Get("qr_save_failed"), ToastLength.Long)?.Show();
                    return;
                }
                RefreshPcList();
                dialog.Dismiss();
                if (connectAfterSave) LaunchSession(entry);
            };
    }

    EditText AddAdditionalAddressesField(Context context, LinearLayout parent, ThemePalette palette, SavedHostEntry? entry)
    {
        var field = AddDialogField(context, parent, palette, AndroidStrings.Get("Devices.AdditionalAddresses"),
            string.Join("\n", entry?.AdditionalEndpoints ?? []));
        field.SetSingleLine(false);
        field.SetMinLines(2);
        field.SetMaxLines(4);
        field.SetFilters([new InputFilterLengthFilter(DirectEndpointList.MaximumTextLength)]);
        if (entry is not null && RecentDirectAddress(entry) is { } discovered)
        {
            var observed = new TextView(context) { Text = AndroidStrings.Format("Devices.RecentDirectAddress", discovered.ToString()) };
            observed.SetTextColor(palette.SecondaryText);
            parent.AddView(observed);
        }
        return field;
    }

    bool HasLocalNetworkPermission() => (int)Build.VERSION.SdkInt < 37 ||
        CheckSelfPermission("android.permission.ACCESS_LOCAL_NETWORK") == Permission.Granted;

    ConnectionEndpoint? RecentDirectAddress(SavedHostEntry entry)
    {
        if (!HasLocalNetworkPermission() || !DeviceDirectoryProtocol.IsHash(entry.Fingerprint) ||
            GetSystemService(ConnectivityService) is not global::Android.Net.ConnectivityManager manager) return null;
        try
        {
            using var network = manager.ActiveNetwork;
            AndroidDefaultNetworkWatch.DirectPaths.ObserveNetwork(network?.NetworkHandle);
            return AndroidDefaultNetworkWatch.DirectPaths.Find(entry.Id, entry.Fingerprint);
        }
        catch (Java.Lang.SecurityException) { return null; }
    }

    (Func<ConnectionPathPreference> Preference, EditText Required, Func<AddressFamilyPreference> Family) AddPathPreferenceField(Context context,
        LinearLayout parent, ThemePalette palette, SavedHostEntry? entry, bool withRelay)
    {
        var choices = new List<(ConnectionPathPreference Mode, string Label)>
        {
            (ConnectionPathPreference.Automatic, "Common.Automatic"),
            (ConnectionPathPreference.DirectOnly, "Devices.DirectOnly")
        };
        if (withRelay) choices.Add((ConnectionPathPreference.RelayOnly, "Devices.RelayOnly"));
        choices.Add((ConnectionPathPreference.SpecifiedDirect, "Devices.SpecifiedDirect"));
        int selectedIndex = Math.Max(0, choices.FindIndex(choice =>
            choice.Mode == (entry?.PathPreference ?? ConnectionPathPreference.Automatic)));
        var label = FluentUi.Text(context, AndroidStrings.Get("Devices.PathPreference"), 12.5f, palette.SecondaryText);
        label.SetPadding(Dp(4), Dp(8), 0, Dp(4));
        parent.AddView(label);
        var selector = new LinearLayout(context) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
        selector.SetGravity(GravityFlags.CenterVertical);
        selector.SetMinimumHeight(Dp(48));
        selector.SetPadding(Dp(12), Dp(8), Dp(10), Dp(8));
        selector.Background = AndroidTheme.MakeInteractive(palette.ButtonNeutralBg, Dp(8), palette.RippleColor,
            palette.CardStroke, Dp(1));
        var valueView = FluentUi.Text(context, AndroidStrings.Get(choices[selectedIndex].Label), 15, palette.PrimaryText);
        selector.AddView(valueView, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        selector.AddView(FluentUi.Icon(context, Resource.Drawable.ic_fluent_chevron_down_24, palette.SecondaryText, 22),
            new LinearLayout.LayoutParams(Dp(22), Dp(22)) { LeftMargin = Dp(6) });
        parent.AddView(selector, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(4) });
        var required = AddLabeledField(context, parent, palette, "Devices.RequiredEndpoint",
            entry?.RequiredDirectEndpoint?.ToString() ?? "");
        var requiredLabel = parent.GetChildAt(parent.ChildCount - 2)!;
        required.SetFilters([new InputFilterLengthFilter(264)]);
        var families = Enum.GetValues<AddressFamilyPreference>();
        int familyIndex = Array.IndexOf(families, entry?.AddressPreference ?? AddressFamilyPreference.PreferIPv6);
        string[] familyLabels = families.Select(item => AndroidStrings.Get("Devices." + item)).ToArray();
        parent.AddView(FluentUi.Text(context, AndroidStrings.Get("Devices.AddressPreference"), 12.5f, palette.SecondaryText));
        var family = FluentUi.Text(context, familyLabels[familyIndex], 15, palette.PrimaryText);
        family.SetPadding(Dp(12), Dp(12), Dp(12), Dp(12));
        family.SetMinimumHeight(Dp(48));
        family.Focusable = true;
        family.Background = AndroidTheme.MakeInteractive(palette.ButtonNeutralBg, Dp(8), palette.RippleColor, palette.CardStroke, Dp(1));
        parent.AddView(family);
        var help = FluentUi.Text(context, "", 12.5f, palette.SecondaryText);
        parent.AddView(help);
        family.Click += (_, _) => AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("Devices.AddressPreference"))!
            .SetSingleChoiceItems(familyLabels, familyIndex, (sender, e) =>
            {
                familyIndex = e.Which;
                family.Text = familyLabels[familyIndex];
                (sender as Dialog)?.Dismiss();
            })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
        ConnectionPathPreference Selected() => choices[selectedIndex].Mode;
        void UpdateVisibility()
        {
            valueView.Text = AndroidStrings.Get(choices[selectedIndex].Label);
            family.Enabled = Selected() != ConnectionPathPreference.RelayOnly;
            family.Alpha = family.Enabled ? 1f : .5f;
            help.Text = AndroidStrings.Get(family.Enabled ? "Devices.AddressHelp" : "Devices.AddressRelay");
            bool specified = Selected() == ConnectionPathPreference.SpecifiedDirect;
            required.Visibility = specified ? ViewStates.Visible : ViewStates.Gone;
            requiredLabel.Visibility = specified ? ViewStates.Visible : ViewStates.Gone;
        }
        UpdateVisibility();
        selector.Click += (_, _) =>
        {
            string[] labels = choices.Select(choice => AndroidStrings.Get(choice.Label)).ToArray();
            AndroidTheme.CreateDialogBuilder(this)
                .SetTitle(AndroidStrings.Get("Devices.PathPreference"))!
                .SetSingleChoiceItems(labels, selectedIndex, (sender, e) =>
                {
                    selectedIndex = e.Which;
                    UpdateVisibility();
                    (sender as Dialog)?.Dismiss();
                })!
                .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
                .Show();
        };
        return (Selected, required, () => families[familyIndex]);
    }

    static bool TryReadPath((Func<ConnectionPathPreference> Preference, EditText Required, Func<AddressFamilyPreference> Family) path,
        out ConnectionPathPreference preference, out ConnectionEndpoint? required)
    {
        preference = path.Preference();
        required = null;
        if (preference != ConnectionPathPreference.SpecifiedDirect ||
            DirectEndpointList.TryParseSingle(path.Required.Text ?? "", out required) &&
            (!System.Net.IPAddress.TryParse(required?.Address, out var ip) || path.Family().Allows(ip))) return true;
        path.Required.Error = AndroidStrings.Get(required is null ? "Devices.RequiredEndpointInvalid" : "Devices.FamilyInvalid");
        return false;
    }

    EditText AddDialogField(Context dialogCtx, LinearLayout parent, ThemePalette p, string hint, string value, InputTypes type = InputTypes.ClassText)
    {
        var edit = new EditText(dialogCtx)
        {
            Hint = hint,
            Text = value,
            InputType = type,
            SaveEnabled = false,
            ImportantForAutofill = ImportantForAutofill.No
        };
        edit.SetSingleLine(true);
        AndroidTheme.StyleField(edit, p);
        parent.AddView(edit, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(10) });
        return edit;
    }

    int Dp(int dp) => (int)Math.Round(dp * Resources!.DisplayMetrics!.Density);

    internal sealed class InsetsListener(Action<int, int, int, int> onInsets) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
                onInsets(bars.Top, bars.Bottom, bars.Left, bars.Right);
            }
            else
            {
#pragma warning disable CA1422
                onInsets(insets.SystemWindowInsetTop, insets.SystemWindowInsetBottom,
                    insets.SystemWindowInsetLeft, insets.SystemWindowInsetRight);
#pragma warning restore CA1422
            }
            return insets;
        }
    }
}
