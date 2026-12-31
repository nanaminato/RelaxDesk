using Android.App;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Mobile.Media;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

/// <summary>
/// Immersive full-screen remote desktop session backed by Resources/layout/activity_remote_session.xml.
/// </summary>
[Activity(
    Label = "RelaxDesk",
    Exported = false,
    Theme = "@style/Theme.RelaxDesk",
    ScreenOrientation = ScreenOrientation.SensorLandscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.UiMode | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
public sealed partial class RemoteSessionActivity : Activity, ISurfaceHolderCallback
{
    public const string ExtraName = "rd_name";
    public const string ExtraHost = "rd_host";
    public const string ExtraPort = "rd_port";
    public const string ExtraUser = "rd_user";
    internal const string ExtraDeviceId = "rd_device_id";
    internal const string ExtraRelayOrigin = "rd_relay_origin";
    internal const string ExtraRelayNamespace = "rd_relay_namespace";
    internal const string ExtraRelayDevice = "rd_relay_device";
    internal const string ExtraRelayFingerprint = "rd_relay_fingerprint";
    internal const string ExtraRelayDirectoryFingerprint = "rd_relay_directory_fingerprint";
    internal const string ExtraStunHost = "rd_stun_host";

    const string LanPermission = "android.permission.ACCESS_LOCAL_NETWORK";
    const int LanRequest = 32;

    DeviceRelayTarget? relayTarget;
    Guid deviceId;
    bool declinedRelayLan;
    AndroidPictureMode pictureMode;
    bool originalPicture;
    NetworkMode videoTransport;
    VideoProfile videoProfile = new();
    int keyboardInset;
    string? relayStunHost;
    bool invalidRelay;

    readonly ViewportMapper viewport = new();
    readonly TouchGestureState gesture = new();
    readonly NetworkTrafficRate trafficRate = new();
    AndroidInputRouter inputRouter = null!;
    InputDeviceMonitor deviceMonitor = null!;
    Button exitCaptureBtn = null!;
    bool showTrafficInBytes;
    string trafficHudLine = "";
    float touchpadSensitivity = 1.35f;
    Button displayBtn = null!;
    TextView zoomText = null!;
    int zoomHintVersion;
    RemoteDesktopSession? session;
    internal RemoteSessionManager? manager;
    internal bool VisibleForPrompt => foreground && !IsFinishing && !IsDestroyed;
    internal (Guid, AndroidPictureMode, VideoProfile, DeviceRelayTarget?, NetworkMode, string?) SessionOptions =>
        (deviceId, pictureMode, videoProfile, relayTarget, videoTransport, relayStunHost);

    View sessionRoot = null!;
    View connectOverlay = null!;
    View connectScroll = null!;
    View connectionFields = null!;
    LinearLayout connectCard = null!;
    FrameLayout stage = null!;
    SurfaceView videoSurface = null!;
    RemoteCursorView cursorView = null!;
    TextView statusText = null!;
    TextView connectName = null!, connectRoute = null!;
    ImageView connectIcon = null!;
    ProgressBar connectProgress = null!;
    View connectHostGroup = null!, connectPortGroup = null!;
    TextView connectHostLabel = null!, connectPortLabel = null!, connectUserLabel = null!, connectPassLabel = null!;
    TextView hudText = null!;
    LinearLayout sessionPill = null!;
    HorizontalScrollView pillScroll = null!;
    LinearLayout pillButtonsContainer = null!;
    HorizontalScrollView extraKeysBar = null!;
    EditText hostInput = null!, portInput = null!, userInput = null!, passInput = null!;
    CheckBox rememberPassCheck = null!;
    Button connectBtn = null!, backListBtn = null!, videoBtn = null!, modeBtn = null!, collapseBtn = null!;
    Button keysToggleBtn = null!, resetZoomBtn = null!, audioToggleBtn = null!, hudToggleBtn = null!, disconnectBtn = null!;
    Button keyboardBtn = null!;
    ImageButton moreBtn = null!;
    RemoteImeEditText keyboardIme = null!;
    bool keyboardOpen;
    int insetTop, insetBottom, insetLeft, insetRight;

    AndroidVideoPreferences videoPreferences = new();
    Surface? activeSurface;
    bool foreground;
    bool requestingPermission;
    bool autoConnectPending;
    bool retryAutoAfterPermission;
    bool touchpadMode = true;
    bool showHud = false;
    bool audioMuted;
    bool pillExpanded = true;
    float pillDragStartRawX;
    float pillStartTranslationX;
    bool pillDragging;
    float lastTouchX, lastTouchY;
    float prevPinchDist;
    long? touchDownTimeMs;
    float touchDownX, touchDownY;
    bool movedSinceDown;
    int touchSlop;
    Handler? uiHandler;
    string pcName = "";

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        touchSlop = ViewConfiguration.Get(this)!.ScaledTouchSlop;
        AndroidStrings.Init(this);
        DiagnosticLogPreference.Load(this);
        AndroidTheme.Init(this);
        LoadUserPreferences();
        pendingUpload = savedInstanceState?.GetString("upload_host");

        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        Window?.SetSoftInputMode(SoftInput.AdjustResize);
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && !OperatingSystem.IsAndroidVersionAtLeast(35))
            Window?.SetDecorFitsSystemWindows(false);

        SetContentView(Resource.Layout.activity_remote_session);
        uiHandler = new Handler(Looper.MainLooper!);

        BindViews();
        BuildKeyboard();
        BuildKeyboardIme();
        InitializeExternalInput();
        WireControlHandlers();
        ApplyLocalization();
        ApplyTheme();
        ApplyResponsiveLayout();

        autoConnectPending = PopulateFromIntentOrStore() && savedInstanceState is null &&
            Intent?.GetStringExtra("rd_session") is null;
        if (savedInstanceState?.GetString("rd_session") is { } sessionId)
            Intent?.PutExtra("rd_session", sessionId);
        UpdateConnectIdentity();
        ApplyConnectBackdrop();
        hostInput.AfterTextChanged += (_, _) => ClearEditedCredentials();
        portInput.AfterTextChanged += (_, _) => ClearEditedCredentials();
        userInput.AfterTextChanged += (_, _) => ClearEditedCredentials();
        EnterImmersiveMode();
    }

    void LoadUserPreferences()
    {
        pictureMode = OriginalPicturePreference.ReadMode(this);
        originalPicture = pictureMode == AndroidPictureMode.RgbLossless;
        videoTransport = VideoTransportPreference.Read(this);
        videoPreferences = AndroidConnectionPreferences.ReadVideoPreferences(this);
        videoProfile = AndroidConnectionPreferences.ReadVideoProfile(this);
        using (var prefs = GetSharedPreferences("relaxdesk_input_v1", global::Android.Content.FileCreationMode.Private))
        {
            float saved = prefs!.GetFloat("sensitivity", 1.35f);
            touchpadSensitivity = float.IsFinite(saved) ? Math.Clamp(saved, 0.5f, 3f) : 1.35f;
            showTrafficInBytes = prefs.GetBoolean("traffic_rate_bytes", false);
        }
    }

    void BindViews()
    {
        sessionRoot = FindViewById<View>(Resource.Id.session_root)!;
        stage = FindViewById<FrameLayout>(Resource.Id.session_stage)!;
        videoSurface = FindViewById<SurfaceView>(Resource.Id.session_video_surface)!;
        if (originalPicture) videoSurface.Holder!.SetFormat(Format.Rgba8888);
        videoSurface.Holder!.AddCallback(this);
        frozenVideo = new ImageView(this) { Visibility = ViewStates.Gone };
        frozenVideo.SetScaleType(ImageView.ScaleType.FitXy);
        stage.AddView(frozenVideo);

        cursorView = new RemoteCursorView(this);
        stage.AddView(cursorView, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        zoomText = new TextView(this) { TextSize = 22f, Visibility = ViewStates.Gone, Clickable = false };
        zoomText.SetPadding(Dp(16), Dp(8), Dp(16), Dp(8));
        ((FrameLayout)sessionRoot).AddView(zoomText, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));

        hudText = FindViewById<TextView>(Resource.Id.session_hud)!;
        sessionPill = FindViewById<LinearLayout>(Resource.Id.session_pill_bar)!;
        pillScroll = FindViewById<HorizontalScrollView>(Resource.Id.session_pill_scroll)!;
        pillButtonsContainer = FindViewById<LinearLayout>(Resource.Id.session_pill_buttons)!;
        collapseBtn = FindViewById<Button>(Resource.Id.btn_pill_collapse)!;
        videoBtn = FindViewById<Button>(Resource.Id.btn_video)!;
        modeBtn = FindViewById<Button>(Resource.Id.btn_mode)!;
        keysToggleBtn = FindViewById<Button>(Resource.Id.btn_keys_toggle)!;
        resetZoomBtn = FindViewById<Button>(Resource.Id.btn_reset_zoom)!;
        audioToggleBtn = FindViewById<Button>(Resource.Id.btn_audio_toggle)!;
        hudToggleBtn = FindViewById<Button>(Resource.Id.btn_hud_toggle)!;
        disconnectBtn = FindViewById<Button>(Resource.Id.btn_disconnect)!;
        extraKeysBar = FindViewById<HorizontalScrollView>(Resource.Id.extra_keys_bar)!;
        connectOverlay = FindViewById<View>(Resource.Id.connect_overlay)!;
        connectScroll = FindViewById<View>(Resource.Id.connect_scroll)!;
        connectBackdrop = FindViewById<ImageView>(Resource.Id.connect_backdrop)!;
        connectBackdropScrim = FindViewById<View>(Resource.Id.connect_backdrop_scrim)!;
        connectionFields = FindViewById<View>(Resource.Id.connect_fields)!;
        connectCard = FindViewById<LinearLayout>(Resource.Id.connect_card)!;
        statusText = FindViewById<TextView>(Resource.Id.connect_status)!;
        connectName = FindViewById<TextView>(Resource.Id.connect_name)!;
        connectRoute = FindViewById<TextView>(Resource.Id.connect_route)!;
        connectIcon = FindViewById<ImageView>(Resource.Id.connect_icon)!;
        connectProgress = FindViewById<ProgressBar>(Resource.Id.connect_progress)!;
        connectHostGroup = FindViewById<View>(Resource.Id.connect_host_group)!;
        connectPortGroup = FindViewById<View>(Resource.Id.connect_port_group)!;
        connectHostLabel = FindViewById<TextView>(Resource.Id.connect_host_label)!;
        connectPortLabel = FindViewById<TextView>(Resource.Id.connect_port_label)!;
        connectUserLabel = FindViewById<TextView>(Resource.Id.connect_user_label)!;
        connectPassLabel = FindViewById<TextView>(Resource.Id.connect_pass_label)!;
        hostInput = FindViewById<EditText>(Resource.Id.input_host)!;
        portInput = FindViewById<EditText>(Resource.Id.input_port)!;
        userInput = FindViewById<EditText>(Resource.Id.input_user)!;
        passInput = FindViewById<EditText>(Resource.Id.input_password)!;
        passInput.SaveEnabled = false;
        rememberPassCheck = FindViewById<CheckBox>(Resource.Id.chk_remember_password)!;
        backListBtn = FindViewById<Button>(Resource.Id.btn_back_list)!;
        connectBtn = FindViewById<Button>(Resource.Id.btn_connect)!;

        displayBtn = new Button(this) { TextSize = 12f };
        displayBtn.SetAllCaps(false);
        pillButtonsContainer.AddView(displayBtn, 3, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(40)));
        keyboardBtn = new Button(this) { TextSize = 12f };
        keyboardBtn.SetAllCaps(false);
        keyboardBtn.StateListAnimator = null;
        keyboardBtn.Elevation = 0;
        keyboardBtn.SetPadding(Dp(10), 0, Dp(10), 0);
        pillButtonsContainer.AddView(keyboardBtn, 4, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(40)));
        moreBtn = new ImageButton(this);
        moreBtn.SetImageResource(Resource.Drawable.ic_fluent_more_horizontal_24);
        moreBtn.SetScaleType(ImageView.ScaleType.CenterInside);
        moreBtn.SetPadding(Dp(8), 0, Dp(8), 0);
        pillButtonsContainer.AddView(moreBtn, 0, new LinearLayout.LayoutParams(Dp(40), Dp(40)));
        // Secondary actions live in the More sheet so the session bar stays compact.
        videoBtn.Visibility = keysToggleBtn.Visibility = displayBtn.Visibility =
            resetZoomBtn.Visibility = audioToggleBtn.Visibility = hudToggleBtn.Visibility = ViewStates.Gone;
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        ApplyTheme();
        ApplyResponsiveLayout();
    }

    bool PopulateFromIntentOrStore()
    {
        if (Guid.TryParse(Intent?.GetStringExtra(ExtraDeviceId), out var parsedDeviceId))
            deviceId = parsedDeviceId;
        if (Intent?.GetStringExtra(ExtraRelayOrigin) is { } relayOrigin)
        {
            var settings = DeviceDirectorySettings.Parse(relayOrigin, Intent.GetStringExtra(ExtraRelayNamespace) ?? "");
            string? id = Intent.GetStringExtra(ExtraRelayDevice);
            string? pin = Intent.GetStringExtra(ExtraRelayFingerprint);
            string? directoryPin = Intent.GetStringExtra(ExtraRelayDirectoryFingerprint);
            if (settings is null || !DeviceDirectoryProtocol.IsDeviceId(id) || !DeviceDirectoryProtocol.IsHash(pin) ||
                (directoryPin is not null && !DeviceDirectoryProtocol.IsHash(directoryPin)))
            {
                invalidRelay = true;
                statusText.Text = AndroidStrings.Get("Directory.InvalidSettings");
                return false;
            }
            relayTarget = new(settings with { CertificateSha256 = directoryPin }, id!, pin!);
            if (deviceId == Guid.Empty)
                deviceId = ConnectionStore.FindRelay(this, relayTarget)?.Id ?? Guid.Empty;
            string? stun = Intent.GetStringExtra(ExtraStunHost);
            if (stun is { Length: > 0 and <= 253 } && System.Uri.CheckHostName(stun) != UriHostNameType.Unknown) relayStunHost = stun;
            pcName = Intent.GetStringExtra(ExtraName) ?? AndroidStrings.Format("Directory.RelaySelected", id!);
            hostInput.Text = id;
            portInput.Text = "48200";
            userInput.Text = Intent.GetStringExtra(ExtraUser) ?? "";
            hostInput.Enabled = portInput.Enabled = false;
            statusText.Text = AndroidStrings.Get("connect_prompt");
            return true;
        }
        string? intentHost = Intent?.GetStringExtra(ExtraHost);
        if (!string.IsNullOrWhiteSpace(intentHost))
        {
            pcName = Intent?.GetStringExtra(ExtraName) ?? intentHost;
            hostInput.Text = intentHost;
            int intentPort = Intent?.GetIntExtra(ExtraPort, 48200) ?? 48200;
            portInput.Text = intentPort.ToString();
            userInput.Text = Intent?.GetStringExtra(ExtraUser) ?? "";
            if (deviceId == Guid.Empty)
                deviceId = ConnectionStore.Load(this).FirstOrDefault(e => e.Relay is null &&
                    string.Equals(e.Host, intentHost, StringComparison.OrdinalIgnoreCase) && e.Port == intentPort)?.Id ?? Guid.Empty;
            return true;
        }

        var latest = ConnectionStore.Load(this).FirstOrDefault(entry => entry.Relay is null);
        if (latest is not null)
        {
            deviceId = latest.Id;
            pcName = latest.Name;
            hostInput.Text = latest.Host;
            portInput.Text = latest.Port.ToString();
            userInput.Text = latest.Username;
            LoadSavedPasswordIfAny();
        }
        else
        {
            portInput.Text = "48200";
        }
        return false;
    }

    void UpdateConnectIdentity()
    {
        connectName.Text = string.IsNullOrWhiteSpace(pcName) ? "RelaxDesk" : pcName;
        if (relayTarget is { } relay)
        {
            connectRoute.Text = AndroidStrings.Format("Directory.RelaySelected", relay.DeviceId);
            connectRoute.Visibility = ViewStates.Visible;
            connectHostGroup.Visibility = connectPortGroup.Visibility = ViewStates.Gone;
        }
        else
        {
            connectRoute.Visibility = ViewStates.Gone;
            connectHostGroup.Visibility = connectPortGroup.Visibility = ViewStates.Visible;
        }
    }

    void ReturnToList()
    {
        if (session is { HasPresentedFrame: true } active)
            CaptureDesktopThumbnail(active);
        if (manager is { } owner && owner.Pending is { Length: > 0 } pending)
        {
            bool canPause = pending.All(job => !job.Download || job.Durable);
            string[] options = canPause ? ["tasks_keep", "tasks_pause", "tasks_cancel"] : ["tasks_keep", "tasks_cancel"];
            AndroidTheme.CreateDialogBuilder(this)
                .SetTitle(AndroidStrings.Get("tasks_disconnect"))!
                .SetItems(options.Select(key => AndroidStrings.Get(key)).ToArray(), (_, e) =>
                {
                    if (e.Which == 0) owner.ContinueTransfers();
                    else
                    {
                        var jobs = AndroidUploadSources.Jobs;
                        foreach (var job in pending)
                        {
                            if (canPause && e.Which == 1) jobs.Pause(job.Id);
                            else jobs.Cancel(job.Id);
                        }
                        StopSession();
                    }
                    Finish();
                })!.Show();
            return;
        }
        StopSession();
        Finish();
    }

#pragma warning disable CA1422
    public override void OnBackPressed() => ReturnToList();
#pragma warning restore CA1422

    void StopSession()
    {
        RemoveRefreshBanner();
        manager?.Stop();
        inputRouter?.ExitPointerCapture();
        ResetTouchInput();
        ClearFrozenVideo();
    }

    int Dp(int dp) => (int)Math.Round(dp * Resources!.DisplayMetrics!.Density);

    sealed class InsetsListener(Action<int, int, int, int, int> onInsets) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
                onInsets(bars.Top, bars.Bottom, bars.Left, bars.Right, insets.GetInsets(WindowInsets.Type.Ime()).Bottom);
            }
            return insets;
        }
    }

    protected override void OnStart()
    {
        base.OnStart();
        foreground = true;
        WatchTransfers();
        deviceMonitor?.Start(uiHandler);
        ApplyExternalInputPreferences();
        if (RemoteSessionManager.Current is { } owner &&
            (Intent?.GetStringExtra("rd_session") == owner.SessionId.ToString() ||
             int.TryParse(portInput.Text, out int port) && owner.Matches(hostInput.Text ?? "", port, userInput.Text ?? "", relayTarget)))
        {
            autoConnectPending = false;
            owner.Attach(this);
        }
        else if (manager is { EndMessage: { } reason })
        {
            manager = null;
            DismissTransferBanner(immediate: true);
            sessionPill.Visibility = extraKeysBar.Visibility = hudText.Visibility = ViewStates.Gone;
            FluentMotion.AnimateOverlayIn(connectOverlay, connectCard);
            ShowConnectionProgress(false);
            statusText.Text = reason;
        }
        session?.AttachSurface(activeSurface);
        session?.SetVideoPaused(false);
        if (session is { HasPresentedFrame: true } resumed) resumed.NotifyNetworkChanged();
        EnterImmersiveMode();
        StartPendingAutoConnect();
    }

    protected override void OnPause()
    {
        inputRouter?.ReleaseAll("activity_paused");
        session?.ReleaseAllInputs();
        base.OnPause();
    }

    protected override void OnStop()
    {
        if (session is { HasPresentedFrame: true } active)
            CaptureDesktopThumbnail(active);
        foreground = false;
        deviceMonitor?.Stop();
        inputRouter?.ExitPointerCapture();
        transferPicker?.Dismiss();
        HideIncomingBanner();
        latencySheet?.Dismiss();
        sessionMenu?.Dismiss();
        HideKeyboard();
        ClearFrozenVideo();
        ResetTrafficHud();
        passInput.Text = "";
        ResetTouchInput();
        manager?.Detach(this);
        base.OnStop();
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (!hasFocus)
        {
            inputRouter?.ExitPointerCapture();
            inputRouter?.ReleaseAll("window_focus_lost");
        }
    }

    public override void OnTopResumedActivityChanged(bool isTopResumedActivity)
    {
        base.OnTopResumedActivityChanged(isTopResumedActivity);
        if (!isTopResumedActivity)
        {
            inputRouter?.ExitPointerCapture();
            inputRouter?.ReleaseAll("top_resumed_lost");
        }
    }

    public void OnPointerCaptureChanged(bool hasCapture)
    {
        inputRouter?.OnPlatformPointerCaptureChanged(hasCapture);
    }

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e is not null && inputRouter is not null && connectOverlay.Visibility != ViewStates.Visible)
        {
            bool editorFocused = ReferenceEquals(CurrentFocus, keyboardIme) && keyboardOpen;
            bool localUiFocused = sessionMenu?.IsShowing == true || latencySheet?.IsShowing == true ||
                (CurrentFocus is EditText && !ReferenceEquals(CurrentFocus, keyboardIme));
            if (inputRouter.TryDispatchKeyEvent(e, editorFocused, localUiFocused))
                return true;
        }
        return base.DispatchKeyEvent(e);
    }

    public override void OnProvideKeyboardShortcuts(IList<KeyboardShortcutGroup>? data, IMenu? menu, int deviceId)
    {
        base.OnProvideKeyboardShortcuts(data, menu, deviceId);
        if (data is null || !OperatingSystem.IsAndroidVersionAtLeast(24)) return;
        var items = new List<KeyboardShortcutInfo>
        {
            new(AndroidStrings.Get("shortcut_show_toolbar"), Keycode.MoveHome, MetaKeyStates.CtrlOn | MetaKeyStates.AltOn),
            new(AndroidStrings.Get("shortcut_send_sas"), Keycode.MoveEnd, MetaKeyStates.CtrlOn | MetaKeyStates.AltOn)
        };
        data.Add(new KeyboardShortcutGroup("RelaxDesk", items));
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        if (manager is { } owner) outState.PutString("rd_session", owner.SessionId.ToString());
        outState.PutString("upload_host", pendingUpload);
        base.OnSaveInstanceState(outState);
    }

    protected override void OnDestroy()
    {
        manager?.Detach(this);
        frozenVideo?.SetImageDrawable(null);
        frozenBitmap?.Dispose();
        frozenBitmap = null;
        connectBackdrop?.SetImageDrawable(null);
        connectBackdropBitmap?.Dispose();
        connectBackdropBitmap = null;
        base.OnDestroy();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != LanRequest || !requestingPermission) return;
        requestingPermission = false;
        bool retryAuto = retryAutoAfterPermission;
        retryAutoAfterPermission = false;
        if (IsFinishing || IsDestroyed) return;
        if (!HasLanPermission())
        {
            if (relayTarget is not { } route || ConnectionStore.FindRelay(this, route)?.PathPreference is
                ConnectionPathPreference.DirectOnly or ConnectionPathPreference.SpecifiedDirect)
            {
                ShowConnectionProgress(false);
                statusText.Text = AndroidStrings.Get("err_lan_permission_denied");
                return;
            }
            declinedRelayLan = true;
        }
        if (retryAuto)
        {
            autoConnectPending = true;
            StartPendingAutoConnect();
        }
        else
        {
            statusText.Text = AndroidStrings.Get("connect_prompt");
            if (!string.IsNullOrEmpty(passInput.Text)) StartConnect();
        }
    }

    public void SurfaceCreated(ISurfaceHolder holder) { activeSurface = holder.Surface; if (foreground) session?.AttachSurface(activeSurface); }
    public void SurfaceChanged(ISurfaceHolder holder, Format format, int width, int height)
    {
        if (originalPicture) session?.RequestKeyFrame();
    }
    public void SurfaceDestroyed(ISurfaceHolder holder) { activeSurface = null; session?.AttachSurface(null); }
}
