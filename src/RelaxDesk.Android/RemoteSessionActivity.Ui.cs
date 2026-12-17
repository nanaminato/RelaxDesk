using Android.Content.Res;
using Android.Graphics;
using Android.Net;
using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Mobile.Media;
using CoreRemoteInput = RelaxDesk.Core.Input.RemoteInput;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    static readonly int[] VideoFrameRates = [5, 10, 15, 24, 30, 45, 60, 90, 120, 144];
    static readonly int[] VideoBitrates = [100_000, 250_000, 500_000, 1_000_000, 2_000_000, 4_000_000, 6_000_000, 8_000_000, 12_000_000, 16_000_000, 20_000_000, 30_000_000, 50_000_000, 100_000_000];
    static readonly int?[] VideoMaximumHeights = [null, 2160, 1440, 1080, 720];
    static readonly string[] DisplayModeKeys = ["display_fit", "display_fill", "display_pixels"];
    static readonly string[] TrafficUnitLabels = ["kb/s · Mb/s", "KB/s · MB/s"];

    void WireControlHandlers()
    {
        stage.LayoutChange += (_, _) =>
        {
            viewport.SetViewSize(stage.Width, stage.Height);
            UpdateVideoSurfaceLayout();
        };
        stage.Touch += OnStageTouch;
        stage.GenericMotion += OnStageGenericMotion;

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
        collapseBtn.Touch += OnPillCollapseTouch;
        videoBtn.Click += (_, _) => ShowVideoSettings();
        audioToggleBtn.Click += (_, _) =>
        {
            audioMuted = !audioMuted;
            audioToggleBtn.Text = audioMuted ? "🔇" : "🔊";
            session?.SetAudioMuted(audioMuted);
        };
        displayBtn.Click += (_, _) => ShowDisplaySettings();
        modeBtn.Click += (_, _) =>
        {
            ResetTouchInput();
            touchpadMode = !touchpadMode;
            modeBtn.Text = AndroidStrings.Get(touchpadMode ? "mode_touchpad" : "mode_direct");
            Toast.MakeText(this, AndroidStrings.Get(touchpadMode ? "gesture_hint_touchpad" : "gesture_hint_direct"),
                ToastLength.Long)?.Show();
        };
        keyboardBtn.Click += (_, _) => ShowTextInputDialog();
        moreBtn.Click += (_, _) => ShowSessionMenu();
        keysToggleBtn.Click += (_, _) =>
        {
            extraKeysBar.Visibility = extraKeysBar.Visibility == ViewStates.Visible ? ViewStates.Gone : ViewStates.Visible;
            ApplyResponsiveLayout();
        };
        resetZoomBtn.Click += (_, _) =>
        {
            viewport.ResetTransform();
            UpdateVideoSurfaceLayout();
        };
        hudToggleBtn.LongClick += (_, args) =>
        {
            args.Handled = true;
            if (session is { } active) ShowLatencyDetails(active);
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
    }

    void OnPillCollapseTouch(object? sender, View.TouchEventArgs e)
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
    }

    void ApplyLocalization()
    {
        connectHostLabel.Text = AndroidStrings.Get("hint_host");
        connectPortLabel.Text = AndroidStrings.Get("hint_port");
        connectUserLabel.Text = AndroidStrings.Get("hint_user");
        connectPassLabel.Text = AndroidStrings.Get("hint_password");
        hostInput.Hint = portInput.Hint = userInput.Hint = passInput.Hint = "";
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
        keyboardBtn.Text = AndroidStrings.Get("keyboard_input");
        moreBtn.ContentDescription = AndroidStrings.Get("Directory.MoreActions");
        sendTextBtn.Text = AndroidStrings.Get("send_text");
        statusText.Text = AndroidStrings.Get("connect_prompt");
        quickInputEdit.Hint = AndroidStrings.Get("quick_input_hint");
        quickInputSend.Text = AndroidStrings.Get("send");
        quickInputClose.ContentDescription = AndroidStrings.Get("quick_input_close");
    }

    void ApplyTheme()
    {
        var p = AndroidTheme.GetPalette(this);
        AndroidTheme.ApplyWindowChrome(this, immersiveDark: connectOverlay.Visibility != ViewStates.Visible);

        UpdateReconnectScrim();
        connectCard.Background = AndroidTheme.MakeRounded(p.CardBackground, Dp(12), p.CardStroke, Dp(1));
        connectCard.Elevation = p.IsLight ? Dp(4) : 0f;
        statusText.SetTextColor(p.PrimaryText);
        connectName.SetTextColor(p.PrimaryText);
        connectRoute.SetTextColor(p.AccentSubtleText);
        connectRoute.Background = AndroidTheme.MakeRounded(p.AccentSubtleBg, Dp(999));
        connectRoute.SetPadding(Dp(10), Dp(4), Dp(10), Dp(4));
        connectIcon.Background = AndroidTheme.MakeRounded(p.AccentSubtleBg, Dp(12));
        connectIcon.ImageTintList = ColorStateList.ValueOf(p.AccentSubtleText);
        foreach (var label in new[] { connectHostLabel, connectPortLabel, connectUserLabel, connectPassLabel })
            label.SetTextColor(p.SecondaryText);
        connectProgress.IndeterminateTintList = ColorStateList.ValueOf(p.AccentBg);

        void StyleEditText(EditText edit) => AndroidTheme.StyleField(edit, p);
        StyleEditText(hostInput);
        StyleEditText(portInput);
        StyleEditText(userInput);
        StyleEditText(passInput);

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

        void StyleSessionButton(Button btn)
        {
            btn.SetTextColor(p.SessionButtonText);
            btn.Background = AndroidTheme.MakeInteractive(p.SessionButtonBg, Dp(6), sessionRipple);
        }
        StyleSessionButton(videoBtn);
        StyleSessionButton(modeBtn);
        StyleSessionButton(keysToggleBtn);
        StyleSessionButton(displayBtn);
        StyleSessionButton(resetZoomBtn);
        StyleSessionButton(audioToggleBtn);
        StyleSessionButton(hudToggleBtn);
        StyleSessionButton(keyboardBtn);
        moreBtn.ImageTintList = ColorStateList.ValueOf(p.SessionButtonText);
        moreBtn.Background = AndroidTheme.MakeInteractive(p.SessionButtonBg, Dp(6), sessionRipple);
        quickInputBar.Background = AndroidTheme.MakeRounded(p.SessionPillBg, Dp(12), p.SessionPillStroke, Dp(1));
        quickInputBar.Elevation = Dp(6);
        AndroidTheme.StyleField(quickInputEdit, p);
        quickInputSend.SetTextColor(p.AccentText);
        quickInputSend.Background = AndroidTheme.MakeInteractive(p.AccentBg, Dp(8), Color.ParseColor("#33FFFFFF"));
        quickInputClose.ImageTintList = ColorStateList.ValueOf(p.SecondaryText);
        quickInputClose.Background = AndroidTheme.MakeInteractive(Color.Transparent, Dp(20), p.RippleColor);

        disconnectBtn.SetTextColor(p.DangerText);
        disconnectBtn.Background = AndroidTheme.MakeInteractive(p.DangerBg, Dp(6), sessionRipple);

        hudText.SetTextColor(p.HudText);
        hudText.Background = AndroidTheme.MakeRounded(p.HudBg, Dp(8), p.SessionPillStroke, Dp(1));
        zoomText.SetTextColor(p.PrimaryText);
        zoomText.Background = AndroidTheme.MakeRounded(p.SessionPillBg, Dp(12), p.SessionPillStroke, Dp(1));

        extraKeysBar.Background = AndroidTheme.MakeRounded(p.ExtraKeysBarBg, Dp(12), p.SessionPillStroke, Dp(1));
        extraKeysBar.Elevation = Dp(4);
        var activeRipple = Color.ParseColor("#2EFFFFFF");
        foreach (var btn in extraKeyButtons)
        {
            bool active = (ReferenceEquals(btn, ctrlBtn) && stickyCtrl)
                || (ReferenceEquals(btn, altBtn) && stickyAlt)
                || (ReferenceEquals(btn, shiftBtn) && stickyShift)
                || (ReferenceEquals(btn, winBtn) && stickyWin)
                || ReferenceEquals(btn, sendTextBtn);
            btn.SetTextColor(active ? p.AccentText : p.KeyText);
            btn.Background = AndroidTheme.MakeInteractive(active ? p.AccentBg : p.KeyBg, Dp(6),
                active ? activeRipple : sessionRipple);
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

        int bottomInset = Math.Max(insetBottom, keyboardInset);
        int quickBottom = Dp(8) + bottomInset;
        if (quickInputBar.LayoutParameters is FrameLayout.LayoutParams quickLp)
        {
            int available = Math.Max(1, safeWidth - Dp(16));
            quickLp.Width = Math.Min(available, Dp(720));
            quickLp.LeftMargin = Dp(8) + insetLeft;
            quickLp.RightMargin = Dp(8) + insetRight;
            quickLp.BottomMargin = quickBottom;
            quickLp.Gravity = GravityFlags.Bottom | GravityFlags.CenterHorizontal;
            quickInputBar.LayoutParameters = quickLp;
        }
        if (extraKeysBar.LayoutParameters is FrameLayout.LayoutParams keysLp)
        {
            if (quickInputBar.Visibility == ViewStates.Visible)
            {
                // Keyboard mode mirrors Windows App: shortcut keys sit above
                // the text input bar, which in turn sits above the IME.
                keysLp.Width = Math.Min(Math.Max(1, safeWidth - Dp(16)), Dp(720));
                keysLp.LeftMargin = Dp(8) + insetLeft;
                keysLp.RightMargin = Dp(8) + insetRight;
                keysLp.BottomMargin = quickBottom + Dp(56) + Dp(6);
                keysLp.Gravity = GravityFlags.Bottom | GravityFlags.CenterHorizontal;
                extraKeysBar.SetPadding(0, 0, 0, 0);
            }
            else
            {
                keysLp.Width = ViewGroup.LayoutParams.MatchParent;
                keysLp.LeftMargin = 0;
                keysLp.RightMargin = 0;
                keysLp.BottomMargin = 0;
                keysLp.Gravity = GravityFlags.Bottom;
                extraKeysBar.SetPadding(insetLeft, 0, insetRight, insetBottom);
            }
            extraKeysBar.LayoutParameters = keysLp;
        }
    }

    void BuildQuickInputBar()
    {
        var p = AndroidTheme.GetPalette(this);
        quickInputBar = new LinearLayout(this) { Orientation = Orientation.Horizontal, Visibility = ViewStates.Gone };
        quickInputBar.SetGravity(GravityFlags.CenterVertical);
        quickInputBar.SetPadding(Dp(10), Dp(6), Dp(6), Dp(6));
        quickInputEdit = new EditText(this)
        {
            SaveEnabled = false,
            ImportantForAutofill = ImportantForAutofill.No
        };
        quickInputEdit.SetSingleLine(true);
        quickInputEdit.ImeOptions = ImeAction.Send;
        quickInputEdit.InputType = global::Android.Text.InputTypes.ClassText;
        quickInputEdit.SetFilters([new global::Android.Text.InputFilterLengthFilter(InputProtocol.MaximumTextUnits)]);
        quickInputEdit.EditorAction += (_, e) =>
        {
            if (e.ActionId is ImeAction.Send or ImeAction.Done or ImeAction.Go)
            {
                e.Handled = true;
                SendQuickInput();
            }
        };
        quickInputBar.AddView(quickInputEdit, new LinearLayout.LayoutParams(0, Dp(44), 1f));
        quickInputSend = FluentUi.Button(this, p, AndroidStrings.Get("send"), primary: true, heightDp: 40, textSp: 13.5f);
        quickInputSend.Click += (_, _) => SendQuickInput();
        quickInputBar.AddView(quickInputSend, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(40))
        {
            LeftMargin = Dp(6)
        });
        quickInputClose = FluentUi.IconButton(this, p, Resource.Drawable.ic_fluent_dismiss_24,
            AndroidStrings.Get("quick_input_close"), p.SecondaryText, 40);
        quickInputClose.Click += (_, _) => HideQuickInput();
        quickInputBar.AddView(quickInputClose, new LinearLayout.LayoutParams(Dp(40), Dp(40)) { LeftMargin = Dp(2) });
        var frame = (FrameLayout)sessionRoot;
        var lp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Bottom | GravityFlags.CenterHorizontal,
            BottomMargin = Dp(8),
            LeftMargin = Dp(8),
            RightMargin = Dp(8)
        };
        int overlayIndex = frame.IndexOfChild(connectOverlay);
        if (overlayIndex < 0) frame.AddView(quickInputBar, lp);
        else frame.AddView(quickInputBar, overlayIndex, lp);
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

    void ShowConnectionProgress(bool connecting)
    {
        connectionFields.Visibility = connectBtn.Visibility = connecting ? ViewStates.Gone : ViewStates.Visible;
        connectProgress.Visibility = connecting ? ViewStates.Visible : ViewStates.Gone;
        if (connecting) statusText.Text = AndroidStrings.Get("status_connecting_tls");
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
        var modes = CreateSettingsSpinner(dialogCtx, DisplayModeKeys.Select(AndroidStrings.Get).ToArray());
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
        var trafficUnits = CreateSettingsSpinner(dialogCtx, TrafficUnitLabels);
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

        var fps = CreateSettingsSpinner(dialogCtx, VideoFrameRates.Select(value => $"{value} FPS").ToArray());
        fps.SetSelection(Math.Max(0, Array.IndexOf(VideoFrameRates, videoPreferences.FramesPerSecond)));
        layout.AddView(fps);

        var bitrateLabel = new TextView(dialogCtx) { Text = AndroidStrings.Get("video_bitrate") };
        bitrateLabel.SetTextColor(p.PrimaryText);
        bitrateLabel.SetPadding(0, Dp(8), 0, 0);
        layout.AddView(bitrateLabel);

        var bitrate = CreateSettingsSpinner(dialogCtx,
            VideoBitrates.Select(value => $"{value / 1_000_000d:0.##} Mbps").ToArray());
        bitrate.SetSelection(Math.Max(0, Array.IndexOf(VideoBitrates, videoPreferences.Bitrate)));
        layout.AddView(bitrate);

        Spinner? resolution = null;
        if (session?.SupportsVideoScaling == true)
        {
            var resolutionLabel = new TextView(dialogCtx) { Text = AndroidStrings.Get("video_resolution") };
            resolutionLabel.SetTextColor(p.PrimaryText);
            resolutionLabel.SetPadding(0, Dp(8), 0, 0);
            layout.AddView(resolutionLabel);
            resolution = CreateSettingsSpinner(dialogCtx, VideoMaximumHeights.Select(height => height switch
            {
                null => AndroidStrings.Get("video_resolution_original"),
                2160 => "4K",
                _ => $"{height}p"
            }).ToArray());
            resolution.SetSelection(Array.IndexOf(VideoMaximumHeights, videoPreferences.MaximumHeight));
            resolution.Enabled = !(videoPreferences.Automatic && videoPreferences.AllowResolutionReduction);
            layout.AddView(resolution);
        }
        var automatic = new CheckBox(dialogCtx) { Text = AndroidStrings.Get("video_auto"), Checked = videoPreferences.Automatic };
        automatic.SetTextColor(p.PrimaryText);
        automatic.ButtonTintList = ColorStateList.ValueOf(p.AccentBg);
        layout.AddView(automatic);

        CheckBox? autoResolution = null;
        if (session?.SupportsVideoScaling == true)
        {
            autoResolution = new CheckBox(dialogCtx)
            {
                Text = AndroidStrings.Get("video_auto_resolution"),
                Checked = videoPreferences.AllowResolutionReduction,
                Enabled = videoPreferences.Automatic
            };
            autoResolution.SetTextColor(p.PrimaryText);
            autoResolution.ButtonTintList = ColorStateList.ValueOf(p.AccentBg);
            layout.AddView(autoResolution);
        }
        void UpdateResolutionControls()
        {
            if (autoResolution is { } resCheck) resCheck.Enabled = automatic.Checked;
            if (resolution is { } resolutionPicker)
                resolutionPicker.Enabled = !(automatic.Checked && autoResolution?.Checked == true);
        }
        automatic.CheckedChange += (_, _) => UpdateResolutionControls();
        if (autoResolution is { } resolutionToggle)
            resolutionToggle.CheckedChange += (_, _) => UpdateResolutionControls();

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
                int? maximumHeight = resolution is null ? videoPreferences.MaximumHeight : VideoMaximumHeights[resolution.SelectedItemPosition];
                bool allowResolutionReduction = autoResolution?.Checked ?? videoPreferences.AllowResolutionReduction;
                videoPreferences = new(VideoFrameRates[fps.SelectedItemPosition], VideoBitrates[bitrate.SelectedItemPosition],
                    automatic.Checked, maximumHeight, allowResolutionReduction);
                using var prefs = GetSharedPreferences("relaxdesk_video_v1", global::Android.Content.FileCreationMode.Private);
                using var editor = prefs!.Edit();
                editor!.PutInt("fps", videoPreferences.FramesPerSecond);
                editor.PutInt("bitrate", videoPreferences.Bitrate);
                editor.PutBoolean("automatic", videoPreferences.Automatic);
                editor.PutInt("maximum_height", videoPreferences.MaximumHeight ?? 0);
                editor.PutBoolean("allow_resolution_reduction", videoPreferences.AllowResolutionReduction);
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
                hudText.Text = activeSession.VideoSettingsStatus + "\n" + activeSession.SessionPathStatus + audioPath + "\n" + activeSession.Telemetry.FormatHud() + "\n" + activeSession.Latency.Hud(AndroidStrings.Get) +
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
        int w = Math.Max(1, (int)Math.Round(width));
        int h = Math.Max(1, (int)Math.Round(height));
        int l = (int)Math.Round(left);
        int t = (int)Math.Round(top);
        var lp = videoSurface.LayoutParameters as FrameLayout.LayoutParams ?? new FrameLayout.LayoutParams(w, h);
        if (lp.Width != w || lp.Height != h || lp.LeftMargin != l || lp.TopMargin != t || videoSurface.LayoutParameters != lp)
        {
            lp.Width = w;
            lp.Height = h;
            lp.LeftMargin = l;
            lp.TopMargin = t;
            videoSurface.LayoutParameters = lp;
        }
        if (viewport.TryNormalizedToView(viewport.CursorNormalizedX, viewport.CursorNormalizedY, out float x, out float y))
            cursorView.UpdateLocalPosition(x, y);
    }

    void ShowTextInputDialog()
    {
        ShowQuickInput();
    }

    void ShowQuickInput()
    {
        if (session is not { CanSendInput: true, InputSuspended: false }) return;
        bool wasVisible = quickInputBar.Visibility == ViewStates.Visible;
        if (!wasVisible) keysBarWasVisibleBeforeKeyboard = extraKeysBar.Visibility == ViewStates.Visible;
        quickInputBar.Visibility = ViewStates.Visible;
        extraKeysBar.Visibility = ViewStates.Visible;
        ApplyResponsiveLayout();
        quickInputEdit.RequestFocus();
        quickInputEdit.Post(() =>
        {
            if (quickInputBar.Visibility != ViewStates.Visible) return;
            (GetSystemService(InputMethodService) as InputMethodManager)?
                .ShowSoftInput(quickInputEdit, ShowFlags.Implicit);
        });
    }

    void HideQuickInput()
    {
        if (quickInputBar is null) return;
        bool wasVisible = quickInputBar.Visibility == ViewStates.Visible;
        if (quickInputEdit is not null)
            (GetSystemService(InputMethodService) as InputMethodManager)?
                .HideSoftInputFromWindow(quickInputEdit.WindowToken, HideSoftInputFlags.None);
        quickInputBar.Visibility = ViewStates.Gone;
        quickInputEdit?.ClearFocus();
        if (wasVisible && !keysBarWasVisibleBeforeKeyboard) extraKeysBar.Visibility = ViewStates.Gone;
        keysBarWasVisibleBeforeKeyboard = false;
        ApplyResponsiveLayout();
    }

    void SendQuickInput()
    {
        if (session is not { CanSendInput: true, InputSuspended: false } target) return;
        string text = quickInputEdit.Text ?? "";
        if (text.Length == 0) return;
        if (!InputProtocol.TextValid(text))
        {
            Toast.MakeText(this, AndroidStrings.Get("quick_input_too_long"), ToastLength.Short)?.Show();
            return;
        }
        target.SendInput(new CoreRemoteInput("text", Text: text));
        quickInputEdit.Text = "";
        quickInputEdit.RequestFocus();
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
}
