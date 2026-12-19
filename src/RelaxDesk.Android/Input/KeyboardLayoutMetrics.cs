namespace RelaxDesk.Mobile;

/// <summary>
/// Pure responsive geometry for the Android remote-session keyboard bar and 3-group extended pad.
/// </summary>
internal readonly record struct KeyboardLayoutMetrics(
    int PanelWidthDp,
    int PanelHorizontalMarginDp,
    int PanelVerticalPaddingDp,
    int PanelHorizontalPaddingDp,
    int BarKeyHeightDp,
    int BarKeyMarginDp,
    bool StretchBarKeys,
    int KeyHeightDp,
    int KeyMarginDp,
    int GroupGapDp,
    int BarToPanelGapDp)
{
    public const int ExtendedRows = 4;
    public const int MaxPanelWidthDp = 1200;
    public const int MinBarKeyStretchWidthDp = 52;

    public int AdditionalPanelHeightDp =>
        PanelVerticalPaddingDp * 2 + ExtendedRows * (KeyHeightDp + KeyMarginDp * 2);

    /// <summary>
    /// Computes exact width and left margin within the cutout-safe horizontal band,
    /// avoiding FrameLayout's Gravity.CenterHorizontal shift when left/right insets are asymmetric.
    /// </summary>
    public static (int PanelWidthPx, int LeftMarginPx) ComputeHorizontalPlacement(
        int rootWidthPx,
        int insetLeftPx,
        int insetRightPx,
        int horizontalMarginPx,
        int maxPanelWidthPx)
    {
        int safeLeft = Math.Max(0, insetLeftPx);
        int safeRight = Math.Max(0, insetRightPx);
        int margin = Math.Max(0, horizontalMarginPx);
        int available = Math.Max(1, rootWidthPx - safeLeft - safeRight - margin * 2);
        int width = Math.Min(available, Math.Max(1, maxPanelWidthPx));
        int leftMargin = safeLeft + margin + (available - width) / 2;
        return (width, leftMargin);
    }

    public static KeyboardLayoutMetrics Compute(float safeWidthDp, float safeHeightDp, int visibleBarKeyCount)
    {
        float widthDp = Math.Max(240f, safeWidthDp);
        float heightDp = Math.Max(240f, safeHeightDp);
        int horizontalMarginDp = widthDp >= 840f ? 6 : 6;
        int panelWidthDp = Math.Clamp((int)MathF.Floor(widthDp - horizontalMarginDp * 2), 240, MaxPanelWidthDp);

        int barKeyHeightDp = Math.Clamp((int)MathF.Round(heightDp * 0.075f), 34, 46);
        int barKeyMarginDp = widthDp >= 840f ? 3 : 2;
        int barTotalHeightDp = barKeyHeightDp + barKeyMarginDp * 2 + 4;

        int keyMarginDp = widthDp >= 840f ? 3 : 2;
        int panelVerticalPaddingDp = widthDp >= 840f ? 6 : 4;
        int panelHorizontalPaddingDp = widthDp >= 840f ? 6 : 4;
        int barToPanelGapDp = 4;

        // Keep total keyboard height around ~50% of the viewport on tablets and compact on landscape phones.
        float targetTotalHeightDp = heightDp * 0.52f;
        float availableForRowsDp = targetTotalHeightDp - barTotalHeightDp - barToPanelGapDp - panelVerticalPaddingDp * 2 - 8f;
        int rawKeyHeightDp = (int)MathF.Round(availableForRowsDp / ExtendedRows - keyMarginDp * 2);
        int keyHeightDp = Math.Clamp(rawKeyHeightDp, 34, 58);

        int groupGapDp = Math.Clamp((int)MathF.Round(panelWidthDp * 0.042f), 8, 44);
        int effectiveBarKeys = Math.Max(1, visibleBarKeyCount);
        bool stretchBarKeys = panelWidthDp >= effectiveBarKeys * MinBarKeyStretchWidthDp;

        return new KeyboardLayoutMetrics(
            PanelWidthDp: panelWidthDp,
            PanelHorizontalMarginDp: horizontalMarginDp,
            PanelVerticalPaddingDp: panelVerticalPaddingDp,
            PanelHorizontalPaddingDp: panelHorizontalPaddingDp,
            BarKeyHeightDp: barKeyHeightDp,
            BarKeyMarginDp: barKeyMarginDp,
            StretchBarKeys: stretchBarKeys,
            KeyHeightDp: keyHeightDp,
            KeyMarginDp: keyMarginDp,
            GroupGapDp: groupGapDp,
            BarToPanelGapDp: barToPanelGapDp);
    }
}
