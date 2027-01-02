using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Diagnostics;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Presentation;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class StatisticsWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Topology _topology;
    private readonly TextBlock[] _values = new TextBlock[4];
    private readonly TextBlock[,] _readings = new TextBlock[Enum.GetValues<LatencyStage>().Length, 4];
    private readonly Trend _latency = new(20, " ms");
    private readonly Trend _throughput = new(60, "");
    private readonly string _id, _logPath;
    private bool _closed, _sampling, _exporting;
    private PipelineSnapshot? _previous;
    private int _revision;
    private string? _transport;
    internal string? FullReport { get; private set; }
    internal string? ShareReport { get; private set; }
    internal SessionDiagnosticSample? Sample { get; private set; }
    internal int Updates { get; private set; }

    private static TextBlock Caption(string key) => new() { Text = Strings.Get(key), FontSize = 12, TextWrapping = TextWrapping.Wrap };

    internal StatisticsWindow(Window owner, AppearancePalette palette, SessionClient client, DesktopAttempt attempt,
        NetworkDiagnosticRecorder network, string endpoint, DateTimeOffset connected, string id, string logPath)
    {
        InitializeComponent();
        _topology = new(palette, endpoint);
        _id = id;
        _logPath = logPath;
        Title = Strings.Get("Ui.SessionStatisticsWindow.Text043");
        _summary.Text = Strings.Get("Ui.SessionStatisticsWindow.Text364");
        FontFamily = owner.FontFamily;
        Background = owner.Background;
        Foreground = owner.Foreground;
        RequestedThemeVariant = owner.RequestedThemeVariant;
        Icon = owner.Icon;
        var surface = Brush.Parse(palette.Surface);
        var border = Brush.Parse(palette.Border);
        foreach (var card in new[] { _tableCard, _topologyCard, _networkCard, _detailsCard, _performanceCard })
        {
            card.Background = surface;
            card.BorderBrush = border;
        }
        Border Card(Control content) => new()
        {
            Background = surface, BorderBrush = border,
            BorderThickness = new(1), CornerRadius = new(8), Padding = new(11, 9), Margin = new(3), Child = content
        };
        var labels = new[] { "Stats.KpiFps", "Stats.KpiBitrate", "Stats.KpiRtt", "Stats.KpiVideoLatency" };
        for (int i = 0; i < labels.Length; i++)
        {
            _values[i] = new TextBlock { Text = "—", FontSize = 19, FontWeight = FontWeight.SemiBold };
            _metricsGrid.Children.Add(Card(new StackPanel { Spacing = 3, Children = { Caption(labels[i]), _values[i] } }));
        }
        Border Chart(Trend trend, string title, string first, string second)
        {
            var a = Caption(first);
            var b = Caption(second);
            a.Foreground = trend.First;
            b.Foreground = trend.Second;
            return Card(new StackPanel { Spacing = 5, Children =
            {
                new DockPanel { Children = { trend.Maximum, Caption(title) } }, trend, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { a, b } }
            }});
        }
        _chartsGrid.Children.Add(Chart(_latency, "Stats.ChartLatency", "Stats.LegendRtt", "Stats.LegendVideo"));
        _chartsGrid.Children.Add(Chart(_throughput, "Stats.ChartThroughput", "Stats.LegendFps", "Stats.LegendBitrate"));
        for (int i = 0; i <= _readings.GetLength(0); i++)
        {
            var row = new Grid { ColumnDefinitions = new("2*,*,*,*") };
            var header = new[] { Strings.Get("Latency.Title"), Strings.Get("Latency.Current"), Strings.Get("Latency.Mean"), "P95" };
            for (int column = 0; column < 4; column++)
            {
                var field = new TextBlock { Text = i == 0 ? header[column] : "—", FontSize = 12, TextWrapping = TextWrapping.Wrap };
                Grid.SetColumn(field, column);
                row.Children.Add(field);
                if (i > 0) _readings[i - 1, column] = field;
            }
            _table.Children.Add(row);
        }
        _table.Children.Add(Caption("Latency.Hint"));
        _topologyHost.Children.Add(_topology);
        _overviewTab.Header = Strings.Get("Stats.TabOverview");
        _networkTab.Header = Strings.Get("Stats.TabNetwork");
        _detailsTab.Header = Strings.Get("Stats.TabDetails");
        _performanceTab.Header = Strings.Get("Stats.TabPerformance");
        SizeChanged += (_, _) =>
        {
            _metricsGrid.Columns = Bounds.Width < 565 ? 2 : 4;
            _chartsGrid.Columns = Bounds.Width < 565 ? 1 : 2;
        };
        _copy.Content = Strings.Get("Ui.SessionStatisticsWindow.Text169");
        _share.Content = Strings.Get("Viewer.StatisticsShareCopy");
        _export.Content = Strings.Get("Viewer.ExportDiagnosticBundle");
        _close.Content = Strings.Get("Ui.SessionStatisticsWindow.Text394");
        _close.Click += (_, _) => Close();
        _copy.Click += async (_, _) => await Copy(false);
        _share.Click += async (_, _) => await Copy(true);
        _export.Click += async (_, _) => await Export();
        KeyDown += async (_, e) =>
        {
            if (e.Key != Key.C || e.KeyModifiers != KeyModifiers.Control) return;
            e.Handled = true;
            await Copy(false);
        };
        var copy = _copy;
        var share = _share;
        async Task Refresh()
        {
            if (_sampling || _closed || attempt.Token.IsCancellationRequested) return;
            _sampling = true;
            try
            {
                var snapshot = await Task.Run(attempt.ReadStatistics);
                if (_closed || attempt.Token.IsCancellationRequested) return;
                Update(snapshot, client, attempt, network, endpoint, connected);
                copy.IsEnabled = share.IsEnabled = true;
                _export.IsEnabled = !_exporting;
                Updates++;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException)
            {
                _summary.Text = Strings.Get("Ui.SessionStatistics.Text423");
                Sample = null;
                FullReport = ShareReport = null;
                copy.IsEnabled = share.IsEnabled = _export.IsEnabled = false;
            }
            finally { _sampling = false; }
        }
        copy.IsEnabled = share.IsEnabled = false;
        _timer.Tick += async (_, _) => await Refresh();
        Opened += async (_, _) => { _timer.Start(); await Refresh(); };
        Closed += (_, _) => { _closed = true; _timer.Stop(); _lastAudio = null; Sample = null; FullReport = ShareReport = null; };
    }

    private async Task Copy(bool share)
    {
        if ((share ? ShareReport : FullReport) is not { } text || Clipboard is null) return;
        try
        {
            await Clipboard.SetTextAsync(text);
            _feedback.Text = Strings.Get(share ? "Viewer.StatisticsShareCopied" : "Ui.SessionStatistics.Text216");
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException or System.Runtime.InteropServices.ExternalException)
        { _feedback.Text = Strings.Get("Ui.SessionStatistics.Text138"); }
    }

    internal Task SaveBundle(string path, SessionDiagnosticSample snapshot) =>
        Task.Run(() => SessionDiagnosticBundle.Write(path, snapshot, _id, _logPath, GraphicsDiagnostics.CodecCapabilitiesJson));

    private async Task Export()
    {
        if (_exporting || Sample is not { } snapshot) return;
        _exporting = true;
        _export.IsEnabled = false;
        try
        {
            using var target = await StorageProvider.SaveFilePickerAsync(new()
            {
                Title = Strings.Get("Viewer.ExportDiagnosticBundle"), DefaultExtension = "zip",
                SuggestedFileName = "RelaxDesk-diagnostics.zip", ShowOverwritePrompt = true,
                FileTypeChoices = [new FilePickerFileType(Strings.Get("Viewer.DiagnosticBundleFilter")) { Patterns = ["*.zip"] }]
            });
            if (target is null || _closed) return;
            if (target.TryGetLocalPath() is not { } path) throw new IOException();
            await SaveBundle(path, snapshot);
            _feedback.Text = Strings.Get("Viewer.DiagnosticBundleSaved");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { _feedback.Text = Strings.Get("Viewer.DiagnosticBundleFailed"); }
        finally { _exporting = false; _export.IsEnabled = Sample is not null; }
    }

    private sealed class Trend : Control
    {
        internal readonly IBrush First = Brush.Parse("#3285DF"), Second = Brush.Parse("#0C9D82");
        private readonly Queue<(double? A, double? B)> _points = new();
        internal readonly TextBlock Maximum = new() { FontSize = 11 };
        private readonly int _minimum;
        private readonly string _unit;
        private double _top;
        internal Trend(int minimum, string unit)
        {
            _minimum = minimum;
            _top = minimum;
            _unit = unit;
            Height = 88;
            DockPanel.SetDock(Maximum, Dock.Right);
        }

        internal void Add(double? a, double? b)
        {
            if (_points.Count == 40) _points.Dequeue();
            _points.Enqueue((a, b));
            var peak = _points.Max(p => Math.Max(p.A ?? 0, p.B ?? 0));
            _top = Math.Max(_minimum, Math.Ceiling(peak * 1.15 / 10) * 10);
            Maximum.Text = $"{_top:F0}{_unit}";
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            var grid = new Pen(Brush.Parse("#28828B95"));
            for (int i = 0; i <= 4; i++)
                context.DrawLine(grid, new(0, Bounds.Height * i / 4), new(Bounds.Width, Bounds.Height * i / 4));
            void Line(IEnumerable<double?> values, IBrush brush)
            {
                var pen = new Pen(brush, 2);
                Point? previous = null;
                int i = 40 - _points.Count;
                foreach (var value in values)
                {
                    var point = new Point(i++ * Bounds.Width / 39, Bounds.Height * (1 - value.GetValueOrDefault() / _top));
                    if (value.HasValue && previous.HasValue) context.DrawLine(pen, previous.Value, point);
                    previous = value.HasValue ? point : null;
                }
            }
            Line(_points.Select(p => p.A), First);
            Line(_points.Select(p => p.B), Second);
        }
    }
}
