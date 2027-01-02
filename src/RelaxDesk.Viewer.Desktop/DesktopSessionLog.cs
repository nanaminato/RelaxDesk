using RelaxDesk.Windows.Diagnostics;

namespace RelaxDesk.Viewer.Desktop;

internal enum SessionEvent { Connecting, Connected, Retrying, Failed, Cancelled, Finished }

// Keep diagnostic inputs typed. Never record addresses, free text, exception
// messages, server responses, clipboard data or login material.
internal sealed class DesktopSessionLog(DesktopLibrary library) : IAsyncDisposable
{
    private readonly Guid _id = Guid.NewGuid();
    internal string ActivityId => _id.ToString("N");
    private DiagnosticFileLog? _writer;

    private void Write(string fields) =>
        (_writer ??= new(library.LogPath)).TryWrite($"correlation_id={_id:N} {fields}");

    internal void Record(SessionEvent operation, Exception? error = null)
    {
        if (!library.Logging.Enabled) return;
        Write($"operation={operation} error_type={error?.GetType().Name ?? "none"} hresult=0x{error?.HResult ?? 0:X8}");
    }

    internal void Frames(long received, long submitted, long bitmap, long busy)
    {
        if (library.Logging.Detailed)
            Write($"operation=frames received={received} submitted={submitted} bitmap={bitmap} gpu_busy={busy}");
    }

    public ValueTask DisposeAsync() => _writer?.DisposeAsync() ?? ValueTask.CompletedTask;
}
