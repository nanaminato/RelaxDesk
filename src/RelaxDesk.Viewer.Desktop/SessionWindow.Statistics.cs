using Avalonia.Controls;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Diagnostics;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly Button _statistics = new() { Content = Strings.Get("Desktop.Stats"), IsEnabled = false };
    private Action? _openStatistics;
    private StatisticsWindow? _statisticsWindow;

    private void EnableStatistics(DesktopAttempt attempt, SessionClient client, string id, NetworkDiagnosticRecorder network)
    {
        var connected = DateTimeOffset.UtcNow;
        _statistics.IsEnabled = true;
        _openStatistics = () =>
        {
            if (_current != attempt || attempt.Token.IsCancellationRequested) return;
            if (_statisticsWindow is { } current)
            {
                if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
                current.Activate();
                return;
            }
            attempt.Release();
            var endpoint = client.DirectControlEndpoint?.ToString() ?? _selectedLogin?.Address ?? _host.Text ?? "";
            var dialog = new StatisticsWindow(this, _palette, client, attempt, network, endpoint, connected, id, _library.LogPath);
            _statisticsWindow = dialog;
            dialog.Closed += (_, _) =>
            {
                _statisticsWindow = null;
                if (_current == attempt && attempt.InputReady && IsActive) _video.Surface.FocusInput();
            };
            dialog.Show(this);
        };
    }

    private void DisableStatistics()
    {
        _statistics.IsEnabled = false;
        _openStatistics = null;
        _statisticsWindow?.Close();
    }
}
