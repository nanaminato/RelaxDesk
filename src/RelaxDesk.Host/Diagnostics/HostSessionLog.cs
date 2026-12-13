using RelaxDesk.Windows.Diagnostics;

namespace RelaxDesk.Host.Diagnostics;

internal static class HostSessionLog
{
    private static readonly Lazy<DiagnosticFileLog> Log = new(() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "logs", "host.log")));
    public static IAsyncDisposable Lifetime { get; } = new LogLifetime();

    private sealed class LogLifetime : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Log.IsValueCreated ? Log.Value.DisposeAsync() : ValueTask.CompletedTask;
    }
    // Only structured pipeline errors/recovery call this. Startup credentials,
    // invitations, wire messages and input contents must never be passed here.
    public static void Write(string diagnostic)
    {
        string line = DiagnosticFileLog.Normalize(diagnostic) + $" correlation_id={DiagnosticCorrelation.Current}";
        Console.WriteLine(line);
        if (DiagnosticLogSetting.Host.Enabled)
            WriteToFile(diagnostic);
    }

    // Packet sampling can fill an unread child-process stdout pipe during recovery.
    public static void WriteSample(string diagnostic)
    {
        if (DiagnosticLogSetting.Host.Detailed)
            WriteToFile(diagnostic);
    }

    // Diagnostic stack samples are file-only, even if a console is attached.
    public static void WriteSampleAlways(string diagnostic)
    {
        if (DiagnosticLogSetting.Host.Enabled) WriteToFile(diagnostic);
    }

    private static void WriteToFile(string diagnostic) =>
        Log.Value.TryWrite($"correlation_id={DiagnosticCorrelation.Current} " + diagnostic);
}
