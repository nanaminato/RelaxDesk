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
using Android.Window;
using RelaxDesk.Core.Rendezvous;
using OperationCanceledException = System.OperationCanceledException;
using Orientation = Android.Widget.Orientation;

namespace RelaxDesk.Mobile;

/// <summary>Adds, removes and activates Relay servers for the Android Viewer.</summary>
[Activity(Exported = false, EnableOnBackInvokedCallback = true, Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize |
        ConfigChanges.ScreenLayout | ConfigChanges.UiMode)]
public sealed class RelayServersActivity : Activity
{
    readonly List<DeviceDirectorySettings> servers = [];
    ThemePalette palette;
    readonly Dictionary<(Uri, Guid), (ViewerAccessState? State, DateTimeOffset? CheckedAt)> lastAccess = [];
    readonly Dictionary<(Uri, Guid), ViewerAccessState?> listAccess = [];
    TextView? accessStatus, lastCheck, status;
    EditText? origin, displayName, invite, adminAddress;
    ScrollView? listScroll;
    LinearLayout? activationFields;
    readonly List<View> navigation = [];
    readonly Dictionary<(Uri, Guid), Button> listRows = [];
    int listScrollY;
    CheckBox? useProxy, customAdmin;
    Button? save, activate, openAdmin, approve, refresh, more;
    CancellationTokenSource? operation, accessQuery;
    DeviceDirectorySettings? current;
    ViewerAccessState? currentAccess;
    bool accessChecking, resumed;
    BackCallback? systemBack;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        AndroidStrings.Init(this);
        AndroidTheme.Init(this);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            var callback = new BackCallback(NavigateBack);
            systemBack = callback;
            OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(IOnBackInvokedDispatcher.PriorityDefault, callback);
        }
        Show();
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (resumed && current is not null && operation is null) _ = RefreshAccessAsync();
        else resumed = true;
    }

    protected override void OnDestroy()
    {
        operation?.Cancel();
        accessQuery?.Cancel();
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && systemBack is { } callback)
        {
            OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(callback);
            callback.Dispose();
        }
        base.OnDestroy();
    }

    public override void OnBackPressed() => NavigateBack();

    [System.Runtime.Versioning.SupportedOSPlatform("android33.0")]
    sealed class BackCallback(Action callback) : Java.Lang.Object, IOnBackInvokedCallback
    {
        public void OnBackInvoked() => callback();
    }

    void NavigateBack()
    {
        if (operation is not null) { operation.Cancel(); return; }
        if (origin is not null || current is not null) Show();
        else Finish();
    }

    void Show(DeviceDirectorySettings? select = null, bool adding = false, string? proposedAddress = null)
    {
        accessQuery?.Cancel();
        accessQuery = null;
        currentAccess = null;
        accessChecking = false;
        if (listScroll is not null) listScrollY = listScroll.ScrollY;
        listScroll = null;
        navigation.Clear();
        listRows.Clear();
        origin = displayName = invite = adminAddress = null;
        useProxy = customAdmin = null;
        activationFields = null;
        accessStatus = lastCheck = status = null;
        save = activate = openAdmin = approve = refresh = more = null;
        bool loadFailed = false;
        try { servers.Clear(); servers.AddRange(RelayServerStore.Load(this)); }
        catch (Exception error) when (error is IOException or InvalidDataException) { loadFailed = true; }
        current = select is null ? null : servers.FirstOrDefault(server => DeviceDirectoryCatalog.Same(server, select));
        palette = AndroidTheme.GetPalette(this);
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        page.SetBackgroundColor(palette.PageBackground);
        page.SetOnApplyWindowInsetsListener(new MainActivity.InsetsListener((top, bottom, left, right) =>
            page.SetPadding(left, top, right, bottom)));
        var bar = new LinearLayout(this);
        bar.SetGravity(GravityFlags.CenterVertical);
        bar.SetBackgroundColor(palette.AppBarBackground);
        bar.SetPadding(Dp(12), Dp(10), Dp(16), Dp(10));
        var back = Action("settings_back");
        back.Text = "‹";
        back.TextSize = 22;
        back.ContentDescription = AndroidStrings.Get("settings_back");
        back.Click += (_, _) => NavigateBack();
        bar.AddView(back, new LinearLayout.LayoutParams(Dp(44), Dp(44)));
        bool split = (Resources?.Configuration?.ScreenWidthDp ?? 0) >= 720 && !adding;
        var title = SectionTitle(adding ? "Directory.AddServer" : current is not null && !split
            ? "Directory.Title" : "relay_servers");
        title.TextSize = 20;
        title.SetPadding(Dp(14), 0, Dp(12), 0);
        bar.AddView(title, new LinearLayout.LayoutParams(0, -2, 1f));
        if (!adding && (current is null || split))
        {
            var add = Action("Directory.AddServer");
            add.Click += (_, _) => Show(adding: true);
            bar.AddView(add);
            navigation.Add(add);
        }
        if (current is not null)
        {
            more = Action("Directory.ServerActions");
            more.Text = "⋮";
            more.ContentDescription = AndroidStrings.Get("Directory.ServerActions");
            more.Click += (_, _) => ShowServerMenu();
            bar.AddView(more, new LinearLayout.LayoutParams(Dp(48), Dp(44)));
        }
        page.AddView(bar);
        var divider = new View(this);
        divider.SetBackgroundColor(palette.AppBarDivider);
        page.AddView(divider, new LinearLayout.LayoutParams(-1, Dp(1)));
        var body = new LinearLayout(this) { Orientation = split ? Orientation.Horizontal : Orientation.Vertical };
        page.AddView(body, new LinearLayout.LayoutParams(-1, 0, 1f));
        if (split || !adding && current is null)
        {
            var list = Pane(out var scroll);
            listScroll = scroll;
            body.AddView(scroll, split ? new LinearLayout.LayoutParams(Dp(300), -1) : new LinearLayout.LayoutParams(-1, -1));
            if (loadFailed) list.AddView(Note(AndroidStrings.Get("Directory.SaveFailed")));
            else if (servers.Count == 0) list.AddView(Note(AndroidStrings.Get("Directory.NoServers")));
            foreach (var server in servers)
            {
                var row = Action("Directory.Title");
                row.Text = RowText(server, listAccess.GetValueOrDefault((server.Origin, server.ServerId)));
                listRows[(server.Origin, server.ServerId)] = row;
                row.SetSingleLine(false);
                row.Gravity = GravityFlags.Start | GravityFlags.CenterVertical;
                if (current is not null && DeviceDirectoryCatalog.Same(current, server))
                    row.Selected = true;
                row.Click += (_, _) => Show(server);
                list.AddView(row, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(8) });
                navigation.Add(row);
            }
            scroll.Post(() => scroll.ScrollTo(0, listScrollY));
        }
        if (split || adding || current is not null)
        {
            var detail = Pane(out var detailScroll);
            body.AddView(detailScroll, split ? new LinearLayout.LayoutParams(0, -1, 1f) : new LinearLayout.LayoutParams(-1, -1));
            if (adding || current is not null) BuildForm(detail, adding, proposedAddress);
            else detail.AddView(Note(AndroidStrings.Get("Directory.SelectSavedServer")));
        }
        SetContentView(page);
        AndroidTheme.ApplyWindowChrome(this);
        page.RequestApplyInsets();
        UpdateControls();
        if (current is not null) _ = RefreshAccessAsync();
    }

    LinearLayout Pane(out ScrollView scroll)
    {
        scroll = new ScrollView(this) { FillViewport = true };
        var shell = new LinearLayout(this) { Orientation = Orientation.Vertical, FocusableInTouchMode = true };
        shell.SetPadding(Dp(16), Dp(16), Dp(16), Dp(24));
        scroll.AddView(shell);
        shell.RequestFocus();
        return shell;
    }

    void BuildForm(LinearLayout shell, bool adding, string? proposedAddress)
    {
        var settings = Card(shell);
        settings.AddView(SectionTitle(adding ? "Directory.AddServer" : "Directory.Title"));
        status = Note("");
        status.SetTextIsSelectable(true);
        settings.AddView(status);
        displayName = Field(settings, "Directory.DisplayName", current?.DisplayName ?? "");
        displayName.SetFilters([new InputFilterLengthFilter(80)]);
        if (adding)
        {
            origin = Field(settings, "Directory.Origin", proposedAddress ?? "", InputTypes.ClassText | InputTypes.TextVariationUri);
            settings.AddView(Note(AndroidStrings.Get("Directory.AutoId")));
        }
        else if (current is { } server)
        {
            var identity = Note(server.Origin.GetLeftPart(UriPartial.Authority) + "\n" +
                $"{AndroidStrings.Get("Directory.ServerId")}: {server.ServerId:D}");
            identity.SetTextIsSelectable(true);
            settings.AddView(identity);
        }
        useProxy = new CheckBox(this) { Text = AndroidStrings.Get("Directory.UseSystemProxy"), Checked = current?.UseSystemProxy ?? true };
        useProxy.SetTextColor(palette.PrimaryText);
        settings.AddView(useProxy);
        save = Action(adding ? "Directory.AddServerAction" : "Directory.Save");
        save.Click += async (_, _) =>
        {
            if (adding) await AddServerAsync();
            else await SaveSettingsAsync();
        };
        settings.AddView(save, new LinearLayout.LayoutParams(-1, Dp(48)) { TopMargin = Dp(8) });
        if (adding || current is null) return;

        var authorization = Card(shell);
        authorization.AddView(SectionTitle("Directory.ViewerAuthorization"));
        accessStatus = Note(AndroidStrings.Get(StateText(null)));
        authorization.AddView(accessStatus);
        lastCheck = Note("");
        authorization.AddView(lastCheck);
        refresh = Action("Directory.RefreshAccess");
        refresh.Click += async (_, _) => await RefreshAccessAsync();
        authorization.AddView(refresh, new LinearLayout.LayoutParams(-1, Dp(44)) { TopMargin = Dp(8) });
        activationFields = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        invite = Field(activationFields, "Directory.Invite", "", InputTypes.ClassText | InputTypes.TextVariationPassword);
        activate = Action("Directory.Activate");
        activate.Click += async (_, _) => await ActivateAsync();
        activationFields.AddView(activate, new LinearLayout.LayoutParams(-1, Dp(48)) { TopMargin = Dp(8) });
        authorization.AddView(activationFields);

        var admin = Card(shell);
        admin.AddView(SectionTitle("Directory.AdminTitle"));
        using var prefs = GetSharedPreferences(MainActivity.DirectoryPrefs, FileCreationMode.Private)!;
        string stored = prefs.GetString("admin:" + ViewerAccess.KeyName(current), "") ?? "";
        customAdmin = new CheckBox(this) { Text = AndroidStrings.Get("Directory.CustomAdmin"),
            Checked = stored.Length > 0 && ViewerAccess.AdminPage(stored) != ViewerAccess.AdminPage(current.Origin.AbsoluteUri) };
        customAdmin.SetTextColor(palette.PrimaryText);
        admin.AddView(customAdmin);
        var addressPanel = new LinearLayout(this) { Orientation = Orientation.Vertical,
            Visibility = customAdmin.Checked ? ViewStates.Visible : ViewStates.Gone };
        adminAddress = Field(addressPanel, "Directory.AdminOrigin", stored, InputTypes.ClassText | InputTypes.TextVariationUri);
        admin.AddView(addressPanel);
        customAdmin.CheckedChange += (_, _) => addressPanel.Visibility = customAdmin.Checked ? ViewStates.Visible : ViewStates.Gone;
        openAdmin = Action("Directory.AdminOpen");
        openAdmin.Click += (_, _) => OpenAdmin(false);
        admin.AddView(openAdmin, new LinearLayout.LayoutParams(-1, Dp(44)));
        approve = Action("Directory.AdminApprove");
        approve.Click += async (_, _) => await ApproveAsync();
        admin.AddView(approve, new LinearLayout.LayoutParams(-1, Dp(44)) { TopMargin = Dp(8) });
    }

    void ShowServerMenu()
    {
        if (more is null || current is not { } server || operation is not null) return;
        var menu = new PopupMenu(this, more);
        menu.DismissEvent += (_, _) => menu.Dispose();
        var options = menu.Menu!;
        if (currentAccess == ViewerAccessState.Active || lastAccess.GetValueOrDefault((server.Origin, server.ServerId)).State == ViewerAccessState.Active)
            options.Add(0, 1, 0, AndroidStrings.Get("Directory.Reactivate"));
        options.Add(0, 2, 1, AndroidStrings.Get("Directory.ChangeAddress"));
        options.Add(0, 3, 2, AndroidStrings.Get("Directory.RemoveServer"));
        menu.MenuItemClick += async (_, e) =>
        {
            if (e.Item?.ItemId == 1)
            {
                await RefreshAccessAsync();
                if (current == server && currentAccess == ViewerAccessState.Active)
                    SetStatus("Directory.AlreadyActivated");
            }
            else if (e.Item?.ItemId == 2) Show(adding: true, proposedAddress: server.Origin.AbsoluteUri);
            else if (e.Item?.ItemId == 3 && await ConfirmDirectoryPrompt("Directory.RemoveServer",
                AndroidStrings.Format("Directory.RemoveServerPrompt", server.Origin.GetLeftPart(UriPartial.Authority)),
                "Directory.RemoveServer", CancellationToken.None) && current == server && !IsFinishing && !IsDestroyed)
                RemoveCurrent();
        };
        menu.Show();
    }

    void UpdateControls()
    {
        bool idle = operation is null;
        foreach (var view in navigation) view.Enabled = idle;
        if (origin is not null) origin.Enabled = idle;
        if (displayName is not null) displayName.Enabled = idle;
        if (useProxy is not null) useProxy.Enabled = idle;
        if (save is not null) save.Enabled = idle;
        if (more is not null) more.Enabled = idle;
        if (refresh is not null) refresh.Enabled = idle && !accessChecking;
        bool canActivate = !accessChecking && currentAccess == ViewerAccessState.Inactive;
        if (activationFields is not null)
        {
            // A routine refresh must not erase a code in progress. Other confirmed states clear it.
            activationFields.Visibility = canActivate ? ViewStates.Visible : ViewStates.Gone;
            if (!canActivate && !accessChecking && invite is not null) invite.Text = "";
        }
        if (invite is not null) invite.Enabled = idle && canActivate;
        if (activate is not null) activate.Enabled = idle && canActivate;
        if (customAdmin is not null) customAdmin.Enabled = idle;
        if (adminAddress is not null) adminAddress.Enabled = idle;
        if (openAdmin is not null) openAdmin.Enabled = idle;
        if (approve is not null)
            approve.Visibility = canActivate ? ViewStates.Visible : ViewStates.Gone;
        if (approve is not null) approve.Enabled = idle && canActivate;
    }

    static string StateText(ViewerAccessState? state) => state switch
    {
        ViewerAccessState.Active => "Directory.AccessActive",
        ViewerAccessState.Inactive => "Directory.AccessInactive",
        ViewerAccessState.Revoked => "Directory.AccessRevoked",
        _ => "Directory.AccessUnknown"
    };

    static string RowText(DeviceDirectorySettings server, ViewerAccessState? state) =>
        (server.DisplayName is { Length: > 0 } name ? name + "\n" : "") +
            server.Origin.GetLeftPart(UriPartial.Authority) + "\n" + AndroidStrings.Get(StateText(state));

    TextView Note(string value)
    {
        var view = new TextView(this) { Text = value, TextSize = 13.5f };
        view.SetTextColor(palette.SecondaryText);
        view.SetPadding(0, Dp(4), 0, Dp(4));
        return view;
    }

    async Task RefreshAccessAsync()
    {
        accessQuery?.Cancel();
        accessQuery = null;
        if (current is not { } server || accessStatus is null) return;
        var view = accessStatus;
        var identity = (server.Origin, server.ServerId);
        var previous = lastAccess.GetValueOrDefault(identity);
        if (lastCheck is not null && previous.CheckedAt is { } checkedAt)
            lastCheck.Text = AndroidStrings.Format("Directory.LastChecked", checkedAt.ToLocalTime().ToString("g"),
                AndroidStrings.Get(StateText(previous.State)));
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
            var checkedNow = DateTimeOffset.Now;
            lastAccess[identity] = (state, checkedNow);
            view.Text = AndroidStrings.Get(StateText(state)) + (state == ViewerAccessState.Revoked
                ? "\n" + AndroidStrings.Get("Directory.ContactAdmin") : "");
            if (lastCheck is not null)
                lastCheck.Text = AndroidStrings.Format("Directory.LastChecked", checkedNow.ToString("g"),
                    AndroidStrings.Get(StateText(state)));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException)
        {
            if (!cancellation.IsCancellationRequested)
            {
                currentAccess = null;
                view.Text = AndroidStrings.Get("Directory.ServerChanged");
            }
        }
        catch (Exception)
        {
            if (!cancellation.IsCancellationRequested)
            {
                currentAccess = null;
                view.Text = AndroidStrings.Get("Directory.AccessUnknown");
            }
        }
        finally
        {
            bool current = ReferenceEquals(accessQuery, cancellation);
            if (current)
            {
                accessQuery = null;
                accessChecking = false;
                listAccess[identity] = currentAccess;
                if (!IsFinishing && !IsDestroyed && listRows.TryGetValue(identity, out var row))
                    row.Text = RowText(server, currentAccess);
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
            var existing = servers.FirstOrDefault(server => DeviceDirectoryCatalog.Same(server, found));
            var toSave = existing ?? (found with { DisplayName = ReadDisplayName() });
            if (existing is null) RelayServerStore.Remember(this, toSave, verifiedEdit: true);
            added = toSave;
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
            else if (!IsFinishing && !IsDestroyed) UpdateControls();
        }
    }

    string? ReadDisplayName()
    {
        string value = displayName?.Text?.Trim() ?? "";
        return value.Length == 0 ? null : value;
    }

    async Task SaveSettingsAsync()
    {
        if (operation is not null || current is not { } server) return;
        var edited = server with { DisplayName = ReadDisplayName(), UseSystemProxy = useProxy?.Checked == true };
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        UpdateControls();
        try
        {
            if (edited.UseSystemProxy != server.UseSystemProxy)
            {
                SetStatus("Directory.CheckingEndpoint");
                var certificate = await DeviceDirectoryClient.VerifyEndpoint(edited, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (certificate is not null)
                {
                    if (!await ConfirmCertificate(edited.Origin, certificate, cancellation.Token))
                    { SetStatus("Directory.CertificateDeclined"); return; }
                    edited = edited with { CertificateSha256 = certificate.Sha256 };
                    if (await DeviceDirectoryClient.VerifyEndpoint(edited, cancellation.Token) is not null)
                    { SetStatus("Directory.EndpointFailed"); return; }
                }
            }
            cancellation.Token.ThrowIfCancellationRequested();
            RelayServerStore.Remember(this, edited, verifiedEdit: true);
            operation = null;
            Show(edited);
            SetStatus("Directory.SettingsSaved");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException) { SetStatus("Directory.ServerChanged"); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            AuthenticationException or CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.SaveFailed"); }
        finally
        {
            operation = null;
            if (!IsFinishing && !IsDestroyed) UpdateControls();
        }
    }

    async Task ActivateAsync()
    {
        if (operation is not null || current is not { } server || currentAccess != ViewerAccessState.Inactive || accessChecking) return;
        if (string.IsNullOrWhiteSpace(invite?.Text)) { SetStatus("Directory.InviteRequired"); return; }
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
            if (!IsFinishing && !IsDestroyed) UpdateControls();
        }
        if (!cancellation.IsCancellationRequested) await RefreshAccessAsync();
    }

    async Task ApproveAsync()
    {
        if (operation is not null || current is not { } server || currentAccess != ViewerAccessState.Inactive || accessChecking) return;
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
            if (!IsFinishing && !IsDestroyed) UpdateControls();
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
        listAccess.Remove((server.Origin, server.ServerId));
        lastAccess.Remove((server.Origin, server.ServerId));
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

    int Dp(int value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);
}
