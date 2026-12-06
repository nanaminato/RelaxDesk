using System.Globalization;

namespace RelaxDesk.Host;

internal static class HostSessionDuration
{
    public const string Variable = "RELAXDESK_MAX_SESSION_MINUTES";

    public static TimeSpan? Parse(string? value)
    {
        if (string.IsNullOrEmpty(value) || value == "0") return null;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
            minutes is < 1 or > 1440)
            throw new ArgumentException($"{Variable} must be 0 or a whole number of minutes from 1 to 1440.");
        return TimeSpan.FromMinutes(minutes);
    }

    public static void Start(CancellationTokenSource session, TimeSpan? maximum)
    {
        if (maximum is { } duration) session.CancelAfter(duration);
    }

    public static async Task Verify()
    {
        if (Parse(null) is not null || Parse("0") is not null ||
            Parse("1") != TimeSpan.FromMinutes(1) || Parse("1440") != TimeSpan.FromDays(1))
            throw new InvalidOperationException("Unexpected session duration bounds.");
        foreach (var invalid in new[] { "-1", "1.5", "1441", "off" })
        {
            try { Parse(invalid); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException($"Invalid session duration accepted ({invalid}).");
        }

        using var host = new CancellationTokenSource();
        using var session = CancellationTokenSource.CreateLinkedTokenSource(host.Token);
        using var next = CancellationTokenSource.CreateLinkedTokenSource(host.Token);
        using var observed = new SemaphoreSlim(0);
        using var registration = session.Token.Register(() => observed.Release());
        Start(next, null);
        Start(session, TimeSpan.FromMilliseconds(20));
        if (!await observed.WaitAsync(TimeSpan.FromSeconds(5)) ||
            host.IsCancellationRequested || next.IsCancellationRequested)
            throw new InvalidOperationException("The deadline must cancel only the approved session.");
        Console.WriteLine("PASS Host session duration bounds and per-session cancellation");
    }
}
