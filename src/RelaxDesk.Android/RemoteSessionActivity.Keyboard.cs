using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Mobile.Media.Input;
using CoreRemoteInput = RelaxDesk.Core.Input.RemoteInput;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    SessionKey ctrlKey = null!, altKey = null!, shiftKey = null!, winKey = null!, altGrKey = null!;
    SessionKey secureAttentionBtn = null!, keyboardLayoutSwitch = null!, rightPageToggleKey = null!;
    LinearLayout extraKeysRow = null!;
    LinearLayout additionalKeyboardPanel = null!, numericKeyboardPage = null!, specialKeyboardPage = null!;
    View leftMiddleGap = null!, middleRightGap = null!;
    readonly List<SessionKey> keyboardKeys = [];
    readonly List<SessionKey> barKeys = [];
    readonly List<(View Cell, int Weight)> extendedCells = [];
    bool showingNumericPage = true;
    long lastUnmappableToastMs;

    void BuildKeyboard()
    {
        extraKeysRow = FindViewById<LinearLayout>(Resource.Id.extra_keys_row)!;
        extraKeysRow.RemoveAllViews();
        extraKeysRow.SetPadding(Dp(2), Dp(2), Dp(2), Dp(2));
        extraKeysBar.HorizontalScrollBarEnabled = false;
        extraKeysBar.FillViewport = true;
        barKeys.Clear();

        winKey = MakeModifierKey("Win", RemoteModifier.LeftWin);
        shiftKey = MakeModifierKey("Shift", RemoteModifier.LeftShift);
        ctrlKey = MakeModifierKey("Ctrl", RemoteModifier.LeftCtrl);
        altKey = MakeModifierKey("Alt", RemoteModifier.LeftAlt);
        altGrKey = MakeModifierKey("AltGr", RemoteModifier.RightAlt);
        AddBarKey(extraKeysRow, winKey);
        AddBarKey(extraKeysRow, shiftKey);
        AddBarKey(extraKeysRow, ctrlKey);
        AddBarKey(extraKeysRow, altKey);
        AddBarKey(extraKeysRow, altGrKey);
        AddBarKey(extraKeysRow, MakeKeyboardKey("Del", () => SendTapKey(0x2E, 0x53, true)));
        AddBarKey(extraKeysRow, MakeKeyboardKey("Esc", () => SendTapKey(0x1B, 0x01, false)));
        AddBarKey(extraKeysRow, MakeKeyboardKey("Tab", () => SendTapKey(0x09, 0x0F, false)));
        keyboardLayoutSwitch = MakeKeyboardKey("123", ToggleKeyboardLayout);
        AddBarKey(extraKeysRow, keyboardLayoutSwitch);
        secureAttentionBtn = MakeKeyboardKey("Ctrl+Alt+Del", () =>
        {
            session?.SendInput(new CoreRemoteInput("sas"));
            ReleaseStickyModifiers();
        }, textSize: 10.5f);
        secureAttentionBtn.Visibility = ViewStates.Gone;
        AddBarKey(extraKeysRow, secureAttentionBtn);

        BuildAdditionalKeyboard();
    }

    SessionKey MakeModifierKey(string text, RemoteModifier modifier)
    {
        var key = MakeKeyboardKey(text, () => inputRouter?.HandleExtendedModifierTap(modifier), modifier: true);
        key.LongClickable = true;
        key.LongClick += (_, e) =>
        {
            inputRouter?.HandleExtendedModifierLongPress(modifier);
            e.Handled = true;
        };
        return key;
    }

    SessionKey MakeKeyboardKey(string text, Action action, bool modifier = false, float textSize = 12f,
        int? iconResource = null, string? contentDescription = null)
    {
        var key = new SessionKey(this, text, modifier, textSize, iconResource)
        {
            ContentDescription = contentDescription ?? (text.Length > 0 ? text : null)
        };
        key.Click += (_, _) => action();
        keyboardKeys.Add(key);
        PaintKeyboardKey(key, ModifierLatchState.Inactive);
        return key;
    }

    void AddBarKey(LinearLayout row, SessionKey key)
    {
        barKeys.Add(key);
        key.SetPadding(Dp(10), 0, Dp(10), 0);
        key.SetMinimumWidth(Dp(48));
        row.AddView(key, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(40))
        {
            LeftMargin = Dp(2), RightMargin = Dp(2), TopMargin = Dp(2), BottomMargin = Dp(2)
        });
    }

    int CountVisibleBarKeys()
    {
        int count = 0;
        foreach (var key in barKeys)
            if (key.Visibility == ViewStates.Visible) count++;
        return count;
    }

    void ApplyKeyboardResponsiveLayout(KeyboardLayoutMetrics metrics)
    {
        int panelPadH = Dp(metrics.PanelHorizontalPaddingDp);
        int panelPadV = Dp(metrics.PanelVerticalPaddingDp);
        additionalKeyboardPanel.SetPadding(panelPadH, panelPadV, panelPadH, panelPadV);

        int gapPx = Dp(metrics.GroupGapDp);
        if (leftMiddleGap.LayoutParameters is LinearLayout.LayoutParams lmLp && lmLp.Width != gapPx)
        {
            lmLp.Width = gapPx;
            leftMiddleGap.LayoutParameters = lmLp;
        }
        if (middleRightGap.LayoutParameters is LinearLayout.LayoutParams mrLp && mrLp.Width != gapPx)
        {
            mrLp.Width = gapPx;
            middleRightGap.LayoutParameters = mrLp;
        }

        int keyHeightPx = Dp(metrics.KeyHeightDp);
        int keyMarginPx = Dp(metrics.KeyMarginDp);
        foreach (var (cell, weight) in extendedCells)
        {
            if (cell.LayoutParameters is LinearLayout.LayoutParams cellLp)
            {
                if (cellLp.Height != keyHeightPx || cellLp.LeftMargin != keyMarginPx || cellLp.Weight != weight)
                {
                    cellLp.Height = keyHeightPx;
                    cellLp.Weight = weight;
                    cellLp.LeftMargin = keyMarginPx;
                    cellLp.RightMargin = keyMarginPx;
                    cellLp.TopMargin = keyMarginPx;
                    cellLp.BottomMargin = keyMarginPx;
                    cell.LayoutParameters = cellLp;
                }
            }
        }

        int barKeyHeightPx = Dp(metrics.BarKeyHeightDp);
        int barKeyMarginPx = Dp(metrics.BarKeyMarginDp);
        if (extraKeysRow.LayoutParameters is FrameLayout.LayoutParams rowLp)
        {
            int targetRowWidth = metrics.StretchBarKeys
                ? ViewGroup.LayoutParams.MatchParent
                : ViewGroup.LayoutParams.WrapContent;
            if (rowLp.Width != targetRowWidth)
            {
                rowLp.Width = targetRowWidth;
                extraKeysRow.LayoutParameters = rowLp;
            }
        }

        foreach (var key in barKeys)
        {
            if (key.LayoutParameters is not LinearLayout.LayoutParams keyLp) continue;
            if (metrics.StretchBarKeys)
            {
                key.SetMinimumWidth(0);
                key.SetPadding(Dp(4), 0, Dp(4), 0);
                keyLp.Width = 0;
                keyLp.Weight = 1f;
            }
            else
            {
                key.SetMinimumWidth(Dp(48));
                key.SetPadding(Dp(10), 0, Dp(10), 0);
                keyLp.Width = ViewGroup.LayoutParams.WrapContent;
                keyLp.Weight = 0f;
            }
            keyLp.Height = barKeyHeightPx;
            keyLp.LeftMargin = barKeyMarginPx;
            keyLp.RightMargin = barKeyMarginPx;
            keyLp.TopMargin = barKeyMarginPx;
            keyLp.BottomMargin = barKeyMarginPx;
            key.LayoutParameters = keyLp;
        }
    }

    void ApplyKeyboardTheme(ThemePalette palette)
    {
        extraKeysBar.Background = AndroidTheme.MakeRounded(palette.SessionPillBg, Dp(12), palette.SessionPillStroke, Dp(1));
        extraKeysBar.Elevation = Dp(4);
        additionalKeyboardPanel.Background = AndroidTheme.MakeRounded(palette.SessionPillBg, Dp(12), palette.SessionPillStroke, Dp(1));
        additionalKeyboardPanel.Elevation = Dp(6);
        foreach (var key in keyboardKeys) PaintKeyboardKey(key, GetKeyLatchState(key), force: true);
    }

    ModifierLatchState GetKeyLatchState(SessionKey key)
    {
        if (inputRouter is null) return ModifierLatchState.Inactive;
        if (ReferenceEquals(key, ctrlKey)) return inputRouter.Modifiers.GetUiState(RemoteModifier.LeftCtrl);
        if (ReferenceEquals(key, altKey)) return inputRouter.Modifiers.GetUiState(RemoteModifier.LeftAlt);
        if (ReferenceEquals(key, shiftKey)) return inputRouter.Modifiers.GetUiState(RemoteModifier.LeftShift);
        if (ReferenceEquals(key, winKey)) return inputRouter.Modifiers.GetUiState(RemoteModifier.LeftWin);
        if (ReferenceEquals(key, altGrKey)) return inputRouter.Modifiers.GetUiState(RemoteModifier.RightAlt);
        return ModifierLatchState.Inactive;
    }

    void PaintKeyboardKey(SessionKey key, ModifierLatchState state, bool force = false)
    {
        if (!force && key.RenderedState == state) return;
        key.RenderedState = state;
        var palette = AndroidTheme.GetPalette(this);
        bool active = state != ModifierLatchState.Inactive;
        bool locked = state == ModifierLatchState.Locked;

        key.Background = AndroidTheme.MakeInteractive(
            active ? palette.AccentBg : palette.KeyBg,
            Dp(6),
            active ? Color.ParseColor("#33FFFFFF") : palette.RippleColor,
            locked ? palette.AccentText : active ? null : palette.CardStroke,
            locked ? Dp(2) : active ? 0 : Dp(1));

        var foreground = active ? palette.AccentText : palette.KeyText;
        key.Label.SetTextColor(foreground);
        key.Label.SetTypeface(null, locked ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        key.IconView?.ImageTintList = ColorStateList.ValueOf(foreground);

        if (key.Indicator is { } indicator)
        {
            indicator.SetBackgroundColor(active ? palette.AccentText : palette.HintText);
            if (indicator.LayoutParameters is FrameLayout.LayoutParams lp)
            {
                int w = Dp(locked ? 26 : 18);
                int h = Dp(locked ? 3 : 2);
                if (lp.Width != w || lp.Height != h)
                {
                    lp.Width = w;
                    lp.Height = h;
                    indicator.LayoutParameters = lp;
                }
            }
        }

        if (key.LockDot is { } dot)
        {
            dot.Visibility = locked ? ViewStates.Visible : ViewStates.Gone;
            if (locked)
                dot.Background = AndroidTheme.MakeRounded(palette.AccentText, Dp(3));
        }

        if (key.BaseText.Length > 0 && key.Indicator is not null)
        {
            key.ContentDescription = state switch
            {
                ModifierLatchState.OneShot => AndroidStrings.Format("keyboard_modifier_oneshot", key.BaseText),
                ModifierLatchState.Locked => AndroidStrings.Format("keyboard_modifier_locked", key.BaseText),
                _ => key.BaseText
            };
        }
    }

    void RefreshModifierKeyVisuals()
    {
        if (ctrlKey is null) return;
        PaintKeyboardKey(winKey, GetKeyLatchState(winKey));
        PaintKeyboardKey(shiftKey, GetKeyLatchState(shiftKey));
        PaintKeyboardKey(ctrlKey, GetKeyLatchState(ctrlKey));
        PaintKeyboardKey(altKey, GetKeyLatchState(altKey));
        PaintKeyboardKey(altGrKey, GetKeyLatchState(altGrKey));
    }

    void ReleaseStickyModifiers()
    {
        inputRouter?.ReleaseAllUiModifiers();
    }

    void SendTapKey(int vk, int scan, bool ext)
    {
        if (inputRouter is not null)
        {
            inputRouter.HandleExtendedKeyTap(vk, scan, ext);
            return;
        }
        if (session is null) return;
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: false));
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: true));
    }

    void SendShiftedSymbol(int vk, int scan)
    {
        if (inputRouter is not null)
        {
            inputRouter.HandleExtendedShiftedKeyTap(vk, scan);
            return;
        }
        if (session is null) return;
        session.SendInput(new CoreRemoteInput("key", VirtualKey: 0xA0, ScanCode: 0x2A, Extended: false, Up: false));
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: false, Up: false));
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: false, Up: true));
        session.SendInput(new CoreRemoteInput("key", VirtualKey: 0xA0, ScanCode: 0x2A, Extended: false, Up: true));
    }

    void SendBackspace() => SendTapKey(0x08, 0x0E, false);
    void SendEnter() => SendTapKey(0x0D, 0x1C, false);

    void SendRightClick()
    {
        if (session is null) return;
        session.SendInput(new CoreRemoteInput("button", Button: 2, Up: false));
        session.SendInput(new CoreRemoteInput("button", Button: 2, Up: true));
        inputRouter?.ReleaseOneShotUiModifiers();
    }

    void ShowUnmappableShortcutFeedback()
    {
        long now = global::Android.OS.SystemClock.UptimeMillis();
        if (now - lastUnmappableToastMs < 1500) return;
        lastUnmappableToastMs = now;
        Toast.MakeText(this, AndroidStrings.Get("keyboard_shortcut_unmappable"), ToastLength.Short)?.Show();
    }

    void ToggleKeyboard()
    {
        if (keyboardOpen) HideKeyboard();
        else ShowSystemKeyboard();
    }

    void ToggleKeyboardLayout()
    {
        if (additionalKeyboardPanel.Visibility == ViewStates.Visible) ShowSystemKeyboard();
        else ShowAdditionalKeyboard();
    }

    void BuildKeyboardIme()
    {
        keyboardIme = new RemoteImeEditText(this)
        {
            Alpha = 0f,
            SaveEnabled = false,
            ImportantForAutofill = ImportantForAutofill.No,
            InputType = global::Android.Text.InputTypes.ClassText,
            ImeOptions = ImeAction.None,
            Focusable = true,
            FocusableInTouchMode = true
        };
        keyboardIme.SetCursorVisible(false);
        keyboardIme.SetTextColor(Color.Transparent);
        keyboardIme.SetHintTextColor(Color.Transparent);
        keyboardIme.SetBackgroundColor(Color.Transparent);
        keyboardIme.SetPadding(0, 0, 0, 0);
        keyboardIme.TextCommitted = (text, ts) => inputRouter?.HandleImeCommitText(text, ts) == true;
        keyboardIme.ComposingTextUpdated = (text, ts) => inputRouter?.HandleImeSetComposingText(text, ts) == true;
        keyboardIme.ComposingFinished = ts => inputRouter?.HandleImeFinishComposingText(ts) == true;
        keyboardIme.DeleteSurrounding = (before, after) => inputRouter?.HandleImeDeleteSurroundingText(before, after);
        keyboardIme.ImeKeyHandler = (ev, ts) => inputRouter?.HandleImeKeyEvent(ev, ts) == true;
        keyboardIme.PreImeKeyHandler = (ev, composing) =>
            inputRouter is not null && inputRouter.TryDispatchKeyEventPreIme(ev, composing);
        keyboardIme.QueryComposing = () => inputRouter?.Keyboard.IsImeComposing == true;
        var frame = (FrameLayout)sessionRoot;
        var lp = new FrameLayout.LayoutParams(Dp(1), Dp(1)) { Gravity = GravityFlags.Top | GravityFlags.Start };
        int overlayIndex = frame.IndexOfChild(connectOverlay);
        if (overlayIndex < 0) frame.AddView(keyboardIme, lp);
        else frame.AddView(keyboardIme, overlayIndex, lp);
    }

    void UpdateImeInputType()
    {
        if (keyboardIme is null || inputRouter is null) return;
        var desired = inputRouter.KeyboardMode == KeyboardInputMode.ScancodePreferred
            ? global::Android.Text.InputTypes.ClassText | global::Android.Text.InputTypes.TextFlagNoSuggestions
            : global::Android.Text.InputTypes.ClassText;
        if (keyboardIme.InputType != desired)
        {
            keyboardIme.InputType = desired;
            if (keyboardOpen)
                (GetSystemService(InputMethodService) as InputMethodManager)?.RestartInput(keyboardIme);
        }
    }

    void ShowSystemKeyboard()
    {
        if (session is not { CanSendInput: true, InputSuspended: false }) return;
        inputRouter?.ReleaseKeyboardDevices("open_session_keyboard");
        additionalKeyboardPanel.Visibility = ViewStates.Gone;
        keyboardLayoutSwitch.Label.Text = "123";
        keyboardOpen = true;
        extraKeysBar.Visibility = ViewStates.Visible;
        ApplyResponsiveLayout();
        keyboardIme.RequestFocus();
        keyboardIme.Post(() =>
        {
            if (!keyboardOpen || additionalKeyboardPanel.Visibility == ViewStates.Visible) return;
            if (OperatingSystem.IsAndroidVersionAtLeast(30) && Window?.InsetsController is { } insetsController)
            {
                insetsController.Show(WindowInsets.Type.Ime());
            }
            else
            {
#pragma warning disable CA1422
                (GetSystemService(InputMethodService) as InputMethodManager)?
                    .ShowSoftInput(keyboardIme, ShowFlags.Forced);
#pragma warning restore CA1422
            }
        });
    }

    void OnSystemKeyboardDismissed()
    {
        inputRouter?.Keyboard.DiscardImeComposingState();
        ReleaseStickyModifiers();
        keyboardOpen = false;
        keyboardLayoutSwitch.Label.Text = "123";
        keyboardIme?.ClearFocus();
        extraKeysBar.Visibility = ViewStates.Gone;
        ApplyResponsiveLayout();
    }

    void HideKeyboard()
    {
        if (keyboardIme is null) return;
        bool wasOpen = keyboardOpen;
        (GetSystemService(InputMethodService) as InputMethodManager)?
            .HideSoftInputFromWindow(keyboardIme.WindowToken, HideSoftInputFlags.None);
        inputRouter?.Keyboard.DiscardImeComposingState();
        ReleaseStickyModifiers();
        keyboardOpen = false;
        additionalKeyboardPanel.Visibility = ViewStates.Gone;
        keyboardLayoutSwitch.Label.Text = "123";
        keyboardIme.ClearFocus();
        if (wasOpen) extraKeysBar.Visibility = ViewStates.Gone;
        ApplyResponsiveLayout();
    }

    void ShowAdditionalKeyboard()
    {
        if (session is not { CanSendInput: true, InputSuspended: false }) return;
        (GetSystemService(InputMethodService) as InputMethodManager)?
            .HideSoftInputFromWindow(keyboardIme.WindowToken, HideSoftInputFlags.None);
        keyboardIme.ClearFocus();
        keyboardOpen = true;
        ApplyRightKeyboardPage();
        additionalKeyboardPanel.Visibility = ViewStates.Visible;
        extraKeysBar.Visibility = ViewStates.Visible;
        keyboardLayoutSwitch.Label.Text = "ABC";
        ApplyResponsiveLayout();
    }

    void ToggleRightKeyboardPage()
    {
        showingNumericPage = !showingNumericPage;
        ApplyRightKeyboardPage();
    }

    void ApplyRightKeyboardPage()
    {
        numericKeyboardPage.Visibility = showingNumericPage ? ViewStates.Visible : ViewStates.Gone;
        specialKeyboardPage.Visibility = showingNumericPage ? ViewStates.Gone : ViewStates.Visible;
        string toggleLabel = AndroidStrings.Get(showingNumericPage ? "keyboard_special_keys" : "keyboard_number_keys");
        rightPageToggleKey.Label.Text = toggleLabel;
        rightPageToggleKey.ContentDescription = toggleLabel;
    }

    void BuildAdditionalKeyboard()
    {
        extendedCells.Clear();
        additionalKeyboardPanel = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            Visibility = ViewStates.Gone
        };
        additionalKeyboardPanel.SetPadding(Dp(4), Dp(4), Dp(4), Dp(4));

        var leftGroup = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var middleGroup = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var rightGroupHost = new FrameLayout(this);
        numericKeyboardPage = new LinearLayout(this) { Orientation = Orientation.Vertical };
        specialKeyboardPage = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        rightGroupHost.AddView(numericKeyboardPage, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        rightGroupHost.AddView(specialKeyboardPage, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        leftMiddleGap = new Space(this);
        middleRightGap = new Space(this);
        additionalKeyboardPanel.AddView(leftGroup, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        additionalKeyboardPanel.AddView(leftMiddleGap, new LinearLayout.LayoutParams(Dp(20), ViewGroup.LayoutParams.MatchParent));
        additionalKeyboardPanel.AddView(middleGroup, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        additionalKeyboardPanel.AddView(middleRightGap, new LinearLayout.LayoutParams(Dp(20), ViewGroup.LayoutParams.MatchParent));
        additionalKeyboardPanel.AddView(rightGroupHost, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        void AddRow(LinearLayout group, params (SessionKey? Key, int Weight)[] cells)
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            foreach (var (key, weight) in cells)
            {
                var cell = key is null ? (View)new Space(this) : key;
                if (key is not null) key.SetPadding(0, 0, 0, 0);
                extendedCells.Add((cell, weight));
                row.AddView(cell, new LinearLayout.LayoutParams(0, Dp(46), weight)
                {
                    LeftMargin = Dp(2), RightMargin = Dp(2), TopMargin = Dp(2), BottomMargin = Dp(2)
                });
            }
            group.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        }

        SessionKey Key(string label, Action action, float size = 12f) => MakeKeyboardKey(label, action, textSize: size);
        SessionKey Digit(string label, int vk, int scan) => Key(label, () => SendTapKey(vk, scan, false), 14f);

        // Left 3x4 group: F1-F12 (persistent across both right-hand modes)
        AddRow(leftGroup,
            (Key("F1", () => SendTapKey(0x70, 0x3B, false), 12f), 1),
            (Key("F2", () => SendTapKey(0x71, 0x3C, false), 12f), 1),
            (Key("F3", () => SendTapKey(0x72, 0x3D, false), 12f), 1));
        AddRow(leftGroup,
            (Key("F4", () => SendTapKey(0x73, 0x3E, false), 12f), 1),
            (Key("F5", () => SendTapKey(0x74, 0x3F, false), 12f), 1),
            (Key("F6", () => SendTapKey(0x75, 0x40, false), 12f), 1));
        AddRow(leftGroup,
            (Key("F7", () => SendTapKey(0x76, 0x41, false), 12f), 1),
            (Key("F8", () => SendTapKey(0x77, 0x42, false), 12f), 1),
            (Key("F9", () => SendTapKey(0x78, 0x43, false), 12f), 1));
        AddRow(leftGroup,
            (Key("F10", () => SendTapKey(0x79, 0x44, false), 12f), 1),
            (Key("F11", () => SendTapKey(0x7A, 0x57, false), 12f), 1),
            (Key("F12", () => SendTapKey(0x7B, 0x58, false), 12f), 1));

        // Middle 3x4 group: tools, edit keys, arithmetic column (/, *, -, +), and right-group mode toggle
        var mouse = MakeKeyboardKey("", SendRightClick, iconResource: Resource.Drawable.ic_fluent_mouse_24,
            contentDescription: AndroidStrings.Get("keyboard_right_click"));
        var screenshot = MakeKeyboardKey("", () => SendTapKey(0x2C, 0x37, true),
            iconResource: Resource.Drawable.ic_fluent_camera_24,
            contentDescription: AndroidStrings.Get("keyboard_screenshot"));
        var backspace = Key("⌫", SendBackspace, 18f);
        var enterIcon = Key("↵", SendEnter, 18f);
        var slash = Key("/", () => SendTapKey(0xBF, 0x35, false), 14f);
        var star = Key("*", () => SendShiftedSymbol(0x38, 0x09), 14f);
        var minus = Key("-", () => SendTapKey(0xBD, 0x0C, false), 14f);
        var plus = Key("+", () => SendShiftedSymbol(0xBB, 0x0D), 14f);
        rightPageToggleKey = Key(AndroidStrings.Get("keyboard_special_keys"), ToggleRightKeyboardPage, 12f);

        AddRow(middleGroup, (mouse, 1), (backspace, 1), (slash, 1));
        AddRow(middleGroup, (screenshot, 1), (enterIcon, 1), (star, 1));
        AddRow(middleGroup, (null, 1), (null, 1), (minus, 1));
        AddRow(middleGroup, (rightPageToggleKey, 2), (plus, 1));

        // Right 3x4 group (Numpad page)
        AddRow(numericKeyboardPage,
            (Digit("7", 0x37, 0x08), 1),
            (Digit("8", 0x38, 0x09), 1),
            (Digit("9", 0x39, 0x0A), 1));
        AddRow(numericKeyboardPage,
            (Digit("4", 0x34, 0x05), 1),
            (Digit("5", 0x35, 0x06), 1),
            (Digit("6", 0x36, 0x07), 1));
        AddRow(numericKeyboardPage,
            (Digit("1", 0x31, 0x02), 1),
            (Digit("2", 0x32, 0x03), 1),
            (Digit("3", 0x33, 0x04), 1));
        AddRow(numericKeyboardPage,
            (Digit("0", 0x30, 0x0B), 1),
            (Digit(".", 0xBE, 0x34), 1),
            (Key("Enter", SendEnter, 12f), 1));

        // Right 3x4 group (Special / navigation page)
        AddRow(specialKeyboardPage,
            (Key("Home", () => SendTapKey(0x24, 0x47, true), 11.5f), 1),
            (Key("↑", () => SendTapKey(0x26, 0x48, true), 17f), 1),
            (Key("PgUp", () => SendTapKey(0x21, 0x49, true), 11.5f), 1));
        AddRow(specialKeyboardPage,
            (Key("←", () => SendTapKey(0x25, 0x4B, true), 17f), 1),
            (null, 1),
            (Key("→", () => SendTapKey(0x27, 0x4D, true), 17f), 1));
        AddRow(specialKeyboardPage,
            (Key("End", () => SendTapKey(0x23, 0x4F, true), 11.5f), 1),
            (Key("↓", () => SendTapKey(0x28, 0x50, true), 17f), 1),
            (Key("PgDn", () => SendTapKey(0x22, 0x51, true), 11.5f), 1));
        AddRow(specialKeyboardPage,
            (Key(AndroidStrings.Get("keyboard_insert"), () => SendTapKey(0x2D, 0x52, true), 11.5f), 1),
            (Key(AndroidStrings.Get("keyboard_delete"), () => SendTapKey(0x2E, 0x53, true), 11.5f), 1),
            (Key("Enter", SendEnter, 12f), 1));

        ApplyRightKeyboardPage();

        var frame = (FrameLayout)sessionRoot;
        var lp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Bottom | GravityFlags.CenterHorizontal,
            BottomMargin = Dp(6),
            LeftMargin = Dp(6),
            RightMargin = Dp(6)
        };
        int overlayIndex = frame.IndexOfChild(connectOverlay);
        if (overlayIndex < 0) frame.AddView(additionalKeyboardPanel, lp);
        else frame.AddView(additionalKeyboardPanel, overlayIndex, lp);
    }
}

sealed class SessionKey : FrameLayout
{
    public string BaseText { get; }
    public TextView Label { get; }
    public ImageView? IconView { get; }
    public View? Indicator { get; }
    public View? LockDot { get; }
    public ModifierLatchState? RenderedState { get; set; }

    public SessionKey(Context context, string text, bool modifier, float textSizeSp = 12f, int? iconResource = null)
        : base(context)
    {
        BaseText = text;
        Clickable = true;
        Focusable = true;
        Label = new TextView(context) { Text = text, TextSize = textSizeSp, Gravity = GravityFlags.Center };
        Label.SetIncludeFontPadding(false);
        Label.SetTextColor(Color.Black);
        var labelLp = new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Center
        };
        if (modifier) labelLp.BottomMargin = Dp(context, 5);
        AddView(Label, labelLp);
        if (iconResource is { } resource)
        {
            Label.Visibility = ViewStates.Gone;
            IconView = new ImageView(context);
            IconView.SetImageResource(resource);
            IconView.SetScaleType(ImageView.ScaleType.CenterInside);
            AddView(IconView, new LayoutParams(Dp(context, 24), Dp(context, 24)) { Gravity = GravityFlags.Center });
        }
        if (modifier)
        {
            Indicator = new View(context);
            AddView(Indicator, new LayoutParams(Dp(context, 18), Dp(context, 2))
            {
                Gravity = GravityFlags.Bottom | GravityFlags.CenterHorizontal,
                BottomMargin = Dp(context, 4)
            });
            LockDot = new View(context) { Visibility = ViewStates.Gone };
            AddView(LockDot, new LayoutParams(Dp(context, 5), Dp(context, 5))
            {
                Gravity = GravityFlags.Top | GravityFlags.End,
                TopMargin = Dp(context, 4),
                RightMargin = Dp(context, 4)
            });
        }
    }

    static int Dp(Context context, float value) =>
        (int)Math.Round(value * context.Resources!.DisplayMetrics!.Density);
}
