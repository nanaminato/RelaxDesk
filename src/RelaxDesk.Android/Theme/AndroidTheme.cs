using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;

namespace RelaxDesk.Mobile;

internal enum AppThemeMode
{
    System,
    Light,
    Dark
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
    Color RippleColor);

/// <summary>
/// Manages Light / Dark / Follow-System theme preference and Fluent 2 semantic color palettes
/// for all RelaxDesk Android activities and dialogs.
/// </summary>
internal static class AndroidTheme
{
    const string PrefsName = "relaxdesk_settings_v1";
    const string KeyTheme = "theme_mode";

    // Microsoft Fluent 2 Dark Theme tokens (neutral charcoal canvas, #0078D4 / #60CDFF accent)
    static readonly ThemePalette DarkPalette = new(
        IsLight: false,
        PageBackground: Color.ParseColor("#FF1C1C1C"),
        AppBarBackground: Color.ParseColor("#FF202020"),
        AppBarDivider: Color.ParseColor("#FF333333"),
        CardBackground: Color.ParseColor("#FF2B2B2B"),
        CardStroke: Color.ParseColor("#FF3A3A3A"),
        PrimaryText: Color.ParseColor("#FFFFFFFF"),
        SecondaryText: Color.ParseColor("#FFC5C5C5"),
        HintText: Color.ParseColor("#FF8E8E8E"),
        ButtonNeutralBg: Color.ParseColor("#FF363636"),
        ButtonNeutralText: Color.White,
        AccentBg: Color.ParseColor("#FF0078D4"),
        AccentText: Color.White,
        AccentSubtleBg: Color.ParseColor("#FF1E3A56"),
        AccentSubtleText: Color.ParseColor("#FF60CDFF"),
        DangerBg: Color.ParseColor("#FFC42B1C"),
        DangerText: Color.White,
        OverlayScrim: Color.ParseColor("#F51C1C1C"),
        SessionPillBg: Color.ParseColor("#F2202020"),
        SessionPillStroke: Color.ParseColor("#33FFFFFF"),
        SessionButtonBg: Color.ParseColor("#1FFFFFFF"),
        SessionButtonText: Color.White,
        ExtraKeysBarBg: Color.ParseColor("#F0202020"),
        KeyBg: Color.ParseColor("#FF333333"),
        KeyText: Color.White,
        HudBg: Color.ParseColor("#EB202020"),
        HudText: Color.ParseColor("#FF6CCB5F"),
        RippleColor: Color.ParseColor("#29FFFFFF"));

    // Microsoft Fluent 2 Light Theme tokens (Windows 11 neutral Mica #F3F3F3 canvas, #0067C0 accent)
    static readonly ThemePalette LightPalette = new(
        IsLight: true,
        PageBackground: Color.ParseColor("#FFF3F3F3"),
        AppBarBackground: Color.ParseColor("#FFFFFFFF"),
        AppBarDivider: Color.ParseColor("#FFE5E5E5"),
        CardBackground: Color.ParseColor("#FFFFFFFF"),
        CardStroke: Color.ParseColor("#FFE5E5E5"),
        PrimaryText: Color.ParseColor("#FF1A1A1A"),
        SecondaryText: Color.ParseColor("#FF5D5D5D"),
        HintText: Color.ParseColor("#FF767676"),
        ButtonNeutralBg: Color.ParseColor("#FFF0F0F0"),
        ButtonNeutralText: Color.ParseColor("#FF1A1A1A"),
        AccentBg: Color.ParseColor("#FF0067C0"),
        AccentText: Color.White,
        AccentSubtleBg: Color.ParseColor("#FFEBF3FC"),
        AccentSubtleText: Color.ParseColor("#FF0067C0"),
        DangerBg: Color.ParseColor("#FFC42B1C"),
        DangerText: Color.White,
        OverlayScrim: Color.ParseColor("#F2F3F3F3"),
        SessionPillBg: Color.ParseColor("#F2202020"),
        SessionPillStroke: Color.ParseColor("#33FFFFFF"),
        SessionButtonBg: Color.ParseColor("#1FFFFFFF"),
        SessionButtonText: Color.White,
        ExtraKeysBarBg: Color.ParseColor("#F0202020"),
        KeyBg: Color.ParseColor("#FF333333"),
        KeyText: Color.White,
        HudBg: Color.ParseColor("#EB202020"),
        HudText: Color.ParseColor("#FF6CCB5F"),
        RippleColor: Color.ParseColor("#1A000000"));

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
            _ => "system"
        });
        editor?.Apply();
    }

    public static bool IsLight(Context context) => currentMode switch
    {
        AppThemeMode.Light => true,
        AppThemeMode.Dark => false,
        _ => ((context.Resources?.Configuration?.UiMode ?? UiMode.NightUndefined) & UiMode.NightMask) != UiMode.NightYes
    };

    public static ThemePalette GetPalette(Context context) => IsLight(context) ? LightPalette : DarkPalette;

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
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var controller = window.InsetsController;
            if (controller is not null)
            {
                int mask = (int)(WindowInsetsControllerAppearance.LightStatusBars | WindowInsetsControllerAppearance.LightNavigationBars);
                controller.SetSystemBarsAppearance(light ? mask : 0, mask);
            }
        }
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
