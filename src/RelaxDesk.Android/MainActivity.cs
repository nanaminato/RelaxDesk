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
    Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.UiMode)]
public sealed partial class MainActivity : Activity
{
    View root = null!;
    LinearLayout appBar = null!;
    View appBarDivider = null!;
    TextView mainTitle = null!;
    LinearLayout contentColumn = null!;
    LinearLayout pcListContainer = null!;
    Button btnAddPc = null!, btnMoreMenu = null!;
    TextView txtSectionTitle = null!;

    int insetTop, insetBottom, insetLeft, insetRight;
    int currentColumns = 1;
    bool openingSession;
    bool presenceForeground;
    CancellationTokenSource? presenceScan;
    AndroidDefaultNetworkWatch? presenceNetwork;
    readonly SemaphoreSlim presenceSlots = new(4);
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
        btnMoreMenu = FindViewById<Button>(Resource.Id.btn_more_menu)!;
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
        btnMoreMenu.Text = "⚙";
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

        btnMoreMenu.SetTextColor(p.ButtonNeutralText);
        btnMoreMenu.Background = AndroidTheme.MakeInteractive(p.ButtonNeutralBg, Dp(8), p.RippleColor, p.CardStroke, Dp(1));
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

        appBar.SetPadding(appBarStart + insetLeft, Dp(12) + insetTop, appBarEnd + insetRight, Dp(12));
        root.SetPadding(0, 0, 0, insetBottom);

        int maxContentWidthPx = Dp(1080);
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

        currentColumns = widthDp >= 900f ? 3 : widthDp >= 600f ? 2 : 1;
    }

    void ShowAddComputer()
    {
        string[] methods = [AndroidStrings.Get("Directory.UseDirect"), AndroidStrings.Get("Directory.ViewerEntry"),
            AndroidStrings.Get("qr_scan")];
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("dialog_add_pc"))!
            .SetItems(methods, (_, e) =>
            {
                if (e.Which == 0) ShowHostDialog(null);
                else if (e.Which == 1) ShowDirectoryDialog();
                else StartActivityForResult(typeof(ConnectionQrScannerActivity), ScanConnectionQrRequest);
            })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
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
        pcListContainer.RemoveAllViews();
        var p = AndroidTheme.GetPalette(this);
        var hosts = ConnectionStore.Load(this);
        if (hosts.Count == 0)
        {
            var empty = new TextView(this)
            {
                Text = AndroidStrings.Get("empty_hint"),
                TextSize = 14f,
                Gravity = GravityFlags.Center
            };
            empty.SetTextColor(p.SecondaryText);
            empty.SetPadding(Dp(24), Dp(48), Dp(24), Dp(48));
            pcListContainer.AddView(empty);
            return;
        }

        var inflater = LayoutInflater!;
        int cols = Math.Max(1, currentColumns);
        int gap = Dp(10);

        if (cols == 1)
        {
            foreach (var entry in hosts)
            {
                var card = InflatePcCard(inflater, pcListContainer, entry, p);
                pcListContainer.AddView(card);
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
                    var card = InflatePcCard(inflater, row, hosts[index], p);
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

    View InflatePcCard(LayoutInflater inflater, ViewGroup parent, SavedHostEntry entry, ThemePalette p)
    {
        var card = inflater.Inflate(Resource.Layout.item_pc_card, parent, false)!;
        card.Background = AndroidTheme.MakeInteractive(p.CardBackground, Dp(12), p.RippleColor, p.CardStroke, Dp(1));
        card.Elevation = p.IsLight ? Dp(1) : 0f;

        var badge = card.FindViewById<TextView>(Resource.Id.card_pc_badge)!;
        badge.Background = AndroidTheme.MakeRounded(p.AccentSubtleBg, Dp(10));
        badge.SetTextColor(p.AccentSubtleText);

        var nameView = card.FindViewById<TextView>(Resource.Id.card_pc_name)!;
        nameView.Text = string.IsNullOrWhiteSpace(entry.Name) ? entry.Host : entry.Name;
        nameView.SetTextColor(p.PrimaryText);

        var detailView = card.FindViewById<TextView>(Resource.Id.card_pc_detail)!;
        detailView.Text = entry.Relay is { } relay
            ? AndroidStrings.Format("Directory.RelaySelected", relay.DeviceId)
            : $"{entry.Host}:{entry.Port}  •  {entry.Username}";
        detailView.SetTextColor(p.SecondaryText);
        if (presenceScan is { } scan)
            _ = UpdatePresence(entry, detailView, scan.Token);

        var editBtn = card.FindViewById<Button>(Resource.Id.card_btn_edit)!;
        editBtn.Text = AndroidStrings.Get("edit");
        editBtn.SetTextColor(p.ButtonNeutralText);
        editBtn.Background = AndroidTheme.MakeInteractive(p.ButtonNeutralBg, Dp(8), p.RippleColor, p.CardStroke, Dp(1));
        editBtn.Click += (_, _) =>
        {
            if (entry.Relay is not null) ShowDirectoryDialog(entry);
            else ShowHostDialog(entry);
        };

        card.Click += (_, _) => LaunchSession(entry);
        return card;
    }

    async Task UpdatePresence(SavedHostEntry entry, TextView detail, CancellationToken cancellation)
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
        string original = detail.Text ?? "";
        detail.Text = original + " · " + AndroidStrings.Get("Devices.Checking");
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
                detail.Text = original + " · " + AndroidStrings.Get(result) +
                    (result == "Devices.DirectOnline" && directRoundTrip is { } rtt
                        ? $" · RTT {rtt.TotalMilliseconds:F1} ms" : "");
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

        var scroll = new ScrollView(dialogCtx);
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
                    PathPreference = preference, RequiredDirectEndpoint = required };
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

    (Func<ConnectionPathPreference> Preference, EditText Required) AddPathPreferenceField(Context context,
        LinearLayout parent, ThemePalette palette, SavedHostEntry? entry, bool withRelay)
    {
        var choices = new List<(ConnectionPathPreference Mode, string Label)>
        {
            (ConnectionPathPreference.Automatic, "Common.Automatic"),
            (ConnectionPathPreference.DirectOnly, "Devices.DirectOnly")
        };
        if (withRelay) choices.Add((ConnectionPathPreference.RelayOnly, "Devices.RelayOnly"));
        choices.Add((ConnectionPathPreference.SpecifiedDirect, "Devices.SpecifiedDirect"));
        var label = new TextView(context) { Text = AndroidStrings.Get("Devices.PathPreference") };
        var path = new Spinner(context);
        var adapter = new ArrayAdapter<string>(context, global::Android.Resource.Layout.SimpleSpinnerItem,
            choices.Select(choice => AndroidStrings.Get(choice.Label)).ToArray());
        adapter.SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
        path.Adapter = adapter;
        path.SetSelection(Math.Max(0, choices.FindIndex(choice => choice.Mode == entry?.PathPreference)));
        parent.AddView(label);
        parent.AddView(path);
        var required = AddDialogField(context, parent, palette, AndroidStrings.Get("Devices.RequiredEndpoint"),
            entry?.RequiredDirectEndpoint?.ToString() ?? "");
        required.SetFilters([new InputFilterLengthFilter(264)]);
        ConnectionPathPreference Selected() => choices[Math.Max(0, path.SelectedItemPosition)].Mode;
        void Update() => required.Visibility = Selected() == ConnectionPathPreference.SpecifiedDirect
            ? ViewStates.Visible : ViewStates.Gone;
        path.ItemSelected += (_, _) => Update();
        Update();
        return (Selected, required);
    }

    static bool TryReadPath((Func<ConnectionPathPreference> Preference, EditText Required) path,
        out ConnectionPathPreference preference, out ConnectionEndpoint? required)
    {
        preference = path.Preference();
        required = null;
        if (preference != ConnectionPathPreference.SpecifiedDirect ||
            DirectEndpointList.TryParseSingle(path.Required.Text ?? "", out required)) return true;
        path.Required.Error = AndroidStrings.Get("Devices.RequiredEndpointInvalid");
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
        edit.SetTextColor(p.PrimaryText);
        edit.SetHintTextColor(p.HintText);
        edit.BackgroundTintList = ColorStateList.ValueOf(p.CardStroke);
        parent.AddView(edit);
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
            return insets;
        }
    }
}
