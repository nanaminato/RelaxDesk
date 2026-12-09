using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Tests.Display;

internal static class DisplayWindowLayoutChecks
{
    public static int Run()
    {
        int checks = 0;
        void Check(bool condition)
        {
            if (!condition) throw new InvalidOperationException($"Per-display window layout check {checks + 1} failed");
            checks++;
        }

        var primary = new DisplayInfo("primary", new(0, 0, 1920, 1080), 0, 96, 96, true, false);
        var left = new DisplayInfo("left", new(-800, -240, 800, 1280), 90, 144, 144, false, false);
        var state = new DisplaySessionInfo([left, primary], ["primary", "left", "all"], "all", 7);
        var regions = DisplayWindowLayout.Calculate(state);
        Check(regions.Length == 2 && regions.All(region => region.Generation == 7));
        Check(regions[0].VideoRegion == new DisplayBounds(0, 0, 800, 1280));
        Check(regions[1].VideoRegion == new DisplayBounds(800, 240, 1920, 1080));
        Check(regions[1].DesktopBounds == new DisplayBounds(-800, -240, 2720, 1320));
        var scaled = DisplayWindowLayout.Calculate(state, 720);
        Check(scaled[0].VideoRegion.Right == scaled[1].VideoRegion.X);
        Check(scaled[1].VideoRegion.Right == VideoSettingsProtocol.EncodedSize(2720, 1320, 720).Width);
        Check(scaled[1].VideoRegion.Bottom == 620); // The wide canvas reaches the 1280-pixel limit first.
        var fit = VideoViewport.Calculate(800, 800, 800, 1280, new());
        Check(!regions[0].TryMapInput(7, fit, 0, 0, false, out _, out _));
        Check(!regions[0].TryMapInput(6, fit, fit.DestinationX, 0, false, out _, out _));
        Check(regions[0].TryMapInput(7, fit, fit.DestinationX, 0, false, out int x, out int y) && x == 0 && y == 0);
        Check(scaled[0].TryMapInput(7, fit, 999, 999, true, out x, out y));
        Check(HostPixel(x, -800, 2720) == -1 && HostPixel(y, -240, 1320) == 1039);
        var physical = VideoViewport.Calculate(1920, 1080, 1920, 1080, new(100));
        Check(regions[1].TryMapInput(7, physical, 0, 0, false, out x, out y));
        Check(HostPixel(x, -800, 2720) == 0 && HostPixel(y, -240, 1320) == 0);
        Check(regions[1].TryMapInput(7, physical, 1919, 1079, false, out x, out y) && x == 65535 && y == 65535);
        Check(!regions[1].TryMapInput(7, fit, 500, 500, false, out _, out _));
        Check(DisplayWindowLayout.Calculate(state with { Selected = "primary" }).Length == 0);
        Check(DisplayWindowLayout.Calculate(state with { Selected = "", Unavailable = true }).Length == 0);
        Check(DisplayWindowLayout.Calculate(state with { Allowed = ["primary", "all"] }).Length == 0);
        Check(DisplayWindowLayout.Calculate(state with { Displays = [left with { Bounds = new(-400, -240, 800, 1280) }, primary] }).Length == 0);
        var dual4K = new[]
        {
            primary with { Bounds = new(0, 0, 3840, 2160) },
            left with { Bounds = new(-3840, 0, 3840, 2160) }
        };
        Check(DisplayTopology.Select(dual4K, "primary").Width == 3840 && DisplayTopology.Select(dual4K, "left").Width == 3840);
        var independent = state with { Displays = dual4K, Selected = "primary", Allowed = ["primary", "left"] };
        var streams = DisplayWindowLayout.CalculateIndependent(independent);
        Check(streams.Length == 2 && streams.All(region => region.Generation == 7 &&
                                                           region.VideoRegion == new DisplayBounds(0, 0, 3840, 2160) &&
                                                           region.DesktopBounds == new DisplayBounds(-3840, 0, 7680, 2160)));
        Check(DisplayWindowLayout.CalculateIndependent(independent, 1080).All(region =>
            region.VideoRegion == new DisplayBounds(0, 0, 1920, 1080)));
        Check(DisplayWindowLayout.CalculateIndependent(independent with { Allowed = ["primary"] }) is [{ DisplayId: "primary" }]);
        Check(DisplayWindowLayout.CalculateIndependent(independent with { Unavailable = true, Selected = "" }).Length == 0);
        var primaryWindow = streams.Single(region => region.DisplayId == "primary");
        var primaryFit = VideoViewport.Calculate(3840, 2160, 3840, 2160, new(100));
        Check(primaryWindow.TryMapInput(7, primaryFit, 0, 0, false, out x, out y) &&
              HostPixel(x, -3840, 7680) == 0 && y == 0);
        Check(!primaryWindow.TryMapInput(6, primaryFit, 0, 0, false, out _, out _));
        try { _ = DisplayWindowLayout.Calculate(state with { Displays = dual4K }); }
        catch (IOException) { checks++; return Report(checks); }
        throw new InvalidOperationException("An oversized display union was accepted");
    }

    private static int Report(int checks)
    {
        Console.WriteLine($"PASS {checks} per-display region/input contracts; no window, capture, or physical monitor claims");
        return checks;
    }

    private static long HostPixel(int normalized, int origin, int size) => origin + (normalized * (long)(size - 1) + 32767) / 65535;
}