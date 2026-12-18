namespace RelaxDesk.Viewer.Session;

internal static class VideoBitrateChoices
{
    public static ReadOnlySpan<int> BitsPerSecond =>
        [1_000_000, 2_000_000, 4_000_000, 6_000_000, 8_000_000, 12_000_000, 16_000_000, 20_000_000, 30_000_000, 50_000_000, 100_000_000];

    public static string Label(int bitrate) => $"{bitrate / 1_000_000d:g} Mbit/s";
}
