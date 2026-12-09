using RelaxDesk.SharedUI;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using RelaxDesk.Core;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Media;
using RelaxDesk.Viewer.Diagnostics;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private Func<ViewerStatistics>? _statisticsSource;
    private SessionStatisticsWindow? _statisticsWindow;
    private Func<ToolbarStatistics>? _toolbarStatisticsSource;
    private SessionPaths? _sessionPaths;
    private ViewerConnectionDetails? _connectionDetails;

    private void BeginStatistics(Func<ViewerStatistics> source, ViewerConnectionDetails details)
    { EndStatistics(); _statisticsSource=source; _connectionDetails=details; }

    private void EndStatistics(){_statisticsSource=null;_toolbarStatisticsSource=null;_connectionDetails=null;RefreshStatisticsToolbar();var window=_statisticsWindow;_statisticsWindow=null;window?.Close();}

    private void OpenStatistics(bool expandPerformance = false)
    {
        if (_statisticsSource is null || _connectionDetails is null) return;
        if (_statisticsWindow is { } existing) { if (existing.IsVisible) existing.Activate(); return; }
        ReleaseHeldInputs();
        var counters = _toolbarStatisticsSource;
        var window = new SessionStatisticsWindow(this, _statisticsSource, _connectionDetails,
            () => counters?.Invoke().ControlRtt ?? -1,
            () => (_sessionToolbar?.MediaPathText ?? "", _sessionToolbar?.PresentedVideoForDiagnostics),
            () => TryViewportLayout(out var layout) ? new(layout.DestinationWidth, layout.DestinationHeight) : null);
        window.PerformanceDetails.IsExpanded = expandPerformance;
        _statisticsWindow = window;
        window.Closed += (_, _) => { if (ReferenceEquals(_statisticsWindow, window)) _statisticsWindow = null; };
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(_statisticsWindow, window)) window.ShowDialog();
        });
    }

    private void RefreshStatisticsToolbar() => _sessionToolbar?.SetStatistics(_statisticsSource is null ? null : () => OpenStatistics(),
        _toolbarStatisticsSource, paths =>
        {
            _sessionPaths = paths;
            if (paths is { } active) ViewerSessionLog.Record($"connection-path video={active.Video} control={active.Control}");
            UpdateViewTitle();
        });
}
