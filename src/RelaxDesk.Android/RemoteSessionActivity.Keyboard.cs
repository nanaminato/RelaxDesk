using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using CoreRemoteInput = RelaxDesk.Core.Input.RemoteInput;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    SessionKey ctrlKey = null!, altKey = null!, shiftKey = null!, winKey = null!, altGrKey = null!;
    SessionKey secureAttentionBtn = null!, keyboardLayoutSwitch = null!;
    LinearLayout additionalKeyboardPanel = null!;
    bool stickyCtrl, stickyAlt, stickyShift, stickyWin, stickyAltGr;
    const int AdditionalKeyboardRows = 6;

    static readonly Color KeyboardBarColor = Color.ParseColor("#E62B2B2B");
    static readonly Color KeyboardBorderColor = Color.ParseColor("#33FFFFFF");
    static readonly Color KeyboardKeyColor = Color.ParseColor("#FF3A3A3A");
    static readonly Color KeyboardKeyActiveColor = Color.ParseColor("#FF1167B1");
    static readonly Color KeyboardKeyTextColor = Color.ParseColor("#FFF5F5F5");
    static readonly Color KeyboardKeyIndicatorColor = Color.ParseColor("#99FFFFFF");

    void BuildKeyboard()
    {
        var row = FindViewById<LinearLayout>(Resource.Id.extra_keys_row)!;
        row.RemoveAllViews();
        row.SetPadding(Dp(2), Dp(2), Dp(2), Dp(2));
        extraKeysBar.Background = AndroidTheme.MakeRounded(KeyboardBarColor, Dp(12), KeyboardBorderColor, Dp(1));
        extraKeysBar.Elevation = Dp(4);
        extraKeysBar.HorizontalScrollBarEnabled = false;

        winKey = MakeKeyboardKey("Win", () => ToggleModifier(ref stickyWin, winKey, 0x5B, 0x5B, true), modifier: true);
        shiftKey = MakeKeyboardKey("Shift", () => ToggleModifier(ref stickyShift, shiftKey, 0xA0, 0x2A, false), modifier: true);
        ctrlKey = MakeKeyboardKey("Ctrl", () => ToggleModifier(ref stickyCtrl, ctrlKey, 0xA2, 0x1D, false), modifier: true);
        altKey = MakeKeyboardKey("Alt", () => ToggleModifier(ref stickyAlt, altKey, 0xA4, 0x38, false), modifier: true);
        altGrKey = MakeKeyboardKey("AltGr", () => ToggleModifier(ref stickyAltGr, altGrKey, 0xA5, 0x38, true), modifier: true);
        AddBarKey(row, winKey);
        AddBarKey(row, shiftKey);
        AddBarKey(row, ctrlKey);
        AddBarKey(row, altKey);
        AddBarKey(row, altGrKey);
        AddBarKey(row, MakeKeyboardKey("Del", () => SendTapKey(0x2E, 0x53, true)));
        AddBarKey(row, MakeKeyboardKey("Esc", () => SendTapKey(0x1B, 0x01, false)));
        AddBarKey(row, MakeKeyboardKey("Tab", () => SendTapKey(0x09, 0x0F, false)));
        keyboardLayoutSwitch = MakeKeyboardKey("123", ToggleKeyboardLayout);
        AddBarKey(row, keyboardLayoutSwitch);
        secureAttentionBtn = MakeKeyboardKey("Ctrl+Alt+Del", () =>
        {
            session?.SendInput(new CoreRemoteInput("sas"));
            ReleaseStickyModifiers();
        }, textSize: 10.5f);
        secureAttentionBtn.Visibility = ViewStates.Gone;
        AddBarKey(row, secureAttentionBtn);

        BuildAdditionalKeyboard();
    }

    SessionKey MakeKeyboardKey(string text, Action action, bool modifier = false, float textSize = 12f)
    {
        var key = new SessionKey(this, text, modifier, textSize);
        key.Click += (_, _) => action();
        PaintKeyboardKey(key, false);
        return key;
    }

    void AddBarKey(LinearLayout row, SessionKey key)
    {
        key.SetPadding(Dp(10), 0, Dp(10), 0);
        key.SetMinimumWidth(Dp(48));
        row.AddView(key, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(40))
        {
            LeftMargin = Dp(2), RightMargin = Dp(2), TopMargin = Dp(2), BottomMargin = Dp(2)
        });
    }

    void PaintKeyboardKey(SessionKey key, bool active)
    {
        key.Background = AndroidTheme.MakeInteractive(active ? KeyboardKeyActiveColor : KeyboardKeyColor,
            Dp(5), Color.ParseColor("#33FFFFFF"));
        key.Label.SetTextColor(KeyboardKeyTextColor);
        key.Indicator?.SetBackgroundColor(active ? Color.White : KeyboardKeyIndicatorColor);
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
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: !state));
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

    void ToggleKeyboard()
    {
        if (quickInputBar.Visibility == ViewStates.Visible || additionalKeyboardPanel.Visibility == ViewStates.Visible)
            HideQuickInput();
        else ShowQuickInput();
    }

    void ToggleKeyboardLayout()
    {
        if (additionalKeyboardPanel.Visibility == ViewStates.Visible) ShowQuickInput();
        else ShowAdditionalKeyboard();
    }

    void ShowAdditionalKeyboard()
    {
        if (session is not { CanSendInput: true, InputSuspended: false }) return;
        (GetSystemService(InputMethodService) as InputMethodManager)?
            .HideSoftInputFromWindow(quickInputEdit.WindowToken, HideSoftInputFlags.None);
        quickInputEdit.ClearFocus();
        quickInputBar.Visibility = ViewStates.Gone;
        additionalKeyboardPanel.Visibility = ViewStates.Visible;
        extraKeysBar.Visibility = ViewStates.Visible;
        keyboardLayoutSwitch.Label.Text = "ABC";
        ApplyResponsiveLayout();
        additionalKeyboardPanel.Post(() => ApplyResponsiveLayout());
    }

    void BuildAdditionalKeyboard()
    {
        additionalKeyboardPanel = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        additionalKeyboardPanel.Background = AndroidTheme.MakeRounded(KeyboardBarColor, Dp(12), KeyboardBorderColor, Dp(1));
        additionalKeyboardPanel.Elevation = Dp(6);
        additionalKeyboardPanel.SetPadding(Dp(4), Dp(6), Dp(4), Dp(6));

        void Row(params (string Label, Action Action, float Size)[] keys)
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            foreach (var (label, action, size) in keys)
            {
                var key = MakeKeyboardKey(label, action, false, size);
                key.SetPadding(Dp(2), 0, Dp(2), 0);
                row.AddView(key, new LinearLayout.LayoutParams(0, Dp(40), 1f)
                {
                    LeftMargin = Dp(2), RightMargin = Dp(2), TopMargin = Dp(2), BottomMargin = Dp(2)
                });
            }
            additionalKeyboardPanel.AddView(row, new LinearLayout.LayoutParams(-1, -2));
        }

        Row(("F1", () => SendTapKey(0x70, 0x3B, false), 12f), ("F2", () => SendTapKey(0x71, 0x3C, false), 12f),
            ("F3", () => SendTapKey(0x72, 0x3D, false), 12f), ("F4", () => SendTapKey(0x73, 0x3E, false), 12f),
            ("F5", () => SendTapKey(0x74, 0x3F, false), 12f), ("F6", () => SendTapKey(0x75, 0x40, false), 12f));
        Row(("F7", () => SendTapKey(0x76, 0x41, false), 12f), ("F8", () => SendTapKey(0x77, 0x42, false), 12f),
            ("F9", () => SendTapKey(0x78, 0x43, false), 12f), ("F10", () => SendTapKey(0x79, 0x44, false), 12f),
            ("F11", () => SendTapKey(0x7A, 0x57, false), 12f), ("F12", () => SendTapKey(0x7B, 0x58, false), 12f));
        Row(("←", () => SendTapKey(0x25, 0x4B, true), 17f), ("↑", () => SendTapKey(0x26, 0x48, true), 17f),
            ("↓", () => SendTapKey(0x28, 0x50, true), 17f), ("→", () => SendTapKey(0x27, 0x4D, true), 17f),
            ("Home", () => SendTapKey(0x24, 0x47, true), 10.5f), ("End", () => SendTapKey(0x23, 0x4F, true), 10.5f),
            ("PgUp", () => SendTapKey(0x21, 0x49, true), 10.5f), ("PgDn", () => SendTapKey(0x22, 0x51, true), 10.5f));
        Row(("Ins", () => SendTapKey(0x2D, 0x52, true), 10.5f), ("⌫", () => SendTapKey(0x08, 0x0E, false), 17f),
            ("↵", () => SendTapKey(0x0D, 0x1C, false), 17f), ("Space", () => SendTapKey(0x20, 0x39, false), 10.5f));
        Row(("1", () => SendTapKey(0x31, 0x02, false), 12f), ("2", () => SendTapKey(0x32, 0x03, false), 12f),
            ("3", () => SendTapKey(0x33, 0x04, false), 12f), ("4", () => SendTapKey(0x34, 0x05, false), 12f),
            ("5", () => SendTapKey(0x35, 0x06, false), 12f), ("6", () => SendTapKey(0x36, 0x07, false), 12f),
            ("7", () => SendTapKey(0x37, 0x08, false), 12f), ("8", () => SendTapKey(0x38, 0x09, false), 12f),
            ("9", () => SendTapKey(0x39, 0x0A, false), 12f), ("0", () => SendTapKey(0x30, 0x0B, false), 12f));
        Row(("-", () => SendTapKey(0xBD, 0x0C, false), 12f), ("=", () => SendTapKey(0xBB, 0x0D, false), 12f),
            ("[", () => SendTapKey(0xDB, 0x1A, false), 12f), ("]", () => SendTapKey(0xDD, 0x1B, false), 12f),
            ("\\", () => SendTapKey(0xDC, 0x2B, false), 12f), (";", () => SendTapKey(0xBA, 0x27, false), 12f),
            ("'", () => SendTapKey(0xDE, 0x28, false), 12f), (",", () => SendTapKey(0xBC, 0x33, false), 12f),
            (".", () => SendTapKey(0xBE, 0x34, false), 12f), ("/", () => SendTapKey(0xBF, 0x35, false), 12f));

        var frame = (FrameLayout)sessionRoot;
        var lp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Bottom | GravityFlags.CenterHorizontal,
            BottomMargin = Dp(8),
            LeftMargin = Dp(8),
            RightMargin = Dp(8)
        };
        int overlayIndex = frame.IndexOfChild(connectOverlay);
        if (overlayIndex < 0) frame.AddView(additionalKeyboardPanel, lp);
        else frame.AddView(additionalKeyboardPanel, overlayIndex, lp);
    }
}

sealed class SessionKey : FrameLayout
{
    public TextView Label { get; }
    public View? Indicator { get; }

    public SessionKey(Context context, string text, bool modifier, float textSizeSp = 12f) : base(context)
    {
        Clickable = true;
        Focusable = true;
        Label = new TextView(context) { Text = text, TextSize = textSizeSp, Gravity = GravityFlags.Center };
        Label.SetTextColor(Color.White);
        Label.SetIncludeFontPadding(false);
        var labelLp = new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Center
        };
        if (modifier) labelLp.BottomMargin = Dp(context, 5);
        AddView(Label, labelLp);
        if (modifier)
        {
            Indicator = new View(context);
            Indicator.SetBackgroundColor(Color.ParseColor("#99FFFFFF"));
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
