using Android.App;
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
        var sheet = sessionMenu = new Dialog(this);
        sheet.DismissEvent += (_, _) =>
        {
            if (ReferenceEquals(sessionMenu, sheet)) sessionMenu = null;
        };
        sheet.RequestWindowFeature((int)WindowFeatures.NoTitle);

        var outer = new FrameLayout(this);
        outer.SetPadding(Dp(8), Dp(20), Dp(8), Dp(8) + insetBottom);
        var body = new LinearLayout(this) { Orientation = Orientation.Vertical };
        body.Background = AndroidTheme.MakeRounded(palette.CardBackground, Dp(20), palette.CardStroke, Dp(1));
        body.Elevation = Dp(8);
        body.SetPadding(Dp(16), Dp(10), Dp(16), Dp(14));
        var scroll = new ScrollView(this);
        scroll.AddView(body);
        outer.AddView(scroll, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent));

        var handle = new View(this);
        handle.Background = AndroidTheme.MakeRounded(palette.CardStroke, Dp(2));
        handle.LayoutParameters = new LinearLayout.LayoutParams(Dp(36), Dp(4)) { Gravity = GravityFlags.CenterHorizontal };
        body.AddView(handle);
        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(0, Dp(4), 0, Dp(2));
        header.AddView(FluentUi.Text(this, AndroidStrings.Get("Directory.MoreActions"), 19, palette.PrimaryText,
            semibold: true), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var close = FluentUi.IconButton(this, palette, Resource.Drawable.ic_fluent_dismiss_24,
            AndroidStrings.Get("cancel"), palette.SecondaryText, 40);
        close.Click += (_, _) => sheet.Dismiss();
        header.AddView(close, new LinearLayout.LayoutParams(Dp(40), Dp(40)));
        body.AddView(header);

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

        sheet.SetContentView(outer);
        var window = sheet.Window!;
        window.SetGravity(GravityFlags.Bottom | GravityFlags.CenterHorizontal);
        window.SetBackgroundDrawableResource(global::Android.Resource.Color.Transparent);
        sheet.Show();
        window.SetLayout(Math.Min(Resources!.DisplayMetrics!.WidthPixels, Dp(580)), ViewGroup.LayoutParams.WrapContent);
        FluentMotion.AnimateSheetIn(body);
    }
}
