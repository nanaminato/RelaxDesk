namespace RelaxDesk.Host;

internal static class HostSessionLog
{
    static readonly Lazy<RelaxDesk.Windows.DiagnosticFileLog> Log = new(() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "logs", "host.log")));
    public static IAsyncDisposable Lifetime { get; } = new LogLifetime();

    sealed class LogLifetime : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Log.IsValueCreated ? Log.Value.DisposeAsync() : ValueTask.CompletedTask;
    }
    // Only structured pipeline errors/recovery call this. Startup credentials,
    // invitations, wire messages and input contents must never be passed here.
    public static void Write(string diagnostic)
    {
        string line = RelaxDesk.Windows.DiagnosticFileLog.Normalize(diagnostic) + $" correlation_id={RelaxDesk.Windows.DiagnosticCorrelation.Current}";
        Console.WriteLine(line);
        if (RelaxDesk.Windows.DiagnosticLogSetting.Host.Enabled)
            WriteToFile(diagnostic);
    }

    // Packet sampling can fill an unread child-process stdout pipe during recovery.
    public static void WriteSample(string diagnostic)
    {
        if (RelaxDesk.Windows.DiagnosticLogSetting.Host.Detailed)
            WriteToFile(diagnostic);
    }

    static void WriteToFile(string diagnostic) =>
        Log.Value.TryWrite($"correlation_id={RelaxDesk.Windows.DiagnosticCorrelation.Current} " + diagnostic);
}
