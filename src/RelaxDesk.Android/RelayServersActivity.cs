using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using RelaxDesk.Core.Rendezvous;
using OperationCanceledException = System.OperationCanceledException;
using Orientation = Android.Widget.Orientation;

namespace RelaxDesk.Mobile;

/// <summary>Adds, removes and activates Relay servers for the Android Viewer.</summary>
[Activity(Exported = false, Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize |
        ConfigChanges.ScreenLayout | ConfigChanges.UiMode)]
public sealed class RelayServersActivity : Activity
{
    readonly List<DeviceDirectorySettings> servers = [];
    ThemePalette palette;
    Spinner? picker;
    TextView? accessStatus, serverIdView, status;
    EditText? origin, invite, adminAddress;
    CheckBox? useProxy, customAdmin;
    View? adminPanel;
    Button? add, remove, activate, openAdmin, approve, refresh;
    CancellationTokenSource? operation, accessQuery;
    DeviceDirectorySettings? current;
    ViewerAccessState? currentAccess;
    bool accessChecking, resumed;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        AndroidStrings.Init(this);
        AndroidTheme.Init(this);
        Show();
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (resumed) _ = RefreshAccessAsync();
        else resumed = true;
    }

    protected override void OnDestroy()
    {
        operation?.Cancel();
        accessQuery?.Cancel();
        base.OnDestroy();
    }

    void Show(DeviceDirectorySettings? select = null)
    {
        accessQuery?.Cancel();
        accessQuery = null;
        currentAccess = null;
        try { servers.Clear(); servers.AddRange(RelayServerStore.Load(this)); }
        catch (Exception error) when (error is IOException or InvalidDataException)
        { servers.Clear(); }
        current = select is not null
            ? servers.FirstOrDefault(server => DeviceDirectoryCatalog.Same(server, select))
            : current is not null ? servers.FirstOrDefault(server => DeviceDirectoryCatalog.Same(server, current)) : null;
        current ??= servers.FirstOrDefault();
        palette = AndroidTheme.GetPalette(this);
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        page.SetBackgroundColor(palette.PageBackground);
        page.SetOnApplyWindowInsetsListener(new MainActivity.InsetsListener((top, bottom, left, right) =>
            page.SetPadding(left, top, right, bottom)));
        var bar = new LinearLayout(this);
        bar.SetGravity(GravityFlags.CenterVertical);
        bar.SetBackgroundColor(palette.AppBarBackground);
        bar.SetPadding(Dp(12), Dp(10), Dp(16), Dp(10));
        var back = new Button(this) { Text = "‹", TextSize = 22, ContentDescription = AndroidStrings.Get("settings_back") };
        back.SetTextColor(palette.PrimaryText);
        back.Background = AndroidTheme.MakeInteractive(palette.ButtonNeutralBg, Dp(8), palette.RippleColor, palette.CardStroke, Dp(1));
        back.SetPadding(0, 0, 0, 0);
        back.Click += (_, _) => Finish();
        bar.AddView(back, new LinearLayout.LayoutParams(Dp(40), Dp(40)));
        var title = new TextView(this) { Text = AndroidStrings.Get("relay_servers"), TextSize = 20 };
        title.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        title.SetTextColor(palette.PrimaryText);
        title.SetPadding(Dp(14), 0, 0, 0);
        bar.AddView(title);
        page.AddView(bar);
        var divider = new View(this);
        divider.SetBackgroundColor(palette.AppBarDivider);
        page.AddView(divider, new LinearLayout.LayoutParams(-1, Dp(1)));
        var scroll = new ScrollView(this);
        var shell = new LinearLayout(this) { Orientation = Orientation.Vertical };
        shell.SetPadding(Dp(16), Dp(16), Dp(16), Dp(24));
        scroll.AddView(shell);
        page.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        SetContentView(page);
        AndroidTheme.ApplyWindowChrome(this);
        page.RequestApplyInsets();

        var pickerSection = Card(shell);
        pickerSection.AddView(SectionTitle("Directory.SavedServers"));
        picker = new Spinner(this);
        var adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerItem,
            servers.Select(Label).ToArray());
        adapter.SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
        picker.Adapter = adapter;
        if (servers.Count > 0)
        {
            int index = current is null ? 0 : Math.Max(0, servers.FindIndex(server => DeviceDirectoryCatalog.Same(server, current)));
            picker.SetSelection(index);
            pickerSection.AddView(picker, new LinearLayout.LayoutParams(-1, -2));
            picker.ItemSelected += (_, e) =>
            {
                if (e.Position < 0 || e.Position >= servers.Count) return;
                var next = servers[e.Position];
                if (current is not null && DeviceDirectoryCatalog.Same(current, next)) return;
                current = next;
                SelectionChanged();
            };
        }
        else
        {
            picker.Visibility = ViewStates.Gone;
            pickerSection.AddView(new TextView(this) { Text = AndroidStrings.Get("Directory.NoServers") });
        }
        serverIdView = new TextView(this) { TextSize = 12.5f };
        serverIdView.SetTextColor(palette.SecondaryText);
        serverIdView.SetTextIsSelectable(true);
        pickerSection.AddView(serverIdView, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(6) });
        accessStatus = new TextView(this) { TextSize = 13.5f };
        accessStatus.SetTextColor(palette.SecondaryText);
        pickerSection.AddView(accessStatus, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(6) });
        var pickerActions = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        refresh = Action("Directory.RefreshAccess");
        refresh.Click += async (_, _) => await RefreshAccessAsync();
        pickerActions.AddView(refresh, new LinearLayout.LayoutParams(0, Dp(44), 1f));
        remove = Action("Directory.RemoveServer");
        remove.Click += (_, _) => RemoveCurrent();
        pickerActions.AddView(remove, new LinearLayout.LayoutParams(0, Dp(44), 1f) { LeftMargin = Dp(8) });
        pickerSection.AddView(pickerActions, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(8) });

        var addSection = Card(shell);
        addSection.AddView(SectionTitle("Directory.AddServer"));
        origin = Field(addSection, "Directory.Origin", "", InputTypes.ClassText | InputTypes.TextVariationUri);
        addSection.AddView(new TextView(this) { Text = AndroidStrings.Get("Directory.AutoId"), TextSize = 12.5f });
        useProxy = new CheckBox(this) { Text = AndroidStrings.Get("Directory.UseSystemProxy"), Checked = true };
        useProxy.SetTextColor(palette.PrimaryText);
        addSection.AddView(useProxy);
        add = Action("Directory.AddServerAction");
        add.Click += async (_, _) => await AddServerAsync();
        addSection.AddView(add, new LinearLayout.LayoutParams(-1, Dp(48)) { TopMargin = Dp(8) });

        var activation = Card(shell);
        activation.AddView(SectionTitle("Directory.Invite"));
        invite = Field(activation, "Directory.Invite", "");
        invite.InputType = InputTypes.ClassText | InputTypes.TextVariationPassword;
        activate = Action("Directory.Activate");
        activate.Click += async (_, _) => await ActivateAsync();
        activation.AddView(activate, new LinearLayout.LayoutParams(-1, Dp(48)) { TopMargin = Dp(8) });

        var admin = Card(shell);
        admin.AddView(SectionTitle("Directory.AdminTitle"));
        customAdmin = new CheckBox(this) { Text = AndroidStrings.Get("Directory.CustomAdmin") };
        customAdmin.SetTextColor(palette.PrimaryText);
        admin.AddView(customAdmin);
        adminPanel = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        adminAddress = Field((LinearLayout)adminPanel, "Directory.AdminOrigin", "", InputTypes.ClassText | InputTypes.TextVariationUri);
        admin.AddView(adminPanel);
        customAdmin.CheckedChange += (_, _) =>
            adminPanel.Visibility = customAdmin.Checked ? ViewStates.Visible : ViewStates.Gone;
        openAdmin = Action("Directory.AdminOpen");
        openAdmin.Click += (_, _) => OpenAdmin(false);
        admin.AddView(openAdmin, new LinearLayout.LayoutParams(-1, Dp(44)));
        approve = Action("Directory.AdminApprove");
        approve.Click += async (_, _) => await ApproveAsync();
        admin.AddView(approve, new LinearLayout.LayoutParams(-1, Dp(44)) { TopMargin = Dp(8) });

        status = new TextView(this) { TextSize = 13.5f };
        status.SetTextColor(palette.PrimaryText);
        status.SetTextIsSelectable(true);
        shell.AddView(status, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(8) });

        SelectionChanged();
    }

    void SelectionChanged()
    {
        accessQuery?.Cancel();
        accessQuery = null;
        currentAccess = null;
        accessChecking = false;
        accessStatus!.Text = "";
        serverIdView!.Text = current is null ? "" : $"{AndroidStrings.Get("Directory.ServerId")}: {current.ServerId:D}";
        status!.Text = "";
        invite!.Text = "";
        if (current is null)
        {
            customAdmin!.Checked = false;
            adminAddress!.Text = "";
        }
        else
        {
            using var prefs = GetSharedPreferences(MainActivity.DirectoryPrefs, FileCreationMode.Private)!;
            string key = "admin:" + ViewerAccess.KeyName(current);
            string stored = prefs.GetString(key, "") ?? "";
            adminAddress!.Text = stored;
            customAdmin!.Checked = stored.Length > 0 &&
                ViewerAccess.AdminPage(stored) != ViewerAccess.AdminPage(current.Origin.AbsoluteUri);
        }
        adminPanel!.Visibility = customAdmin!.Checked ? ViewStates.Visible : ViewStates.Gone;
        UpdateControls();
        _ = RefreshAccessAsync();
    }

    void UpdateControls()
    {
        bool idle = operation is null;
        bool has = current is not null;
        if (picker is not null) picker.Enabled = idle;
        if (origin is not null) origin.Enabled = idle;
        if (useProxy is not null) useProxy.Enabled = idle;
        if (add is not null) add.Enabled = idle;
        if (remove is not null) remove.Enabled = idle && has;
        if (refresh is not null) refresh.Enabled = idle && has;
        bool activation = has && !accessChecking && currentAccess is not (ViewerAccessState.Active or ViewerAccessState.Revoked);
        if (invite is not null) invite.Enabled = idle && activation;
        if (activate is not null) activate.Enabled = idle && activation;
        if (customAdmin is not null) customAdmin.Enabled = idle && has;
        if (adminAddress is not null) adminAddress.Enabled = idle && has;
        if (openAdmin is not null) openAdmin.Enabled = idle && has;
        if (approve is not null) approve.Enabled = idle && has;
    }

    async Task RefreshAccessAsync()
    {
        accessQuery?.Cancel();
        accessQuery = null;
        if (current is not { } server)
        {
            accessStatus!.Text = "";
            currentAccess = null;
            accessChecking = false;
            UpdateControls();
            return;
        }
        var cancellation = new CancellationTokenSource();
        accessQuery = cancellation;
        accessChecking = true;
        accessStatus!.Text = AndroidStrings.Get("Directory.AccessChecking");
        UpdateControls();
        try
        {
            using var client = new DeviceDirectoryClient(server) { OpenViewerKey = () => AndroidDeviceKey.OpenViewer(server) };
            var state = await client.Status(cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            currentAccess = state;
            accessStatus.Text = AndroidStrings.Get(state switch
            {
                ViewerAccessState.Active => "Directory.AccessActive",
                ViewerAccessState.Inactive => "Directory.AccessInactive",
                ViewerAccessState.Revoked => "Directory.AccessRevoked",
                _ => "Directory.AccessUnknown"
            });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException)
        {
            if (!cancellation.IsCancellationRequested)
            {
                currentAccess = null;
                accessStatus.Text = AndroidStrings.Get("Directory.ServerChanged");
            }
        }
        catch (Exception)
        {
            if (!cancellation.IsCancellationRequested)
            {
                currentAccess = null;
                accessStatus.Text = AndroidStrings.Get("Directory.AccessUnknown");
            }
        }
        finally
        {
            bool current = ReferenceEquals(accessQuery, cancellation);
            if (current)
            {
                accessQuery = null;
                accessChecking = false;
            }
            cancellation.Dispose();
            if (current && !IsFinishing && !IsDestroyed) UpdateControls();
        }
    }

    async Task AddServerAsync()
    {
        if (operation is not null) return;
        if (DeviceDirectorySettings.ParseOrigin(origin?.Text ?? "") is not { } parsed)
        { SetStatus("Directory.InvalidSettings"); return; }
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        SetStatus("Directory.CheckingEndpoint");
        UpdateControls();
        DeviceDirectorySettings? added = null;
        try
        {
            var found = await DeviceDirectoryClient.Discover(parsed, useProxy?.Checked == true,
                ConfirmCertificate, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (found is null) { SetStatus("Directory.CertificateDeclined"); return; }
            if (!await ConfirmDirectoryPrompt("Directory.Title", AndroidStrings.Format("Directory.ConfirmServer",
                found.Origin.AbsoluteUri, found.ServerId.ToString("D")), "Directory.Save", cancellation.Token))
            { SetStatus("Directory.ServerDeclined"); return; }
            RelayServerStore.Remember(this, found);
            added = found;
            SetStatus("Directory.Saved");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException) { SetStatus("Directory.ServerChanged"); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            AuthenticationException or CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.EndpointFailed"); }
        finally
        {
            operation = null;
            if (added is not null)
            {
                Show(added);
                SetStatus("Directory.Saved");
            }
            else if (!cancellation.IsCancellationRequested) UpdateControls();
        }
    }

    async Task ActivateAsync()
    {
        if (operation is not null || current is not { } server) return;
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        SetStatus("Directory.CheckingEndpoint");
        UpdateControls();
        try
        {
            using var client = new DeviceDirectoryClient(server) { OpenViewerKey = () => AndroidDeviceKey.OpenViewer(server) };
            await client.Redeem(invite?.Text ?? "", cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            invite!.Text = "";
            SetStatus("Directory.Activated");
        }
        catch (AuthenticationException) { if (!cancellation.IsCancellationRequested) SetStatus("Directory.InviteRejected"); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.Unavailable"); }
        finally
        {
            operation = null;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
        if (!cancellation.IsCancellationRequested) await RefreshAccessAsync();
    }

    async Task ApproveAsync()
    {
        if (operation is not null || current is not { } server) return;
        if (ViewerAccess.AdminPage(AdminOrigin()) is null) { SetStatus("Directory.InvalidSettings"); return; }
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        SetStatus("Directory.CheckingEndpoint");
        UpdateControls();
        try
        {
            using var client = new DeviceDirectoryClient(server) { OpenViewerKey = () => AndroidDeviceKey.OpenViewer(server) };
            bool ok = await client.RequestApproval(item =>
            {
                if (cancellation.IsCancellationRequested) return;
                status!.Text = AndroidStrings.Get("Directory.AdminWaiting") + "\n" + item.Code + "\n" + item.Fingerprint;
                OpenAdmin(true);
            }, cancellation.Token);
            if (!cancellation.IsCancellationRequested) SetStatus(ok ? "Directory.AdminDone" : "Directory.AdminDenied");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            AuthenticationException or CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.Unavailable"); }
        finally
        {
            operation = null;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
        if (!cancellation.IsCancellationRequested) await RefreshAccessAsync();
    }

    void RemoveCurrent()
    {
        if (operation is not null || current is not { } server) return;
        try
        {
            if (!RelayServerStore.Remove(this, server))
            {
                SetStatus("Directory.ServerInUse");
                return;
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            SetStatus("Directory.SaveFailed");
            return;
        }
        current = null;
        Show();
    }

    void OpenAdmin(bool approval)
    {
        if (current is not { } server) return;
        var page = ViewerAccess.AdminPage(AdminOrigin(), approval);
        if (page is null) { SetStatus("Directory.InvalidSettings"); return; }
        try
        {
            StartActivity(new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(page.AbsoluteUri)));
            using var prefs = GetSharedPreferences(MainActivity.DirectoryPrefs, FileCreationMode.Private)!;
            prefs.Edit()!.PutString("admin:" + ViewerAccess.KeyName(server), page.GetLeftPart(UriPartial.Authority))!.Apply();
        }
        catch (ActivityNotFoundException) { SetStatus("Directory.Unavailable"); }
    }

    string AdminOrigin() => current is null ? "" :
        customAdmin?.Checked == true ? adminAddress?.Text ?? "" : current.Origin.AbsoluteUri;

    Task<bool> ConfirmCertificate(Uri origin, DirectoryCertificate certificate, CancellationToken cancellation) =>
        ConfirmDirectoryPrompt("Directory.CertificateTitle", AndroidStrings.Format("Directory.CertificatePrompt",
            origin.AbsoluteUri, certificate.Sha256, certificate.NotBefore.ToString("g"), certificate.NotAfter.ToString("g")),
            "Directory.TrustCertificate", cancellation);

    async Task<bool> ConfirmDirectoryPrompt(string title, string message, string positive,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var prompt = AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get(title))!
            .SetMessage(message)!
            .SetPositiveButton(AndroidStrings.Get(positive), (_, _) => decision.TrySetResult(true))!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => decision.TrySetResult(false))!
            .Create()!;
        prompt.DismissEvent += (_, _) => decision.TrySetResult(false);
        prompt.Show();
        using var registration = cancellation.Register(() => RunOnUiThread(() =>
        {
            if (decision.TrySetCanceled(cancellation)) prompt.Dismiss();
        }));
        bool accepted = await decision.Task;
        cancellation.ThrowIfCancellationRequested();
        return accepted;
    }

    void SetStatus(string key)
    {
        if (status is not null) status.Text = AndroidStrings.Get(key);
    }

    LinearLayout Card(LinearLayout parent)
    {
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.Background = AndroidTheme.MakeRounded(palette.CardBackground, Dp(12), palette.CardStroke, Dp(1));
        card.Elevation = palette.IsLight ? Dp(1) : 0f;
        card.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        parent.AddView(card, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(12) });
        return card;
    }

    TextView SectionTitle(string key)
    {
        var title = new TextView(this) { Text = AndroidStrings.Get(key), TextSize = 16 };
        title.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        title.SetTextColor(palette.PrimaryText);
        title.SetPadding(0, 0, 0, Dp(6));
        return title;
    }

    EditText Field(LinearLayout parent, string hintKey, string value, InputTypes type = InputTypes.ClassText)
    {
        var edit = new EditText(this)
        {
            Hint = AndroidStrings.Get(hintKey),
            Text = value,
            InputType = type,
            SaveEnabled = false,
            ImportantForAutofill = ImportantForAutofill.No
        };
        edit.SetSingleLine(true);
        AndroidTheme.StyleField(edit, palette);
        parent.AddView(edit, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(8) });
        return edit;
    }

    Button Action(string key)
    {
        var button = new Button(this) { Text = AndroidStrings.Get(key), TextSize = 15 };
        button.SetAllCaps(false);
        button.StateListAnimator = null;
        button.Elevation = 0;
        button.BackgroundTintList = null;
        button.Background = AndroidTheme.MakeInteractive(palette.ButtonNeutralBg, Dp(6), palette.RippleColor, palette.CardStroke, Dp(1));
        button.SetTextColor(palette.ButtonNeutralText);
        button.SetMinimumHeight(Dp(44));
        button.SetPadding(Dp(12), 0, Dp(12), 0);
        return button;
    }

    static string Label(DeviceDirectorySettings server) =>
        $"{server.Origin.GetLeftPart(UriPartial.Authority)} · {server.ServerId:N}"[..Math.Min(
            $"{server.Origin.GetLeftPart(UriPartial.Authority)} · {server.ServerId:N}".Length, 64)];

    int Dp(int value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);
}
