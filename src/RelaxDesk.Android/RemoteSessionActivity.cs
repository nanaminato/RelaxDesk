using Android.App;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Net;
using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Mobile.Media;
using System.Security.Authentication;
using CoreRemoteInput = RelaxDesk.Core.Input.RemoteInput;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

/// <summary>
/// Immersive full-screen remote desktop session backed by Resources/layout/activity_remote_session.xml.
/// </summary>
[Activity(
    Label = "RelaxDesk",
    Exported = false,
    Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    ScreenOrientation = ScreenOrientation.SensorLandscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.UiMode | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
public sealed partial class RemoteSessionActivity : Activity, ISurfaceHolderCallback
{
    public const string ExtraName = "rd_name";
    public const string ExtraHost = "rd_host";
    public const string ExtraPort = "rd_port";
    public const string ExtraUser = "rd_user";
    internal const string ExtraRelayOrigin = "rd_relay_origin";
    internal const string ExtraRelayNamespace = "rd_relay_namespace";
    internal const string ExtraRelayDevice = "rd_relay_device";
    internal const string ExtraRelayFingerprint = "rd_relay_fingerprint";
    internal const string ExtraRelayDirectoryFingerprint = "rd_relay_directory_fingerprint";
    internal const string ExtraStunHost = "rd_stun_host";
    DeviceRelayTarget? relayTarget;
    bool declinedRelayLan;
    bool originalPicture;
    NetworkMode videoTransport;
    int keyboardInset;
    string? relayStunHost;
    bool invalidRelay;

    const string LanPermission = "android.permission.ACCESS_LOCAL_NETWORK";
    const int LanRequest = 32;

    readonly ViewportMapper viewport = new();
    readonly TouchGestureState gesture = new();
    readonly NetworkTrafficRate trafficRate = new();
    bool showTrafficInBytes;
    string trafficHudLine = "";
    float touchpadSensitivity = 1.35f;
    Button displayBtn = null!;
    TextView zoomText = null!;
    int zoomHintVersion;
    RemoteDesktopSession? session;
    CancellationTokenSource? sessionCts;

    View sessionRoot = null!;
    View connectOverlay = null!;
    View connectionFields = null!;
    LinearLayout connectCard = null!;
    FrameLayout stage = null!;
    SurfaceView videoSurface = null!;
    RemoteCursorView cursorView = null!;
    TextView statusText = null!;
    TextView hudText = null!;
    LinearLayout sessionPill = null!;
    HorizontalScrollView pillScroll = null!;
    LinearLayout pillButtonsContainer = null!;
    HorizontalScrollView extraKeysBar = null!;
    Button secureAttentionBtn = null!;
    EditText hostInput = null!, portInput = null!, userInput = null!, passInput = null!;
    CheckBox rememberPassCheck = null!;
    Button connectBtn = null!, backListBtn = null!, videoBtn = null!, modeBtn = null!, collapseBtn = null!;
    Button keysToggleBtn = null!, resetZoomBtn = null!, audioToggleBtn = null!, hudToggleBtn = null!, disconnectBtn = null!;
    Button ctrlBtn = null!, altBtn = null!, shiftBtn = null!, winBtn = null!, sendTextBtn = null!;
    readonly List<Button> extraKeyButtons = [];
    int insetTop, insetBottom, insetLeft, insetRight;

    AndroidVideoPreferences videoPreferences = new();
    Surface? activeSurface;
    bool foreground;
    bool requestingPermission;
    bool autoConnectPending;
    bool retryAutoAfterPermission;
    bool touchpadMode = true;
    bool showHud = true;
    bool audioMuted;
    bool pillExpanded = true;
    float pillDragStartRawX;
    float pillStartTranslationX;
    bool pillDragging;
    bool stickyCtrl, stickyAlt, stickyShift, stickyWin;
    float lastTouchX, lastTouchY;
    float prevPinchDist;
    int secondPointerId;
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
        originalPicture = OriginalPicturePreference.Read(this);
        videoTransport = VideoTransportPreference.Read(this);
        using (var prefs = GetSharedPreferences("relaxdesk_video_v1", global::Android.Content.FileCreationMode.Private))
        {
            try
            {
                int maximumHeight = prefs!.GetInt("maximum_height", 0);
                videoPreferences = new AndroidVideoPreferences(prefs.GetInt("fps", 30), prefs.GetInt("bitrate", 8_000_000),
                    prefs.GetBoolean("automatic", false), maximumHeight == 0 ? null : maximumHeight).Validate();
            }
            catch (InvalidDataException) { videoPreferences = new(); }
        }
        using (var prefs = GetSharedPreferences("relaxdesk_input_v1", global::Android.Content.FileCreationMode.Private))
        {
            float saved = prefs!.GetFloat("sensitivity", 1.35f);
            touchpadSensitivity = float.IsFinite(saved) ? Math.Clamp(saved, 0.5f, 3f) : 1.35f;
            showTrafficInBytes = prefs.GetBoolean("traffic_rate_bytes", false);
        }
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        Window?.SetSoftInputMode(SoftInput.AdjustResize);
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && !OperatingSystem.IsAndroidVersionAtLeast(35))
            Window?.SetDecorFitsSystemWindows(false);

        SetContentView(Resource.Layout.activity_remote_session);
        uiHandler = new Handler(Looper.MainLooper!);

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
        stage.LayoutChange += (_, _) =>
        {
            viewport.SetViewSize(stage.Width, stage.Height);
            UpdateVideoSurfaceLayout();
        };
        stage.Touch += OnStageTouch;
        stage.GenericMotion += OnStageGenericMotion;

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
        connectionFields = FindViewById<View>(Resource.Id.connect_fields)!;
        connectCard = FindViewById<LinearLayout>(Resource.Id.connect_card)!;
        statusText = FindViewById<TextView>(Resource.Id.connect_status)!;
        hostInput = FindViewById<EditText>(Resource.Id.input_host)!;
        portInput = FindViewById<EditText>(Resource.Id.input_port)!;
        userInput = FindViewById<EditText>(Resource.Id.input_user)!;
        passInput = FindViewById<EditText>(Resource.Id.input_password)!;
        rememberPassCheck = FindViewById<CheckBox>(Resource.Id.chk_remember_password)!;
        backListBtn = FindViewById<Button>(Resource.Id.btn_back_list)!;
        connectBtn = FindViewById<Button>(Resource.Id.btn_connect)!;

        sessionRoot.SetOnApplyWindowInsetsListener(new InsetsListener((top, bottom, left, right, imeBottom) =>
        {
            insetTop = top;
            insetBottom = bottom;
            insetLeft = left;
            insetRight = right;
            keyboardInset = imeBottom;
            ApplyResponsiveLayout();
        }));

        // Tap to toggle collapse/expand; when collapsed, drag horizontally to reposition.
        collapseBtn.Touch += (_, e) =>
        {
            var ev = e.Event;
            if (ev is null) return;
            switch (ev.ActionMasked)
            {
                case MotionEventActions.Down:
                    pillDragStartRawX = ev.RawX;
                    pillStartTranslationX = sessionPill.TranslationX;
                    pillDragging = false;
                    e.Handled = true;
                    break;

                case MotionEventActions.Move:
                    float dx = ev.RawX - pillDragStartRawX;
                    if (!pillExpanded && (pillDragging || MathF.Abs(dx) > Dp(8)))
                    {
                        pillDragging = true;
                        float maxOffset = Math.Max(0f, (stage.Width - sessionPill.Width) * 0.5f - Dp(8));
                        sessionPill.TranslationX = Math.Clamp(pillStartTranslationX + dx, -maxOffset, maxOffset);
                    }
                    e.Handled = true;
                    break;

                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    if (!pillDragging)
                    {
                        pillExpanded = !pillExpanded;
                        pillScroll.Visibility = pillExpanded ? ViewStates.Visible : ViewStates.Gone;
                        collapseBtn.Text = pillExpanded ? "‹" : "≡";
                        if (pillExpanded) sessionPill.TranslationX = 0f;
                    }
                    pillDragging = false;
                    e.Handled = true;
                    break;
            }
        };
        videoBtn.Click += (_, _) => ShowVideoSettings();
        audioToggleBtn.Click += (_, _) =>
        {
            audioMuted = !audioMuted;
            audioToggleBtn.Text = audioMuted ? "🔇" : "🔊";
            session?.SetAudioMuted(audioMuted);
        };
        displayBtn = new Button(this) { TextSize = 12f };
        displayBtn.SetAllCaps(false);
        pillButtonsContainer.AddView(displayBtn, 3, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(34)));
        displayBtn.Click += (_, _) => ShowDisplaySettings();
        modeBtn.Click += (_, _) =>
        {
            ResetTouchInput();
            touchpadMode = !touchpadMode;
            modeBtn.Text = AndroidStrings.Get(touchpadMode ? "mode_touchpad" : "mode_direct");
        };
        keysToggleBtn.Click += (_, _) =>
        {
            extraKeysBar.Visibility = extraKeysBar.Visibility == ViewStates.Visible ? ViewStates.Gone : ViewStates.Visible;
        };
        resetZoomBtn.Click += (_, _) =>
        {
            viewport.ResetTransform();
            UpdateVideoSurfaceLayout();
        };
        hudToggleBtn.Click += (_, _) =>
        {
            showHud = !showHud;
            ResetTrafficHud();
            hudText.Text = "";
            hudText.Visibility = showHud && session is not null ? ViewStates.Visible : ViewStates.Gone;
        };
        disconnectBtn.Click += (_, _) => ReturnToList();
        backListBtn.Click += (_, _) => ReturnToList();
        connectBtn.Click += (_, _) => StartConnect();
        passInput.EditorAction += (_, e) =>
        {
            if (e.ActionId != ImeAction.Done) return;
            e.Handled = true;
            StartConnect();
        };

        PopulateExtraKeysBar();
        ApplyLocalization();
        ApplyTheme();
        ApplyResponsiveLayout();
        autoConnectPending = PopulateFromIntentOrStore() && savedInstanceState is null;
        hostInput.AfterTextChanged += (_, _) => ClearEditedCredentials();
        portInput.AfterTextChanged += (_, _) => ClearEditedCredentials();
        userInput.AfterTextChanged += (_, _) => ClearEditedCredentials();
        EnterImmersiveMode();
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        ApplyTheme();
        ApplyResponsiveLayout();
    }

    void ApplyLocalization()
    {
        hostInput.Hint = AndroidStrings.Get("hint_host");
        portInput.Hint = AndroidStrings.Get("hint_port");
        userInput.Hint = AndroidStrings.Get("hint_user");
        passInput.Hint = AndroidStrings.Get("hint_password");
        rememberPassCheck.Text = AndroidStrings.Get("remember_password");
        backListBtn.Text = AndroidStrings.Get("back_list");
        connectBtn.Text = AndroidStrings.Get("connect_btn");
        videoBtn.Text = AndroidStrings.Get("video_settings");
        modeBtn.Text = AndroidStrings.Get(touchpadMode ? "mode_touchpad" : "mode_direct");
        keysToggleBtn.Text = AndroidStrings.Get("keys_bar");
        displayBtn.Text = AndroidStrings.Get("display_settings");
        resetZoomBtn.Text = AndroidStrings.Get("display_reset");
        hudToggleBtn.Text = AndroidStrings.Get("metrics");
        disconnectBtn.Text = AndroidStrings.Get("disconnect");
        sendTextBtn.Text = AndroidStrings.Get("send_text");
        statusText.Text = AndroidStrings.Get("connect_prompt");
    }

    void ApplyTheme()
    {
        var p = AndroidTheme.GetPalette(this);
        AndroidTheme.ApplyWindowChrome(this, immersiveDark: connectOverlay.Visibility != ViewStates.Visible);

        UpdateReconnectScrim();
        connectCard.Background = AndroidTheme.MakeRounded(p.CardBackground, Dp(12), p.CardStroke, Dp(1));
        connectCard.Elevation = p.IsLight ? Dp(4) : 0f;
        statusText.SetTextColor(p.PrimaryText);

        foreach (var edit in new[] { hostInput, portInput, userInput, passInput })
        {
            edit.SetTextColor(p.PrimaryText);
            edit.SetHintTextColor(p.HintText);
            edit.BackgroundTintList = ColorStateList.ValueOf(p.CardStroke);
        }
        rememberPassCheck.SetTextColor(p.SecondaryText);
        rememberPassCheck.ButtonTintList = ColorStateList.ValueOf(p.AccentBg);

        backListBtn.SetTextColor(p.ButtonNeutralText);
        backListBtn.Background = AndroidTheme.MakeInteractive(p.ButtonNeutralBg, Dp(8), p.RippleColor, p.CardStroke, Dp(1));
        connectBtn.SetTextColor(p.AccentText);
        connectBtn.Background = AndroidTheme.MakeInteractive(p.AccentBg, Dp(8), Color.ParseColor("#33FFFFFF"));

        var sessionRipple = p.RippleColor;
        sessionPill.Background = AndroidTheme.MakeRounded(p.SessionPillBg, Dp(12), p.SessionPillStroke, Dp(1));
        sessionPill.Elevation = Dp(6);
        collapseBtn.SetTextColor(p.SessionButtonText);
        collapseBtn.Background = AndroidTheme.MakeInteractive(Color.Transparent, Dp(6), sessionRipple);
        foreach (var btn in new[] { videoBtn, modeBtn, keysToggleBtn, displayBtn, resetZoomBtn, audioToggleBtn, hudToggleBtn })
        {
            btn.SetTextColor(p.SessionButtonText);
            btn.Background = AndroidTheme.MakeInteractive(p.SessionButtonBg, Dp(6), sessionRipple);
        }
        disconnectBtn.SetTextColor(p.DangerText);
        disconnectBtn.Background = AndroidTheme.MakeInteractive(p.DangerBg, Dp(6), sessionRipple);

        hudText.SetTextColor(p.HudText);
        hudText.Background = AndroidTheme.MakeRounded(p.HudBg, Dp(8), p.SessionPillStroke, Dp(1));
        zoomText.SetTextColor(p.PrimaryText);
        zoomText.Background = AndroidTheme.MakeRounded(p.SessionPillBg, Dp(12), p.SessionPillStroke, Dp(1));

        extraKeysBar.SetBackgroundColor(p.ExtraKeysBarBg);
        foreach (var btn in extraKeyButtons)
        {
            bool active = (ReferenceEquals(btn, ctrlBtn) && stickyCtrl)
                || (ReferenceEquals(btn, altBtn) && stickyAlt)
                || (ReferenceEquals(btn, shiftBtn) && stickyShift)
                || (ReferenceEquals(btn, winBtn) && stickyWin)
                || ReferenceEquals(btn, sendTextBtn);
            btn.SetTextColor(active ? p.AccentText : p.KeyText);
            btn.Background = AndroidTheme.MakeInteractive(active ? p.AccentBg : p.KeyBg, Dp(6),
                active ? Color.ParseColor("#2EFFFFFF") : sessionRipple);
        }
    }

    void ApplyResponsiveLayout()
    {
        var dm = Resources!.DisplayMetrics!;
        float density = Math.Max(1f, dm.Density);
        int safeWidth = Math.Max(1, dm.WidthPixels - insetLeft - insetRight);
        int loginBottom = Math.Max(insetBottom, keyboardInset);
        int safeHeight = Math.Max(1, dm.HeightPixels - insetTop - loginBottom);
        float heightDp = safeHeight / density;

        int overlayPad = Dp(heightDp < 420f ? 10 : 16);
        connectOverlay.SetPadding(overlayPad + insetLeft, overlayPad + insetTop, overlayPad + insetRight, overlayPad + loginBottom);

        int cardPad = Dp(heightDp < 420f ? 14 : 20);
        connectCard.SetPadding(cardPad, cardPad, cardPad, cardPad);
        int maxCardWidth = Dp(480);
        int targetCardWidth = safeWidth - overlayPad * 2 > maxCardWidth ? maxCardWidth : ViewGroup.LayoutParams.MatchParent;
        var cardLp = connectCard.LayoutParameters ?? new LinearLayout.LayoutParams(targetCardWidth, ViewGroup.LayoutParams.WrapContent);
        if (cardLp.Width != targetCardWidth)
        {
            cardLp.Width = targetCardWidth;
            connectCard.LayoutParameters = cardLp;
        }

        if (sessionPill.LayoutParameters is FrameLayout.LayoutParams pillLp)
        {
            pillLp.TopMargin = Dp(8) + insetTop;
            pillLp.LeftMargin = Dp(8) + insetLeft;
            pillLp.RightMargin = Dp(8) + insetRight;
            sessionPill.LayoutParameters = pillLp;
        }

        if (hudText.LayoutParameters is FrameLayout.LayoutParams hudLp)
        {
            hudLp.TopMargin = Dp(12) + insetTop;
            hudLp.LeftMargin = Dp(12) + insetLeft;
            hudText.LayoutParameters = hudLp;
        }

        extraKeysBar.SetPadding(insetLeft, 0, insetRight, insetBottom);
    }

    void PopulateExtraKeysBar()
    {
        var p = AndroidTheme.GetPalette(this);
        var row = FindViewById<LinearLayout>(Resource.Id.extra_keys_row)!;
        row.AddView(MakeKeyButton("Esc", p.KeyBg, p.KeyText, () => SendTapKey(0x1B, 0x01, false)));
        row.AddView(MakeKeyButton("Tab", p.KeyBg, p.KeyText, () => SendTapKey(0x09, 0x0F, false)));

        ctrlBtn = MakeKeyButton("Ctrl", p.KeyBg, p.KeyText, () => ToggleModifier(ref stickyCtrl, ctrlBtn, 0xA2, 0x1D, false));
        altBtn = MakeKeyButton("Alt", p.KeyBg, p.KeyText, () => ToggleModifier(ref stickyAlt, altBtn, 0xA4, 0x38, false));
        shiftBtn = MakeKeyButton("Shift", p.KeyBg, p.KeyText, () => ToggleModifier(ref stickyShift, shiftBtn, 0xA0, 0x2A, false));
        winBtn = MakeKeyButton("Win", p.KeyBg, p.KeyText, () => ToggleModifier(ref stickyWin, winBtn, 0x5B, 0x5B, true));
        row.AddView(ctrlBtn);
        row.AddView(altBtn);
        row.AddView(shiftBtn);
        row.AddView(winBtn);

        row.AddView(MakeKeyButton("←", p.KeyBg, p.KeyText, () => SendTapKey(0x25, 0x4B, true)));
        row.AddView(MakeKeyButton("↑", p.KeyBg, p.KeyText, () => SendTapKey(0x26, 0x48, true)));
        row.AddView(MakeKeyButton("↓", p.KeyBg, p.KeyText, () => SendTapKey(0x28, 0x50, true)));
        row.AddView(MakeKeyButton("→", p.KeyBg, p.KeyText, () => SendTapKey(0x27, 0x4D, true)));
        row.AddView(MakeKeyButton("Del", p.KeyBg, p.KeyText, () => SendTapKey(0x2E, 0x53, true)));
        secureAttentionBtn = MakeKeyButton("Ctrl+Alt+Del", p.KeyBg, p.KeyText, () =>
        {
            if (session is { SupportsSecureAttention: true } active)
                active.SendInput(new CoreRemoteInput("sas"));
        });
        secureAttentionBtn.Visibility = ViewStates.Gone;
        row.AddView(secureAttentionBtn);
        row.AddView(MakeKeyButton("Win+D", p.KeyBg, p.KeyText, () =>
        {
            session?.SendInput(new CoreRemoteInput("key", VirtualKey: 0x5B, ScanCode: 0x5B, Extended: true, Up: false));
            session?.SendInput(new CoreRemoteInput("key", VirtualKey: 0x44, ScanCode: 0x20, Extended: false, Up: false));
            session?.SendInput(new CoreRemoteInput("key", VirtualKey: 0x44, ScanCode: 0x20, Extended: false, Up: true));
            session?.SendInput(new CoreRemoteInput("key", VirtualKey: 0x5B, ScanCode: 0x5B, Extended: true, Up: true));
        }));
        sendTextBtn = MakeKeyButton(AndroidStrings.Get("send_text"), p.AccentBg, p.AccentText, ShowTextInputDialog);
        row.AddView(sendTextBtn);
        row.AddView(MakeKeyButton(AndroidStrings.Get("share_menu"), p.KeyBg, p.KeyText, ShowShareMenu));
    }

    bool PopulateFromIntentOrStore()
    {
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
            string? stun = Intent.GetStringExtra(ExtraStunHost);
            if (stun is { Length: > 0 and <= 253 } && System.Uri.CheckHostName(stun) != UriHostNameType.Unknown) relayStunHost = stun;
            pcName = Intent.GetStringExtra(ExtraName) ?? AndroidStrings.Format("Directory.RelaySelected", id!);
            hostInput.Text = id;
            portInput.Text = "48200";
            userInput.Text = Intent.GetStringExtra(ExtraUser) ?? "";
            hostInput.Enabled = portInput.Enabled = false;
            statusText.Text = AndroidStrings.Format("Directory.RelaySelected", id!);
            return true;
        }
        string? intentHost = Intent?.GetStringExtra(ExtraHost);
        if (!string.IsNullOrWhiteSpace(intentHost))
        {
            pcName = Intent?.GetStringExtra(ExtraName) ?? intentHost;
            hostInput.Text = intentHost;
            portInput.Text = (Intent?.GetIntExtra(ExtraPort, 48200) ?? 48200).ToString();
            userInput.Text = Intent?.GetStringExtra(ExtraUser) ?? "";
            return true;
        }

        var latest = ConnectionStore.Load(this).FirstOrDefault(entry => entry.Relay is null);
        if (latest is not null)
        {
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

    void EnterImmersiveMode()
    {
        if (Window is null) return;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var controller = Window.InsetsController;
            if (controller is not null)
            {
                int bars = WindowInsets.Type.StatusBars() | WindowInsets.Type.NavigationBars();
                if (connectOverlay.Visibility == ViewStates.Visible)
                    controller.Show(bars);
                else
                    controller.Hide(bars);
                controller.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
            }
        }
    }

    void ToggleModifier(ref bool state, Button btn, int vk, int scan, bool ext)
    {
        if (session is null) return;
        state = !state;
        var p = AndroidTheme.GetPalette(this);
        btn.SetTextColor(state ? p.AccentText : p.KeyText);
        btn.Background = AndroidTheme.MakeInteractive(state ? p.AccentBg : p.KeyBg, Dp(6), Color.ParseColor("#2EFFFFFF"));
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: !state));
    }

    void SendTapKey(int vk, int scan, bool ext)
    {
        if (session is null) return;
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: false));
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: true));
        ReleaseStickyModifiers();
    }

    void ReleaseStickyModifiers()
    {
        if (stickyCtrl) ToggleModifier(ref stickyCtrl, ctrlBtn, 0xA2, 0x1D, false);
        if (stickyAlt) ToggleModifier(ref stickyAlt, altBtn, 0xA4, 0x38, false);
        if (stickyShift) ToggleModifier(ref stickyShift, shiftBtn, 0xA0, 0x2A, false);
        if (stickyWin) ToggleModifier(ref stickyWin, winBtn, 0x5B, 0x5B, true);
    }

    bool HasLanPermission() =>
        (int)Build.VERSION.SdkInt < 37 || CheckSelfPermission(LanPermission) == Permission.Granted;

    void StartPendingAutoConnect()
    {
        if (!foreground || !autoConnectPending || IsFinishing) return;
        autoConnectPending = false;
        StartConnect(useSavedPassword: true);
    }

    void StartConnect(bool useSavedPassword = false)
    {
        if (!foreground || requestingPermission || session is not null || IsFinishing || invalidRelay) return;
        string ip = (hostInput.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(ip) || !int.TryParse(portInput.Text, out int port) || port is < 1 or > 65535)
        {
            statusText.Text = AndroidStrings.Get("err_invalid_endpoint");
            return;
        }
        string username = userInput.Text ?? "";
        string password = useSavedPassword
            ? PasswordStore.Load(this, ip, port, username, relayTarget) ?? ""
            : passInput.Text ?? "";
        if (useSavedPassword && password.Length == 0)
        {
            ShowConnectionProgress(false);
            return;
        }
        bool shouldRemember = rememberPassCheck.Checked;
        if (!PasswordVerifier.ValidUserName(username) || password.Length == 0)
        {
            ShowConnectionProgress(false);
            statusText.Text = AndroidStrings.Get("err_invalid_user");
            return;
        }

        var savedRelay = relayTarget is { } route ? ConnectionStore.FindRelay(this, route) : null;
        if (!HasLanPermission() && (relayTarget is null ||
            savedRelay?.PathPreference is ConnectionPathPreference.DirectOnly or ConnectionPathPreference.SpecifiedDirect ||
            !declinedRelayLan && savedRelay is { Fingerprint.Length: > 0,
                PathPreference: ConnectionPathPreference.Automatic }))
        {
            retryAutoAfterPermission = useSavedPassword;
            requestingPermission = true;
            if (useSavedPassword) ShowConnectionProgress(true);
            RequestPermissions([LanPermission], LanRequest);
            return;
        }

        passInput.Text = "";
        if (useSavedPassword)
        {
            rememberPassCheck.Checked = true;
            BeginSessionConnect(ip, port, username, password);
            return;
        }

        if (shouldRemember)
        {
            if (!PasswordStore.TrySaveEncrypted(this, ip, port, username, password, relayTarget))
            {
                // Keystore encryption unavailable: ask user whether to save in plaintext or not save.
                AndroidTheme.CreateDialogBuilder(this)
                    .SetTitle(AndroidStrings.Get("enc_unavail_title"))!
                    .SetMessage(AndroidStrings.Get("enc_unavail_msg"))!
                    .SetCancelable(false)!
                    .SetPositiveButton(AndroidStrings.Get("save_plain"), (_, _) =>
                    {
                        PasswordStore.SavePlaintext(this, ip, port, username, password, relayTarget);
                        BeginSessionConnect(ip, port, username, password);
                    })!
                    .SetNegativeButton(AndroidStrings.Get("dont_save"), (_, _) =>
                    {
                        PasswordStore.Clear(this, ip, port, username, relayTarget);
                        BeginSessionConnect(ip, port, username, password);
                    })!
                    .Show();
                return;
            }
        }
        else
        {
            PasswordStore.Clear(this, ip, port, username, relayTarget);
        }

        BeginSessionConnect(ip, port, username, password);
    }

    void LoadSavedPasswordIfAny()
    {
        if (invalidRelay) return;
        string ip = (hostInput.Text ?? "").Trim();
        string user = (userInput.Text ?? "").Trim();
        if (string.IsNullOrEmpty(ip) || string.IsNullOrEmpty(user) || !int.TryParse(portInput.Text, out int port))
            return;
        string? saved = PasswordStore.Load(this, ip, port, user, relayTarget);
        if (!string.IsNullOrEmpty(saved))
        {
            passInput.Text = saved;
            rememberPassCheck.Checked = true;
        }
    }

    void ClearEditedCredentials()
    {
        autoConnectPending = false;
        passInput.Text = "";
    }

    void ShowConnectionProgress(bool connecting)
    {
        connectionFields.Visibility = connectBtn.Visibility = connecting ? ViewStates.Gone : ViewStates.Visible;
        if (connecting) statusText.Text = AndroidStrings.Get("status_connecting_tls");
    }

    void BeginSessionConnect(string ip, int port, string username, string password)
    {
        if (session is not null || IsFinishing) return;
        (GetSystemService(InputMethodService) as InputMethodManager)?.HideSoftInputFromWindow(passInput.WindowToken, HideSoftInputFlags.None);
        string displayName = string.IsNullOrWhiteSpace(pcName) ? ip : pcName;
        // An Intent/list row may predate a completed certificate confirmation.
        // Resolve trust for the actual endpoint on every attempt.
        var route = relayTarget;
        var saved = route is null ? ConnectionStore.FindDirect(this, ip, port) : ConnectionStore.FindRelay(this, route);
        var pathPreference = saved?.PathPreference ?? ConnectionPathPreference.Automatic;
        string pinToUse = route is not null
            ? route.MatchesFingerprint(saved?.Fingerprint ?? "") ? route.HostFingerprint : ""
            : saved?.Fingerprint ?? "";
        var additional = HasLanPermission() ? saved?.AdditionalEndpoints : null;
        var directEntry = saved ?? new SavedHostEntry(displayName, ip, port, pinToUse, username, DateTime.UtcNow.Ticks);
        try
        {
            if (route is null)
                ConnectionStore.SaveOrUpdate(this, directEntry with { Username = username, LastUsedUtcTicks = DateTime.UtcNow.Ticks });
            else if (saved is not null)
            {
                ConnectionStore.SaveOrUpdate(this, saved with { Username = username, LastUsedUtcTicks = DateTime.UtcNow.Ticks });
                if (saved.Username.Length > 0 && saved.Username != username)
                    PasswordStore.Clear(this, ip, port, saved.Username, route);
            }
        }
        catch (IOException)
        {
            ShowConnectionProgress(false);
            statusText.Text = AndroidStrings.Get("qr_save_failed");
            return;
        }

        var cts = new CancellationTokenSource();
        sessionCts = cts;
        var activeSession = PrepareSession();

        RemoteDesktopSession PrepareSession(bool retrying = false)
        {
            var prepared = new RemoteDesktopSession
            {
                OriginalPicture = originalPicture,
                AudioQuality = AudioQualityPreference.Read(this)
            };
            prepared.InputSuspended = true;
            prepared.CaptureBeforeRetry = () => FreezeVideoAsync(prepared);
            prepared.ConfigureVideo(videoPreferences);
            session = prepared;
            viewport.ResetPointer();
            cursorView.ApplyStyle(new(RemoteCursorMode.Default));
            prepared.AttachSurface(foreground ? activeSurface : null);

            prepared.StatusChanged += msg => RunOnUiThread(() =>
            {
                if (ReferenceEquals(session, prepared) && !IsFinishing) statusText.Text = msg;
            });
            prepared.FirstFramePresented += () => RunOnUiThread(() =>
            {
                if (!ReferenceEquals(session, prepared) || IsFinishing) return;
                ClearFrozenVideo();
                reconnecting = false;
                prepared.InputSuspended = false;
                connectOverlay.Visibility = ViewStates.Gone;
                EnterImmersiveMode();
                sessionPill.Visibility = ViewStates.Visible;
                secureAttentionBtn.Visibility = prepared.SupportsSecureAttention ? ViewStates.Visible : ViewStates.Gone;
            });
            prepared.VideoSizeChanged += (w, h) => RunOnUiThread(() =>
            {
                if (!ReferenceEquals(session, prepared) || IsFinishing) return;
                viewport.SetVideoSize(w, h);
                UpdateVideoSurfaceLayout();
            });
            prepared.PointerUpdated += ptr => RunOnUiThread(() =>
            {
                if (!ReferenceEquals(session, prepared) || IsFinishing) return;
                cursorView.ApplyRemoteState(ptr);
                if (viewport.TrySyncRemotePointer(ptr))
                {
                    if (viewport.TryNormalizedToView(viewport.CursorNormalizedX, viewport.CursorNormalizedY, out float vx, out float vy))
                        cursorView.UpdateLocalPosition(vx, vy);
                }
            });

            prepared.PointerStyleChanged += update => RunOnUiThread(() =>
            {
                if (ReferenceEquals(session, prepared) && !IsFinishing && !IsDestroyed)
                    cursorView.ApplyStyle(update);
            });

            reconnecting = retrying;
            if (retrying) extraKeysBar.Visibility = ViewStates.Gone;
            UpdateReconnectScrim();
            connectOverlay.Visibility = ViewStates.Visible;
            EnterImmersiveMode();
            ShowConnectionProgress(true);
            sessionPill.Visibility = ViewStates.Gone;
            secureAttentionBtn.Visibility = ViewStates.Gone;
            hudText.Visibility = showHud ? ViewStates.Visible : ViewStates.Gone;
            ResetTrafficHud();
            hudText.Text = "";
            ScheduleHudTick(prepared, sampleTraffic: true);
            return prepared;
        }

        Task<RemoteDesktopSession?> ReplaceSession(RemoteDesktopSession previous)
        {
            var ready = new TaskCompletionSource<RemoteDesktopSession?>(TaskCreationOptions.RunContinuationsAsynchronously);
            RunOnUiThread(() =>
            {
                if (!ReferenceEquals(session, previous) || cts.IsCancellationRequested || IsFinishing || IsDestroyed)
                {
                    ready.TrySetResult(null);
                    return;
                }
                ResetTouchInput();
                previous.Dispose();
                ready.TrySetResult(PrepareSession(retrying: true));
            });
            return ready.Task;
        }

        _ = Task.Run(async () =>
        {
            string endMessage = AndroidStrings.Get("disconnected");
            bool credentialsRejected = false;
            bool replaced = false;
            try
            {
                string? approvedPin = null;
                var outage = new System.Diagnostics.Stopwatch();
                int retry = 0;
                bool recoveringDesktop = false;
                bool recoveringNetwork = false;
                bool preferRelayTcp = false;
                while (true)
                {
                    bool recovering = retry > 0;
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    if (recovering)
                    {
                        var remaining = ConnectionRecovery.RecoveryWindow - outage.Elapsed;
                        if (remaining <= TimeSpan.Zero) throw new TimeoutException(AndroidStrings.Get("err_reconnect_exhausted"));
                        attempt.CancelAfter(remaining);
                    }
                    var visible = new System.Diagnostics.Stopwatch();
                    activeSession.FirstFramePresented += () =>
                    {
                        visible.Start();
                        if (recovering) attempt.CancelAfter(Timeout.InfiniteTimeSpan);
                    };
                    string? verified = null;
                    var observedSession = activeSession;
                    using var network = AndroidDefaultNetworkWatch.Start(this, () => observedSession.HasPresentedFrame,
                        observedSession.NotifyNetworkChanged);
                    try
                    {
                        await activeSession.RunAsync(ip, port, approvedPin ?? pinToUse, username, password,
                            AndroidDeviceKey.OpenProbeKey,
                            (pin, token) => recovering || route is not null && !route.MatchesFingerprint(pin)
                                ? Task.FromResult(false) : ConfirmServerCertificateAsync(pin, token),
                            pin =>
                            {
                                verified = pin;
                                if (!recovering && route is null)
                                    ConnectionStore.SaveOrUpdate(this, directEntry with
                                    { Fingerprint = pin, Username = username, LastUsedUtcTicks = DateTime.UtcNow.Ticks });
                                else if (!recovering && route is not null && pin != pinToUse && route.MatchesFingerprint(pin) &&
                                    ConnectionStore.FindRelay(this, route) is { } verifiedRelay)
                                    ConnectionStore.SaveOrUpdate(this, verifiedRelay with { Fingerprint = pin });
                            }, attempt.Token,
                            recovering ? null : ConfirmSessionTakeoverAsync,
                            recovering ? null : ConfirmRdpTakeoverAsync, reconnectOnly: recovering, relayTarget: route,
                            preferTcp: preferRelayTcp, videoTransport: videoTransport, stunHost: relayStunHost, requestTotp: RequestTotpAsync,
                            additionalDirectEndpoints: preferRelayTcp && pathPreference != ConnectionPathPreference.DirectOnly ? null : additional,
                            directPathCache: network is not null && (!preferRelayTcp || pathPreference == ConnectionPathPreference.DirectOnly) && HasLanPermission()
                                ? AndroidDefaultNetworkWatch.DirectPaths : null,
                            deviceProfileId: saved?.Id ?? Guid.Empty, pathPreference: pathPreference,
                            requiredDirectEndpoint: saved?.RequiredDirectEndpoint,
                            directoryAliases: route == saved?.Relay ? saved?.AdditionalDirectoryAliases : null,
                            allowLocalCandidates: HasLanPermission());
                        break;
                    }
                    catch (Exception error) when (!cts.IsCancellationRequested)
                    {
                        if (activeSession.HasPresentedFrame)
                        {
                            approvedPin = verified ?? approvedPin;
                            if (visible.Elapsed >= TimeSpan.FromSeconds(10))
                            {
                                retry = 0;
                                outage.Reset();
                                recoveringDesktop = false;
                                recoveringNetwork = false;
                            }
                        }
                        var transportRecovery = ConnectionRecovery.EvaluateTransportFailure(error, approvedPin is not null,
                            activeSession.RequiresTcpRecovery, recoveringNetwork, activeSession.NetworkChangePending, route is not null);
                        recoveringNetwork = transportRecovery.RecoveringNetwork;
                        preferRelayTcp |= videoTransport == NetworkMode.Auto && transportRecovery.ForceTcp;
                        bool retryDesktop = ConnectionRecovery.CanRetryDesktop(error, recoveringDesktop);
                        if (approvedPin is null || !(retryDesktop || transportRecovery.Retry)) throw;
                        if (!outage.IsRunning) outage.Start();
                        recoveringDesktop |= retryDesktop;
                        var delay = ConnectionRecovery.Delay(++retry, outage.Elapsed, Random.Shared.NextDouble());
                        if (delay is null) throw new TimeoutException(AndroidStrings.Get("err_reconnect_exhausted"), error);
                        if (DiagnosticLogPreference.Enabled)
                            global::Android.Util.Log.Info("RelaxDesk", $"reconnect_wait attempt={retry} desktop={recoveringDesktop} cause={error.GetType().Name} delay_ms={(int)delay.Value.TotalMilliseconds}");
                        var replacement = await ReplaceSession(activeSession).ConfigureAwait(false);
                        if (replacement is null) break;
                        activeSession = replacement;
                        RunOnUiThread(() =>
                        {
                            if (!IsFinishing && !IsDestroyed) statusText.Text = AndroidStrings.Get("status_reconnecting");
                        });
                        bool networkAvailable = false;
                        if (recoveringNetwork && network is not null)
                            networkAvailable = await network.WaitForNewDefaultNetwork(delay.Value, cts.Token).ConfigureAwait(false);
                        else
                            await Task.Delay(delay.Value, cts.Token).ConfigureAwait(false);
                        if (DiagnosticLogPreference.Enabled)
                            global::Android.Util.Log.Info("RelaxDesk", $"reconnect_resume attempt={retry} trigger={(networkAvailable ? "default-network" : "backoff")}");
                    }
                }
            }
            catch (System.OperationCanceledException) when (cts.IsCancellationRequested) { endMessage = AndroidStrings.Get("disconnected"); }
            catch (RequiredConnectionPathUnavailableException) { endMessage = AndroidStrings.Get("Devices.RequiredPathUnavailable"); }
            catch (HostConsentRejectedException) { endMessage = AndroidStrings.Get("err_host_rejected"); }
            catch (PasswordLoginRejectedException)
            {
                credentialsRejected = true;
                endMessage = AndroidStrings.Get("err_invalid_credentials");
            }
            catch (HostAdmissionException ex) { endMessage = ex.Reason switch
            {
                "admission-pending-v5" => AndroidStrings.Get("err_admission_pending"),
                "admission-busy-v5" => AndroidStrings.Get("err_admission_busy"),
                "admission-rate-limited-v5" => AndroidStrings.Get("err_admission_rate_limited"),
                "takeover-cancel-v5" => AndroidStrings.Get("err_takeover_cancelled"),
                TotpExchange.Cancelled => RelaxDesk.Core.Localization.Strings.Get("Admission.Cancelled"),
                TotpExchange.Rejected => RelaxDesk.Core.Localization.Strings.Get("Admission.TotpRejected"),
                FullControlProtocol.UpdateRequired => RelaxDesk.Core.Localization.Strings.Get("Admission.UpdateRequired"),
                VideoSettingsProtocol.PolicyUnavailableKind => RelaxDesk.Core.Localization.Strings.Get("Admission.VideoPolicyUnavailable"),
                "admission-rdp-taken-over-v1" => AndroidStrings.Get("err_rdp_took_over"),
                "admission-rdp-takeover-failed-v1" => AndroidStrings.Get("err_rdp_takeover_failed"),
                _ => AndroidStrings.Get("err_session_state_changed")
            }; }
            catch (RemoteSessionEndedException ex)
            {
                replaced = ex.Reason == SessionEndReason.ReplacedByViewer;
                endMessage = AndroidStrings.Get(ex.Reason switch
                {
                    SessionEndReason.ReplacedByViewer => "err_session_replaced",
                    SessionEndReason.ExternalRdpTookOver => "err_rdp_took_over",
                    SessionEndReason.MaximumDuration => "err_session_maximum_duration",
                    SessionEndReason.InputIdleTimeout => "err_session_input_idle_timeout",
                    _ => "err_session_ended"
                });
            }
            catch (UdpMediaUnavailableException) { endMessage = AndroidStrings.Get("video_transport_unavailable"); }
            catch (AuthenticationException) { endMessage = AndroidStrings.Get("err_tls_auth_failed"); }
            catch (Exception ex) { endMessage = $"{ex.GetType().Name}: {ex.Message}"; }
            finally
            {
                password = "";
                if (DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Info("RelaxDesk", $"session_end replaced={replaced} cancelled={cts.IsCancellationRequested}");
            }

            RunOnUiThread(() =>
            {
                if (!ReferenceEquals(session, activeSession)) return;
                ResetTouchInput();
                ClearFrozenVideo();
                reconnecting = false;
                activeSession.Dispose();
                session = null;
                sessionCts?.Dispose();
                sessionCts = null;
                if (IsFinishing || IsDestroyed) return;
                if (replaced)
                {
                    Toast.MakeText(this, endMessage, ToastLength.Short)?.Show();
                    Finish();
                    return;
                }
                sessionPill.Visibility = ViewStates.Gone;
                extraKeysBar.Visibility = ViewStates.Gone;
                hudText.Visibility = ViewStates.Gone;
                connectOverlay.Visibility = ViewStates.Visible;
                EnterImmersiveMode();
                ShowConnectionProgress(false);
                if (credentialsRejected)
                {
                    PasswordStore.Clear(this, ip, port, username, route);
                    passInput.Text = "";
                    if (foreground) passInput.RequestFocus();
                }
                else if (foreground)
                {
                    LoadSavedPasswordIfAny();
                }
                statusText.Text = endMessage;
            });
        });
    }

    Task<bool> ConfirmSessionTakeoverAsync(CancellationToken ct) => ConnectionConfirmation.Show(this,
        AndroidStrings.Get("takeover_title"),
        AndroidStrings.Get("takeover_msg"),
        AndroidStrings.Get("takeover_accept"), ct);

    Task<bool> ConfirmRdpTakeoverAsync(CancellationToken ct) => ConnectionConfirmation.Show(this,
        AndroidStrings.Get("takeover_title"),
        AndroidStrings.Get("rdp_takeover_msg"),
        AndroidStrings.Get("takeover_accept"), ct);

    Task<bool> ConfirmServerCertificateAsync(string fingerprint, CancellationToken ct) =>
        ConnectionConfirmation.VerifyHost(this, fingerprint, ct);

    async Task<TotpAnswer?> RequestTotpAsync(CancellationToken ct)
    {
        var completion = new TaskCompletionSource<TotpAnswer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        AlertDialog? dialog = null;
        using var registration = ct.Register(() =>
        {
            completion.TrySetCanceled(ct);
            RunOnUiThread(() => dialog?.Dismiss());
        });
        RunOnUiThread(() =>
        {
            if (ct.IsCancellationRequested || IsDestroyed || IsFinishing)
            {
                completion.TrySetResult(null);
                return;
            }
            var builder = AndroidTheme.CreateDialogBuilder(this);
            ClearFrozenVideo();
            var context = builder.Context!;
            var palette = AndroidTheme.GetPalette(this);
            var panel = new LinearLayout(context) { Orientation = Orientation.Vertical };
            panel.SetPadding(Dp(20), 0, Dp(20), Dp(8));
            var input = new EditText(context);
            input.SetSingleLine(true);
            input.InputType = global::Android.Text.InputTypes.ClassNumber;
            input.SetTextColor(palette.PrimaryText);
            input.BackgroundTintList = ColorStateList.ValueOf(palette.HintText);
            panel.AddView(input);
            var remember = new CheckBox(context) { Text = RelaxDesk.Core.Localization.Strings.Get("Admission.RememberDevice") };
            remember.SetTextColor(palette.PrimaryText);
            panel.AddView(remember);
            dialog = builder
                .SetTitle(RelaxDesk.Core.Localization.Strings.Get("Admission.Authentication"))!
                .SetMessage(RelaxDesk.Core.Localization.Strings.Get("Admission.EnterTotp"))!
                .SetView(panel)!
                .SetCancelable(false)!
                .SetPositiveButton(RelaxDesk.Core.Localization.Strings.Get("Admission.Continue"), (_, _) =>
                {
                    string code = input.Text?.Trim() ?? "";
                    completion.TrySetResult(TotpExchange.IsCode(code) ? new(code, remember.Checked) : null);
                })!
                .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => completion.TrySetResult(null))!
                .Show();
        });
        return await completion.Task;
    }

    void ReturnToList()
    {
        StopSession();
        Finish();
    }

    void StopSession()
    {
        ResetTouchInput();
        ClearFrozenVideo();
        sessionCts?.Cancel();
    }

    void ResetTouchInput()
    {
        ReleaseStickyModifiers();
        session?.ReleaseAllInputs();
        gesture.Reset();
        touchDownTimeMs = null;
        movedSinceDown = false;
    }

    void ShowZoomHint()
    {
        int version = ++zoomHintVersion;
        zoomText.Animate()?.Cancel();
        zoomText.Alpha = 1f;
        zoomText.Text = $"{viewport.Zoom:0.0}×";
        zoomText.Visibility = ViewStates.Visible;
        uiHandler?.PostDelayed(() =>
        {
            if (IsDestroyed || version != zoomHintVersion) return;
            zoomText.Animate()?.Alpha(0f)?.SetDuration(250)?.Start();
        }, 800);
    }

    void ShowDisplaySettings()
    {
        ResetTouchInput();
        var builder = AndroidTheme.CreateDialogBuilder(this);
        var dialogCtx = builder.Context!;
        var layout = new LinearLayout(dialogCtx) { Orientation = Orientation.Vertical };
        layout.SetPadding(Dp(20), Dp(8), Dp(20), Dp(8));
        var modes = CreateSettingsSpinner(dialogCtx,
            new[] { "display_fit", "display_fill", "display_pixels" }.Select(AndroidStrings.Get).ToArray());
        modes.SetSelection((int)viewport.DisplayMode);
        layout.AddView(modes);
        layout.AddView(new TextView(dialogCtx) { Text = AndroidStrings.Get("display_pixels_tip") });
        var label = new TextView(dialogCtx);
        var sensitivity = new SeekBar(dialogCtx) { Max = 250, Progress = (int)Math.Round(touchpadSensitivity * 100) - 50 };
        void UpdateLabel() => label.Text = $"{AndroidStrings.Get("touchpad_sensitivity")}: {(sensitivity.Progress + 50) / 100f:0.00}";
        sensitivity.ProgressChanged += (_, _) => UpdateLabel();
        UpdateLabel();
        layout.AddView(label);
        layout.AddView(sensitivity);
        var trafficLabel = new TextView(dialogCtx) { Text = AndroidStrings.Get("traffic_rate_unit") };
        trafficLabel.SetPadding(0, Dp(8), 0, 0);
        layout.AddView(trafficLabel);
        var trafficUnits = CreateSettingsSpinner(dialogCtx, ["kb/s · Mb/s", "KB/s · MB/s"]);
        trafficUnits.SetSelection(showTrafficInBytes ? 1 : 0);
        layout.AddView(trafficUnits);
        var scroll = new ScrollView(dialogCtx);
        scroll.AddView(layout);
        builder.SetTitle(AndroidStrings.Get("display_settings"))!
            .SetView(scroll)!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .SetPositiveButton(AndroidStrings.Get("video_apply"), (_, _) =>
            {
                if ((int)viewport.DisplayMode != modes.SelectedItemPosition)
                    viewport.SetDisplayMode((ViewportDisplayMode)modes.SelectedItemPosition);
                touchpadSensitivity = (sensitivity.Progress + 50) / 100f;
                showTrafficInBytes = trafficUnits.SelectedItemPosition == 1;
                using var prefs = GetSharedPreferences("relaxdesk_input_v1", global::Android.Content.FileCreationMode.Private);
                using var editor = prefs!.Edit();
                editor!.PutFloat("sensitivity", touchpadSensitivity);
                editor.PutBoolean("traffic_rate_bytes", showTrafficInBytes);
                editor.Apply();
                UpdateVideoSurfaceLayout();
            })!.Show();
    }

    Spinner CreateSettingsSpinner(global::Android.Content.Context dialogContext, string[] items)
    {
        var palette = AndroidTheme.GetPalette(dialogContext);
        var spinner = new Spinner(dialogContext);
        spinner.Adapter = new ArrayAdapter<string>(dialogContext,
            global::Android.Resource.Layout.SimpleSpinnerDropDownItem, items);
        spinner.SetPopupBackgroundDrawable(AndroidTheme.MakeRounded(
            palette.CardBackground, Dp(8), palette.CardStroke, Dp(1)));
        return spinner;
    }

    void ShowVideoSettings()
    {
        if (originalPicture)
        {
            AndroidTheme.CreateDialogBuilder(this)
                .SetTitle(AndroidStrings.Get("video_original_picture"))!
                .SetMessage(AndroidStrings.Get("video_original_picture_hint"))!
                .SetPositiveButton(AndroidStrings.Get("cancel"), (_, _) => { })!
                .Show();
            return;
        }
        var builder = AndroidTheme.CreateDialogBuilder(this);
        var dialogCtx = builder.Context!;
        var p = AndroidTheme.GetPalette(this);

        var layout = new LinearLayout(dialogCtx) { Orientation = Orientation.Vertical };
        layout.SetPadding(Dp(20), Dp(10), Dp(20), Dp(10));

        var currentText = new TextView(dialogCtx) { Text = AndroidStrings.Get("video_current") + " " + session?.VideoSettingsStatus };
        currentText.SetTextColor(p.SecondaryText);
        currentText.SetPadding(0, 0, 0, Dp(8));
        layout.AddView(currentText);

        var fpsLabel = new TextView(dialogCtx) { Text = AndroidStrings.Get("video_fps") };
        fpsLabel.SetTextColor(p.PrimaryText);
        layout.AddView(fpsLabel);

        int[] rates = [5, 10, 15, 24, 30, 45, 60, 90, 120, 144];
        var fps = CreateSettingsSpinner(dialogCtx, rates.Select(value => $"{value} FPS").ToArray());
        fps.SetSelection(Math.Max(0, Array.IndexOf(rates, videoPreferences.FramesPerSecond)));
        layout.AddView(fps);

        var bitrateLabel = new TextView(dialogCtx) { Text = AndroidStrings.Get("video_bitrate") };
        bitrateLabel.SetTextColor(p.PrimaryText);
        bitrateLabel.SetPadding(0, Dp(8), 0, 0);
        layout.AddView(bitrateLabel);

        int[] bitrates = [100_000, 250_000, 500_000, 1_000_000, 2_000_000, 4_000_000, 6_000_000, 8_000_000, 12_000_000, 16_000_000, 20_000_000, 30_000_000, 50_000_000, 100_000_000];
        var bitrate = CreateSettingsSpinner(dialogCtx,
            bitrates.Select(value => $"{value / 1_000_000d:0.##} Mbps").ToArray());
        bitrate.SetSelection(Math.Max(0, Array.IndexOf(bitrates, videoPreferences.Bitrate)));
        layout.AddView(bitrate);

        int?[] heights = [null, 2160, 1440, 1080, 720];
        Spinner? resolution = null;
        if (session?.SupportsVideoScaling == true)
        {
            var resolutionLabel = new TextView(dialogCtx) { Text = AndroidStrings.Get("video_resolution") };
            resolutionLabel.SetTextColor(p.PrimaryText);
            resolutionLabel.SetPadding(0, Dp(8), 0, 0);
            layout.AddView(resolutionLabel);
            resolution = CreateSettingsSpinner(dialogCtx, heights.Select(height => height switch
            {
                null => AndroidStrings.Get("video_resolution_original"),
                2160 => "4K",
                _ => $"{height}p"
            }).ToArray());
            resolution.SetSelection(Array.IndexOf(heights, videoPreferences.MaximumHeight));
            resolution.Enabled = !videoPreferences.Automatic;
            layout.AddView(resolution);
        }
        var automatic = new CheckBox(dialogCtx) { Text = AndroidStrings.Get("video_auto"), Checked = videoPreferences.Automatic };
        if (resolution is { } resolutionPicker)
            automatic.CheckedChange += (_, _) => resolutionPicker.Enabled = !automatic.Checked;
        automatic.SetTextColor(p.PrimaryText);
        automatic.ButtonTintList = ColorStateList.ValueOf(p.AccentBg);
        layout.AddView(automatic);

        var tipText = new TextView(dialogCtx) { Text = AndroidStrings.Get("video_tip"), TextSize = 12f };
        tipText.SetTextColor(p.SecondaryText);
        tipText.SetPadding(0, Dp(6), 0, 0);
        layout.AddView(tipText);

        var scroll = new ScrollView(dialogCtx);
        scroll.AddView(layout);

        builder.SetTitle(AndroidStrings.Get("video_settings"))!
            .SetView(scroll)!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .SetPositiveButton(AndroidStrings.Get("video_apply"), (_, _) =>
            {
                int? maximumHeight = resolution is null ? videoPreferences.MaximumHeight : heights[resolution.SelectedItemPosition];
                videoPreferences = new(rates[fps.SelectedItemPosition], bitrates[bitrate.SelectedItemPosition], automatic.Checked, maximumHeight);
                using var prefs = GetSharedPreferences("relaxdesk_video_v1", global::Android.Content.FileCreationMode.Private);
                using var editor = prefs!.Edit();
                editor!.PutInt("fps", videoPreferences.FramesPerSecond);
                editor.PutInt("bitrate", videoPreferences.Bitrate);
                editor.PutBoolean("automatic", videoPreferences.Automatic);
                editor.PutInt("maximum_height", videoPreferences.MaximumHeight ?? 0);
                editor.Apply();
                session?.ConfigureVideo(videoPreferences);
            })!.Show();
    }

    void ScheduleHudTick(RemoteDesktopSession activeSession, bool sampleTraffic)
    {
        uiHandler?.PostDelayed(() =>
        {
            if (!ReferenceEquals(session, activeSession) || IsFinishing || IsDestroyed) return;
            if (showHud && foreground)
            {
                if (sampleTraffic)
                {
                    int uid = global::Android.OS.Process.MyUid();
                    var rates = trafficRate.Sample(TrafficStats.GetUidRxBytes(uid), TrafficStats.GetUidTxBytes(uid),
                        SystemClock.ElapsedRealtime());
                    trafficHudLine = rates is { } rate
                        ? $"\n↑ {NetworkTrafficRate.Format(rate.UploadKbps, showTrafficInBytes)}  ↓ {NetworkTrafficRate.Format(rate.DownloadKbps, showTrafficInBytes)}"
                        : "";
                }
                string audioPath = activeSession.AudioPathStatus is { } activeAudio ? "\n" + activeAudio : "";
                hudText.Text = activeSession.VideoSettingsStatus + "\n" + activeSession.SessionPathStatus + audioPath + "\n" + activeSession.Telemetry.FormatHud() +
                    $"\n{AndroidStrings.Get("pointer_hud")} {viewport.CursorNormalizedX},{viewport.CursorNormalizedY}" + trafficHudLine;
            }
            ScheduleHudTick(activeSession, !sampleTraffic);
        }, 500);
    }

    void ResetTrafficHud()
    {
        trafficRate.Reset();
        trafficHudLine = "";
    }

    void UpdateVideoSurfaceLayout()
    {
        if (!viewport.TryGetFittedRect(out float left, out float top, out float width, out float height))
            return;
        var lp = new FrameLayout.LayoutParams(Math.Max(1, (int)Math.Round(width)), Math.Max(1, (int)Math.Round(height)));
        lp.LeftMargin = (int)Math.Round(left);
        lp.TopMargin = (int)Math.Round(top);
        videoSurface.LayoutParameters = lp;
        if (viewport.TryNormalizedToView(viewport.CursorNormalizedX, viewport.CursorNormalizedY, out float x, out float y))
            cursorView.UpdateLocalPosition(x, y);
    }

    void OnStageTouch(object? sender, View.TouchEventArgs e)
    {
        var ev = e.Event;
        if (ev is null || session is null) return;
        e.Handled = true;
        if (!session.CanSendInput || session.InputSuspended) return;

        if (ev.ActionMasked == MotionEventActions.Cancel)
        {
            ResetTouchInput();
            return;
        }
        int pointers = ev.PointerCount;
        var action = ev.ActionMasked;

        if (pointers >= 2)
        {
            bool firstPair = !gesture.MultiplePointers && action == MotionEventActions.PointerDown;
            if (gesture.EnterMultiplePointers())
                session.SendInput(new CoreRemoteInput("button", Button: 1, Up: true));
            if (pointers > 2)
            {
                gesture.CancelPair();
                return;
            }

            var first = (X: ev.GetX(0), Y: ev.GetY(0));
            var second = (X: ev.GetX(1), Y: ev.GetY(1));
            if (action == MotionEventActions.PointerUp)
            {
                if (gesture.EndPair(ev.GetPointerId(ev.ActionIndex) == secondPointerId,
                    ev.EventTime, first, second, touchSlop))
                    SendTouchClick(2);
                return;
            }

            float dx = first.X - second.X;
            float dy = first.Y - second.Y;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            float midX = (first.X + second.X) * 0.5f;
            float midY = (first.Y + second.Y) * 0.5f;

            if (firstPair)
            {
                secondPointerId = ev.GetPointerId(ev.ActionIndex);
                var anchor = ev.ActionIndex == 0 ? second : first;
                bool eligible = touchpadMode && !movedSinceDown && touchDownTimeMs is long start &&
                    ev.EventTime - start >= TouchGestureState.LongPressMilliseconds &&
                    !TouchGestureState.Moved((touchDownX, touchDownY), anchor, touchSlop);
                gesture.BeginPair(eligible, ev.EventTime, first, second);
                prevPinchDist = Math.Max(1f, dist);
                lastTouchX = midX;
                lastTouchY = midY;
            }
            else if (action == MotionEventActions.Move && gesture.MovePair(first, second, touchSlop))
            {
                float scale = dist / Math.Max(1f, prevPinchDist);
                viewport.ApplyScaleAndPan(scale, midX, midY, midX - lastTouchX, midY - lastTouchY);
                prevPinchDist = Math.Max(1f, dist);
                lastTouchX = midX;
                lastTouchY = midY;
                UpdateVideoSurfaceLayout();
                ShowZoomHint();
            }
            return;
        }

        if (gesture.MultiplePointers)
        {
            if (action == MotionEventActions.Up)
            {
                gesture.Reset();
                touchDownTimeMs = null;
            }
            return;
        }

        float x = ev.GetX();
        float y = ev.GetY();

        switch (action)
        {
            case MotionEventActions.Down:
                touchDownTimeMs = ev.EventTime;
                touchDownX = lastTouchX = x;
                touchDownY = lastTouchY = y;
                movedSinceDown = false;
                if (!touchpadMode && viewport.TryViewToNormalized(x, y, true, out int nx, out int ny))
                {
                    cursorView.UpdateLocalPosition(x, y);
                    session.SendInput(new CoreRemoteInput("move", X: nx, Y: ny));
                    gesture.BeginDirect();
                    session.SendInput(new CoreRemoteInput("button", Button: 1, Up: false));
                }
                break;

            case MotionEventActions.Move:
                float mdx = x - lastTouchX;
                float mdy = y - lastTouchY;
                if (!movedSinceDown && TouchGestureState.Moved((touchDownX, touchDownY), (x, y), touchSlop))
                    movedSinceDown = true;
                lastTouchX = x;
                lastTouchY = y;

                if (touchpadMode)
                {
                    if (viewport.TryApplyRelativeDelta(mdx, mdy, touchpadSensitivity, out int rx, out int ry))
                    {
                        if (viewport.TryNormalizedToView(rx, ry, out float vx, out float vy))
                            cursorView.UpdateLocalPosition(vx, vy);
                        session.SendInput(new CoreRemoteInput("move", X: rx, Y: ry));
                    }
                }
                else if (viewport.TryViewToNormalized(x, y, true, out int tx, out int ty))
                {
                    cursorView.UpdateLocalPosition(x, y);
                    session.SendInput(new CoreRemoteInput("move", X: tx, Y: ty));
                }
                break;

            case MotionEventActions.Up:
                if (touchpadMode)
                {
                    if (touchDownTimeMs is long downTime && !movedSinceDown)
                        SendTouchClick(ev.EventTime - downTime >= TouchGestureState.LongPressMilliseconds ? 2 : 1);
                }
                else if (gesture.ReleaseDirect())
                {
                    session.SendInput(new CoreRemoteInput("button", Button: 1, Up: true));
                }
                movedSinceDown = false;
                touchDownTimeMs = null;
                break;

        }
    }

    void SendTouchClick(int button)
    {
        session?.SendInput(new CoreRemoteInput("button", Button: button, Up: false));
        session?.SendInput(new CoreRemoteInput("button", Button: button, Up: true));
    }

    void OnStageGenericMotion(object? sender, View.GenericMotionEventArgs e)
    {
        var ev = e.Event;
        if (ev is null || session is null) return;

        if (!session.CanSendInput || session.InputSuspended) return;
        if (ev.Action == MotionEventActions.HoverMove)
        {
            if (viewport.TryViewToNormalized(ev.GetX(), ev.GetY(), false, out int nx, out int ny))
            {
                cursorView.UpdateLocalPosition(ev.GetX(), ev.GetY());
                session.SendInput(new CoreRemoteInput("move", X: nx, Y: ny));
                e.Handled = true;
            }
        }
        else if (ev.Action == MotionEventActions.Scroll)
        {
            int wheelY = (int)Math.Round(ev.GetAxisValue(Axis.Vscroll) * 120f);
            int wheelX = (int)Math.Round(ev.GetAxisValue(Axis.Hscroll) * 120f);
            if (wheelX != 0 || wheelY != 0)
            {
                session.SendInput(new CoreRemoteInput("wheel", WheelX: wheelX, WheelY: wheelY));
                e.Handled = true;
            }
        }
    }

    public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        if (session is not null && AndroidKeyMapper.TryMap(keyCode, out int vk, out int scan, out bool ext))
        {
            session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: false, Repeat: (e?.RepeatCount ?? 0) > 0));
            return true;
        }
        return base.OnKeyDown(keyCode, e);
    }

    public override bool OnKeyUp(Keycode keyCode, KeyEvent? e)
    {
        if (session is not null && AndroidKeyMapper.TryMap(keyCode, out int vk, out int scan, out bool ext))
        {
            session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: true));
            return true;
        }
        return base.OnKeyUp(keyCode, e);
    }

    void ShowTextInputDialog()
    {
        if (session is not { CanSendInput: true, InputSuspended: false } target) return;
        var builder = AndroidTheme.CreateDialogBuilder(this);
        var dialogCtx = builder.Context!;
        var p = AndroidTheme.GetPalette(this);

        var container = new LinearLayout(dialogCtx) { Orientation = Orientation.Vertical };
        container.SetPadding(Dp(20), Dp(12), Dp(20), Dp(4));

        var input = new EditText(dialogCtx) { Hint = AndroidStrings.Get("text_hint") };
        input.SetTextColor(p.PrimaryText);
        input.SetHintTextColor(p.HintText);
        input.BackgroundTintList = ColorStateList.ValueOf(p.CardStroke);
        container.AddView(input);

        builder
            .SetTitle(AndroidStrings.Get("send_text"))!
            .SetView(container)!
            .SetPositiveButton(AndroidStrings.Get("send"), (_, _) =>
            {
                string text = input.Text ?? "";
                if (ReferenceEquals(target, session) && InputProtocol.TextValid(text))
                    target.SendInput(new CoreRemoteInput("text", Text: text));
            })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    Button MakeKeyButton(string title, Color bg, Color fg, Action onClick)
    {
        var btn = new Button(this) { Text = title, TextSize = 12f };
        btn.SetTextColor(fg);
        btn.SetAllCaps(false);
        btn.SetPadding(Dp(12), Dp(6), Dp(12), Dp(6));
        btn.SetMinWidth(Dp(40));
        btn.SetMinHeight(Dp(34));
        btn.Background = AndroidTheme.MakeInteractive(bg, Dp(6), Color.ParseColor("#2EFFFFFF"));
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        lp.LeftMargin = Dp(4);
        lp.RightMargin = Dp(4);
        btn.LayoutParameters = lp;
        btn.Click += (_, _) => onClick();
        extraKeyButtons.Add(btn);
        return btn;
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
        session?.AttachSurface(activeSurface);
        if (session is { HasPresentedFrame: true } resumed) resumed.NotifyNetworkChanged();
        EnterImmersiveMode();
        StartPendingAutoConnect();
    }

    protected override void OnStop()
    {
        foreground = false;
        ClearFrozenVideo();
        ResetTrafficHud();
        passInput.Text = "";
        ResetTouchInput();
        session?.AttachSurface(null);
        base.OnStop();
    }

    protected override void OnDestroy() { StopSession(); base.OnDestroy(); }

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
