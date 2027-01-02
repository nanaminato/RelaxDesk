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
    private readonly TabControl _tabs = new();
    private readonly TextBlock _summary = new() { Text = Strings.Get("Ui.SessionStatisticsWindow.Text364"), FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _feedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _health = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly Topology _topology;
    private readonly SelectableTextBlock _network = Report();
    private readonly SelectableTextBlock _details = Report();
    private readonly SelectableTextBlock _performance = Report();
    private readonly TextBlock[] _values = new TextBlock[4];
    private readonly TextBlock[,] _readings = new TextBlock[Enum.GetValues<LatencyStage>().Length, 4];
    private readonly Trend _latency = new(20, " ms");
    private readonly Trend _throughput = new(60, "");
    private readonly Button _export = new() { Content = Strings.Get("Viewer.ExportDiagnosticBundle"), IsEnabled = false };
    private readonly string _id, _logPath;
    private bool _closed, _sampling, _exporting;
    private PipelineSnapshot? _previous;
    private int _revision;
    private string? _transport;
    internal string? FullReport { get; private set; }
    internal string? ShareReport { get; private set; }
    internal SessionDiagnosticSample? Sample { get; private set; }
    internal int Updates { get; private set; }

    private static SelectableTextBlock Report() => new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private static TextBlock Caption(string key) => new() { Text = Strings.Get(key), FontSize = 12, TextWrapping = TextWrapping.Wrap };

    internal StatisticsWindow(Window owner, AppearancePalette palette, SessionClient client, DesktopAttempt attempt,
        NetworkDiagnosticRecorder network, string endpoint, DateTimeOffset connected, string id, string logPath)
    {
        _topology = new(palette, endpoint);
        _id = id;
        _logPath = logPath;
        Title = Strings.Get("Ui.SessionStatisticsWindow.Text043");
        Width = 660;
        Height = 620;
        MinWidth = MinHeight = 420;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = owner.FontFamily;
        FontSize = 13.5;
        Background = owner.Background;
        Foreground = owner.Foreground;
        RequestedThemeVariant = owner.RequestedThemeVariant;
        Icon = owner.Icon;
        Border Card(Control content) => new()
        {
            Background = Brush.Parse(palette.Surface), BorderBrush = Brush.Parse(palette.Border),
            BorderThickness = new(1), CornerRadius = new(8), Padding = new(11, 9), Margin = new(3), Child = content
        };
        var metrics = new Avalonia.Controls.Primitives.UniformGrid { Columns = 4 };
        var labels = new[] { "Stats.KpiFps", "Stats.KpiBitrate", "Stats.KpiRtt", "Stats.KpiVideoLatency" };
        for (int i = 0; i < labels.Length; i++)
        {
            _values[i] = new TextBlock { Text = "—", FontSize = 19, FontWeight = FontWeight.SemiBold };
            metrics.Children.Add(Card(new StackPanel { Spacing = 3, Children = { Caption(labels[i]), _values[i] } }));
        }
        var charts = new Avalonia.Controls.Primitives.UniformGrid { Columns = 2 };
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
        charts.Children.Add(Chart(_latency, "Stats.ChartLatency", "Stats.LegendRtt", "Stats.LegendVideo"));
        charts.Children.Add(Chart(_throughput, "Stats.ChartThroughput", "Stats.LegendFps", "Stats.LegendBitrate"));
        var table = new StackPanel { Spacing = 5 };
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
            table.Children.Add(row);
        }
        table.Children.Add(Caption("Latency.Hint"));
        void Tab(string key, Control body) => _tabs.Items.Add(new TabItem
        {
            Header = Strings.Get(key), Content = new ScrollViewer { Content = body, Padding = new(3, 10) }
        });
        Tab("Stats.TabOverview", new StackPanel { Children = { metrics, charts, Card(table) } });
        Tab("Stats.TabNetwork", new StackPanel { Children =
        {
            Card(new StackPanel { Spacing = 12, Children = { _health, _topology } }),
            Card(_network)
        }});
        Tab("Stats.TabDetails", Card(_details));
        Tab("Stats.TabPerformance", Card(_performance));
        SizeChanged += (_, _) =>
        {
            metrics.Columns = Bounds.Width < 565 ? 2 : 4;
            charts.Columns = Bounds.Width < 565 ? 1 : 2;
        };
        var copy = new Button { Content = Strings.Get("Ui.SessionStatisticsWindow.Text169") };
        var share = new Button { Content = Strings.Get("Viewer.StatisticsShareCopy") };
        var close = new Button { Content = Strings.Get("Ui.SessionStatisticsWindow.Text394"), IsCancel = true };
        close.Click += (_, _) => Close();
        copy.Click += async (_, _) => await Copy(false);
        share.Click += async (_, _) => await Copy(true);
        _export.Click += async (_, _) => await Export();
        KeyDown += async (_, e) =>
        {
            if (e.Key != Key.C || e.KeyModifiers != KeyModifiers.Control) return;
            e.Handled = true;
            await Copy(false);
        };
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var item in new[] { copy, share, _export, close })
        {
            item.Margin = new(3);
            buttons.Children.Add(item);
        }
        var footer = new StackPanel { Children = { _feedback, buttons } };
        DockPanel.SetDock(footer, Dock.Bottom);
        DockPanel.SetDock(_summary, Dock.Top);
        Content = new DockPanel { Margin = new(16), Children = { _summary, footer, _tabs } };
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
