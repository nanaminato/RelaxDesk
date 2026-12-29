namespace RelaxDesk.Core.Presentation;

public enum AppearanceTheme { Light, Dark, Forest, Peach }

public sealed record SemanticPalette(
    string DangerFill, string DangerFillHover, string DangerFillPressed,
    string DangerSurface, string DangerSurfaceHover, string DangerSurfacePressed,
    string DangerBorder, string DangerText,
    string SuccessText, string WarningText,
    string StatusSuccessDot, string StatusSuccessHalo,
    string StatusInfoDot, string StatusInfoHalo,
    string StatusProgressDot, string StatusProgressHalo,
    string StatusWarningDot, string StatusWarningHalo,
    string StatusErrorDot, string StatusErrorHalo,
    string StatusNeutralDot, string StatusNeutralHalo)
{
    public static SemanticPalette For(AppearanceTheme theme) => theme switch
    {
        AppearanceTheme.Dark => new(
            "#D94336", "#E05548", "#C43629",
            "#462526", "#533031", "#633537",
            "#805456", "#FFB4AC",
            "#96DD92", "#FFCB82",
            "#4ADE80", "#143B24",
            "#60A5FA", "#172D4F",
            "#38BDF8", "#123548",
            "#FBBF24", "#422E12",
            "#F87171", "#451C1E",
            "#9CA3AF", "#2B3038"),
        _ => new(
            "#C42B1C", "#B22518", "#9E2115",
            "#FDE7E9", "#FAD2D6", "#F9C9CE",
            "#F4C7CC", "#A4262C",
            "#296B38", "#825016",
            "#16A34A", "#DCFCE7",
            "#2563EB", "#DBEAFE",
            "#0EA5E9", "#E0F2FE",
            "#D97706", "#FEF3C7",
            "#DC2626", "#FEE2E2",
            "#94A3B8", "#F1F5F9")
    };
}

public sealed record AppearancePalette(
    string Background, string Layer, string Surface, string Border,
    string Button, string Hover, string Pressed, string Accent,
    string AccentText, string Selection, string Text, string Secondary, string Muted)
{
    public static AppearancePalette For(AppearanceTheme theme) => theme switch
    {
        AppearanceTheme.Dark => new(
            "#1C1C1C", "#232323", "#2C2C2C", "#454545",
            "#373737", "#414141", "#505050", "#0067B8",
            "#86CFFF", "#203D58", "#F8F8F8", "#C8C8C8", "#989898"),
        AppearanceTheme.Forest => new(
            "#E8F0E3", "#F0F5EB", "#FAFCF6", "#C3D5BC",
            "#E1EED8", "#D4E7CB", "#C7DEBB", "#326341",
            "#285638", "#DAECD2", "#1D3326", "#4B6252", "#617666"),
        AppearanceTheme.Peach => new(
            "#F9E8E7", "#FDF1EE", "#FFF9F5", "#E7C7C8",
            "#F8DDE0", "#F3CDD4", "#EDBDC7", "#A33559",
            "#8F284B", "#F9DBE2", "#402733", "#735460", "#80626E"),
        _ => new(
            "#F3F3F3", "#F9F9F9", "#FFFFFF", "#E5E5E5",
            "#FBFBFB", "#F3F3F3", "#EAEAEA", "#0067C0",
            "#0067C0", "#EBF3FC", "#1A1A1A", "#5D5D5D", "#767676")
    };
}
