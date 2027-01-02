using Avalonia.Media;
using Avalonia.Threading;
using RelaxDesk.Core.Media;
using Avalonia.Controls;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Diagnostics;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly Button _statistics = new() { Content = Strings.Get("Desktop.Stats"), IsEnabled = false };
    private readonly CheckBox _showHud = new() { Content = Strings.Get("Viewer.ShowStatisticsHud"), IsEnabled = false };
    private readonly TextBlock _hud = new()
    {
        IsVisible = false, Height = 42, Padding = new(10, 5, 10, 0), FontSize = 11,
        FontFamily = new("Consolas, Segoe UI, Microsoft YaHei UI"),
        TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };
    private DispatcherTimer? _hudTimer;
    private Action? _openStatistics;
    private StatisticsWindow? _statisticsWindow;

    private void EnableStatistics(DesktopAttempt attempt, SessionClient client, string id, NetworkDiagnosticRecorder network)
    {
        var connected = DateTimeOffset.UtcNow;
        _statistics.IsEnabled = _showHud.IsEnabled = true;
        var previous = attempt.Metrics.ReadCounters();
        var revision = client.VideoTransportRevision;
        var transport = client.Video.TransportName;
        void Refresh(object? sender, EventArgs args)
        {
            if (_current != attempt || attempt.Token.IsCancellationRequested) return;
            var paths = client.ReadConfirmedPaths() ?? client.ReadSessionPaths();
            RefreshToolbarPath(paths.Describe(), paths.Describe(includeTransport: true));
            UpdateRefreshOffer(attempt);
            if (_sessionMenu.IsOpen && !_qualityMenu.IsOpen) _refreshQuality?.Invoke();
            var counters = attempt.Metrics.ReadCounters();
            var nextRevision = client.VideoTransportRevision;
            var nextTransport = client.Video.TransportName;
            var rate = revision == nextRevision && transport == nextTransport &&
                counters.ElapsedSeconds - previous.ElapsedSeconds >= .45
                ? PipelineRate.BetweenCounters(previous, counters) : null;
            (previous, revision, transport) = (counters, nextRevision, nextTransport);
            var media = rate is null ? "— FPS   ·   — Mbit/s" :
                $"{rate.FramesPerSecond:F1} FPS   ·   {rate.ApplicationMegabitsPerSecond:F2} Mbit/s";
            var loss = PacketLossDisplay.Format(client.PacketLossPercent, Strings.Get);
            var rtt = LatencyReading.Ms(client.Latency.Read(LatencyStage.Rtt).Current);
            var timing = $"{transport}   ·   {loss}   ·   RTT {rtt}";
            var codec = attempt.VideoPath.Read()?.CompactLabel();
            var suffix = string.IsNullOrEmpty(codec) ? "" : $"   ·   {codec}";
            _hud.Text = $"{media}   ·   {timing}{suffix}\n{client.Latency.Hud(Strings.Get)}";
            ToolTip.SetTip(_statistics, $"{paths.Describe(includeTransport: true)}\n{media}{suffix}\n{timing}");
            ToolTip.SetTip(_hud, _hud.Text);
        }
        Refresh(null, EventArgs.Empty);
        _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _hudTimer.Tick += Refresh;
        _hudTimer.Start();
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
        _hudTimer?.Stop();
        _hudTimer = null;
        _hud.Text = null;
        ToolTip.SetTip(_hud, null);
        ToolTip.SetTip(_statistics, null);
        _showHud.IsChecked = false;
        _statistics.IsEnabled = _showHud.IsEnabled = false;
        _openStatistics = null;
        _statisticsWindow?.Close();
    }
}
