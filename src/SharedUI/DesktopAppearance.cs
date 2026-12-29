using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using RelaxDesk.Core.Presentation;

namespace RelaxDesk.SharedUI;

internal static class DesktopAppearance
{
    private const string SettingsKey = @"Software\RelaxDesk\Appearance";
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private static ResourceDictionary? activeBrushes;
    private static AppearanceTheme current;
    private static string? role;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    public static bool IsDark => current == AppearanceTheme.Dark;
    public static event EventHandler? ThemeChanged;

    public static void UpdateDarkTitleBar(Window window, bool isDark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;
        int dark = isDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
    }

    public static void ApplyWindowChrome(Window window, bool roundCorners = false)
    {
        if (new WindowInteropHelper(window).Handle != 0)
        {
            ApplyWindowChromeCore(window, roundCorners);
            return;
        }
        window.SourceInitialized += (_, _) => ApplyWindowChromeCore(window, roundCorners);
    }

    private static void ApplyWindowChromeCore(Window window, bool roundCorners)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;
        int dark = IsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        if (roundCorners)
        {
            int round = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
        }
    }

    public static void Initialize(Application app, string applicationRole)
    {
        role = applicationRole;
        string? saved = null;
        try
        {
            using var settings = Registry.CurrentUser.OpenSubKey(SettingsKey);
            saved = settings?.GetValue(role) as string;
        }
        catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException) { }
        Apply(app, Enum.TryParse<AppearanceTheme>(saved, out var theme) && Enum.IsDefined(theme)
            ? theme : AppearanceTheme.Light);
    }

    public static void Configure(ComboBox selector)
    {
        foreach (var theme in Enum.GetValues<AppearanceTheme>())
        {
            var item = new ComboBoxItem { Tag = theme };
            LocalizedText.Bind(item, nameof(item.Content), $"Appearance.{theme}");
            selector.Items.Add(item);
            if (current == theme) selector.SelectedItem = item;
        }

        selector.SelectionChanged += (_, _) =>
        {
            if (selector.SelectedItem is not ComboBoxItem { Tag: AppearanceTheme theme } || theme == current) return;
            if (Application.Current is { } app) Apply(app, theme);
            if (role is null) return;
            try
            {
                using var settings = Registry.CurrentUser.CreateSubKey(SettingsKey);
                settings.SetValue(role, theme.ToString());
            }
            catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException) { }
        };
    }

    internal static void Apply(Application app, AppearanceTheme theme)
    {
        var palette = AppearancePalette.For(theme);
        bool dark = theme == AppearanceTheme.Dark;
        var brushes = new ResourceDictionary();
        void Add(string key, string hex) => AddColor(key, (Color)ColorConverter.ConvertFromString(hex));
        void AddColor(string key, Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            brushes[key] = brush;
        }
        Color Blend(string from, string to, double fraction)
        {
            var a = (Color)ColorConverter.ConvertFromString(from);
            var b = (Color)ColorConverter.ConvertFromString(to);
            byte Mix(byte start, byte end) => (byte)Math.Round(start + (end - start) * fraction);
            return Color.FromRgb(Mix(a.R, b.R), Mix(a.G, b.G), Mix(a.B, b.B));
        }

        Add("AppBackground", palette.Background);
        Add("LayerSurface", palette.Layer);
        Add("CardSurface", palette.Surface);
        Add("CardBorder", palette.Border);
        Add("ControlSurface", palette.Button);
        AddColor("ControlBorder", Blend(palette.Border, palette.Text, .08));
        AddColor("ControlBorderBottom", Blend(palette.Border, palette.Text, .21));
        Add("InputRestBottom", palette.Muted);
        Add("ControlAccent", palette.Accent);
        Add("ControlAccentText", palette.AccentText);
        AddColor("ControlAccentHover", Blend(palette.Accent, "#000000", .09));
        AddColor("ControlAccentPressed", Blend(palette.Accent, "#000000", .19));
        Add("ControlHover", palette.Hover);
        Add("ControlPressed", palette.Pressed);
        Add("ControlSelection", palette.Selection);
        Add("ControlText", palette.Text);
        Add("ControlTextSecondary", palette.Secondary);
        Add("ControlTextDisabled", palette.Muted);
        Add("SubtleDivider", palette.Border);
        Add("DangerSurface", dark ? "#462526" : "#FDE7E9");
        Add("DangerSurfaceHover", dark ? "#533031" : "#FAD2D6");
        Add("DangerSurfacePressed", dark ? "#633537" : "#F9C9CE");
        Add("DangerBorder", dark ? "#805456" : "#F4C7CC");
        Add("DangerText", dark ? "#FFB4AC" : "#A4262C");
        Add("SuccessText", dark ? "#96DD92" : "#296B38");
        Add("WarningText", dark ? "#FFCB82" : "#825016");
        Add("StatusSuccessDot", dark ? "#4ADE80" : "#16A34A");
        Add("StatusSuccessHalo", dark ? "#143B24" : "#DCFCE7");
        Add("StatusInfoDot", dark ? "#60A5FA" : "#2563EB");
        Add("StatusInfoHalo", dark ? "#172D4F" : "#DBEAFE");
        Add("StatusProgressDot", dark ? "#38BDF8" : "#0EA5E9");
        Add("StatusProgressHalo", dark ? "#123548" : "#E0F2FE");
        Add("StatusWarningDot", dark ? "#FBBF24" : "#D97706");
        Add("StatusWarningHalo", dark ? "#422E12" : "#FEF3C7");
        Add("StatusErrorDot", dark ? "#F87171" : "#DC2626");
        Add("StatusErrorHalo", dark ? "#451C1E" : "#FEE2E2");
        Add("StatusNeutralDot", dark ? "#9CA3AF" : "#94A3B8");
        Add("StatusNeutralHalo", dark ? "#2B3038" : "#F1F5F9");

        int index = activeBrushes is null ? -1 : app.Resources.MergedDictionaries.IndexOf(activeBrushes);
        if (index >= 0)
            app.Resources.MergedDictionaries[index] = brushes;
        else
            app.Resources.MergedDictionaries.Add(brushes);

        activeBrushes = brushes;
        current = theme;
        foreach (Window window in app.Windows)
            UpdateDarkTitleBar(window, dark);
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }
}
