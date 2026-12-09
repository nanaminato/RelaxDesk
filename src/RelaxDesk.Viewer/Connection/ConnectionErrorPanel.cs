using RelaxDesk.SharedUI;
using System.IO;
using System.Windows;
using System.Windows.Input;
using RelaxDesk.Core.Connection;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Diagnostics;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private ConnectionErrorDetails? _connectionError;
    private int _errorGeneration;
    private bool _errorCopying;
    private readonly CancellationTokenSource _errorPanelLifetime = new();
    private Func<string, CancellationToken, Task>? _errorCopyForVerification;

    private void ConfigureErrorDetails()
    {
        clearError.Click += (_, _) => ClearConnectionError(); copyError.Click += async (_, _) => await CopyConnectionError();
        errorReport.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy,
            async (_, args) => { args.Handled = true; await CopyConnectionError(errorReport.SelectedText); },
            (_, args) => { args.CanExecute = _connectionError is not null && !_errorCopying && errorReport.SelectionLength > 0; args.Handled = true; }));
        Closed += (_, _) => _errorPanelLifetime.Cancel();
    }

    private void ClearConnectionError()
    { _connectionError = null; _errorGeneration++; errorReport.Clear(); errorDetails.IsExpanded = false; errorDetails.Visibility = Visibility.Collapsed; copyError.IsEnabled = false; copyErrorFeedback.Text = ""; }

    private void ShowConnectionError(Exception error, string stage)
    {
        _connectionError = ConnectionErrorDetails.Capture(error, stage, DiagnosticCorrelation.Current);
        _errorGeneration++; errorReport.Text = _connectionError.Report(); errorDetails.Visibility = Visibility.Visible; errorDetails.IsExpanded = false;
        copyError.IsEnabled = !_errorCopying; copyErrorFeedback.Text = "";
    }

    private async Task CopyConnectionError(string? selection = null)
    {
        if (_connectionError is null || _errorCopying || selection is { Length: 0 }) return;
        int generation = _errorGeneration; string report = selection ?? _connectionError.Report(); _errorCopying = true; copyError.IsEnabled = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_errorPanelLifetime.Token); deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var copy = App.VerificationMode && _errorCopyForVerification is not null ? _errorCopyForVerification(report, deadline.Token) : DiagnosticClipboardCopy.Write(report, deadline.Token);
            await copy.WaitAsync(deadline.Token);
            if (generation == _errorGeneration) LocalizedText.Bind(copyErrorFeedback,"Text","Ui.ConnectionErrorPanel.Text215");
        }
        catch (Exception error)
        {
            if (generation == _errorGeneration && !_errorPanelLifetime.IsCancellationRequested) LocalizedText.Bind(copyErrorFeedback,"Text","Ui.ConnectionErrorPanel.Text137");
            ViewerSessionLog.Record("error-details-copy-failed", error);
        }
        finally { _errorCopying = false; if (!_errorPanelLifetime.IsCancellationRequested) copyError.IsEnabled = _connectionError is not null; }
    }
}

internal static class DiagnosticClipboardCopy
{
    private static int _active;
    public static Task Write(string report, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (report.Length > 2048) throw new InvalidDataException("Diagnostic copy exceeds bound");
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0) throw new IOException("Diagnostic clipboard worker busy");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try { ct.ThrowIfCancellationRequested(); System.Windows.Clipboard.SetDataObject(report, true); done.TrySetResult(); }
            catch (Exception error) { done.TrySetException(error); }
            finally { Interlocked.Exchange(ref _active, 0); }
        }) { IsBackground = true,Name = "RelaxDesk diagnostic copy" };
        try { worker.SetApartmentState(ApartmentState.STA); worker.Start(); }
        catch { Interlocked.Exchange(ref _active, 0); throw; }
        return done.Task;
    }
}
