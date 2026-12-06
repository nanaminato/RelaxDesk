using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using Android.Views;
using Android.Widget;
using RelaxDesk.Core;
using Orientation = Android.Widget.Orientation;

namespace RelaxDesk.Mobile;

[Activity(Exported = false, Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize |
        ConfigChanges.ScreenLayout | ConfigChanges.UiMode)]
public sealed class SettingsActivity : Activity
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
        bar.SetBackgroundColor(palette.AppBarBackground);
        bar.SetPadding(Dp(12), Dp(8), Dp(16), Dp(8));
        var back = new Button(this) { Text = "‹", TextSize = 24, ContentDescription = AndroidStrings.Get("settings_back") };
        back.SetTextColor(palette.ButtonNeutralText);
        back.Background = AndroidTheme.MakeRounded(palette.ButtonNeutralBg, Dp(18));
        back.Click += (_, _) => Finish();
        bar.AddView(back, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        var title = new TextView(this) { Text = AndroidStrings.Get("settings_title"), TextSize = 20 };
        title.SetTextColor(palette.PrimaryText);
        title.SetPadding(Dp(14), 0, 0, 0);
        bar.AddView(title);
        page.AddView(bar);

        var scroll = new ScrollView(this);
        var options = new LinearLayout(this) { Orientation = Orientation.Vertical };
        options.SetPadding(Dp(16), Dp(16), Dp(16), Dp(16));
        scroll.AddView(options);
        page.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));

        AddOption("select_language", ShowLanguageDialog);
        AddOption("select_theme", ShowThemeDialog);
        AddOption("video_picture_mode", ShowPictureModeDialog);
        AddOption("audio_quality", ShowAudioQualityDialog);
        AddOption("diag_title", ShowDiagnosticsMenu);
        SetContentView(page);
        AndroidTheme.ApplyWindowChrome(this);
        page.RequestApplyInsets();

        void AddOption(string key, Action action)
        {
            var button = new Button(this) { Text = AndroidStrings.Get(key), Gravity = GravityFlags.Start | GravityFlags.CenterVertical };
            button.SetAllCaps(false);
            button.SetTextColor(palette.PrimaryText);
            button.Background = AndroidTheme.MakeRounded(palette.CardBackground, Dp(12), palette.CardStroke, Dp(1));
            button.SetPadding(Dp(16), Dp(8), Dp(16), Dp(8));
            button.SetMinimumHeight(Dp(52));
            button.Click += (_, _) => action();
            options.AddView(button, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(8) });
        }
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
        string[] labels =
        [
            AndroidStrings.Get("theme_system"),
            AndroidStrings.Get("theme_light"),
            AndroidStrings.Get("theme_dark")
        ];
        int checkedIndex = AndroidTheme.CurrentMode switch
        {
            AppThemeMode.Light => 1,
            AppThemeMode.Dark => 2,
            _ => 0
        };
        AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("select_theme"))!
            .SetSingleChoiceItems(labels, checkedIndex, (sender, e) =>
            {
                var mode = e.Which switch
                {
                    1 => AppThemeMode.Light,
                    2 => AppThemeMode.Dark,
                    _ => AppThemeMode.System
                };
                AndroidTheme.SetMode(this, mode);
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
