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

        // Fluent 2 Top AppBar with subtle divider
        var bar = new LinearLayout(this);
        bar.SetGravity(GravityFlags.CenterVertical);
        bar.SetBackgroundColor(palette.AppBarBackground);
        bar.SetPadding(Dp(12), Dp(10), Dp(16), Dp(10));
        var back = new Button(this) { Text = "‹", TextSize = 22, ContentDescription = AndroidStrings.Get("settings_back") };
        back.SetTextColor(palette.PrimaryText);
        back.Background = AndroidTheme.MakeInteractive(palette.ButtonNeutralBg, Dp(8), palette.RippleColor, palette.CardStroke, Dp(1));
        back.SetPadding(0, 0, 0, 0);
        back.Click += (_, _) => Finish();
        bar.AddView(back, new LinearLayout.LayoutParams(Dp(40), Dp(40)));
        var title = new TextView(this) { Text = AndroidStrings.Get("settings_title"), TextSize = 20 };
        title.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        title.SetTextColor(palette.PrimaryText);
        title.SetPadding(Dp(14), 0, 0, 0);
        bar.AddView(title);
        page.AddView(bar);

        var divider = new View(this);
        divider.SetBackgroundColor(palette.AppBarDivider);
        page.AddView(divider, new LinearLayout.LayoutParams(-1, Dp(1)));

        var scroll = new ScrollView(this);
        var shell = new LinearLayout(this) { Orientation = Orientation.Vertical };
        shell.SetPadding(Dp(16), Dp(16), Dp(16), Dp(24));
        scroll.AddView(shell);
        page.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));

        // Grouped Fluent 2 Settings Card
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.Background = AndroidTheme.MakeRounded(palette.CardBackground, Dp(12), palette.CardStroke, Dp(1));
        card.Elevation = palette.IsLight ? Dp(1) : 0f;
        card.ClipToOutline = true;
        shell.AddView(card, new LinearLayout.LayoutParams(-1, -2));

        string currentLang = AndroidStrings.SupportedLanguages.FirstOrDefault(l => l.Code == AndroidStrings.CurrentLanguage).DisplayName ?? AndroidStrings.CurrentLanguage;
        string currentTheme = AndroidStrings.Get(AndroidTheme.LabelKey(AndroidTheme.CurrentMode));
        string currentPicture = AndroidStrings.Get(OriginalPicturePreference.Read(this) ? "video_original_picture" : "video_standard_picture");
        string[] audioKeys = ["audio_quality_auto", "audio_quality_saver", "audio_quality_standard", "audio_quality_high", "audio_quality_lossless"];
        int audioIdx = Math.Clamp((int)AudioQualityPreference.Read(this), 0, audioKeys.Length - 1);
        string currentAudio = AndroidStrings.Get(audioKeys[audioIdx]);

        bool firstRow = true;
        AddOption("select_language", currentLang, ShowLanguageDialog);
        AddOption("select_theme", currentTheme, ShowThemeDialog);
        AddOption("video_picture_mode", currentPicture, ShowPictureModeDialog);
        AddOption("video_transport", AndroidStrings.Get(TransportKey(VideoTransportPreference.Read(this))), ShowTransportDialog);
        AddOption("audio_quality", currentAudio, ShowAudioQualityDialog);
        AddOption("relay_servers", AndroidStrings.Get("relay_servers_hint"), () => StartActivity(typeof(RelayServersActivity)));
        AddOption("diag_title", null, ShowDiagnosticsMenu);

        SetContentView(page);
        AndroidTheme.ApplyWindowChrome(this);
        page.RequestApplyInsets();

        void AddOption(string key, string? subtitleText, Action action)
        {
            if (!firstRow)
            {
                var rowDivider = new View(this);
                rowDivider.SetBackgroundColor(palette.CardStroke);
                var divLp = new LinearLayout.LayoutParams(-1, Dp(1)) { LeftMargin = Dp(16), RightMargin = Dp(16) };
                card.AddView(rowDivider, divLp);
            }
            firstRow = false;

            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
            row.SetMinimumHeight(Dp(56));
            row.Background = AndroidTheme.MakeInteractive(Color.Transparent, 0, palette.RippleColor);
            row.Click += (_, _) => action();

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

            var chevron = new TextView(this) { Text = "›", TextSize = 20 };
            chevron.SetTextColor(palette.SecondaryText);
            chevron.SetPadding(Dp(12), 0, 0, 0);
            row.AddView(chevron, new LinearLayout.LayoutParams(-2, -2));

            card.AddView(row, new LinearLayout.LayoutParams(-1, -2));
        }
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

    void ShowPictureModeDialog()
    {
        string[] modes = [AndroidStrings.Get("video_standard_picture"), AndroidStrings.Get("video_original_picture")];
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("video_picture_mode"))!
            .SetSingleChoiceItems(modes, OriginalPicturePreference.Read(this) ? 1 : 0, (sender, e) =>
            {
                OriginalPicturePreference.Write(this, e.Which == 1);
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

    int Dp(int dp) => (int)Math.Round(dp * Resources!.DisplayMetrics!.Density);
}
