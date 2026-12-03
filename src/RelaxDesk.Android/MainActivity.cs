using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using RelaxDesk.Core;
using Orientation = Android.Widget.Orientation;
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
        openingSession = false;
        AndroidStrings.Init(this);
        AndroidTheme.Init(this);
        ApplyLocalization();
        ApplyTheme();
        ApplyResponsiveLayout();
        RefreshPcList();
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
        btnAddPc.Background = AndroidTheme.MakeRounded(p.AccentBg, Dp(18));

        btnMoreMenu.SetTextColor(p.ButtonNeutralText);
        btnMoreMenu.Background = AndroidTheme.MakeRounded(p.ButtonNeutralBg, Dp(18));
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
        card.Background = AndroidTheme.MakeRounded(p.CardBackground, Dp(12), p.CardStroke, Dp(1));

        var badge = card.FindViewById<TextView>(Resource.Id.card_pc_badge)!;
        badge.Background = AndroidTheme.MakeRounded(p.AccentBg, Dp(14));
        badge.SetTextColor(p.AccentText);

        var nameView = card.FindViewById<TextView>(Resource.Id.card_pc_name)!;
        nameView.Text = string.IsNullOrWhiteSpace(entry.Name) ? entry.Host : entry.Name;
        nameView.SetTextColor(p.PrimaryText);

        var detailView = card.FindViewById<TextView>(Resource.Id.card_pc_detail)!;
        detailView.Text = entry.Relay is { } relay
            ? AndroidStrings.Format("Directory.RelaySelected", relay.DeviceId)
            : $"{entry.Host}:{entry.Port}  •  {entry.Username}";
        detailView.SetTextColor(p.SecondaryText);

        var editBtn = card.FindViewById<Button>(Resource.Id.card_btn_edit)!;
        editBtn.Text = AndroidStrings.Get("edit");
        editBtn.SetTextColor(p.ButtonNeutralText);
        editBtn.Background = AndroidTheme.MakeRounded(p.ButtonNeutralBg, Dp(18));
        editBtn.Click += (_, _) =>
        {
            if (entry.Relay is not null) ShowDirectoryDialog(entry);
            else ShowHostDialog(entry);
        };

        card.Click += (_, _) => LaunchSession(entry);
        return card;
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
                ConnectionStore.Delete(this, existing.Host, existing.Port);
                PasswordStore.Clear(this, existing.Host, existing.Port, existing.Username);
                RefreshPcList();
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
                string pin = ConnectionStore.Load(this).FirstOrDefault(saved => saved.Relay is null &&
                    saved.Port == port && string.Equals(saved.Host, ip, StringComparison.OrdinalIgnoreCase))?.Fingerprint ?? "";
                var entry = new SavedHostEntry(displayName, ip, port, pin, user, DateTime.UtcNow.Ticks);
                try { ConnectionStore.SaveOrUpdate(this, entry); }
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
