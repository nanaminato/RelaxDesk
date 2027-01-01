using Android.Content.Res;
using Android.Graphics;
using Android.Net;
using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Mobile.Media;
using CoreRemoteInput = RelaxDesk.Core.Input.RemoteInput;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    LinearLayout? refreshBanner;
    NetworkRefresh? displayedRefresh;

    void UpdateRefreshBanner(RemoteDesktopSession active)
    {
        var offer = foreground ? active.RefreshSuggestion : null;
        if (offer == displayedRefresh) return;
        RemoveRefreshBanner();
        if (offer is not { } choice) return;
        displayedRefresh = choice;
        var banner = refreshBanner = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal
        };
        banner.SetGravity(GravityFlags.CenterVertical);
        banner.SetPadding(Dp(12), Dp(4), Dp(6), Dp(4));
        banner.SetBackgroundColor(Color.Argb(242, 30, 36, 48));
        var label = new TextView(this)
        {
            Text = AndroidStrings.Get(choice == NetworkRefresh.Weak ? "video_refresh_weak" : "video_refresh_stable"),
            TextSize = 14
        };
        label.SetTextColor(Color.White);
        banner.AddView(label, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        var apply = new Button(this) { Text = AndroidStrings.Get("video_refresh_apply") };
        var close = new Button(this) { Text = "×", ContentDescription = AndroidStrings.Get("video_refresh_dismiss") };
        apply.Click += (_, _) =>
        {
            if (ReferenceEquals(active, session)) active.ApplyRefresh(choice);
            RemoveRefreshBanner();
        };
        close.Click += (_, _) =>
        {
            if (ReferenceEquals(active, session)) active.DismissRefresh();
            RemoveRefreshBanner();
        };
        banner.AddView(apply);
        banner.AddView(close, Dp(48), Dp(48));
        var layout = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Bottom, BottomMargin = Dp(48) + insetBottom,
            LeftMargin = Dp(12) + insetLeft, RightMargin = Dp(12) + insetRight
        };
        ((FrameLayout)sessionRoot).AddView(banner, layout);
    }

    void RemoveRefreshBanner()
    {
        if (refreshBanner?.Parent is ViewGroup parent) parent.RemoveView(refreshBanner);
        refreshBanner = null;
        displayedRefresh = null;
    }

    static readonly int[] VideoFrameRates = [5, 10, 15, 24, 30, 45, 60, 90, 120, 144];
    static readonly int[] VideoBitrates = [1_000_000, 2_000_000, 4_000_000, 6_000_000, 8_000_000, 12_000_000, 16_000_000, 20_000_000, 30_000_000, 50_000_000, 100_000_000];
    static readonly int?[] VideoMaximumHeights = [null, 2160, 1440, 1080, 720];
    static readonly string[] DisplayModeKeys = ["display_fit", "display_fill", "display_pixels"];
    static readonly string[] TrafficUnitLabels = ["kb/s · Mb/s", "KB/s · MB/s"];
    int lastLayoutWidth, lastLayoutHeight;

    void WireControlHandlers()
    {
        stage.LayoutChange += (_, _) =>
        {
            viewport.SetViewSize(stage.Width, stage.Height);
            UpdateVideoSurfaceLayout();
            if (stage.Width != lastLayoutWidth || stage.Height != lastLayoutHeight)
            {
                lastLayoutWidth = stage.Width;
                lastLayoutHeight = stage.Height;
                ApplyResponsiveLayout();
            }
        };
        stage.Touch += OnStageTouch;
        stage.GenericMotion += OnStageGenericMotion;

        sessionRoot.SetOnApplyWindowInsetsListener(new InsetsListener((top, bottom, left, right, imeBottom) =>
        {
            int previousKeyboardInset = keyboardInset;
            insetTop = top;
            insetBottom = bottom;
            insetLeft = left;
            insetRight = right;
            keyboardInset = imeBottom;
            if (previousKeyboardInset > 0 && imeBottom == 0 && keyboardOpen &&
                additionalKeyboardPanel.Visibility != ViewStates.Visible)
            {
                OnSystemKeyboardDismissed();
                return;
            }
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
        keyboardBtn.Click += (_, _) => ToggleKeyboard();
        moreBtn.Click += (_, _) => ShowSessionMenu();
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
            if (showHud && session is not null) FluentMotion.AnimateFadeIn(hudText);
            else FluentMotion.AnimateFadeOut(hudText);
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
                    if (pillExpanded)
                    {
                        FluentMotion.AnimateFadeIn(pillScroll, FluentMotion.FastMs);
                        if (FluentMotion.IsEnabled(this))
                            sessionPill.Animate()?.TranslationX(0f)?.SetDuration(FluentMotion.FastMs)?.Start();
                        else
                            sessionPill.TranslationX = 0f;
                    }
                    else
                    {
                        pillScroll.Visibility = ViewStates.Gone;
                    }
                    collapseBtn.Text = pillExpanded ? "‹" : "≡";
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
        collapseBtn.ContentDescription = AndroidStrings.Get("shortcut_show_toolbar");
        moreBtn.ContentDescription = AndroidStrings.Get("Directory.MoreActions");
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
        ApplyKeyboardTheme(p);

        disconnectBtn.SetTextColor(p.DangerText);
        disconnectBtn.Background = AndroidTheme.MakeInteractive(p.DangerBg, Dp(6), sessionRipple);

        hudText.SetTextColor(p.HudText);
        hudText.Background = AndroidTheme.MakeRounded(p.HudBg, Dp(8), p.SessionPillStroke, Dp(1));
        zoomText.SetTextColor(p.PrimaryText);
        zoomText.Background = AndroidTheme.MakeRounded(p.SessionPillBg, Dp(12), p.SessionPillStroke, Dp(1));
        if (exitCaptureBtn is not null)
        {
            exitCaptureBtn.Background = AndroidTheme.MakeInteractive(p.AccentBg, Dp(16), Color.ParseColor("#33FFFFFF"));
            exitCaptureBtn.SetTextColor(p.AccentText);
        }

    }

    void ApplyResponsiveLayout()
    {
        var dm = Resources!.DisplayMetrics!;
        float density = Math.Max(1f, dm.Density);
        int rootWidth = sessionRoot.Width > 0 ? sessionRoot.Width : dm.WidthPixels;
        int rootHeight = sessionRoot.Height > 0 ? sessionRoot.Height : dm.HeightPixels;
        int safeWidth = Math.Max(1, rootWidth - insetLeft - insetRight);
        int loginBottom = Math.Max(insetBottom, keyboardInset);
        int safeHeight = Math.Max(1, rootHeight - insetTop - loginBottom);
        float heightDp = safeHeight / density;

        int overlayPad = Dp(heightDp < 420f ? 10 : 16);
        connectScroll.SetPadding(overlayPad + insetLeft, overlayPad + insetTop, overlayPad + insetRight, overlayPad + loginBottom);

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

        if (exitCaptureBtn?.LayoutParameters is FrameLayout.LayoutParams exitLp)
        {
            int top = Dp(12) + insetTop;
            int right = Dp(12) + insetRight;
            if (exitLp.TopMargin != top || exitLp.RightMargin != right)
            {
                exitLp.TopMargin = top;
                exitLp.RightMargin = right;
                exitCaptureBtn.LayoutParameters = exitLp;
            }
        }

        int bottomInset = Math.Max(insetBottom, keyboardInset);
        float viewportSafeHeightDp = Math.Max(1, rootHeight - insetTop - insetBottom) / density;
        var keyboardMetrics = KeyboardLayoutMetrics.Compute(safeWidth / density, viewportSafeHeightDp, CountVisibleBarKeys());
        ApplyKeyboardResponsiveLayout(keyboardMetrics);

        int horizontalMarginPx = Dp(keyboardMetrics.PanelHorizontalMarginDp);
        var (panelWidthPx, panelLeftMarginPx) = KeyboardLayoutMetrics.ComputeHorizontalPlacement(
            rootWidth, insetLeft, insetRight, horizontalMarginPx, Dp(keyboardMetrics.PanelWidthDp));
        int additionalHeight = Dp(keyboardMetrics.AdditionalPanelHeightDp);
        if (additionalKeyboardPanel.LayoutParameters is FrameLayout.LayoutParams additionalLp)
        {
            additionalLp.Width = panelWidthPx;
            additionalLp.LeftMargin = panelLeftMarginPx;
            additionalLp.RightMargin = 0;
            additionalLp.BottomMargin = Dp(6) + insetBottom;
            additionalLp.Gravity = GravityFlags.Bottom | GravityFlags.Left;
            additionalKeyboardPanel.LayoutParameters = additionalLp;
        }
        bool additionalVisible = additionalKeyboardPanel.Visibility == ViewStates.Visible;
        bool keyboardVisible = extraKeysBar.Visibility == ViewStates.Visible;
        if (extraKeysBar.LayoutParameters is FrameLayout.LayoutParams keysLp)
        {
            if (keyboardVisible || additionalVisible)
            {
                // Keyboard mode mirrors Windows App: the shortcut bar matches the
                // extended keyboard width and sits directly above the IME or pad.
                keysLp.Width = panelWidthPx;
                keysLp.LeftMargin = panelLeftMarginPx;
                keysLp.RightMargin = 0;
                keysLp.BottomMargin = additionalVisible
                    ? Dp(6) + insetBottom + additionalHeight + Dp(keyboardMetrics.BarToPanelGapDp)
                    : Dp(6) + bottomInset;
                keysLp.Gravity = GravityFlags.Bottom | GravityFlags.Left;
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
        if (connecting)
        {
            FluentMotion.AnimateFadeIn(connectProgress, FluentMotion.FastMs);
            statusText.Text = AndroidStrings.Get("status_connecting_tls");
            FluentMotion.AnimateEntrance(statusText, offsetDp: 6f, durationMs: FluentMotion.FastMs);
        }
        else
        {
            connectProgress.Visibility = ViewStates.Gone;
        }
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
        if (IsFinishing || IsDestroyed) return;
        ResetTouchInput();
        var p = AndroidTheme.GetPalette(this);
        var sheet = FluentUi.CreateBottomSheet(this, p, AndroidStrings.Get("display_settings"), insetBottom,
            out var layout, out var sheetCard);

        layout.AddView(FluentUi.SectionLabel(this, p, AndroidStrings.Get("display_settings")));
        var modes = FluentUi.StyledSpinner(this, p, DisplayModeKeys.Select(AndroidStrings.Get).ToArray());
        modes.SetSelection((int)viewport.DisplayMode);
        layout.AddView(modes, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        var tip = FluentUi.Text(this, AndroidStrings.Get("display_pixels_tip"), 12.5f, p.SecondaryText);
        tip.SetPadding(Dp(4), Dp(6), Dp(4), Dp(10));
        layout.AddView(tip);

        if (session is { ReadyDisplay: { Resolution: { } menu } state } active)
        {
            var target = state.Displays.Single(d => d.Id == menu.DisplayId);
            string current = $"{target.Bounds.Width} × {target.Bounds.Height}";
            string title = AndroidStrings.Get("host_resolution");
            var change = FluentUi.Button(this, p, $"{title} · {current}", primary: false, heightDp: 44);
            layout.AddView(change);
            change.Click += (_, _) =>
            {
                sheet.Dismiss();
                string[] choices = menu.Modes.Select(size => size == menu.Original
                    ? AndroidStrings.Format("host_resolution_restore", size.ToString()) : size.ToString()).ToArray();
                AndroidTheme.CreateDialogBuilder(this).SetTitle(title)!
                    .SetItems(choices, (_, item) =>
                    {
                        var mode = menu.Modes[item.Which];
                        AndroidTheme.CreateDialogBuilder(this).SetTitle(title)!
                            .SetMessage(AndroidStrings.Format("host_resolution_confirm", target.Id, current, mode.ToString()))!
                            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
                            .SetPositiveButton(AndroidStrings.Get("video_apply"), (_, _) =>
                            {
                                if (!ReferenceEquals(session, active) || !active.ChangeHostResolution(state.Generation, mode))
                                    Toast.MakeText(this, AndroidStrings.Get("host_resolution_failed"), ToastLength.Long)?.Show();
                            })!.Show();
                    })!.Show();
            };
        }

        var sensitivityHeader = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        sensitivityHeader.SetGravity(GravityFlags.CenterVertical);
        sensitivityHeader.SetPadding(Dp(4), Dp(8), Dp(4), Dp(6));
        sensitivityHeader.AddView(FluentUi.Text(this, AndroidStrings.Get("touchpad_sensitivity"), 14f, p.PrimaryText, semibold: true),
            new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var sensitivityChip = FluentUi.Chip(this, "", p.AccentSubtleBg, p.AccentSubtleText);
        sensitivityHeader.AddView(sensitivityChip);
        layout.AddView(sensitivityHeader);

        var sensitivity = new SeekBar(this) { Max = 250, Progress = (int)Math.Round(touchpadSensitivity * 100) - 50 };
        sensitivity.ProgressTintList = ColorStateList.ValueOf(p.AccentBg);
        sensitivity.ThumbTintList = ColorStateList.ValueOf(p.AccentBg);
        sensitivity.ProgressBackgroundTintList = ColorStateList.ValueOf(p.CardStroke);
        void UpdateLabel() => sensitivityChip.Text = $"{(sensitivity.Progress + 50) / 100f:0.00}×";
        sensitivity.ProgressChanged += (_, _) => UpdateLabel();
        UpdateLabel();
        layout.AddView(sensitivity, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(8)
        });

        layout.AddView(FluentUi.SectionLabel(this, p, AndroidStrings.Get("traffic_rate_unit")));
        var trafficUnits = FluentUi.StyledSpinner(this, p, TrafficUnitLabels);
        trafficUnits.SetSelection(showTrafficInBytes ? 1 : 0);
        layout.AddView(trafficUnits, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        layout.AddView(FluentUi.SheetActions(this, p, AndroidStrings.Get("cancel"), AndroidStrings.Get("video_apply"),
            onCancel: () => sheet.Dismiss(),
            onApply: () =>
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
                sheet.Dismiss();
            }));

        FluentUi.ShowBottomSheet(this, sheet, sheetCard);
    }

    void ShowVideoSettings()
    {
        if (IsFinishing || IsDestroyed) return;
        ResetTouchInput();
        var p = AndroidTheme.GetPalette(this);
        if (originalPicture)
        {
            var infoSheet = FluentUi.CreateBottomSheet(this, p, AndroidStrings.Get("video_original_picture"), insetBottom,
                out var infoBody, out var infoCard);
            var hint = FluentUi.Notice(this, p, AndroidStrings.Get("video_original_picture_hint"));
            infoBody.AddView(hint, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            var dismissRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            dismissRow.SetGravity(GravityFlags.End);
            dismissRow.SetPadding(0, Dp(14), 0, 0);
            var okBtn = FluentUi.Button(this, p, AndroidStrings.Get("cancel"), primary: true, heightDp: 42);
            okBtn.Click += (_, _) => infoSheet.Dismiss();
            dismissRow.AddView(okBtn);
            infoBody.AddView(dismissRow);
            FluentUi.ShowBottomSheet(this, infoSheet, infoCard);
            return;
        }

        var sheet = FluentUi.CreateBottomSheet(this, p, AndroidStrings.Get("video_settings"), insetBottom,
            out var layout, out var sheetCard);

        var statusBanner = FluentUi.Notice(this, p, AndroidStrings.Get("video_current") + " " + (session?.VideoSettingsStatus ?? ""));
        layout.AddView(statusBanner, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(6)
        });

        Switch? forceSdr = null;
        if (pictureMode is AndroidPictureMode.Auto or AndroidPictureMode.Hevc)
        {
            forceSdr = FluentUi.Toggle(this, p, AndroidStrings.Get("video_force_sdr"),
                AndroidConnectionPreferences.ReadForceSdr(this));
            layout.AddView(forceSdr);
            var hint = FluentUi.Text(this, AndroidStrings.Get("video_force_sdr_hint"), 12.5f, p.SecondaryText);
            hint.SetPadding(Dp(4), 0, Dp(4), Dp(6));
            layout.AddView(hint);
        }

        layout.AddView(FluentUi.SectionLabel(this, p, AndroidStrings.Get("video_fps")));
        var fps = FluentUi.StyledSpinner(this, p, VideoFrameRates.Select(value => $"{value} FPS").ToArray());
        fps.SetSelection(Math.Max(0, Array.IndexOf(VideoFrameRates, videoPreferences.FramesPerSecond)));
        layout.AddView(fps, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        layout.AddView(FluentUi.SectionLabel(this, p, AndroidStrings.Get("video_bitrate")));
        var bitrate = FluentUi.StyledSpinner(this, p,
            VideoBitrates.Select(value => $"{value / 1_000_000d:0.##} Mbps").ToArray());
        bitrate.SetSelection(Math.Max(0, Array.IndexOf(VideoBitrates, videoPreferences.Bitrate)));
        layout.AddView(bitrate, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        Spinner? resolution = null;
        if (session?.SupportsVideoScaling == true)
        {
            layout.AddView(FluentUi.SectionLabel(this, p, AndroidStrings.Get("video_resolution")));
            resolution = FluentUi.StyledSpinner(this, p, VideoMaximumHeights.Select(height => height switch
            {
                null => AndroidStrings.Get("video_resolution_original"),
                2160 => "4K",
                _ => $"{height}p"
            }).ToArray());
            resolution.SetSelection(Math.Max(0, Array.IndexOf(VideoMaximumHeights, videoPreferences.MaximumHeight)));
            resolution.Enabled = !(videoPreferences.Automatic && videoPreferences.AllowResolutionReduction);
            resolution.Alpha = resolution.Enabled ? 1f : 0.45f;
            layout.AddView(resolution, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        }

        var divider = FluentUi.Divider(this, p);
        layout.AddView(divider, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(1))
        {
            TopMargin = Dp(14),
            BottomMargin = Dp(6)
        });

        var automatic = FluentUi.Toggle(this, p, AndroidStrings.Get("video_auto"), videoPreferences.Automatic);
        layout.AddView(automatic, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        Switch? autoResolution = null;
        if (session?.SupportsVideoScaling == true)
        {
            autoResolution = FluentUi.Toggle(this, p, AndroidStrings.Get("video_auto_resolution"), videoPreferences.AllowResolutionReduction);
            autoResolution.Enabled = videoPreferences.Automatic;
            autoResolution.Alpha = autoResolution.Enabled ? 1f : 0.45f;
            layout.AddView(autoResolution, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        }

        void UpdateResolutionControls()
        {
            if (autoResolution is { } resCheck)
            {
                resCheck.Enabled = automatic.Checked;
                resCheck.Animate()?.Alpha(resCheck.Enabled ? 1f : 0.45f)?.SetDuration(FluentMotion.FastMs)?.Start();
            }
            if (resolution is { } resolutionPicker)
            {
                resolutionPicker.Enabled = !(automatic.Checked && autoResolution?.Checked == true);
                resolutionPicker.Animate()?.Alpha(resolutionPicker.Enabled ? 1f : 0.45f)?.SetDuration(FluentMotion.FastMs)?.Start();
            }
        }
        automatic.CheckedChange += (_, _) => UpdateResolutionControls();
        if (autoResolution is { } resolutionToggle)
            resolutionToggle.CheckedChange += (_, _) => UpdateResolutionControls();

        var tipText = FluentUi.Text(this, AndroidStrings.Get("video_tip"), 12.5f, p.SecondaryText);
        tipText.SetPadding(Dp(4), Dp(6), Dp(4), 0);
        layout.AddView(tipText);

        layout.AddView(FluentUi.SheetActions(this, p, AndroidStrings.Get("cancel"), AndroidStrings.Get("video_apply"),
            onCancel: () => sheet.Dismiss(),
            onApply: () =>
            {
                int? maximumHeight = resolution is null ? videoPreferences.MaximumHeight : VideoMaximumHeights[resolution.SelectedItemPosition];
                bool allowResolutionReduction = autoResolution?.Checked ?? videoPreferences.AllowResolutionReduction;
                if (forceSdr is not null)
                {
                    AndroidConnectionPreferences.WriteForceSdr(this, forceSdr.Checked);
                    if (forceSdr.Checked) session?.RequestSdrMapping();
                }
                var updated = new AndroidVideoPreferences(VideoFrameRates[fps.SelectedItemPosition], VideoBitrates[bitrate.SelectedItemPosition],
                    automatic.Checked, maximumHeight, allowResolutionReduction);
                if (updated != videoPreferences)
                {
                    videoPreferences = updated;
                    AndroidConnectionPreferences.WriteVideoPreferences(this, videoPreferences);
                    session?.ConfigureVideo(videoPreferences);
                }
                sheet.Dismiss();
            }));

        FluentUi.ShowBottomSheet(this, sheet, sheetCard);
    }

    int hudGeneration;
    void ScheduleHudTick(RemoteDesktopSession activeSession, bool sampleTraffic)
    {
        int generation = ++hudGeneration;
        uiHandler?.PostDelayed(() =>
        {
            if (generation != hudGeneration || !ReferenceEquals(session, activeSession) || IsFinishing || IsDestroyed) return;
            UpdateRefreshBanner(activeSession);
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
                var hudLines = new List<string>(5) { activeSession.VideoSettingsStatus };
                if (!string.IsNullOrEmpty(activeSession.SessionPathStatus))
                    hudLines.Add(activeSession.SessionPathStatus);
                hudLines.Add(activeSession.Telemetry.FormatHud());
                hudLines.Add($"{activeSession.PacketLoss} · {AndroidStrings.Get("Latency.Video")} {LatencyReading.Ms(activeSession.Latency.Read(LatencyStage.Video, true).Current, true)}");
                if (activeSession.AudioStatistics is { } sound)
                    hudLines.Add(AndroidStrings.Format("Audio.DatagramHealth", sound.Lost, sound.Evicted,
                        sound.DirectDecodePercent, sound.Resyncs, sound.Plc, sound.Fec));
                if (!string.IsNullOrEmpty(trafficHudLine))
                    hudLines.Add(trafficHudLine.TrimStart('\n'));
                hudText.Text = string.Join("\n", hudLines);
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

}
