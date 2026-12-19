using RelaxDesk.Mobile;

namespace RelaxDesk.Android.Tests;

internal static class KeyboardLayoutMetricsTests
{
    public static int Run()
    {
        int checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }

        // Tablet widescreen (e.g. 16:10 1280x800 dp, matching Windows App tablet screenshots)
        var tablet = KeyboardLayoutMetrics.Compute(1280f, 800f, visibleBarKeyCount: 9);
        Check(tablet.PanelWidthDp == KeyboardLayoutMetrics.MaxPanelWidthDp, "Large tablet caps keyboard width at 1200dp");
        Check(tablet.StretchBarKeys, "Tablet modifier bar stretches evenly across panel width");
        Check(tablet.GroupGapDp is >= 32 and <= 44, "Tablet has clear horizontal gaps between 3 groups");
        Check(tablet.KeyHeightDp is >= 48 and <= 58, "Tablet key rows are comfortably sized without dominating screen");
        Check(tablet.AdditionalPanelHeightDp + tablet.BarKeyHeightDp < 400, "Tablet total keyboard stays around half screen or less");

        // Mid-size tablet landscape (960x600 dp)
        var midTablet = KeyboardLayoutMetrics.Compute(960f, 600f, visibleBarKeyCount: 9);
        Check(midTablet.PanelWidthDp == 948, "Mid-size tablet uses full safe width minus horizontal margins");
        Check(midTablet.StretchBarKeys, "Mid-size tablet stretches modifier bar evenly");
        Check(midTablet.GroupGapDp > 24, "Mid-size tablet separates left/middle/right groups");

        // Landscape phone (760x360 dp)
        var phone = KeyboardLayoutMetrics.Compute(760f, 360f, visibleBarKeyCount: 9);
        Check(phone.PanelWidthDp == 748, "Phone landscape uses available width");
        Check(phone.StretchBarKeys, "Phone landscape fits 9 modifier keys evenly");
        Check(phone.KeyHeightDp <= 40, "Phone landscape compacts row height so desktop remains visible");
        Check(phone.GroupGapDp < midTablet.GroupGapDp, "Phone landscape uses smaller group gaps than tablet");

        // Narrow split-screen window (400x500 dp with 10 keys including Ctrl+Alt+Del)
        var narrow = KeyboardLayoutMetrics.Compute(400f, 500f, visibleBarKeyCount: 10);
        Check(!narrow.StretchBarKeys, "Narrow window falls back to scrollable modifier bar instead of cramping keys");
        Check(narrow.PanelWidthDp == 388, "Narrow window fits within safe width");

        // Asymmetric landscape camera cutout on left edge must never clip the right edge
        var (cutoutWidth, cutoutLeft) = KeyboardLayoutMetrics.ComputeHorizontalPlacement(
            rootWidthPx: 2340, insetLeftPx: 112, insetRightPx: 0, horizontalMarginPx: 18, maxPanelWidthPx: 3600);
        Check(cutoutLeft == 130, "Left margin clears camera cutout plus margin");
        Check(cutoutLeft + cutoutWidth == 2322, "Right edge stays inside screen with symmetric margin");

        // Ultra-wide screen centers capped keyboard within safe area
        var (wideWidth, wideLeft) = KeyboardLayoutMetrics.ComputeHorizontalPlacement(
            rootWidthPx: 3000, insetLeftPx: 0, insetRightPx: 0, horizontalMarginPx: 12, maxPanelWidthPx: 2400);
        Check(wideWidth == 2400 && wideLeft == 300, "Capped widescreen keyboard centers symmetrically");

        return checks;
    }
}
