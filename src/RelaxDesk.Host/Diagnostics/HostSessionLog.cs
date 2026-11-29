namespace RelaxDesk.Host;

internal static class HostSessionLog
{
    static readonly Lazy<RelaxDesk.Windows.DiagnosticFileLog> log = new(() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "logs", "host.log")));
    public static IAsyncDisposable Lifetime { get; } = new LogLifetime();

    sealed class LogLifetime : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => log.IsValueCreated ? log.Value.DisposeAsync() : ValueTask.CompletedTask;
    }
    // Only structured pipeline errors/recovery call this. Startup credentials,
    // invitations, wire messages and input contents must never be passed here.
    public static void Write(string diagnostic)
    {
        string line = RelaxDesk.Windows.DiagnosticFileLog.Normalize(diagnostic) + $" correlation_id={RelaxDesk.Windows.DiagnosticCorrelation.Current}";
        Console.WriteLine(line);
        if (RelaxDesk.Windows.DiagnosticLogSetting.Host.Enabled)
            log.Value.TryWrite($"correlation_id={RelaxDesk.Windows.DiagnosticCorrelation.Current} " + diagnostic);
    }
}
