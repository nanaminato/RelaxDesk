using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Transport;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

[Activity(Exported = false, Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize |
        ConfigChanges.ScreenLayout | ConfigChanges.UiMode)]
public sealed partial class SettingsActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        AndroidStrings.Init(this);
        AndroidTheme.Init(this);
        DiagnosticLogPreference.Load(this);
        ShowSettings();
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        ShowSettings();
    }

    void ShowSettings()
    {
        var palette = AndroidTheme.GetPalette(this);
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        page.SetBackgroundColor(palette.PageBackground);
        page.SetOnApplyWindowInsetsListener(new MainActivity.InsetsListener((top, bottom, left, right) =>
            page.SetPadding(left, top, right, bottom)));

        var bar = new LinearLayout(this);
        bar.SetGravity(GravityFlags.CenterVertical);
        bar.SetBackgroundColor(palette.PageBackground);
        bar.SetPadding(Dp(6), Dp(8), Dp(12), Dp(8));
        var back = FluentUi.IconButton(this, palette, Resource.Drawable.ic_fluent_arrow_left_24,
            AndroidStrings.Get("settings_back"));
        back.Click += (_, _) => Finish();
        bar.AddView(back);
        var title = FluentUi.Text(this, AndroidStrings.Get("settings_title"), 22, palette.PrimaryText, semibold: true);
        title.SetPadding(Dp(6), 0, 0, 0);
        bar.AddView(title);
        page.AddView(bar);

        var scroll = new ScrollView(this) { FillViewport = true };
        var shell = new LinearLayout(this) { Orientation = Orientation.Vertical };
        shell.SetPadding(Dp(16), Dp(0), Dp(16), Dp(28));
        var metrics = Resources!.DisplayMetrics!;
        int targetWidth = Math.Min(Dp(760), Math.Max(1, metrics.WidthPixels - Dp(32)));
        scroll.AddView(shell, new FrameLayout.LayoutParams(targetWidth, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.CenterHorizontal
        });
        page.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));

        string currentLang = AndroidStrings.SupportedLanguages.FirstOrDefault(l => l.Code == AndroidStrings.CurrentLanguage).DisplayName ?? AndroidStrings.CurrentLanguage;
        string currentTheme = AndroidStrings.Get(AndroidTheme.LabelKey(AndroidTheme.CurrentMode));
        string currentPicture = AndroidStrings.Get(PictureModeKey(OriginalPicturePreference.ReadMode(this)));
        string[] audioKeys = ["audio_quality_auto", "audio_quality_saver", "audio_quality_standard", "audio_quality_high", "audio_quality_lossless"];
        int audioIdx = Math.Clamp((int)AudioQualityPreference.Read(this), 0, audioKeys.Length - 1);
        string currentAudio = AndroidStrings.Get(audioKeys[audioIdx]);

        LinearLayout? card = null;
        bool firstRow = true;
        void StartGroup(string key)
        {
            var header = FluentUi.SectionLabel(this, palette, AndroidStrings.Get(key));
            header.SetPadding(Dp(4), Dp(16), Dp(4), Dp(6));
            shell.AddView(header);
            card = new LinearLayout(this) { Orientation = Orientation.Vertical };
            card.Background = AndroidTheme.MakeRounded(palette.CardBackground, Dp(12), palette.CardStroke, Dp(1));
            card.Elevation = palette.IsLight ? Dp(1) : 0f;
            card.ClipToOutline = true;
            shell.AddView(card, new LinearLayout.LayoutParams(-1, -2));
            firstRow = true;
        }
        void AddOption(int iconResource, string key, string? subtitleText, Action action)
        {
            var owner = card!;
            if (!firstRow)
            {
                var rowDivider = new View(this);
                rowDivider.SetBackgroundColor(palette.CardStroke);
                owner.AddView(rowDivider, new LinearLayout.LayoutParams(-1, Dp(1))
                {
                    LeftMargin = Dp(62),
                    RightMargin = Dp(8)
                });
            }
            firstRow = false;

            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(Dp(14), Dp(10), Dp(10), Dp(10));
            row.SetMinimumHeight(Dp(62));
            row.Background = AndroidTheme.MakeInteractive(Color.Transparent, 0, palette.RippleColor);
            row.Click += (_, _) => action();

            row.AddView(FluentUi.IconTile(this, palette, iconResource, 36, 20),
                new LinearLayout.LayoutParams(Dp(36), Dp(36)) { RightMargin = Dp(12) });
            var textCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
            var label = new TextView(this) { Text = AndroidStrings.Get(key), TextSize = 15 };
            label.SetTextColor(palette.PrimaryText);
            textCol.AddView(label);
            if (!string.IsNullOrEmpty(subtitleText))
            {
                var sub = new TextView(this) { Text = subtitleText, TextSize = 12.5f };
                sub.SetTextColor(palette.SecondaryText);
                sub.SetPadding(0, Dp(2), 0, 0);
                textCol.AddView(sub);
            }
            row.AddView(textCol, new LinearLayout.LayoutParams(0, -2, 1f));
            row.AddView(FluentUi.Icon(this, Resource.Drawable.ic_fluent_chevron_right_24, palette.SecondaryText, 20),
                new LinearLayout.LayoutParams(Dp(20), Dp(20)) { LeftMargin = Dp(6) });
            owner.AddView(row, new LinearLayout.LayoutParams(-1, -2));
        }

        StartGroup("settings_group_appearance");
        AddOption(Resource.Drawable.ic_fluent_translate_24, "select_language", currentLang, ShowLanguageDialog);
        AddOption(Resource.Drawable.ic_fluent_palette_24, "select_theme", currentTheme, ShowThemeDialog);
        StartGroup("settings_group_connection");
        AddOption(Resource.Drawable.ic_fluent_image_24, "video_picture_mode", currentPicture, ShowPictureModeDialog);
        AddOption(Resource.Drawable.ic_fluent_swap_horiz_24, "video_transport",
            AndroidStrings.Get(TransportKey(VideoTransportPreference.Read(this))), ShowTransportDialog);
        AddOption(Resource.Drawable.ic_fluent_volume_up_24, "audio_quality", currentAudio, ShowAudioQualityDialog);
        StartGroup("settings_group_input");
        AddOption(Resource.Drawable.ic_fluent_keyboard_24, "external_keyboard_mode",
            AndroidStrings.Get(ExternalInputPreferences.ReadKeyboardPassthrough(this) ? "external_keyboard_passthrough" : "external_keyboard_local_ime"),
            ShowExternalKeyboardModeDialog);
        AddOption(Resource.Drawable.ic_fluent_mouse_24, "edge_auto_pan_title",
            AndroidStrings.Get(ExternalInputPreferences.ReadEdgeAutoPan(this) ? "session_state_on" : "session_state_off"),
            () =>
            {
                ExternalInputPreferences.WriteEdgeAutoPan(this, !ExternalInputPreferences.ReadEdgeAutoPan(this));
                ShowSettings();
            });
        var devices = InputDeviceMonitor.EnumerateDevices();
        string deviceSummary = devices.Count == 0
            ? AndroidStrings.Get("input_devices_none")
            : AndroidStrings.Format("input_devices_count", devices.Count);
        AddOption(Resource.Drawable.ic_fluent_info_24, "input_devices_title", deviceSummary, () => ShowInputDevicesDialog(devices));
        StartGroup("settings_group_relay");
        AddOption(Resource.Drawable.ic_fluent_dns_24, "relay_servers", AndroidStrings.Get("relay_servers_hint"),
            () => StartActivity(typeof(RelayServersActivity)));
        AddOption(Resource.Drawable.ic_fluent_bug_24, "diag_title", null, ShowDiagnosticsMenu);

        SetContentView(page);
        AndroidTheme.ApplyWindowChrome(this);
        page.RequestApplyInsets();
    }

    static string TransportKey(NetworkMode mode) => mode switch
    {
        NetworkMode.Tcp => "video_transport_tcp",
        NetworkMode.Udp => "video_transport_udp",
        _ => "video_transport_auto"
    };

    void ShowTransportDialog()
    {
        NetworkMode[] modes = [NetworkMode.Auto, NetworkMode.Tcp, NetworkMode.Udp];
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("video_transport"))!
            .SetSingleChoiceItems(modes.Select(m => AndroidStrings.Get(TransportKey(m))).ToArray(),
                Array.IndexOf(modes, VideoTransportPreference.Read(this)), (sender, e) =>
                {
                    var mode = modes[e.Which];
                    if (mode == NetworkMode.Udp && !MobileQuicDatagrams.Available)
                        Toast.MakeText(this, AndroidStrings.Get("diag_ice_runtime_quic_missing"), ToastLength.Long)?.Show();
                    else
                        VideoTransportPreference.Write(this, mode);
                    (sender as Dialog)?.Dismiss();
                    ShowSettings();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    static string PictureModeKey(AndroidPictureMode mode) => mode switch
    {
        AndroidPictureMode.Av1 => "video_picture_av1",
        AndroidPictureMode.Hevc => "video_picture_hevc",
        AndroidPictureMode.H264 => "video_picture_h264",
        AndroidPictureMode.RgbLossless => "video_original_picture",
        _ => "video_standard_picture"
    };

    void ShowPictureModeDialog()
    {
        AndroidPictureMode[] modes =
        [
            AndroidPictureMode.Auto,
            AndroidPictureMode.Av1,
            AndroidPictureMode.Hevc,
            AndroidPictureMode.H264,
            AndroidPictureMode.RgbLossless
        ];
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("video_picture_mode"))!
            .SetSingleChoiceItems(modes.Select(m => AndroidStrings.Get(PictureModeKey(m))).ToArray(),
                Array.IndexOf(modes, OriginalPicturePreference.ReadMode(this)), (sender, e) =>
                {
                    OriginalPicturePreference.WriteMode(this, modes[e.Which]);
                    (sender as Dialog)?.Dismiss();
                    ShowSettings();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowAudioQualityDialog()
    {
        string[] modes = ["audio_quality_auto", "audio_quality_saver", "audio_quality_standard",
            "audio_quality_high", "audio_quality_lossless"];
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("audio_quality"))!
            .SetSingleChoiceItems(modes.Select(AndroidStrings.Get).ToArray(), (int)AudioQualityPreference.Read(this), (sender, e) =>
            {
                AudioQualityPreference.Write(this, (SystemAudioQuality)e.Which);
                (sender as Dialog)?.Dismiss();
                ShowSettings();
            })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowLanguageDialog()
    {
        string[] labels = AndroidStrings.SupportedLanguages.Select(l => l.DisplayName).ToArray();
        int checkedIndex = Array.FindIndex(AndroidStrings.SupportedLanguages, l => l.Code == AndroidStrings.CurrentLanguage);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("select_language"))!
            .SetSingleChoiceItems(labels, checkedIndex, (sender, e) =>
            {
                AndroidStrings.SetLanguage(this, AndroidStrings.SupportedLanguages[e.Which].Code);
                (sender as Dialog)?.Dismiss();
                ShowSettings();
            })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowThemeDialog()
    {
        var modes = Enum.GetValues<AppThemeMode>();
        string[] labels = modes.Select(mode => AndroidStrings.Get(AndroidTheme.LabelKey(mode))).ToArray();
        int checkedIndex = Array.IndexOf(modes, AndroidTheme.CurrentMode);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("select_theme"))!
            .SetSingleChoiceItems(labels, checkedIndex, (sender, e) =>
            {
                AndroidTheme.SetMode(this, modes[e.Which]);
                (sender as Dialog)?.Dismiss();
                ShowSettings();
            })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowDiagnosticsMenu()
    {
        string[] items = [AndroidStrings.Get(DiagnosticLogPreference.Enabled ? "diag_disable_logging" : "diag_enable_logging"),
            AndroidStrings.Get("diag_keystore"), AndroidStrings.Get("diag_probe"), AndroidStrings.Get("diag_ice_runtime")];
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("diag_title"))!
            .SetItems(items, async (_, e) =>
            {
                if (e.Which == 0)
                {
                    DiagnosticLogPreference.SetEnabled(this, !DiagnosticLogPreference.Enabled);
                }
                else if (e.Which == 1)
                {
                    try
                    {
                        await Task.Run(DeviceKeyProbe.Run);
                        Toast.MakeText(this, AndroidStrings.Get("diag_keystore_ok"), ToastLength.Long)?.Show();
                    }
                    catch (Exception ex)
                    {
                        Toast.MakeText(this, AndroidStrings.Format("diag_keystore_fail", ex.GetType().Name), ToastLength.Long)?.Show();
                    }
                }
                else if (e.Which == 2)
                {
                    StartActivity(typeof(RemoteProbeActivity));
                }
                else if (e.Which == 3)
                {
                    string result = "diag_ice_runtime_ok";
                    try
                    {
                        await Task.Run(LibjuiceIceVideoPath.VerifyRuntime);
                        if (!MobileQuicDatagrams.Available) result = "diag_ice_runtime_quic_missing";
                    }
                    catch (Exception error) when (error is IOException or System.OperationCanceledException or DllNotFoundException or
                        EntryPointNotFoundException or BadImageFormatException or System.Net.Sockets.SocketException)
                    {
                        result = "diag_ice_runtime_gather_failed";
                        global::Android.Util.Log.Info("RelaxDesk", $"ice_runtime_check error_type={error.GetType().Name}");
                    }
                    global::Android.Util.Log.Info("RelaxDesk", $"ice_runtime_check result={result}");
                    if (!IsFinishing && !IsDestroyed)
                        Toast.MakeText(this, AndroidStrings.Get(result), ToastLength.Long)?.Show();
                }
            })!
            .Show();
    }

    void ShowExternalKeyboardModeDialog()
    {
        string[] labels =
        [
            AndroidStrings.Get("external_keyboard_passthrough"),
            AndroidStrings.Get("external_keyboard_local_ime")
        ];
        int checkedIndex = ExternalInputPreferences.ReadKeyboardPassthrough(this) ? 0 : 1;
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("external_keyboard_mode"))!
            .SetSingleChoiceItems(labels, checkedIndex, (sender, e) =>
            {
                ExternalInputPreferences.WriteKeyboardPassthrough(this, e.Which == 0);
                (sender as Dialog)?.Dismiss();
                ShowSettings();
            })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowInputDevicesDialog(List<InputDeviceSummary> devices)
    {
        string message = devices.Count == 0
            ? AndroidStrings.Get("input_devices_none")
            : string.Join("\n", devices.Select(d =>
            {
                List<string> tags = [];
                if (d.IsKeyboard) tags.Add(AndroidStrings.Get("input_device_keyboard"));
                if (d.IsMouse) tags.Add(AndroidStrings.Get("input_device_mouse"));
                if (d.IsTouchpad) tags.Add(AndroidStrings.Get("input_device_touchpad"));
                string origin = AndroidStrings.Get(d.IsExternal ? "input_device_external" : "input_device_builtin");
                return $"• {d.Name} ({string.Join(" / ", tags)}, {origin})";
            }));
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("input_devices_title"))!
            .SetMessage(message)!
            .SetPositiveButton(AndroidStrings.Get("ok"), (_, _) => { })!
            .Show();
    }

    int Dp(int dp) => (int)Math.Round(dp * Resources!.DisplayMetrics!.Density);
}
