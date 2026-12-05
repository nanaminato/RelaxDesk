namespace RelaxPack.Windows;

public sealed class DeploymentLog(TextWriter writer, Action<Exception> reportFailure) : IDisposable
{
    private TextWriter? activeWriter = writer;
    private bool failureReported;

    public void WriteLine(string message)
    {
        try { activeWriter?.WriteLine(message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReportFailure(error);
            Dispose();
        }
    }

    public void Dispose()
    {
        var writerToClose = activeWriter;
        activeWriter = null;
        try { writerToClose?.Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ReportFailure(error); }
    }

    private void ReportFailure(Exception error)
    {
        if (failureReported)
            return;
        failureReported = true;
        try { reportFailure(error); }
        catch (Exception notificationError) when (notificationError is IOException or UnauthorizedAccessException) { }
    }
}
