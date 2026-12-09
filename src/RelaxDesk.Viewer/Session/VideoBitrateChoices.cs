namespace RelaxDesk.Viewer.Session;

internal static class VideoBitrateChoices
{
    public static ReadOnlySpan<int> BitsPerSecond =>
        [500_000, 1_000_000, 2_000_000, 8_000_000, 20_000_000, 40_000_000, 60_000_000, 100_000_000];

    public static string Label(int bitrate) => $"{bitrate / 1_000_000d:g} Mbit/s";
}
