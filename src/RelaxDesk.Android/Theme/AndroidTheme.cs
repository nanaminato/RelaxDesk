using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using RelaxDesk.Core.Presentation;

namespace RelaxDesk.Mobile;

internal enum AppThemeMode
{
    System,
    Light,
    Dark,
    Forest,
    Peach
}

internal readonly record struct ThemePalette(
    bool IsLight,
    Color PageBackground,
    Color AppBarBackground,
    Color AppBarDivider,
    Color CardBackground,
    Color CardStroke,
    Color PrimaryText,
    Color SecondaryText,
    Color HintText,
    Color ButtonNeutralBg,
    Color ButtonNeutralText,
    Color AccentBg,
    Color AccentText,
    Color AccentSubtleBg,
    Color AccentSubtleText,
    Color DangerBg,
    Color DangerText,
    Color OverlayScrim,
    Color SessionPillBg,
    Color SessionPillStroke,
    Color SessionButtonBg,
    Color SessionButtonText,
    Color ExtraKeysBarBg,
    Color KeyBg,
    Color KeyText,
    Color HudBg,
    Color HudText,
    Color RippleColor,
    Color SuccessSubtleBg,
    Color SuccessSubtleText,
    Color WarningSubtleBg,
    Color WarningSubtleText,
    Color DangerSubtleBg,
    Color DangerSubtleText);

internal static class AndroidTheme
{
    const string PrefsName = "relaxdesk_settings_v1";
    const string KeyTheme = "theme_mode";

    static readonly ThemePalette LightPalette = MakePalette(AppearanceTheme.Light);
    static readonly ThemePalette DarkPalette = MakePalette(AppearanceTheme.Dark);
    static readonly ThemePalette ForestPalette = MakePalette(AppearanceTheme.Forest);
    static readonly ThemePalette PeachPalette = MakePalette(AppearanceTheme.Peach);

    static ThemePalette MakePalette(AppearanceTheme theme)
    {
        var p = AppearancePalette.For(theme);
        var s = SemanticPalette.For(theme);
        bool light = theme != AppearanceTheme.Dark;
        Color successBg = Color.ParseColor(s.StatusSuccessHalo);
        Color successText = Color.ParseColor(s.SuccessText);
        Color warningBg = Color.ParseColor(s.StatusWarningHalo);
        Color warningText = Color.ParseColor(s.WarningText);
        Color dangerSubtleBg = Color.ParseColor(s.DangerSurface);
        Color dangerSubtleText = Color.ParseColor(s.DangerText);
        return new(
            IsLight: light,
            PageBackground: Color.ParseColor(p.Background),
            AppBarBackground: Color.ParseColor(p.Surface),
            AppBarDivider: Color.ParseColor(p.Border),
            CardBackground: Color.ParseColor(p.Surface),
            CardStroke: Color.ParseColor(p.Border),
            PrimaryText: Color.ParseColor(p.Text),
            SecondaryText: Color.ParseColor(p.Secondary),
            HintText: Color.ParseColor(p.Muted),
            ButtonNeutralBg: Color.ParseColor(p.Button),
            ButtonNeutralText: Color.ParseColor(p.Text),
            AccentBg: Color.ParseColor(p.Accent),
            AccentText: Color.White,
            AccentSubtleBg: Color.ParseColor(p.Selection),
            AccentSubtleText: Color.ParseColor(p.AccentText),
            DangerBg: Color.ParseColor(s.DangerFill),
            DangerText: Color.White,
            OverlayScrim: Color.ParseColor(p.Background),
            SessionPillBg: Color.ParseColor(p.Surface),
            SessionPillStroke: Color.ParseColor(p.Border),
            SessionButtonBg: Color.ParseColor(p.Button),
            SessionButtonText: Color.ParseColor(p.Text),
            ExtraKeysBarBg: Color.ParseColor(p.Layer),
            KeyBg: Color.ParseColor(p.Button),
            KeyText: Color.ParseColor(p.Text),
            HudBg: Color.ParseColor(p.Surface),
            HudText: Color.ParseColor(p.AccentText),
            RippleColor: Color.ParseColor(light ? "#1A000000" : "#29FFFFFF"),
            SuccessSubtleBg: successBg,
            SuccessSubtleText: successText,
            WarningSubtleBg: warningBg,
            WarningSubtleText: warningText,
            DangerSubtleBg: dangerSubtleBg,
            DangerSubtleText: dangerSubtleText);
    }

    static AppThemeMode currentMode = AppThemeMode.System;

    public static AppThemeMode CurrentMode => currentMode;

    public static void Init(Context context)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        string? saved = prefs?.GetString(KeyTheme, null);
        currentMode = saved switch
        {
            "light" => AppThemeMode.Light,
            "dark" => AppThemeMode.Dark,
            "forest" => AppThemeMode.Forest,
            "peach" => AppThemeMode.Peach,
            _ => AppThemeMode.System
        };
    }

    public static void SetMode(Context context, AppThemeMode mode)
    {
        currentMode = mode;
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutString(KeyTheme, mode switch
        {
            AppThemeMode.Light => "light",
            AppThemeMode.Dark => "dark",
            AppThemeMode.Forest => "forest",
            AppThemeMode.Peach => "peach",
            _ => "system"
        });
        editor?.Apply();
    }

    public static bool IsLight(Context context) => currentMode switch
    {
        AppThemeMode.Light or AppThemeMode.Forest or AppThemeMode.Peach => true,
        AppThemeMode.Dark => false,
        _ => ((context.Resources?.Configuration?.UiMode ?? UiMode.NightUndefined) & UiMode.NightMask) != UiMode.NightYes
    };

    public static ThemePalette GetPalette(Context context) => currentMode switch
    {
        AppThemeMode.Forest => ForestPalette,
        AppThemeMode.Peach => PeachPalette,
        _ => IsLight(context) ? LightPalette : DarkPalette
    };

    public static string LabelKey(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Light => "theme_light",
        AppThemeMode.Dark => "theme_dark",
        AppThemeMode.Forest => "theme_forest",
        AppThemeMode.Peach => "theme_peach",
        _ => "theme_system"
    };

    public static AlertDialog.Builder CreateDialogBuilder(Context context)
    {
        int themeResId = IsLight(context)
            ? global::Android.Resource.Style.ThemeDeviceDefaultLightDialogAlert
            : global::Android.Resource.Style.ThemeDeviceDefaultDialogAlert;
        return new AlertDialog.Builder(context, themeResId);
    }

    public static void ApplyWindowChrome(Activity activity, bool immersiveDark = false)
    {
        var window = activity.Window;
        if (window is null) return;

        bool light = !immersiveDark && IsLight(activity);
        var palette = GetPalette(activity);
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35))
            {
                window.SetDecorFitsSystemWindows(false);
#pragma warning disable CA1422
                window.SetStatusBarColor(immersiveDark ? Color.Black : Color.Transparent);
                window.SetNavigationBarColor(immersiveDark ? Color.Black : Color.Transparent);
#pragma warning restore CA1422
            }
            var controller = window.InsetsController;
            if (controller is not null)
            {
                int mask = (int)(WindowInsetsControllerAppearance.LightStatusBars | WindowInsetsControllerAppearance.LightNavigationBars);
                controller.SetSystemBarsAppearance(light ? mask : 0, mask);
            }
        }
        else
        {
#pragma warning disable CA1422, CS0618
            window.SetStatusBarColor(immersiveDark ? Color.Black : palette.PageBackground);
            window.SetNavigationBarColor(immersiveDark ? Color.Black : palette.PageBackground);
            var decor = window.DecorView;
            var flags = decor.SystemUiFlags;
            if (light)
                flags |= SystemUiFlags.LightStatusBar | SystemUiFlags.LightNavigationBar;
            else
                flags &= ~(SystemUiFlags.LightStatusBar | SystemUiFlags.LightNavigationBar);
            decor.SystemUiFlags = flags;
#pragma warning restore CA1422, CS0618
        }
    }

    public static void StyleField(EditText field, ThemePalette palette)
    {
        int Dp(int value) => (int)Math.Round(value * field.Resources!.DisplayMetrics!.Density);
        var border = new StateListDrawable();
        border.AddState([global::Android.Resource.Attribute.StateFocused],
            MakeRounded(palette.CardBackground, Dp(8), palette.AccentBg, Dp(2)));
        border.AddState([], MakeRounded(palette.CardBackground, Dp(8), palette.CardStroke, Dp(1)));
        field.BackgroundTintList = null;
        field.Background = border;
        field.SetTextColor(palette.PrimaryText);
        field.SetHintTextColor(palette.HintText);
        field.TextSize = 15;
        field.SetMinHeight(Dp(48));
        field.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
    }

    public static void AddAction(LinearLayout panel, Button button, ThemePalette palette, bool primary = false)
    {
        int Dp(int value) => (int)Math.Round(value * panel.Resources!.DisplayMetrics!.Density);
        button.SetAllCaps(false);
        button.StateListAnimator = null;
        button.Elevation = 0;
        button.BackgroundTintList = null;
        button.Background = primary
            ? MakeInteractive(palette.AccentBg, Dp(6), palette.RippleColor)
            : MakeInteractive(palette.ButtonNeutralBg, Dp(6), palette.RippleColor, palette.CardStroke, Dp(1));
        button.SetTextColor(primary ? palette.AccentText : palette.ButtonNeutralText);
        button.TextSize = 15;
        button.SetMinimumHeight(Dp(48));
        button.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        panel.AddView(button, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(primary ? 20 : 12) });
    }

    public static GradientDrawable MakeRounded(Color fill, float radiusPx, Color? strokeColor = null, int strokeWidthPx = 0)
    {
        var drawable = new GradientDrawable();
        drawable.SetColor(fill);
        drawable.SetCornerRadius(radiusPx);
        if (strokeColor.HasValue && strokeWidthPx > 0)
            drawable.SetStroke(strokeWidthPx, strokeColor.Value);
        return drawable;
    }

    public static Drawable MakeInteractive(Color fill, float radiusPx, Color rippleColor, Color? strokeColor = null, int strokeWidthPx = 0)
    {
        var content = MakeRounded(fill, radiusPx, strokeColor, strokeWidthPx);
        var mask = MakeRounded(Color.White, radiusPx);
        return new RippleDrawable(ColorStateList.ValueOf(rippleColor), content, mask);
    }
}
