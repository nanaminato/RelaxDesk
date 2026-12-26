using Android.App;
using RelaxDesk.Core.Clipboard;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    Dialog? sessionMenu;

    void ShowSessionMenu()
    {
        if (session is null || IsFinishing || IsDestroyed) return;
        ResetTouchInput();
        sessionMenu?.Dismiss();
        var palette = AndroidTheme.GetPalette(this);
        var sheet = sessionMenu = FluentUi.CreateBottomSheet(this, palette, AndroidStrings.Get("Directory.MoreActions"),
            insetBottom, out var body, out var sheetCard);
        sheet.DismissEvent += (_, _) =>
        {
            if (ReferenceEquals(sessionMenu, sheet)) sessionMenu = null;
        };

        void Section(string key)
        {
            var label = FluentUi.Text(this, AndroidStrings.Get(key), 12.5f, palette.SecondaryText, semibold: true);
            label.SetPadding(Dp(6), Dp(10), Dp(6), Dp(4));
            body.AddView(label);
        }
        void Row(int iconResource, string titleKey, string? state, Action action, bool chevron = false)
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(Dp(6), Dp(8), Dp(6), Dp(8));
            row.SetMinimumHeight(Dp(54));
            row.Background = AndroidTheme.MakeInteractive(Color.Transparent, Dp(10), palette.RippleColor);
            row.AddView(FluentUi.IconTile(this, palette, iconResource, 36, 20),
                new LinearLayout.LayoutParams(Dp(36), Dp(36)) { RightMargin = Dp(12) });
            row.AddView(FluentUi.Text(this, AndroidStrings.Get(titleKey), 15.5f, palette.PrimaryText,
                semibold: true), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            if (!string.IsNullOrEmpty(state))
            {
                var stateView = FluentUi.Text(this, state, 12.5f, palette.SecondaryText);
                stateView.SetPadding(Dp(8), 0, Dp(4), 0);
                row.AddView(stateView);
            }
            if (chevron)
                row.AddView(FluentUi.Icon(this, Resource.Drawable.ic_fluent_chevron_right_24, palette.SecondaryText, 20),
                    new LinearLayout.LayoutParams(Dp(20), Dp(20)));
            row.Click += (_, _) =>
            {
                sheet.Dismiss();
                action();
            };
            body.AddView(row, new LinearLayout.LayoutParams(-1, -2));
        }

        Section("session_menu_group_view");
        Row(Resource.Drawable.ic_fluent_image_24, "video_settings", null, () => videoBtn.PerformClick(), chevron: true);
        Row(Resource.Drawable.ic_fluent_desktop_24, "display_settings", null, () => displayBtn.PerformClick(), chevron: true);
        Row(Resource.Drawable.ic_fluent_refresh_24, "session_reset_zoom", null, () => resetZoomBtn.PerformClick(), chevron: true);
        Section("session_menu_group_audio");
        Row(Resource.Drawable.ic_fluent_volume_up_24, "session_audio",
            AndroidStrings.Get(audioMuted ? "session_audio_muted" : "session_audio_on"),
            () => audioToggleBtn.PerformClick());
        Row(Resource.Drawable.ic_fluent_bug_24, "session_realtime_metrics",
            AndroidStrings.Get(showHud ? "session_state_on" : "session_state_off"),
            () => hudToggleBtn.PerformClick());
        Row(Resource.Drawable.ic_fluent_info_24, "session_latency_details", null,
            () => { if (session is { } active) ShowLatencyDetails(active); }, chevron: true);
        Section("session_menu_group_tools");
        Row(Resource.Drawable.ic_fluent_copy_24, "session_clipboard_files", null, () => ShowShareMenu(), chevron: true);
        Row(Resource.Drawable.ic_fluent_keyboard_24, "keyboard_input_mode_title",
            AndroidStrings.Get(KeyboardInputModeLabelKey(
                ExternalInputPreferences.ReadKeyboardInputMode(this, deviceId),
                session?.SupportsTextInjectionPolicy == true)),
            ShowKeyboardInputModeDialog, chevron: true);
        if (deviceId != Guid.Empty && DeviceThumbnailStore.IsEnabled(this))
        {
            Row(Resource.Drawable.ic_fluent_camera_24, "session_capture_thumbnail", null,
                () => { if (session is { } active) CaptureDesktopThumbnail(active, manual: true); });
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            Row(Resource.Drawable.ic_fluent_mouse_24, "pointer_capture_title",
                AndroidStrings.Get(inputRouter?.IsPointerCaptured == true ? "session_state_on" : "session_state_off"),
                TogglePointerCapture);
        }

        FluentUi.ShowBottomSheet(this, sheet, sheetCard);
    }

    static string KeyboardInputModeLabelKey(RelaxDesk.Mobile.Media.Input.KeyboardInputMode mode, bool hostSupportsPolicy) => mode switch
    {
        RelaxDesk.Mobile.Media.Input.KeyboardInputMode.ScancodePreferred => hostSupportsPolicy
            ? "keyboard_input_mode_scancode"
            : "keyboard_input_mode_scancode_legacy",
        RelaxDesk.Mobile.Media.Input.KeyboardInputMode.TextInput => "keyboard_input_mode_text",
        _ => "keyboard_input_mode_auto"
    };

    void ShowKeyboardInputModeDialog()
    {
        RelaxDesk.Mobile.Media.Input.KeyboardInputMode[] modes =
        [
            RelaxDesk.Mobile.Media.Input.KeyboardInputMode.Auto,
            RelaxDesk.Mobile.Media.Input.KeyboardInputMode.ScancodePreferred,
            RelaxDesk.Mobile.Media.Input.KeyboardInputMode.TextInput
        ];
        bool hostSupportsPolicy = session?.SupportsTextInjectionPolicy == true;
        var current = ExternalInputPreferences.ReadKeyboardInputMode(this, deviceId);
        var builder = AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("keyboard_input_mode_title"))!
            .SetSingleChoiceItems(modes.Select(m => AndroidStrings.Get(KeyboardInputModeLabelKey(m, hostSupportsPolicy))).ToArray(),
                Math.Max(0, Array.IndexOf(modes, current)), (sender, e) =>
                {
                    ExternalInputPreferences.WriteKeyboardInputMode(this, deviceId, modes[e.Which]);
                    ApplyExternalInputPreferences();
                    (sender as Dialog)?.Dismiss();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!;
        if (session?.Transfers?.CanWriteText == true)
        {
            builder.SetNeutralButton(AndroidStrings.Get("send_text_to_remote_clipboard"), (_, _) => ShowSendTextToClipboardDialog());
        }
        builder.Show();
    }

    long clipboardDialog;

    async Task SendClipboardSnapshot(SessionTransfers target, string value, long dialog)
    {
        if (session?.Transfers != target || clipboardDialog != dialog || !foreground) return;
        ShareMessage("clipboard_sending");
        var result = await target.WriteTextAsync(value);
        if (session?.Transfers != target || clipboardDialog != dialog || !foreground || IsFinishing || IsDestroyed) return;
        ShareMessage(result switch
        {
            ClipboardWriteResult.Written => "clipboard_written",
            ClipboardWriteResult.Rejected => "clipboard_rejected",
            _ => "clipboard_unknown"
        });
    }

    void ShowSendTextToClipboardDialog()
    {
        if (session?.Transfers is not { CanWriteText: true } target || IsFinishing || IsDestroyed) return;
        long dialog = ++clipboardDialog;
        var input = new EditText(this)
        {
            Hint = AndroidStrings.Get("send_text_to_remote_clipboard_hint")
        };
        input.SetMinLines(2);
        input.SetMaxLines(6);
        int pad = Dp(16);
        var container = new FrameLayout(this);
        container.SetPadding(pad, Dp(8), pad, 0);
        container.AddView(input, new FrameLayout.LayoutParams(-1, -2));

        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("send_text_to_remote_clipboard"))!
            .SetMessage(AndroidStrings.Get("send_text_to_remote_clipboard_notice"))!
            .SetView(container)!
            .SetPositiveButton(AndroidStrings.Get("send_text_to_remote_clipboard_action"), async (_, _) =>
            {
                string? value = input.Text;
                if (string.IsNullOrEmpty(value)) return;
                await SendClipboardSnapshot(target, value, dialog);
            })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }
}
