using System.Globalization;
using RelaxDesk.Core.Connection;

namespace RelaxDesk.Host.Session;

internal sealed class HostSessionDeadline : IDisposable
{
    private readonly CancellationTokenSource? _maximum, _idle;
    private readonly CancellationTokenSource _lifetime;
    private readonly TimeSpan? _maximumDuration;

    public HostSessionDeadline(CancellationToken stop, CancellationToken replacement, TimeSpan? maximumDuration, TimeSpan? idleDuration)
    {
        this._maximumDuration = maximumDuration;
        _maximum = maximumDuration is null ? null : new CancellationTokenSource();
        _idle = idleDuration is null ? null : new CancellationTokenSource();
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop, replacement,
            _maximum?.Token ?? CancellationToken.None, _idle?.Token ?? CancellationToken.None);
        RecordInput = _idle is null ? null : () => HostSessionDuration.Start(_idle, idleDuration);
    }

    public CancellationToken Token => _lifetime.Token;
    public Action? RecordInput { get; }
    public SessionEndReason? EndReason => _maximum?.IsCancellationRequested == true ? SessionEndReason.MaximumDuration :
        _idle?.IsCancellationRequested == true ? SessionEndReason.InputIdleTimeout : null;

    public void Start()
    {
        if (_maximum is not null) HostSessionDuration.Start(_maximum, _maximumDuration);
        RecordInput?.Invoke();
    }

    public void Dispose()
    {
        _lifetime.Dispose();
        _maximum?.Dispose();
        _idle?.Dispose();
    }
}

internal static class HostSessionDuration
{
    public const string Variable = "RELAXDESK_MAX_SESSION_MINUTES";
    public const string IdleVariable = "RELAXDESK_IDLE_SESSION_MINUTES";

    public static TimeSpan? Resolve(string variable, int savedMinutes) =>
        Environment.GetEnvironmentVariable(variable) is { } value
            ? Parse(value, variable)
            : savedMinutes == 0 ? null : TimeSpan.FromMinutes(savedMinutes);

    public static TimeSpan? Parse(string? value, string variable = Variable)
    {
        if (string.IsNullOrEmpty(value) || value == "0") return null;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
            minutes is < 1 or > 1440)
            throw new ArgumentException($"{variable} must be 0 or a whole number of minutes from 1 to 1440.");
        return TimeSpan.FromMinutes(minutes);
    }

    public static void Start(CancellationTokenSource session, TimeSpan? maximum)
    {
        if (maximum is { } duration) session.CancelAfter(duration);
    }

    public static async Task Verify()
    {
        const string verificationVariable = "RELAXDESK_SESSION_DURATION_VERIFICATION_OVERRIDE";
        Environment.SetEnvironmentVariable(verificationVariable, null);
        if (Resolve(verificationVariable, 60) != TimeSpan.FromHours(1) || Resolve(verificationVariable, 0) is not null)
            throw new InvalidOperationException("Saved session duration was not applied.");
        Environment.SetEnvironmentVariable(verificationVariable, "0");
        if (Resolve(verificationVariable, 60) is not null)
            throw new InvalidOperationException("An explicit environment override must take precedence.");
        Environment.SetEnvironmentVariable(verificationVariable, null);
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

        using var idle = new CancellationTokenSource();
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(host.Token, idle.Token);
        using var limitedObserved = new SemaphoreSlim(0);
        using var limitedRegistration = limited.Token.Register(() => limitedObserved.Release());
        Start(idle, TimeSpan.FromMilliseconds(20));
        if (!await limitedObserved.WaitAsync(TimeSpan.FromSeconds(5)) ||
            !idle.IsCancellationRequested || next.IsCancellationRequested)
            throw new InvalidOperationException("Idle expiry must propagate only to its own session.");
        using var activeIdle = new CancellationTokenSource();
        using var capped = CancellationTokenSource.CreateLinkedTokenSource(host.Token, activeIdle.Token);
        using var capObserved = new SemaphoreSlim(0);
        using var capRegistration = capped.Token.Register(() => capObserved.Release());
        Start(capped, TimeSpan.FromMilliseconds(20));
        Start(activeIdle, TimeSpan.FromMinutes(1));
        Start(activeIdle, TimeSpan.FromMinutes(1));
        if (!await capObserved.WaitAsync(TimeSpan.FromSeconds(5)) || activeIdle.IsCancellationRequested)
            throw new InvalidOperationException("Rearming the idle deadline must leave the absolute limit in force.");
        Console.WriteLine("PASS Host idle deadline is isolated from other sessions");
    }
}
