using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

namespace RelaxDesk.Mobile;

[Activity(Exported = false, Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize |
        ConfigChanges.ScreenLayout | ConfigChanges.UiMode)]
public sealed partial class SettingsActivity : Activity
{
    ScrollView? settingsScroll;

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
        int previousScrollY = settingsScroll?.ScrollY ?? 0;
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

        var scroll = FluentUi.CreateScrollView(this, fillViewport: true);
        settingsScroll = scroll;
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
        var pictureMode = OriginalPicturePreference.ReadMode(this);
        string currentPicture = AndroidStrings.Get(PictureModeKey(pictureMode));
        string[] audioKeys = ["audio_quality_auto", "audio_quality_saver", "audio_quality_standard", "audio_quality_high", "audio_quality_lossless"];
        int audioIdx = Math.Clamp((int)AudioQualityPreference.Read(this), 0, audioKeys.Length - 1);
        string currentAudio = AndroidStrings.Get(audioKeys[audioIdx]);
        var videoPrefs = AndroidConnectionPreferences.ReadVideoPreferences(this);
        var videoProfile = AndroidConnectionPreferences.ReadVideoProfile(this);
        var currentPreset = AndroidConnectionPreferences.DetectPreset(this);
        var thumbnailMode = DeviceThumbnailStore.GetMode(this);
        int thumbnailCount = DeviceThumbnailStore.Count(this);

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
        AddOption(Resource.Drawable.ic_fluent_desktop_24, "settings_thumbnail_source",
            AndroidStrings.Get(ThumbnailModeKey(thumbnailMode)), ShowThumbnailModeDialog);
        AddOption(Resource.Drawable.ic_fluent_delete_24, "settings_clear_thumbnails",
            thumbnailCount == 0
                ? AndroidStrings.Get("settings_thumbnails_empty")
                : AndroidStrings.Format("settings_thumbnails_count", thumbnailCount),
            () =>
            {
                int cleared = DeviceThumbnailStore.ClearAll(this);
                Toast.MakeText(this, cleared > 0
                    ? AndroidStrings.Format("settings_thumbnails_cleared", cleared)
                    : AndroidStrings.Get("settings_thumbnails_empty"), ToastLength.Short)?.Show();
                ShowSettings();
            });

        StartGroup("settings_group_connection");
        AddOption(Resource.Drawable.ic_fluent_check_circle_24, "settings_experience_preset",
            AndroidStrings.Get(PresetKey(currentPreset)), ShowExperiencePresetDialog);
        AddOption(Resource.Drawable.ic_fluent_image_24, "video_picture_mode", currentPicture, ShowPictureModeDialog);
        if (pictureMode == AndroidPictureMode.Auto)
        {
            AddOption(Resource.Drawable.ic_fluent_refresh_24, "video_auto_codec_priority",
                AndroidStrings.Get(CodecPriorityKey(videoProfile.CodecPriority)), ShowCodecPriorityDialog);
        }
        AddOption(Resource.Drawable.ic_fluent_swap_horiz_24, "video_transport",
            AndroidStrings.Get(TransportKey(VideoTransportPreference.Read(this))), ShowTransportDialog);
        AddOption(Resource.Drawable.ic_fluent_volume_up_24, "audio_quality", currentAudio, ShowAudioQualityDialog);

        if (pictureMode != AndroidPictureMode.RgbLossless)
        {
            StartGroup("settings_group_video_advanced");
            AddOption(Resource.Drawable.ic_fluent_settings_24, "video_fps", $"{videoPrefs.FramesPerSecond} FPS", ShowFrameRateDialog);
            AddOption(Resource.Drawable.ic_fluent_settings_24, "video_bitrate", $"{videoPrefs.Bitrate / 1_000_000d:0.##} Mbps", ShowBitrateDialog);
            AddOption(Resource.Drawable.ic_fluent_desktop_24, "video_resolution", FormatResolution(videoPrefs.MaximumHeight), ShowResolutionDialog);
            AddOption(Resource.Drawable.ic_fluent_refresh_24, "video_auto",
                AndroidStrings.Get(videoPrefs.Automatic ? "session_state_on" : "session_state_off"),
                () =>
                {
                    AndroidConnectionPreferences.WriteVideoPreferences(this, videoPrefs with { Automatic = !videoPrefs.Automatic });
                    ShowSettings();
                });
            if (videoPrefs.Automatic)
            {
                AddOption(Resource.Drawable.ic_fluent_desktop_24, "video_auto_resolution",
                    AndroidStrings.Get(videoPrefs.AllowResolutionReduction ? "session_state_on" : "session_state_off"),
                    () =>
                    {
                        AndroidConnectionPreferences.WriteVideoPreferences(this, videoPrefs with { AllowResolutionReduction = !videoPrefs.AllowResolutionReduction });
                        ShowSettings();
                    });
            }
            AddOption(Resource.Drawable.ic_fluent_settings_24, "video_encoder_preference",
                AndroidStrings.Get(EncoderPreferenceKey(videoProfile.Encoder)), ShowEncoderPreferenceDialog);
            AddOption(Resource.Drawable.ic_fluent_settings_24, "video_gop_seconds",
                FormatGop(videoProfile.GopSeconds), ShowGopDialog);
            AddOption(Resource.Drawable.ic_fluent_settings_24, "video_rate_control",
                AndroidStrings.Get(RateControlKey(videoProfile.RateControl)), ShowRateControlDialog);
            if (videoProfile.RateControl == VideoRateControlPreference.ConstantQuality)
            {
                AddOption(Resource.Drawable.ic_fluent_settings_24, "video_quality_qp",
                    FormatQp(videoProfile.QualityQp), ShowQualityQpDialog);
            }
        }
        StartGroup("settings_group_input");
        AddOption(Resource.Drawable.ic_fluent_keyboard_24, "keyboard_input_mode_title",
            AndroidStrings.Get(KeyboardInputModeKey(ExternalInputPreferences.ReadKeyboardInputMode(this))),
            ShowKeyboardInputModeDialog);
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
        if (previousScrollY > 0)
            scroll.Post(() => scroll.ScrollTo(0, previousScrollY));
    }

    static string ThumbnailModeKey(ThumbnailSourceMode mode) => mode switch
    {
        ThumbnailSourceMode.Automatic => "thumbnail_mode_auto",
        ThumbnailSourceMode.Manual => "thumbnail_mode_manual",
        ThumbnailSourceMode.Off => "thumbnail_mode_off",
        _ => "thumbnail_mode_wallpaper"
    };

    void ShowThumbnailModeDialog()
    {
        ThumbnailSourceMode[] modes =
        [
            ThumbnailSourceMode.Wallpaper,
            ThumbnailSourceMode.Automatic,
            ThumbnailSourceMode.Manual,
            ThumbnailSourceMode.Off
        ];
        var current = DeviceThumbnailStore.GetMode(this);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("settings_thumbnail_source"))!
            .SetSingleChoiceItems(modes.Select(m => AndroidStrings.Get(ThumbnailModeKey(m))).ToArray(),
                Math.Max(0, Array.IndexOf(modes, current)), (sender, e) =>
                {
                    var selected = modes[e.Which];
                    DeviceThumbnailStore.SetMode(this, selected);
                    (sender as Dialog)?.Dismiss();
                    ShowSettings();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    static string PresetKey(AndroidExperiencePreset preset) => preset switch
    {
        AndroidExperiencePreset.Balanced => "preset_balanced",
        AndroidExperiencePreset.LowLatency => "preset_low_latency",
        AndroidExperiencePreset.CrispOffice => "preset_crisp_office",
        AndroidExperiencePreset.BandwidthSaver => "preset_bandwidth_saver",
        AndroidExperiencePreset.Compatibility => "preset_compatibility",
        _ => "preset_custom"
    };

    static string CodecPriorityKey(AutoCodecPriority priority) => priority switch
    {
        AutoCodecPriority.HevcAv1H264 => "video_auto_codec_priority_hevc_av1_h264",
        AutoCodecPriority.HevcH264 => "video_auto_codec_priority_hevc_h264",
        AutoCodecPriority.H264Hevc => "video_auto_codec_priority_h264_hevc",
        _ => "video_auto_codec_priority_av1_hevc_h264"
    };

    static string EncoderPreferenceKey(VideoEncoderPreference encoder) => encoder switch
    {
        VideoEncoderPreference.HardwarePreferred => "video_encoder_hardware",
        VideoEncoderPreference.SoftwareOnly => "video_encoder_software",
        _ => "video_encoder_auto"
    };

    static string RateControlKey(VideoRateControlPreference rateControl) => rateControl switch
    {
        VideoRateControlPreference.ConstantBitrate => "video_rate_control_cbr",
        VideoRateControlPreference.ConstrainedVariableBitrate => "video_rate_control_peak_vbr",
        VideoRateControlPreference.ConstantQuality => "video_rate_control_constant_quality",
        _ => "video_rate_control_auto"
    };

    static string FormatResolution(int? height) => height switch
    {
        null => AndroidStrings.Get("video_resolution_original"),
        2160 => "4K",
        _ => $"{height}p"
    };

    static string FormatGop(int seconds) => seconds == 0
        ? AndroidStrings.Get("video_gop_auto")
        : AndroidStrings.Format("video_gop_seconds_value", seconds);

    static string FormatQp(int qp) => qp == 0
        ? AndroidStrings.Get("video_quality_qp_default")
        : $"QP {qp}";

    void ShowExperiencePresetDialog()
    {
        AndroidExperiencePreset[] presets =
        [
            AndroidExperiencePreset.Balanced,
            AndroidExperiencePreset.LowLatency,
            AndroidExperiencePreset.CrispOffice,
            AndroidExperiencePreset.BandwidthSaver,
            AndroidExperiencePreset.Compatibility
        ];
        var current = AndroidConnectionPreferences.DetectPreset(this);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("settings_experience_preset"))!
            .SetSingleChoiceItems(presets.Select(p => AndroidStrings.Get(PresetKey(p))).ToArray(),
                Array.IndexOf(presets, current), (sender, e) =>
                {
                    AndroidConnectionPreferences.ApplyPreset(this, presets[e.Which]);
                    (sender as Dialog)?.Dismiss();
                    ShowSettings();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowCodecPriorityDialog()
    {
        var priorities = AndroidConnectionPreferences.CodecPriorities;
        var profile = AndroidConnectionPreferences.ReadVideoProfile(this);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("video_auto_codec_priority"))!
            .SetSingleChoiceItems(priorities.Select(p => AndroidStrings.Get(CodecPriorityKey(p))).ToArray(),
                Math.Max(0, Array.IndexOf(priorities, profile.CodecPriority)), (sender, e) =>
                {
                    AndroidConnectionPreferences.WriteVideoProfile(this, profile with { CodecPriority = priorities[e.Which] });
                    (sender as Dialog)?.Dismiss();
                    ShowSettings();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowFrameRateDialog()
    {
        var rates = AndroidConnectionPreferences.FrameRates;
        var current = AndroidConnectionPreferences.ReadVideoPreferences(this);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("video_fps"))!
            .SetSingleChoiceItems(rates.Select(r => $"{r} FPS").ToArray(),
                Math.Max(0, Array.IndexOf(rates, current.FramesPerSecond)), (sender, e) =>
                {
                    AndroidConnectionPreferences.WriteVideoPreferences(this, current with { FramesPerSecond = rates[e.Which] });
                    (sender as Dialog)?.Dismiss();
                    ShowSettings();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowBitrateDialog()
    {
        var bitrates = AndroidConnectionPreferences.Bitrates;
        var current = AndroidConnectionPreferences.ReadVideoPreferences(this);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("video_bitrate"))!
            .SetSingleChoiceItems(bitrates.Select(b => $"{b / 1_000_000d:0.##} Mbps").ToArray(),
                Math.Max(0, Array.IndexOf(bitrates, current.Bitrate)), (sender, e) =>
                {
                    AndroidConnectionPreferences.WriteVideoPreferences(this, current with { Bitrate = bitrates[e.Which] });
                    (sender as Dialog)?.Dismiss();
                    ShowSettings();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowResolutionDialog()
    {
        var heights = AndroidConnectionPreferences.MaximumHeights;
        var current = AndroidConnectionPreferences.ReadVideoPreferences(this);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("video_resolution"))!
            .SetSingleChoiceItems(heights.Select(FormatResolution).ToArray(),
                Math.Max(0, Array.IndexOf(heights, current.MaximumHeight)), (sender, e) =>
                {
                    AndroidConnectionPreferences.WriteVideoPreferences(this, current with { MaximumHeight = heights[e.Which] });
                    (sender as Dialog)?.Dismiss();
                    ShowSettings();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowEncoderPreferenceDialog()
    {
        VideoEncoderPreference[] encoders = [VideoEncoderPreference.Auto, VideoEncoderPreference.HardwarePreferred, VideoEncoderPreference.SoftwareOnly];
        var profile = AndroidConnectionPreferences.ReadVideoProfile(this);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("video_encoder_preference"))!
            .SetSingleChoiceItems(encoders.Select(enc => AndroidStrings.Get(EncoderPreferenceKey(enc))).ToArray(),
                Math.Max(0, Array.IndexOf(encoders, profile.Encoder)), (sender, e) =>
                {
                    AndroidConnectionPreferences.WriteVideoProfile(this, profile with { Encoder = encoders[e.Which] });
                    (sender as Dialog)?.Dismiss();
                    ShowSettings();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowGopDialog()
    {
        var options = AndroidConnectionPreferences.GopSecondsOptions;
        var profile = AndroidConnectionPreferences.ReadVideoProfile(this);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("video_gop_seconds"))!
            .SetSingleChoiceItems(options.Select(FormatGop).ToArray(),
                Math.Max(0, Array.IndexOf(options, profile.GopSeconds)), (sender, e) =>
                {
                    AndroidConnectionPreferences.WriteVideoProfile(this, profile with { GopSeconds = options[e.Which] });
                    (sender as Dialog)?.Dismiss();
                    ShowSettings();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowRateControlDialog()
    {
        VideoRateControlPreference[] modes =
        [
            VideoRateControlPreference.Auto,
            VideoRateControlPreference.ConstantBitrate,
            VideoRateControlPreference.ConstrainedVariableBitrate,
            VideoRateControlPreference.ConstantQuality
        ];
        var profile = AndroidConnectionPreferences.ReadVideoProfile(this);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("video_rate_control"))!
            .SetSingleChoiceItems(modes.Select(m => AndroidStrings.Get(RateControlKey(m))).ToArray(),
                Math.Max(0, Array.IndexOf(modes, profile.RateControl)), (sender, e) =>
                {
                    AndroidConnectionPreferences.WriteVideoProfile(this, profile with { RateControl = modes[e.Which] });
                    (sender as Dialog)?.Dismiss();
                    ShowSettings();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
    }

    void ShowQualityQpDialog()
    {
        var options = AndroidConnectionPreferences.QualityQpOptions;
        var profile = AndroidConnectionPreferences.ReadVideoProfile(this);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("video_quality_qp"))!
            .SetSingleChoiceItems(options.Select(FormatQp).ToArray(),
                Math.Max(0, Array.IndexOf(options, profile.QualityQp)), (sender, e) =>
                {
                    AndroidConnectionPreferences.WriteVideoProfile(this, profile with { QualityQp = options[e.Which] });
                    (sender as Dialog)?.Dismiss();
                    ShowSettings();
                })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
            .Show();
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

    static string KeyboardInputModeKey(RelaxDesk.Mobile.Media.Input.KeyboardInputMode mode) => mode switch
    {
        RelaxDesk.Mobile.Media.Input.KeyboardInputMode.ScancodePreferred => "keyboard_input_mode_scancode",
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
        var current = ExternalInputPreferences.ReadKeyboardInputMode(this);
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("keyboard_input_mode_title"))!
            .SetSingleChoiceItems(modes.Select(m => AndroidStrings.Get(KeyboardInputModeKey(m))).ToArray(),
                Math.Max(0, Array.IndexOf(modes, current)), (sender, e) =>
                {
                    ExternalInputPreferences.WriteKeyboardInputMode(this, modes[e.Which]);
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
