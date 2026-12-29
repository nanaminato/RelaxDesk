using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using Android.Window;
using RelaxDesk.Core.Rendezvous;
using OperationCanceledException = System.OperationCanceledException;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

/// <summary>Adds, edits, removes and activates Relay servers for the Android Viewer.</summary>
[Activity(Exported = false, EnableOnBackInvokedCallback = true, Theme = "@style/Theme.RelaxDesk",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize |
        ConfigChanges.ScreenLayout | ConfigChanges.UiMode)]
public sealed class RelayServersActivity : Activity
{
    readonly List<DeviceDirectorySettings> servers = [];
    ThemePalette palette;
    readonly Dictionary<(Uri, Guid), (ViewerAccessState? State, DateTimeOffset? CheckedAt)> lastAccess = [];
    readonly Dictionary<(Uri, Guid), ViewerAccessState?> listAccess = [];
    readonly HashSet<(Uri, Guid)> listChecked = [];
    TextView? accessStatus, lastCheck, status, accessDetail;
    ImageView? accessIcon;
    EditText? origin, displayName, invite, adminAddress;
    LinearLayout? activationFields, adminBody;
    ImageView? adminChevron;
    readonly List<View> navigation = [];
    readonly Dictionary<(Uri, Guid), TextView> listRows = [];
    Switch? useProxy, customAdmin;
    Button? save, activate, openAdmin, approve, refresh, removeServer;
    ImageButton? more;
    CancellationTokenSource? operation, accessQuery;
    DeviceDirectorySettings? current;
    ViewerAccessState? currentAccess;
    bool accessChecking, resumed, adminExpanded;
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

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if (operation is null)
            Show(current, adding: current is null && origin is not null);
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
        adminExpanded = false;
        navigation.Clear();
        listRows.Clear();
        origin = displayName = invite = adminAddress = null;
        useProxy = customAdmin = null;
        activationFields = adminBody = null;
        adminChevron = null;
        accessStatus = lastCheck = status = accessDetail = null;
        accessIcon = null;
        save = activate = openAdmin = approve = refresh = removeServer = null;
        more = null;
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
        bar.SetBackgroundColor(palette.PageBackground);
        bar.SetPadding(Dp(6), Dp(6), Dp(10), Dp(6));
        bar.SetMinimumHeight(Dp(58));
        var back = FluentUi.IconButton(this, palette, Resource.Drawable.ic_fluent_arrow_left_24,
            AndroidStrings.Get("settings_back"));
        back.Click += (_, _) => NavigateBack();
        bar.AddView(back);
        string titleText = adding ? AndroidStrings.Get("Directory.AddServer")
            : current is not null ? AndroidStrings.Get("Directory.Title") : AndroidStrings.Get("relay_servers");
        var title = FluentUi.Text(this, titleText, 22, palette.PrimaryText, semibold: true);
        title.SetSingleLine(true);
        title.Ellipsize = TextUtils.TruncateAt.End;
        title.SetPadding(Dp(6), 0, Dp(8), 0);
        bar.AddView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        if (!adding)
        {
            if (current is null)
            {
                var add = FluentUi.Button(this, palette, AndroidStrings.Get("Directory.AddServer"), primary: true,
                    heightDp: 44, textSp: 13.5f);
                add.SetPadding(Dp(14), 0, Dp(14), 0);
                add.Click += (_, _) => Show(adding: true);
                bar.AddView(add, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(44)));
                navigation.Add(add);
            }
            else
            {
                more = FluentUi.IconButton(this, palette, Resource.Drawable.ic_fluent_more_horizontal_24,
                    AndroidStrings.Get("Directory.ServerActions"));
                more.Click += (_, _) => ShowServerMenu();
                bar.AddView(more);
            }
        }
        page.AddView(bar);

        var scroll = FluentUi.CreateScrollView(this, fillViewport: true);
        var column = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var metrics = Resources!.DisplayMetrics!;
        int targetWidth = Math.Min(Dp(760), Math.Max(1, metrics.WidthPixels - Dp(32)));
        scroll.AddView(column, new FrameLayout.LayoutParams(targetWidth, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.CenterHorizontal
        });
        page.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1f));

        if (adding) BuildAddPage(column, proposedAddress);
        else if (current is { } server) BuildDetailPage(column, server);
        else BuildListPage(column, loadFailed);

        SetContentView(page);
        AndroidTheme.ApplyWindowChrome(this);
        page.RequestApplyInsets();
        UpdateControls();
        if (current is not null) _ = RefreshAccessAsync();
    }

    void BuildListPage(LinearLayout column, bool loadFailed)
    {
        column.SetPadding(Dp(16), Dp(4), Dp(16), Dp(28));
        if (loadFailed)
        {
            var notice = FluentUi.Notice(this, palette, AndroidStrings.Get("Directory.SaveFailed"));
            column.AddView(notice, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(10) });
        }
        if (servers.Count == 0)
        {
            var empty = new LinearLayout(this) { Orientation = Orientation.Vertical };
            empty.SetGravity(GravityFlags.CenterHorizontal);
            empty.SetPadding(Dp(16), Dp(48), Dp(16), Dp(48));
            empty.AddView(FluentUi.IconTile(this, palette, Resource.Drawable.ic_fluent_dns_24, 80, 38));
            var title = FluentUi.Text(this, AndroidStrings.Get("relay_servers"), 18, palette.PrimaryText, semibold: true);
            title.SetPadding(0, Dp(18), 0, 0);
            empty.AddView(title);
            var hint = FluentUi.Text(this, AndroidStrings.Get("Directory.NoServers"), 14, palette.SecondaryText);
            hint.Gravity = GravityFlags.Center;
            hint.SetPadding(0, Dp(8), 0, Dp(18));
            empty.AddView(hint);
            var add = FluentUi.Button(this, palette, AndroidStrings.Get("Directory.AddServer"), primary: true,
                heightDp: 44, textSp: 14);
            add.Click += (_, _) => Show(adding: true);
            navigation.Add(add);
            empty.AddView(add, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(44)));
            column.AddView(empty, new LinearLayout.LayoutParams(-1, -2));
            return;
        }
        column.AddView(FluentUi.SectionLabel(this, palette, AndroidStrings.Get("Directory.SavedServers")));
        foreach (var server in servers)
        {
            var card = new LinearLayout(this)
            {
                Orientation = Orientation.Horizontal,
                Clickable = true,
                Focusable = true
            };
            card.Background = AndroidTheme.MakeInteractive(palette.CardBackground, Dp(12), palette.RippleColor,
                palette.CardStroke, Dp(1));
            card.Elevation = palette.IsLight ? Dp(1) : 0f;
            card.SetGravity(GravityFlags.CenterVertical);
            card.SetPadding(Dp(14), Dp(14), Dp(10), Dp(14));
            card.AddView(FluentUi.IconTile(this, palette, Resource.Drawable.ic_fluent_dns_24, 46, 23),
                new LinearLayout.LayoutParams(Dp(46), Dp(46)) { RightMargin = Dp(12) });
            var info = new LinearLayout(this) { Orientation = Orientation.Vertical };
            bool named = !string.IsNullOrWhiteSpace(server.DisplayName);
            var name = FluentUi.Text(this, named ? server.DisplayName! : server.Origin.GetLeftPart(UriPartial.Authority),
                16, palette.PrimaryText, semibold: true);
            name.SetSingleLine(true);
            name.Ellipsize = TextUtils.TruncateAt.End;
            info.AddView(name);
            if (named)
            {
                var url = FluentUi.Text(this, server.Origin.GetLeftPart(UriPartial.Authority), 12.5f,
                    palette.SecondaryText);
                url.SetSingleLine(true);
                url.Ellipsize = TextUtils.TruncateAt.Middle;
                url.SetPadding(0, Dp(2), 0, 0);
                info.AddView(url);
            }
            var identity = (server.Origin, server.ServerId);
            var chip = FluentUi.Chip(this, "", palette.ButtonNeutralBg, palette.SecondaryText);
            StyleAccessChip(chip, listAccess.GetValueOrDefault(identity), listChecked.Contains(identity));
            listRows[identity] = chip;
            var chipRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            chipRow.SetPadding(0, Dp(7), 0, 0);
            chipRow.AddView(chip);
            info.AddView(chipRow);
            card.AddView(info, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            card.AddView(FluentUi.Icon(this, Resource.Drawable.ic_fluent_chevron_right_24, palette.SecondaryText, 22),
                new LinearLayout.LayoutParams(Dp(22), Dp(22)) { LeftMargin = Dp(4) });
            card.Click += (_, _) => Show(server);
            column.AddView(card, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(10) });
            navigation.Add(card);
        }
    }

    void BuildAddPage(LinearLayout column, string? proposedAddress)
    {
        column.SetPadding(Dp(16), Dp(4), Dp(16), Dp(28));
        var hero = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        hero.SetGravity(GravityFlags.CenterVertical);
        hero.SetPadding(Dp(4), Dp(2), Dp(4), Dp(16));
        hero.AddView(FluentUi.IconTile(this, palette, Resource.Drawable.ic_fluent_dns_24, 52, 26));
        var intro = FluentUi.Text(this, AndroidStrings.Get("Directory.AddServerIntro"), 13.5f, palette.SecondaryText);
        intro.SetLineSpacing(0, 1.15f);
        intro.SetPadding(Dp(14), 0, 0, 0);
        hero.AddView(intro, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        column.AddView(hero);
        status = FluentUi.Notice(this, palette);
        column.AddView(status, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(12) });

        var card = FluentUi.Card(this, palette);
        origin = LabeledField(card, "Directory.Origin", proposedAddress ?? "",
            InputTypes.ClassText | InputTypes.TextVariationUri);
        var helper = FluentUi.Text(this, AndroidStrings.Get("Directory.AutoId"), 12.5f, palette.SecondaryText);
        helper.SetPadding(Dp(4), Dp(2), Dp(4), Dp(6));
        card.AddView(helper);
        displayName = LabeledField(card, "Directory.DisplayName", "");
        displayName.SetFilters([new InputFilterLengthFilter(80)]);
        useProxy = SwitchRow(card, "Directory.UseSystemProxy", true);
        save = FluentUi.Button(this, palette, AndroidStrings.Get("Directory.AddServerAction"), primary: true,
            heightDp: 48, textSp: 15);
        save.Click += async (_, _) => await AddServerAsync();
        card.AddView(save, new LinearLayout.LayoutParams(-1, Dp(48)) { TopMargin = Dp(14) });
        column.AddView(card);
    }

    void BuildDetailPage(LinearLayout column, DeviceDirectorySettings server)
    {
        column.SetPadding(Dp(16), Dp(4), Dp(16), Dp(28));
        status = FluentUi.Notice(this, palette);
        column.AddView(status, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(12) });

        var hero = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        hero.SetGravity(GravityFlags.CenterVertical);
        hero.SetPadding(Dp(4), Dp(2), Dp(4), Dp(16));
        hero.AddView(FluentUi.IconTile(this, palette, Resource.Drawable.ic_fluent_dns_24, 52, 26));
        var info = new LinearLayout(this) { Orientation = Orientation.Vertical };
        info.SetPadding(Dp(14), 0, 0, 0);
        string display = string.IsNullOrWhiteSpace(server.DisplayName) ? server.Origin.Host : server.DisplayName;
        var heroTitle = FluentUi.Text(this, display, 19, palette.PrimaryText, semibold: true);
        heroTitle.SetSingleLine(true);
        heroTitle.Ellipsize = TextUtils.TruncateAt.End;
        info.AddView(heroTitle);
        var heroUrl = FluentUi.Text(this, server.Origin.GetLeftPart(UriPartial.Authority), 13, palette.SecondaryText);
        heroUrl.SetTextIsSelectable(true);
        heroUrl.SetPadding(0, Dp(2), 0, 0);
        info.AddView(heroUrl);
        hero.AddView(info, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        column.AddView(hero);

        var settings = FluentUi.Card(this, palette);
        settings.AddView(CardTitle("Directory.Title"));
        displayName = LabeledField(settings, "Directory.DisplayName", server.DisplayName ?? "");
        displayName.SetFilters([new InputFilterLengthFilter(80)]);
        var idLabel = FluentUi.Text(this, AndroidStrings.Get("Directory.ServerId"), 12.5f, palette.SecondaryText);
        idLabel.SetPadding(Dp(4), Dp(8), 0, Dp(4));
        settings.AddView(idLabel);
        var idView = FluentUi.Text(this, server.ServerId.ToString("D"), 14, palette.PrimaryText);
        idView.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        idView.SetTextIsSelectable(true);
        idView.SetPadding(Dp(12), Dp(11), Dp(12), Dp(11));
        idView.Background = AndroidTheme.MakeRounded(palette.ButtonNeutralBg, Dp(8), palette.CardStroke, Dp(1));
        settings.AddView(idView, new LinearLayout.LayoutParams(-1, -2));
        useProxy = SwitchRow(settings, "Directory.UseSystemProxy", server.UseSystemProxy);
        save = FluentUi.Button(this, palette, AndroidStrings.Get("Directory.Save"), primary: true,
            heightDp: 44, textSp: 14.5f);
        save.Click += async (_, _) => await SaveSettingsAsync();
        settings.AddView(save, new LinearLayout.LayoutParams(-1, Dp(44)) { TopMargin = Dp(12) });
        column.AddView(settings, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(12) });

        var authorization = FluentUi.Card(this, palette);
        authorization.AddView(CardTitle("Directory.ViewerAuthorization"));
        var statusRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        statusRow.SetGravity(GravityFlags.CenterVertical);
        statusRow.SetPadding(0, Dp(4), 0, 0);
        accessIcon = new ImageView(this);
        statusRow.AddView(accessIcon, new LinearLayout.LayoutParams(Dp(22), Dp(22)) { RightMargin = Dp(8) });
        accessStatus = FluentUi.Text(this, "", 15, palette.PrimaryText, semibold: true);
        accessStatus.SetTextIsSelectable(true);
        statusRow.AddView(accessStatus, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        refresh = FluentUi.Button(this, palette, AndroidStrings.Get("Directory.RefreshAccess"), heightDp: 36,
            textSp: 12.5f);
        refresh.SetPadding(Dp(10), 0, Dp(10), 0);
        refresh.Click += async (_, _) => await RefreshAccessAsync();
        statusRow.AddView(refresh, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(36)));
        authorization.AddView(statusRow);
        lastCheck = FluentUi.Text(this, "", 12.5f, palette.SecondaryText);
        lastCheck.SetPadding(Dp(30), Dp(2), 0, 0);
        lastCheck.SetTextIsSelectable(true);
        authorization.AddView(lastCheck);
        accessDetail = FluentUi.Text(this, "", 13, palette.SecondaryText);
        accessDetail.SetPadding(Dp(30), Dp(4), 0, 0);
        accessDetail.Visibility = ViewStates.Gone;
        authorization.AddView(accessDetail);
        activationFields = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        invite = LabeledField(activationFields, "Directory.Invite", "",
            InputTypes.ClassText | InputTypes.TextVariationPassword);
        activate = FluentUi.Button(this, palette, AndroidStrings.Get("Directory.Activate"), primary: true,
            heightDp: 44, textSp: 14);
        activate.Click += async (_, _) => await ActivateAsync();
        activationFields.AddView(activate, new LinearLayout.LayoutParams(-1, Dp(44)) { TopMargin = Dp(4) });
        authorization.AddView(activationFields);
        column.AddView(authorization, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(12) });

        var admin = FluentUi.Card(this, palette, radiusDp: 12, padH: 0, padV: 0);
        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(Dp(16), Dp(14), Dp(12), Dp(14));
        header.Background = AndroidTheme.MakeInteractive(Color.Transparent, Dp(12), palette.RippleColor);
        header.AddView(FluentUi.IconTile(this, palette, Resource.Drawable.ic_fluent_settings_24, 32, 18),
            new LinearLayout.LayoutParams(Dp(32), Dp(32)) { RightMargin = Dp(10) });
        header.AddView(FluentUi.Text(this, AndroidStrings.Get("Directory.AdminTitle"), 16, palette.PrimaryText,
            semibold: true), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        adminChevron = FluentUi.Icon(this, Resource.Drawable.ic_fluent_chevron_down_24, palette.SecondaryText, 22);
        header.AddView(adminChevron, new LinearLayout.LayoutParams(Dp(22), Dp(22)));
        admin.AddView(header);
        adminBody = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        adminBody.SetPadding(Dp(16), 0, Dp(16), Dp(16));
        admin.AddView(adminBody);
        using (var prefs = GetSharedPreferences(MainActivity.DirectoryPrefs, FileCreationMode.Private)!)
        {
            string stored = prefs.GetString("admin:" + ViewerAccess.KeyName(server), "") ?? "";
            customAdmin = SwitchRow(adminBody, "Directory.CustomAdmin", stored.Length > 0 &&
                ViewerAccess.AdminPage(stored) != ViewerAccess.AdminPage(server.Origin.AbsoluteUri));
            adminBody.AddView(new View(this), new LinearLayout.LayoutParams(-1, Dp(4)));
            var addressPanel = new LinearLayout(this) { Orientation = Orientation.Vertical };
            adminAddress = LabeledField(addressPanel, "Directory.AdminOrigin", stored,
                InputTypes.ClassText | InputTypes.TextVariationUri);
            addressPanel.Visibility = customAdmin.Checked ? ViewStates.Visible : ViewStates.Gone;
            adminBody.AddView(addressPanel);
            customAdmin.CheckedChange += (_, _) =>
                addressPanel.Visibility = customAdmin.Checked ? ViewStates.Visible : ViewStates.Gone;
        }
        openAdmin = FluentUi.Button(this, palette, AndroidStrings.Get("Directory.AdminOpen"), heightDp: 44,
            textSp: 14);
        openAdmin.Click += (_, _) => OpenAdmin(false);
        adminBody.AddView(openAdmin, new LinearLayout.LayoutParams(-1, Dp(44)) { TopMargin = Dp(4) });
        approve = FluentUi.Button(this, palette, AndroidStrings.Get("Directory.AdminApprove"), heightDp: 44,
            textSp: 14);
        approve.Click += async (_, _) => await ApproveAsync();
        adminBody.AddView(approve, new LinearLayout.LayoutParams(-1, Dp(44)) { TopMargin = Dp(8) });
        header.Click += (_, _) =>
        {
            adminExpanded = !adminExpanded;
            adminBody.Visibility = adminExpanded ? ViewStates.Visible : ViewStates.Gone;
            adminChevron?.SetImageResource(adminExpanded
                ? Resource.Drawable.ic_fluent_chevron_up_24
                : Resource.Drawable.ic_fluent_chevron_down_24);
        };
        column.AddView(admin, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(12) });

        removeServer = FluentUi.Button(this, palette, AndroidStrings.Get("Directory.RemoveServer"), danger: true,
            heightDp: 44, textSp: 14);
        removeServer.Click += async (_, _) => await RemoveServerAsync();
        column.AddView(removeServer, new LinearLayout.LayoutParams(-1, Dp(44)) { TopMargin = Dp(2) });
    }

    TextView CardTitle(string key)
    {
        var title = FluentUi.Text(this, AndroidStrings.Get(key), 16, palette.PrimaryText, semibold: true);
        title.SetPadding(0, 0, 0, Dp(6));
        return title;
    }

    EditText LabeledField(LinearLayout parent, string labelKey, string value, InputTypes type = InputTypes.ClassText)
    {
        string label = AndroidStrings.Get(labelKey);
        var labelView = FluentUi.Text(this, label, 12.5f, palette.SecondaryText);
        labelView.SetPadding(Dp(4), Dp(8), 0, Dp(4));
        parent.AddView(labelView);
        var edit = new EditText(this)
        {
            Text = value,
            InputType = type,
            SaveEnabled = false,
            ImportantForAutofill = ImportantForAutofill.No,
            ContentDescription = label
        };
        edit.SetSingleLine(true);
        AndroidTheme.StyleField(edit, palette);
        parent.AddView(edit, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(6) });
        return edit;
    }

    Switch SwitchRow(LinearLayout parent, string key, bool isChecked)
    {
        var toggle = FluentUi.Toggle(this, palette, AndroidStrings.Get(key), isChecked);
        toggle.SetPadding(0, Dp(4), 0, Dp(4));
        parent.AddView(toggle, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(6) });
        return toggle;
    }

    void StyleAccessChip(TextView chip, ViewerAccessState? state, bool checkedState)
    {
        string key = state switch
        {
            ViewerAccessState.Active => "Directory.AccessShortActive",
            ViewerAccessState.Inactive => "Directory.AccessShortInactive",
            ViewerAccessState.Revoked => "Directory.AccessShortRevoked",
            _ => checkedState ? "Directory.AccessShortUnknown" : "Directory.AccessUnchecked"
        };
        Color background, foreground;
        switch (state)
        {
            case ViewerAccessState.Active:
                background = palette.SuccessSubtleBg;
                foreground = palette.SuccessSubtleText;
                break;
            case ViewerAccessState.Inactive:
                background = palette.WarningSubtleBg;
                foreground = palette.WarningSubtleText;
                break;
            case ViewerAccessState.Revoked:
                background = palette.DangerSubtleBg;
                foreground = palette.DangerSubtleText;
                break;
            default:
                background = palette.PageBackground;
                foreground = palette.SecondaryText;
                break;
        }
        chip.Text = AndroidStrings.Get(key);
        chip.SetTextColor(foreground);
        chip.Background = AndroidTheme.MakeRounded(background, Dp(999));
    }

    void ShowAccessChecking()
    {
        if (accessStatus is null) return;
        accessStatus.Text = AndroidStrings.Get("Directory.AccessChecking");
        accessStatus.SetTextColor(palette.SecondaryText);
        if (accessIcon is not null)
        {
            accessIcon.SetImageResource(Resource.Drawable.ic_fluent_info_24);
            accessIcon.ImageTintList = ColorStateList.ValueOf(palette.SecondaryText);
        }
        if (accessDetail is not null)
        {
            accessDetail.Text = "";
            accessDetail.Visibility = ViewStates.Gone;
        }
    }

    void ShowAccessState(ViewerAccessState? state)
    {
        if (accessStatus is null) return;
        accessStatus.Text = AndroidStrings.Get(StateText(state));
        Color tint;
        int icon;
        switch (state)
        {
            case ViewerAccessState.Active:
                tint = palette.SuccessSubtleText;
                icon = Resource.Drawable.ic_fluent_check_circle_24;
                break;
            case ViewerAccessState.Inactive:
                tint = palette.WarningSubtleText;
                icon = Resource.Drawable.ic_fluent_info_24;
                break;
            case ViewerAccessState.Revoked:
                tint = palette.DangerSubtleText;
                icon = Resource.Drawable.ic_fluent_info_24;
                break;
            default:
                tint = palette.SecondaryText;
                icon = Resource.Drawable.ic_fluent_info_24;
                break;
        }
        accessStatus.SetTextColor(tint);
        if (accessIcon is not null)
        {
            accessIcon.SetImageResource(icon);
            accessIcon.ImageTintList = ColorStateList.ValueOf(tint);
        }
        if (accessDetail is not null)
        {
            bool revoked = state == ViewerAccessState.Revoked;
            accessDetail.Text = revoked ? AndroidStrings.Get("Directory.ContactAdmin") : "";
            accessDetail.Visibility = revoked ? ViewStates.Visible : ViewStates.Gone;
        }
    }

    void ShowAccessMessage(string key, bool danger)
    {
        if (accessStatus is null) return;
        accessStatus.Text = AndroidStrings.Get(key);
        var tint = danger ? palette.DangerSubtleText : palette.SecondaryText;
        accessStatus.SetTextColor(tint);
        if (accessIcon is not null)
        {
            accessIcon.SetImageResource(Resource.Drawable.ic_fluent_info_24);
            accessIcon.ImageTintList = ColorStateList.ValueOf(tint);
        }
        if (accessDetail is not null)
        {
            accessDetail.Text = "";
            accessDetail.Visibility = ViewStates.Gone;
        }
    }

    void ShowServerMenu()
    {
        if (more is null || current is not { } server || operation is not null) return;
        var menu = new PopupMenu(this, more);
        menu.DismissEvent += (_, _) => menu.Dispose();
        var options = menu.Menu!;
        if (currentAccess == ViewerAccessState.Active ||
            lastAccess.GetValueOrDefault((server.Origin, server.ServerId)).State == ViewerAccessState.Active)
            options.Add(0, 1, 0, AndroidStrings.Get("Directory.Reactivate"));
        options.Add(0, 3, 1, AndroidStrings.Get("Directory.RemoveServer"));
        menu.MenuItemClick += async (_, e) =>
        {
            if (e.Item?.ItemId == 1)
            {
                await RefreshAccessAsync();
                if (current == server && currentAccess == ViewerAccessState.Active)
                    SetStatus("Directory.AlreadyActivated");
            }
            else if (e.Item?.ItemId == 3) await RemoveServerAsync();
        };
        menu.Show();
    }

    async Task RemoveServerAsync()
    {
        if (operation is not null || current is not { } server) return;
        if (await ConfirmDirectoryPrompt("Directory.RemoveServer",
            AndroidStrings.Format("Directory.RemoveServerPrompt", server.Origin.GetLeftPart(UriPartial.Authority)),
            "Directory.RemoveServer", CancellationToken.None) && current == server && !IsFinishing && !IsDestroyed)
            RemoveCurrent();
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
        if (removeServer is not null) removeServer.Enabled = idle && current is not null;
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

    static string ShortStateText(ViewerAccessState? state) => state switch
    {
        ViewerAccessState.Active => "Directory.AccessShortActive",
        ViewerAccessState.Inactive => "Directory.AccessShortInactive",
        ViewerAccessState.Revoked => "Directory.AccessShortRevoked",
        _ => "Directory.AccessShortUnknown"
    };

    async Task RefreshAccessAsync()
    {
        accessQuery?.Cancel();
        accessQuery = null;
        if (current is not { } server || accessStatus is null) return;
        var identity = (server.Origin, server.ServerId);
        var previous = lastAccess.GetValueOrDefault(identity);
        if (lastCheck is not null && previous.CheckedAt is { } checkedAt)
            lastCheck.Text = AndroidStrings.Format("Directory.LastChecked", checkedAt.ToLocalTime().ToString("g"),
                AndroidStrings.Get(ShortStateText(previous.State)));
        var cancellation = new CancellationTokenSource();
        accessQuery = cancellation;
        accessChecking = true;
        ShowAccessChecking();
        UpdateControls();
        try
        {
            using var client = new DeviceDirectoryClient(server) { OpenViewerKey = () => AndroidDeviceKey.OpenViewer(server) };
            var state = await client.Status(cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            currentAccess = state;
            var checkedNow = DateTimeOffset.Now;
            lastAccess[identity] = (state, checkedNow);
            ShowAccessState(state);
            if (lastCheck is not null)
                lastCheck.Text = AndroidStrings.Format("Directory.LastChecked", checkedNow.ToString("g"),
                    AndroidStrings.Get(ShortStateText(state)));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException)
        {
            if (!cancellation.IsCancellationRequested)
            {
                currentAccess = null;
                ShowAccessMessage("Directory.ServerChanged", true);
            }
        }
        catch (Exception)
        {
            if (!cancellation.IsCancellationRequested)
            {
                currentAccess = null;
                ShowAccessMessage("Directory.AccessUnknown", false);
            }
        }
        finally
        {
            bool isCurrent = ReferenceEquals(accessQuery, cancellation);
            if (isCurrent)
            {
                accessQuery = null;
                accessChecking = false;
                listAccess[identity] = currentAccess;
                listChecked.Add(identity);
                if (!IsFinishing && !IsDestroyed && listRows.TryGetValue(identity, out var chip))
                    StyleAccessChip(chip, currentAccess, true);
            }
            cancellation.Dispose();
            if (isCurrent && !IsFinishing && !IsDestroyed) UpdateControls();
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
                if (cancellation.IsCancellationRequested || status is null) return;
                status.Text = AndroidStrings.Get("Directory.AdminWaiting") + "\n" + item.Code + "\n" + item.Fingerprint;
                status.Visibility = ViewStates.Visible;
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
        var identity = (server.Origin, server.ServerId);
        listAccess.Remove(identity);
        listChecked.Remove(identity);
        listRows.Remove(identity);
        lastAccess.Remove(identity);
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
        if (status is null) return;
        status.Text = AndroidStrings.Get(key);
        status.Visibility = ViewStates.Visible;
    }

    int Dp(int value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);
}
