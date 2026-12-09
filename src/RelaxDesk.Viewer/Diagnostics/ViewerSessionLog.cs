using System.IO;
using RelaxDesk.Core.Input;
using RelaxDesk.Windows.Diagnostics;

namespace RelaxDesk.Viewer.Diagnostics;

internal static class ViewerSessionLog
{
    private static readonly Lazy<DiagnosticFileLog> Normal = new(() =>
        new(LogPath));

    private static DiagnosticFileLog? _verification;
    internal static string LogPath => _verification?.FilePath ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "logs", "viewer.log");
    internal static void VerifyAt(DiagnosticFileLog fixture)
    { if (!App.VerificationMode || Normal.IsValueCreated || _verification is not null) throw new InvalidOperationException("Diagnostic fixture must precede normal logging"); _verification = fixture; }
    public static void Close()
    {
        var log = _verification ?? (Normal.IsValueCreated ? Normal.Value : null);
        if (log is not null) log.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    public static void Record(string operation, Exception? error = null, string? correlationId = null)
    {
        // Deliberately exclude textbox contents, credentials and exception
        // messages that might contain a complete user-supplied invitation.
        var log = _verification;
        if (log is null && DiagnosticLogSetting.Viewer.Enabled) log = Normal.Value;
        log?.TryWrite($"correlation_id={correlationId ?? DiagnosticCorrelation.Current} operation={operation} error_type={error?.GetType().Name ?? "none"} hresult=0x{error?.HResult ?? 0:X8}");
    }

    public static void Cursor(string? sessionId, string stage, RemotePointerUpdate? update = null,
        string? detail = null, Exception? error = null)
    {
        if (sessionId is null || (_verification is null && error is null && stage is ("receive" or "apply") &&
            !DiagnosticLogSetting.Viewer.Detailed)) return;
        Record($"cursor_stage={stage} session_id={sessionId} {detail} {(update is null ? "" : CursorDiagnostics.Describe(update))}", error);
    }
}
