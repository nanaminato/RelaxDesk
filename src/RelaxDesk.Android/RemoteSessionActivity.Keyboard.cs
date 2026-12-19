using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Protocol;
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
    bool stickyCtrl, stickyAlt, stickyShift, stickyWin, stickyAltGr;
    bool showingNumericPage = true;

    void BuildKeyboard()
    {
        extraKeysRow = FindViewById<LinearLayout>(Resource.Id.extra_keys_row)!;
        extraKeysRow.RemoveAllViews();
        extraKeysRow.SetPadding(Dp(2), Dp(2), Dp(2), Dp(2));
        extraKeysBar.HorizontalScrollBarEnabled = false;
        extraKeysBar.FillViewport = true;
        barKeys.Clear();

        winKey = MakeKeyboardKey("Win", () => ToggleModifier(ref stickyWin, winKey, 0x5B, 0x5B, true), modifier: true);
        shiftKey = MakeKeyboardKey("Shift", () => ToggleModifier(ref stickyShift, shiftKey, 0xA0, 0x2A, false), modifier: true);
        ctrlKey = MakeKeyboardKey("Ctrl", () => ToggleModifier(ref stickyCtrl, ctrlKey, 0xA2, 0x1D, false), modifier: true);
        altKey = MakeKeyboardKey("Alt", () => ToggleModifier(ref stickyAlt, altKey, 0xA4, 0x38, false), modifier: true);
        altGrKey = MakeKeyboardKey("AltGr", () => ToggleModifier(ref stickyAltGr, altGrKey, 0xA5, 0x38, true), modifier: true);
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

    SessionKey MakeKeyboardKey(string text, Action action, bool modifier = false, float textSize = 12f,
        int? iconResource = null, string? contentDescription = null)
    {
        var key = new SessionKey(this, text, modifier, textSize, iconResource)
        {
            ContentDescription = contentDescription ?? (text.Length > 0 ? text : null)
        };
        key.Click += (_, _) => action();
        keyboardKeys.Add(key);
        PaintKeyboardKey(key, false);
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
        foreach (var key in keyboardKeys) PaintKeyboardKey(key, IsKeyActive(key));
    }

    bool IsKeyActive(SessionKey key) =>
        (ReferenceEquals(key, ctrlKey) && stickyCtrl) ||
        (ReferenceEquals(key, altKey) && stickyAlt) ||
        (ReferenceEquals(key, shiftKey) && stickyShift) ||
        (ReferenceEquals(key, winKey) && stickyWin) ||
        (ReferenceEquals(key, altGrKey) && stickyAltGr);

    void PaintKeyboardKey(SessionKey key, bool active)
    {
        var palette = AndroidTheme.GetPalette(this);
        key.Background = AndroidTheme.MakeInteractive(active ? palette.AccentBg : palette.KeyBg, Dp(6),
            active ? Color.ParseColor("#33FFFFFF") : palette.RippleColor,
            active ? null : palette.CardStroke, active ? 0 : Dp(1));
        var foreground = active ? palette.AccentText : palette.KeyText;
        key.Label.SetTextColor(foreground);
        key.IconView?.ImageTintList = ColorStateList.ValueOf(foreground);
        key.Indicator?.SetBackgroundColor(active ? palette.AccentText : palette.HintText);
    }

    void ToggleModifier(ref bool state, SessionKey key, int vk, int scan, bool ext)
    {
        if (session is null)
        {
            state = false;
            PaintKeyboardKey(key, false);
            return;
        }
        state = !state;
        PaintKeyboardKey(key, state);
        // A modifier stays down until the next tap key completes the chord,
        // until the user taps it again, or until the keyboard is dismissed.
        var input = new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: !state);
        if (inputRouter is not null)
        {
            if (state) inputRouter.TrySendOwnedPress(RelaxDesk.Mobile.Media.Input.InputOwner.StickyUi, input);
            else inputRouter.TrySendOwnedRelease(RelaxDesk.Mobile.Media.Input.InputOwner.StickyUi, input);
        }
        else
        {
            session.SendInput(input);
        }
    }

    void ClearStickyModifiersVisual()
    {
        if (stickyAltGr) { stickyAltGr = false; PaintKeyboardKey(altGrKey, false); }
        if (stickyWin) { stickyWin = false; PaintKeyboardKey(winKey, false); }
        if (stickyShift) { stickyShift = false; PaintKeyboardKey(shiftKey, false); }
        if (stickyAlt) { stickyAlt = false; PaintKeyboardKey(altKey, false); }
        if (stickyCtrl) { stickyCtrl = false; PaintKeyboardKey(ctrlKey, false); }
    }

    void ReleaseStickyModifiers()
    {
        if (stickyAltGr) ToggleModifier(ref stickyAltGr, altGrKey, 0xA5, 0x38, true);
        if (stickyWin) ToggleModifier(ref stickyWin, winKey, 0x5B, 0x5B, true);
        if (stickyShift) ToggleModifier(ref stickyShift, shiftKey, 0xA0, 0x2A, false);
        if (stickyAlt) ToggleModifier(ref stickyAlt, altKey, 0xA4, 0x38, false);
        if (stickyCtrl) ToggleModifier(ref stickyCtrl, ctrlKey, 0xA2, 0x1D, false);
    }

    void SendTapKey(int vk, int scan, bool ext)
    {
        if (session is null) return;
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: false));
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: true));
        ReleaseStickyModifiers();
    }

    void SendShiftedSymbol(int vk, int scan)
    {
        if (session is null) return;
        bool temporaryShift = !stickyShift;
        if (temporaryShift)
            session.SendInput(new CoreRemoteInput("key", VirtualKey: 0xA0, ScanCode: 0x2A, Extended: false, Up: false));
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: false, Up: false));
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: false, Up: true));
        if (temporaryShift)
            session.SendInput(new CoreRemoteInput("key", VirtualKey: 0xA0, ScanCode: 0x2A, Extended: false, Up: true));
        ReleaseStickyModifiers();
    }

    void SendBackspace() => SendTapKey(0x08, 0x0E, false);
    void SendEnter() => SendTapKey(0x0D, 0x1C, false);

    void SendRightClick()
    {
        if (session is null) return;
        session.SendInput(new CoreRemoteInput("button", Button: 2, Up: false));
        session.SendInput(new CoreRemoteInput("button", Button: 2, Up: true));
        ReleaseStickyModifiers();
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
        keyboardIme.TextCommitted = SendBridgedText;
        keyboardIme.Backspace = SendBackspace;
        keyboardIme.Enter = SendEnter;
        keyboardIme.PreImeKeyHandler = (ev, composing) =>
            inputRouter is not null && inputRouter.TryDispatchKeyEventPreIme(ev, composing);
        var frame = (FrameLayout)sessionRoot;
        var lp = new FrameLayout.LayoutParams(Dp(1), Dp(1)) { Gravity = GravityFlags.Top | GravityFlags.Start };
        int overlayIndex = frame.IndexOfChild(connectOverlay);
        if (overlayIndex < 0) frame.AddView(keyboardIme, lp);
        else frame.AddView(keyboardIme, overlayIndex, lp);
    }

    void SendBridgedText(string text)
    {
        if (session is not { CanSendInput: true, InputSuspended: false } target) return;
        int offset = 0;
        bool modifiers = stickyCtrl || stickyAlt || stickyShift || stickyWin || stickyAltGr;
        if (modifiers)
        {
            // Modifier + character committed by the IME becomes a real chord
            // (Ctrl+C, Win+R, ...), while ordinary typing stays Unicode text.
            if (text.Length > 0 && TryMapCharacter(text[0], out int vk, out int scan))
            {
                SendTapKey(vk, scan, false);
                offset = 1;
            }
            else
            {
                ReleaseStickyModifiers();
            }
        }
        while (offset < text.Length)
        {
            int length = Math.Min(512, text.Length - offset);
            if (offset + length < text.Length && char.IsHighSurrogate(text[offset + length - 1])) length--;
            if (length <= 0) break;
            string chunk = text.Substring(offset, length);
            if (InputProtocol.TextValid(chunk)) target.SendInput(new CoreRemoteInput("text", Text: chunk));
            offset += length;
        }
    }

    static bool TryMapCharacter(char c, out int vk, out int scan)
    {
        char upper = char.ToUpperInvariant(c);
        if (upper is >= 'A' and <= 'Z')
        {
            vk = upper;
            scan = upper switch
            {
                'A' => 0x1E, 'B' => 0x30, 'C' => 0x2E, 'D' => 0x20, 'E' => 0x12, 'F' => 0x21,
                'G' => 0x22, 'H' => 0x23, 'I' => 0x17, 'J' => 0x24, 'K' => 0x25, 'L' => 0x26,
                'M' => 0x32, 'N' => 0x31, 'O' => 0x18, 'P' => 0x19, 'Q' => 0x10, 'R' => 0x13,
                'S' => 0x1F, 'T' => 0x14, 'U' => 0x16, 'V' => 0x2F, 'W' => 0x11, 'X' => 0x2D,
                'Y' => 0x15, 'Z' => 0x2C, _ => 0
            };
            return true;
        }
        if (c is >= '0' and <= '9')
        {
            vk = c;
            scan = c switch
            {
                '0' => 0x0B, '1' => 0x02, '2' => 0x03, '3' => 0x04, '4' => 0x05,
                '5' => 0x06, '6' => 0x07, '7' => 0x08, '8' => 0x09, '9' => 0x0A, _ => 0
            };
            return true;
        }
        if (c == ' ')
        {
            vk = 0x20;
            scan = 0x39;
            return true;
        }
        vk = scan = 0;
        return false;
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
            (GetSystemService(InputMethodService) as InputMethodManager)?
                .ShowSoftInput(keyboardIme, ShowFlags.Implicit);
        });
    }

    void HideKeyboard()
    {
        if (keyboardIme is null) return;
        bool wasOpen = keyboardOpen;
        (GetSystemService(InputMethodService) as InputMethodManager)?
            .HideSoftInputFromWindow(keyboardIme.WindowToken, HideSoftInputFlags.None);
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
    public TextView Label { get; }
    public ImageView? IconView { get; }
    public View? Indicator { get; }

    public SessionKey(Context context, string text, bool modifier, float textSizeSp = 12f, int? iconResource = null)
        : base(context)
    {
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
        }
    }

    static int Dp(Context context, float value) =>
        (int)Math.Round(value * context.Resources!.DisplayMetrics!.Density);
}
