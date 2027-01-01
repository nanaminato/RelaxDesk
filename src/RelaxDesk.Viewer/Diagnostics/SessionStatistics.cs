using RelaxDesk.SharedUI;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using RelaxDesk.Core;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Diagnostics;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Diagnostics;

internal sealed record ViewerStatistics(PipelineSnapshot Pipeline,long Received,long GpuFrames,long CpuFrames,long ReadbackBytes,int RendererGenerations,string Transport = "TCP/TLS", string? Fallback = null, VideoNetworkStatistics? Network = null, VideoQueueStatistics? HostQueue = null, int ControlDepth = 0, long CoalescedMoves = 0, int TransportRevision = 0, long DroppedPointerMoves = 0, int VideoWidth = 0, int VideoHeight = 0, SessionPaths? Paths = null, string? AttachmentPaths = null, ViewerAudioStatistics? Audio = null, int KeyframeRequests = 0, MediaLatency? Latency = null, NetworkDiagnosticSnapshot? NetworkDiagnostics = null);
internal sealed record ViewerAudioStatistics(AudioStreamSession Stream, string Codec, string Transport, long PayloadBytes,
    long Packets, long Plc, long Fec, long Late, double BufferedMs, int DeviceRecoveries, int TransportRecoveries,
    OpusAudioDatagrams.Statistics? Datagrams, AudioSendQueueStatistics? SendQueue);

internal readonly record struct ToolbarStatistics(PipelineCounters Counters, string Transport, int TransportRevision, double ControlRtt,
    SessionPaths? Paths = null, string? AttachmentPaths = null, MediaLatency? Latency = null, QuicSendStatistics? HostSend = null);
internal sealed record ViewerConnectionDetails(string Endpoint, DateTimeOffset ConnectedAt, string ActivityId,
    string Login, int InputVersion, int DisplayVersion, int VideoVersion, string[] Features);

internal sealed partial class SessionStatisticsWindow:Window
{
    private const int ChartHistoryCapacity = 40;
    private readonly List<double?> _rttHistory = new(ChartHistoryCapacity);
    private readonly List<double?> _videoLatencyHistory = new(ChartHistoryCapacity);
    private readonly List<double?> _fpsHistory = new(ChartHistoryCapacity);
    private readonly List<double?> _bitrateHistory = new(ChartHistoryCapacity);
    private int _activeTab;

    internal int ActiveTab => _activeTab;

    private void SelectTab(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && int.TryParse(button.Tag as string, out int index))
            SwitchToTab(index);
    }

    internal void SwitchToTab(int index)
    {
        _activeTab = Math.Clamp(index, 0, 3);
        OverviewPanel.Visibility = _activeTab == 0 ? Visibility.Visible : Visibility.Collapsed;
        NetworkPanel.Visibility = _activeTab == 1 ? Visibility.Visible : Visibility.Collapsed;
        DetailsPanel.Visibility = _activeTab == 2 ? Visibility.Visible : Visibility.Collapsed;
        PerformancePanel.Visibility = _activeTab == 3 ? Visibility.Visible : Visibility.Collapsed;

        var activeStyle = (Style)FindResource("SubNavButtonActive");
        var normalStyle = (Style)FindResource("SubNavButton");
        TabOverviewButton.Style = _activeTab == 0 ? activeStyle : normalStyle;
        TabNetworkButton.Style = _activeTab == 1 ? activeStyle : normalStyle;
        TabDetailsButton.Style = _activeTab == 2 ? activeStyle : normalStyle;
        TabPerformanceButton.Style = _activeTab == 3 ? activeStyle : normalStyle;

        if (_activeTab == 0) RedrawCharts();
        else if (_activeTab == 1) RedrawNetworkTopology();
    }

    private void OnChartCanvasSizeChanged(object sender, SizeChangedEventArgs e) => RedrawCharts();
    private void OnNetworkCanvasSizeChanged(object sender, SizeChangedEventArgs e) => RedrawNetworkTopology();

    private SessionPaths? _lastTopologyPaths;
    private string _lastTopologyRtt = "—";

    private static void AppendHistory(List<double?> buffer, double? value)
    {
        if (buffer.Count >= ChartHistoryCapacity) buffer.RemoveAt(0);
        buffer.Add(value is double v && double.IsFinite(v) && v >= 0 ? v : null);
    }

    private void RedrawCharts()
    {
        var gridBrush = TryFindResource("SubtleDivider") as Brush ?? Brushes.LightGray;
        var rttBrush = TryFindResource("ControlAccent") as Brush ?? Brushes.DodgerBlue;
        var videoBrush = TryFindResource("StatusSuccessDot") as Brush ?? Brushes.SeaGreen;
        var fpsBrush = TryFindResource("StatusInfoDot") as Brush ?? Brushes.RoyalBlue;
        var bitrateBrush = TryFindResource("StatusWarningDot") as Brush ?? Brushes.DarkOrange;

        double latencyMax = DrawDualSparkline(LatencyChartCanvas, _rttHistory, rttBrush, _videoLatencyHistory, videoBrush, gridBrush, minCeiling: 20);
        LatencyChartMax.Text = $"{latencyMax:F0} ms";

        double throughputMax = DrawDualSparkline(ThroughputChartCanvas, _fpsHistory, fpsBrush, _bitrateHistory, bitrateBrush, gridBrush, minCeiling: 60);
        ThroughputChartMax.Text = $"{throughputMax:F0}";
    }

    private static double DrawDualSparkline(Canvas canvas, List<double?> primary, Brush primaryBrush,
        List<double?> secondary, Brush secondaryBrush, Brush gridBrush, double minCeiling)
    {
        canvas.Children.Clear();
        double width = canvas.ActualWidth;
        double height = canvas.ActualHeight;
        if (width < 20 || height < 20) return minCeiling;

        double peak = 0;
        foreach (var v in primary) if (v > peak) peak = v.Value;
        foreach (var v in secondary) if (v > peak) peak = v.Value;
        double ceiling = Math.Max(minCeiling, Math.Ceiling(peak * 1.15 / 10d) * 10d);

        // Subtle horizontal reference grid lines (25%, 50%, 75%)
        for (int i = 1; i <= 3; i++)
        {
            double y = height * i / 4d;
            canvas.Children.Add(new Line
            {
                X1 = 0, X2 = width, Y1 = y, Y2 = y,
                Stroke = gridBrush, StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 2, 3 }
            });
        }

        PlotSeries(canvas, secondary, secondaryBrush, width, height, ceiling, fillArea: false);
        PlotSeries(canvas, primary, primaryBrush, width, height, ceiling, fillArea: true);
        return ceiling;
    }

    private static void PlotSeries(Canvas canvas, List<double?> series, Brush stroke,
        double width, double height, double ceiling, bool fillArea)
    {
        if (series.Count < 2) return;
        const double padTop = 6;
        const double padBottom = 3;
        double usableHeight = Math.Max(1, height - padTop - padBottom);
        double stepX = width / (ChartHistoryCapacity - 1);
        int offset = ChartHistoryCapacity - series.Count;

        var segment = new PointCollection();
        void FlushSegment()
        {
            if (segment.Count < 2) { segment.Clear(); return; }
            if (fillArea && stroke is SolidColorBrush solid)
            {
                var fillPoints = new PointCollection(segment);
                fillPoints.Add(new Point(segment[^1].X, height - padBottom));
                fillPoints.Add(new Point(segment[0].X, height - padBottom));
                canvas.Children.Add(new Polygon
                {
                    Points = fillPoints,
                    Fill = new SolidColorBrush(Color.FromArgb(36, solid.Color.R, solid.Color.G, solid.Color.B)),
                    IsHitTestVisible = false
                });
            }
            canvas.Children.Add(new Polyline
            {
                Points = new PointCollection(segment),
                Stroke = stroke,
                StrokeThickness = 1.8,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            });
            segment.Clear();
        }

        for (int i = 0; i < series.Count; i++)
        {
            if (series[i] is double value)
            {
                double x = (offset + i) * stepX;
                double clamped = Math.Clamp(value / ceiling, 0d, 1d);
                double y = padTop + (1d - clamped) * usableHeight;
                segment.Add(new Point(x, y));
            }
            else
            {
                FlushSegment();
            }
        }
        FlushSegment();
    }

    private void UpdateNetworkDiagnostics(NetworkDiagnosticSnapshot? diagnostics, SessionPaths activePaths, double controlRttMs, string rttText, VideoNetworkStatistics? network, string? fallbackReason)
    {
        _lastTopologyPaths = activePaths;
        _lastTopologyRtt = rttText;
        NetworkRttText.Text = $"RTT {rttText} · {PacketLossDisplay.Format(network?.HostSend, Strings.Get)}";

        NetworkHealthTone tone;
        if (diagnostics is not null)
        {
            tone = diagnostics.EvaluateTone(controlRttMs, network);
        }
        else
        {
            bool relay = activePaths.Video is SessionPath.Relay or SessionPath.RelayQuic
                || activePaths.Control is SessionPath.Relay or SessionPath.RelayQuic;
            tone = !relay && double.IsFinite(controlRttMs) && controlRttMs >= 0 && controlRttMs < 40
                ? NetworkHealthTone.Optimal
                : NetworkHealthTone.Good;
        }

        var (dotKey, haloKey, toneKey) = tone switch
        {
            NetworkHealthTone.Optimal => ("StatusSuccessDot", "StatusSuccessHalo", diagnostics is null ? "NetworkDiag.DirectHealthy" : "NetworkDiag.ToneOptimal"),
            NetworkHealthTone.Good => ("StatusInfoDot", "StatusInfoHalo", "NetworkDiag.ToneGood"),
            NetworkHealthTone.Degraded => ("StatusWarningDot", "StatusWarningHalo", "NetworkDiag.ToneDegraded"),
            _ => ("StatusNeutralDot", "StatusNeutralHalo", "NetworkDiag.ToneUnknown")
        };
        NetworkHealthDot.SetResourceReference(Shape.FillProperty, dotKey);
        NetworkHealthHalo.SetResourceReference(Shape.FillProperty, haloKey);
        NetworkHealthLabel.Text = Strings.Get(toneKey);

        string fallback = FallbackDescription(fallbackReason ?? diagnostics?.FallbackReason).Trim();
        if (!string.IsNullOrEmpty(fallback))
        {
            NetworkFallbackBanner.Visibility = Visibility.Visible;
            NetworkFallbackText.Text = Strings.Format("NetworkDiag.FallbackLine", fallback);
        }
        else
        {
            NetworkFallbackBanner.Visibility = Visibility.Collapsed;
        }

        NetworkCapabilitiesPanel.Children.Clear();
        if (diagnostics is not null)
        {
            NetworkCapabilitiesPanel.Visibility = Visibility.Visible;
            AddCapabilityChip(Strings.Get("NetworkDiag.CapDirectQuic"), diagnostics.DirectRecoveryApproved);
            AddCapabilityChip(Strings.Get("NetworkDiag.CapIceP2p"), diagnostics.IceRecoveryApproved);
            AddCapabilityChip(Strings.Get("NetworkDiag.CapRelayQuic"), diagnostics.RelayRecoveryApproved);
            AddCapabilityChip(Strings.Get("NetworkDiag.CapControlRecovery"), diagnostics.ControlRecoveryApproved);

            string timeline = diagnostics.FormatTimeline();
            if (timeline.Length > 0)
            {
                NetworkTimelineCard.Visibility = Visibility.Visible;
                NetworkProbeMeta.Text = $"{diagnostics.ProbeCount} / {diagnostics.QueryCount}";
                NetworkTimelineText.Text = timeline;
            }
            else
            {
                NetworkTimelineCard.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            NetworkCapabilitiesPanel.Visibility = Visibility.Collapsed;
            NetworkTimelineCard.Visibility = Visibility.Collapsed;
        }

        if (_activeTab == 1) RedrawNetworkTopology();
    }

    private void AddCapabilityChip(string label, bool enabled)
    {
        var chip = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(9, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 4),
            BorderThickness = new Thickness(1)
        };
        chip.SetResourceReference(Border.BackgroundProperty, enabled ? "StatusSuccessHalo" : "LayerSurface");
        chip.SetResourceReference(Border.BorderBrushProperty, enabled ? "StatusSuccessDot" : "CardBorder");
        var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        dot.SetResourceReference(Shape.FillProperty, enabled ? "StatusSuccessDot" : "StatusNeutralDot");
        var text = new TextBlock { Text = label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        text.SetResourceReference(TextBlock.ForegroundProperty, enabled ? "SuccessText" : "ControlTextSecondary");
        stack.Children.Add(dot);
        stack.Children.Add(text);
        chip.Child = stack;
        NetworkCapabilitiesPanel.Children.Add(chip);
    }

    private void RedrawNetworkTopology()
    {
        NetworkTopologyCanvas.Children.Clear();
        double width = NetworkTopologyCanvas.ActualWidth;
        double height = NetworkTopologyCanvas.ActualHeight;
        if (width < 120 || height < 80 || _lastTopologyPaths is not { } paths) return;

        bool videoRelay = paths.Video is SessionPath.Relay or SessionPath.RelayQuic;
        bool controlRelay = paths.Control is SessionPath.Relay or SessionPath.RelayQuic;
        bool anyRelay = videoRelay || controlRelay;
        string videoLabel = SessionPaths.CompactLabel(paths.Video, paths.VideoFamily);
        string controlLabel = SessionPaths.CompactLabel(paths.Control, paths.ControlFamily);
        bool singleLane = string.Equals(videoLabel, controlLabel, StringComparison.Ordinal);

        var cardBg = TryFindResource("CardSurface") as Brush ?? Brushes.White;
        var cardBorder = TryFindResource("CardBorder") as Brush ?? Brushes.LightGray;
        var textPrimary = TryFindResource("ControlText") as Brush ?? Brushes.Black;
        var textSecondary = TryFindResource("ControlTextSecondary") as Brush ?? Brushes.Gray;
        var directBrush = TryFindResource("StatusSuccessDot") as Brush ?? Brushes.SeaGreen;
        var p2pBrush = TryFindResource("ControlAccent") as Brush ?? Brushes.DodgerBlue;
        var relayBrush = TryFindResource("StatusWarningDot") as Brush ?? Brushes.DarkOrange;
        var relayHalo = TryFindResource("StatusWarningHalo") as Brush ?? Brushes.LemonChiffon;
        var iconFont = TryFindResource("FluentIconFont") as FontFamily ?? new FontFamily("Segoe Fluent Icons");

        Brush PathBrush(SessionPath p) => p switch
        {
            SessionPath.Relay or SessionPath.RelayQuic => relayBrush,
            SessionPath.PeerQuic or SessionPath.PeerTcp => p2pBrush,
            _ => directBrush
        };

        double nodeW = Math.Clamp(width * 0.22, 84, 114);
        const double nodeH = 62;
        double leftX = 10;
        double rightX = width - nodeW - 10;
        double midY = height / 2d;
        double nodeY = midY - nodeH / 2d;

        double leftEdge = leftX + nodeW;
        double rightEdge = rightX;

        if (!anyRelay)
        {
            if (singleLane)
            {
                DrawTopologyLink(leftEdge, midY, rightEdge, midY, PathBrush(paths.Video),
                    $"{Strings.Get("NetworkDiag.LaneBoth")} · {videoLabel}", cardBg, textPrimary);
            }
            else
            {
                double topY = midY - 24;
                double botY = midY + 24;
                DrawTopologyLink(leftEdge, topY, rightEdge, topY, PathBrush(paths.Video),
                    $"{Strings.Get("NetworkDiag.LaneVideo")} · {videoLabel}", cardBg, textPrimary);
                DrawTopologyLink(leftEdge, botY, rightEdge, botY, PathBrush(paths.Control),
                    $"{Strings.Get("NetworkDiag.LaneControl")} · {controlLabel}", cardBg, textPrimary);
            }
        }
        else
        {
            double relayW = Math.Clamp(width * 0.20, 82, 106);
            const double relayH = 48;
            double relayX = (width - relayW) / 2d;
            double relayY = singleLane ? midY - relayH / 2d : height - relayH - 12;
            double relayMidY = relayY + relayH / 2d;

            if (singleLane)
            {
                DrawTopologyLink(leftEdge, midY, relayX, relayMidY, relayBrush, null, cardBg, textPrimary);
                DrawTopologyLink(relayX + relayW, relayMidY, rightEdge, midY, relayBrush, null, cardBg, textPrimary);
                DrawPillBadge(width / 2d, relayY - 14, $"{Strings.Get("NetworkDiag.LaneBoth")} · {videoLabel}", relayBrush, cardBg, textPrimary);
            }
            else
            {
                // Video lane
                if (videoRelay)
                {
                    DrawTopologyLink(leftEdge, midY + 10, relayX, relayMidY, relayBrush, null, cardBg, textPrimary);
                    DrawTopologyLink(relayX + relayW, relayMidY, rightEdge, midY + 10, relayBrush, null, cardBg, textPrimary);
                    DrawPillBadge(width / 2d, relayY - 14, $"{Strings.Get("NetworkDiag.LaneVideo")} · {videoLabel}", relayBrush, cardBg, textPrimary);
                }
                else
                {
                    double directY = 26;
                    DrawCurvedLink(leftEdge, midY - 14, rightEdge, midY - 14, directY, PathBrush(paths.Video),
                        $"{Strings.Get("NetworkDiag.LaneVideo")} · {videoLabel}", cardBg, textPrimary);
                }

                // Control lane
                if (controlRelay)
                {
                    DrawTopologyLink(leftEdge, midY + 14, relayX, relayMidY, relayBrush, null, cardBg, textPrimary);
                    DrawTopologyLink(relayX + relayW, relayMidY, rightEdge, midY + 14, relayBrush, null, cardBg, textPrimary);
                    if (!videoRelay)
                        DrawPillBadge(width / 2d, relayY - 14, $"{Strings.Get("NetworkDiag.LaneControl")} · {controlLabel}", relayBrush, cardBg, textPrimary);
                }
                else
                {
                    double directY = 26;
                    DrawCurvedLink(leftEdge, midY - 14, rightEdge, midY - 14, directY, PathBrush(paths.Control),
                        $"{Strings.Get("NetworkDiag.LaneControl")} · {controlLabel}", cardBg, textPrimary);
                }
            }

            DrawTopologyNode(relayX, relayY, relayW, relayH, "\uE753", Strings.Get("NetworkDiag.NodeRelay"),
                null, relayHalo, relayBrush, textPrimary, textSecondary, iconFont);
        }

        string? localSub = paths.VideoFamily switch
        {
            System.Net.Sockets.AddressFamily.InterNetwork => "IPv4",
            System.Net.Sockets.AddressFamily.InterNetworkV6 => "IPv6",
            _ => null
        };
        string remoteSub = _connection.Endpoint;
        if (remoteSub.Length > 16) remoteSub = remoteSub[..15] + "…";

        DrawTopologyNode(leftX, nodeY, nodeW, nodeH, "\uE7F4", Strings.Get("NetworkDiag.NodeLocal"),
            localSub, cardBg, cardBorder, textPrimary, textSecondary, iconFont);
        DrawTopologyNode(rightX, nodeY, nodeW, nodeH, "\uE7F8", Strings.Get("NetworkDiag.NodeRemote"),
            remoteSub, cardBg, cardBorder, textPrimary, textSecondary, iconFont);
    }

    private void DrawTopologyNode(double x, double y, double w, double h, string glyph, string title, string? subtitle,
        Brush bg, Brush border, Brush primaryFg, Brush secondaryFg, FontFamily iconFont)
    {
        var card = new Border
        {
            Width = w, Height = h,
            Background = bg, BorderBrush = border, BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 6, 8, 6)
        };
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var header = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        header.Children.Add(new TextBlock
        {
            Text = glyph, FontFamily = iconFont, FontSize = 14, Foreground = primaryFg,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0)
        });
        header.Children.Add(new TextBlock
        {
            Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = primaryFg,
            VerticalAlignment = VerticalAlignment.Center
        });
        stack.Children.Add(header);
        if (!string.IsNullOrEmpty(subtitle))
        {
            stack.Children.Add(new TextBlock
            {
                Text = subtitle, FontSize = 10.5, Foreground = secondaryFg,
                HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0)
            });
        }
        card.Child = stack;
        Canvas.SetLeft(card, x);
        Canvas.SetTop(card, y);
        NetworkTopologyCanvas.Children.Add(card);
    }

    private void DrawTopologyLink(double x1, double y1, double x2, double y2, Brush stroke, string? label, Brush pillBg, Brush pillFg)
    {
        NetworkTopologyCanvas.Children.Add(new Line
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Stroke = stroke, StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        });
        DrawEndpointDot(x1, y1, stroke);
        DrawEndpointDot(x2, y2, stroke);
        if (!string.IsNullOrEmpty(label))
            DrawPillBadge((x1 + x2) / 2d, (y1 + y2) / 2d, label, stroke, pillBg, pillFg);
    }

    private void DrawCurvedLink(double x1, double y1, double x2, double y2, double apexY, Brush stroke, string label, Brush pillBg, Brush pillFg)
    {
        double midX = (x1 + x2) / 2d;
        var figure = new PathFigure { StartPoint = new Point(x1, y1) };
        figure.Segments.Add(new QuadraticBezierSegment(new Point(midX, apexY), new Point(x2, y2), true));
        NetworkTopologyCanvas.Children.Add(new System.Windows.Shapes.Path
        {
            Data = new PathGeometry([figure]),
            Stroke = stroke, StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        });
        DrawEndpointDot(x1, y1, stroke);
        DrawEndpointDot(x2, y2, stroke);
        // Bezier midpoint at t=0.5 is 0.25*P0 + 0.5*P1 + 0.25*P2
        double labelY = 0.25 * y1 + 0.5 * apexY + 0.25 * y2;
        DrawPillBadge(midX, labelY, label, stroke, pillBg, pillFg);
    }

    private void DrawEndpointDot(double x, double y, Brush fill)
    {
        var dot = new Ellipse { Width = 7, Height = 7, Fill = fill };
        Canvas.SetLeft(dot, x - 3.5);
        Canvas.SetTop(dot, y - 3.5);
        NetworkTopologyCanvas.Children.Add(dot);
    }

    private void DrawPillBadge(double centerX, double centerY, string text, Brush borderBrush, Brush bg, Brush fg)
    {
        var badge = new Border
        {
            Background = bg, BorderBrush = borderBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 2)
        };
        badge.Child = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = fg };
        badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(badge, centerX - badge.DesiredSize.Width / 2d);
        Canvas.SetTop(badge, centerY - badge.DesiredSize.Height / 2d);
        NetworkTopologyCanvas.Children.Add(badge);
    }

    private void UpdateLatency(MediaLatency? latency)
    {
        LatencyTable.Visibility = latency is null ? Visibility.Collapsed : Visibility.Visible;
        LatencyNote.Visibility = LatencyTable.Visibility;
        if (latency is null) return;
        if (LatencyTable.Children.Count == 0)
        {
            for (int row = 0; row < 5; row++)
            {
                LatencyTable.RowDefinitions.Add(new() { Height = GridLength.Auto });
                for (int column = 0; column < 4; column++)
                {
                    var cell = new System.Windows.Controls.TextBlock
                    {
                        TextAlignment = column == 0 ? TextAlignment.Left : TextAlignment.Right,
                        FontWeight = row == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2)
                    };
                    System.Windows.Controls.Grid.SetColumn(cell, column);
                    System.Windows.Controls.Grid.SetRow(cell, row);
                    LatencyTable.Children.Add(cell);
                }
            }
        }
        for (int row = 0; row < 5; row++)
        {
            string[] values = row == 0
                ? [Strings.Get("Latency.Title"), Strings.Get("Latency.Current"), Strings.Get("Latency.Mean"), "P95"]
                : latency.Row((LatencyStage)(row - 1), Strings.Get);
            for (int i = 0; i < 4; i++)
                ((System.Windows.Controls.TextBlock)LatencyTable.Children[row * 4 + i]).Text = values[i];
        }
    }

    private readonly CancellationTokenSource _lifetime=new();
    private readonly Func<ViewerStatistics> _source;
    private readonly ViewerConnectionDetails _connection;
    private readonly Func<double> _latestRtt;
    private readonly Func<(string Text, PresentedVideoDiagnostic? Diagnostic)> _videoPath;
    private readonly Func<VideoPixelSize?> _presentationSize;
    private readonly string _localOs = LocalOsDescription();
    public Task Completion{get;private set;}=Task.CompletedTask;
    internal string DisplayText => ReportText.Text;
    internal string DiagnosticReport { get; private set; } = "";
    private string? _shareReportText;
    private SessionDiagnosticSample? _bundleSample;
    private bool _exportingBundle;
    internal Action<string> WriteToClipboard { get; set; } = System.Windows.Clipboard.SetText;
    internal Func<string?>? ChooseBundlePathForVerification { get; set; }
    internal int Updates{get;private set;}
    internal static string FallbackDescription(string? reason) => reason switch
    {
        null => "",
        "udp-local-unavailable" => Strings.Get("Ui.SessionStatistics.Text517"),
        "udp-not-offered" => Strings.Get("Ui.SessionStatistics.Text510"),
        "udp-attach-failed" => Strings.Get("Ui.SessionStatistics.Text514"),
        "udp-datagrams-silent" => Strings.Get("Ui.SessionStatistics.Text513"),
        "udp-interrupted" => Strings.Get("Ui.SessionStatistics.Text512"),
        "udp-host-fallback" => Strings.Get("Ui.SessionStatistics.Text511"),
        "udp-persistent-loss" or "udp-recovered-persistent-loss" => Strings.Get("Ui.SessionStatistics.Text516"),
        "udp-frame-too-large" => Strings.Get("Ui.SessionStatistics.Text519"),
        TcpVideoFallbackProtocol.Reason => Strings.Get("Ui.SessionStatistics.DirectTcpFallback"),
        "udp-host-send-interrupted" => Strings.Get("Ui.SessionStatistics.Text509"),
        _ => Strings.Get("Ui.SessionStatistics.Text515")
    };
    public SessionStatisticsWindow(Window owner, Func<ViewerStatistics> source, ViewerConnectionDetails connection,
        Func<double> latestRtt, Func<(string Text, PresentedVideoDiagnostic? Diagnostic)> videoPath,
        Func<VideoPixelSize?> presentationSize)
    {
        InitializeComponent();
        DesktopAppearance.ApplyWindowChrome(this);
        Owner=owner;_source=source;_connection=connection;_latestRtt=latestRtt;_videoPath=videoPath;_presentationSize=presentationSize;
        EndpointLabel.Text = connection.Endpoint;
        SizeChanged += (_, _) => UpdateAdaptiveLayout();
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, _) => CopyReport()));
        InputBindings.Add(new KeyBinding(ApplicationCommands.Copy, Key.C, ModifierKeys.Control));
        Loaded+=(_,_)=>Completion=Refresh();Closed+=(_,_)=>{_lifetime.Cancel();_=Completion.ContinueWith(_=>_lifetime.Dispose(),TaskScheduler.Default);};
    }

    private void UpdateAdaptiveLayout()
    {
        bool narrow = ActualWidth > 0 && ActualWidth < 560;
        int targetKpiCols = narrow ? 2 : 4;
        int targetChartCols = narrow ? 1 : 2;
        if (KpiGrid.Columns != targetKpiCols) KpiGrid.Columns = targetKpiCols;
        if (ChartsGrid.Columns != targetChartCols) ChartsGrid.Columns = targetChartCols;
    }

    private void CopyDetails(object sender, RoutedEventArgs e) => CopyReport();

    private void CopyShareDetails(object sender, RoutedEventArgs e)
    {
        if (_shareReportText is { } report) CopyReportText(report, "Viewer.StatisticsShareCopied");
    }

    private void CloseDetails(object sender, RoutedEventArgs e) => Close();

    private async void ExportDiagnosticBundle(object sender, RoutedEventArgs e)
    {
        if (_exportingBundle || _bundleSample is not { } snapshot) return;
        string? destination = ChooseBundlePathForVerification is { } choose ? choose() : ChooseBundlePath();
        if (destination is null) return;
        _exportingBundle = true;
        ExportBundleButton.IsEnabled = false;
        try
        {
            await Task.Run(() => SessionDiagnosticBundle.Write(destination, snapshot, _connection.ActivityId,
                ViewerSessionLog.LogPath, GraphicsDiagnostics.CodecCapabilitiesJson));
            LocalizedText.Bind(CopyStatus, "Text", "Viewer.DiagnosticBundleSaved");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ViewerSessionLog.Record("diagnostic-bundle-failed", error);
            LocalizedText.Bind(CopyStatus, "Text", "Viewer.DiagnosticBundleFailed");
        }
        finally
        {
            _exportingBundle = false;
            ExportBundleButton.IsEnabled = _bundleSample is not null;
        }
    }

    private string? ChooseBundlePath()
    {
        var picker = new SaveFileDialog
        {
            Title = Strings.Get("Viewer.ExportDiagnosticBundle"),
            Filter = Strings.Get("Viewer.DiagnosticBundleFilter") + "|*.zip",
            DefaultExt = ".zip", FileName = "RelaxDesk-diagnostics.zip"
        };
        return picker.ShowDialog(this) == true ? picker.FileName : null;
    }

    private void CopyReport() => CopyReportText(DiagnosticReport.Length == 0 ? DisplayText : DiagnosticReport, "Ui.SessionStatistics.Text216");

    private void CopyReportText(string report, string successKey)
    {
        try { WriteToClipboard(report); LocalizedText.Bind(CopyStatus,"Text",successKey); }
        catch (ExternalException) { LocalizedText.Bind(CopyStatus,"Text","Ui.SessionStatistics.Text138"); }
    }

    private static string LocalOsDescription()
    {
        string architecture = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        string build = Environment.OSVersion.Version.ToString();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            string edition = (key?.GetValue("EditionID") as string) switch { "Core" => "Home", "CoreSingleLanguage" => "Home Single Language", { } value => value, _ => "" };
            string release = key?.GetValue("DisplayVersion") as string ?? "";
            string product = key?.GetValue("InstallationType") as string == "Client"
                ? (Environment.OSVersion.Version.Build >= 22000 ? "Windows 11" : "Windows 10")
                : key?.GetValue("ProductName") as string ?? "Windows";
            return $"{product} {edition} {release} {architecture}（{build}）";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return $"Windows {architecture}（{build}）"; }
    }

    private async Task Refresh()
    {
        ViewerStatistics? previous=null;
        long previousSampleTime = 0;
        try
        {
            while(!_lifetime.IsCancellationRequested)
            {
                var sample=await Task.Run(_source,_lifetime.Token);
                long sampleTime = Stopwatch.GetTimestamp();_lifetime.Token.ThrowIfCancellationRequested();var pipeline=sample.Pipeline;
                // A sampling interval spanning a path switch includes traffic
                // from both paths and cannot be attributed to the displayed one.
                var rate = previous?.Transport == sample.Transport && previous.TransportRevision == sample.TransportRevision
                    ? PipelineRate.Between(previous.Pipeline, pipeline) : null;
                var previousAudio = previous?.Audio;
                previous = sample;
                string Format(string name)
                {
                    var stage=pipeline.Stages.FirstOrDefault(value=>value.Name==name);
                    return stage is null?Strings.Get("Ui.SessionStatistics.Text328"):$"{stage.P50Milliseconds:F2} / {stage.P95Milliseconds:F2} ms  (n={stage.Samples})";
                }
                string network = "";
                if (sample.Transport == "UDP" && sample.Network is { } udp)
                {
                    double observed = udp.Frames.DeliveredFrames + (double)udp.Frames.MissingFrames;
                    string gaps = observed == 0 ? Strings.Get("Ui.SessionStatistics.Text406") : $"{udp.Frames.MissingFrames * 100d / observed:F1}%";
                    network = Strings.Format("Ui.SessionStatistics.Text050",gaps,udp.Frames.ReassemblyDepth,udp.Frames.DiscardedAssemblies);
                    if (udp.Frames.FrameArrivalJitterMs is double jitter)
                        network += Strings.Format("Ui.SessionStatistics.Text439",jitter);
                    if (udp.HostSend?.EstimatedLossPercent() is double lossPercent)
                        network += Strings.Format("Ui.SessionStatistics.Text026", lossPercent);
                    if (sample.HostQueue is null && udp.HostSend is { VideoQueueDepth: int depth, VideoQueueDrops: long drops })
                        network += Strings.Format("Ui.SessionStatistics.Text030",depth,drops);
                    if (udp.Quic is { } path)
                    {
                        string variation = path.RttVariationMicroseconds == uint.MaxValue ? Strings.Get("Ui.SessionStatistics.Text328") : $"{path.RttVariationMicroseconds / 1000d:F2} ms";
                        network += Strings.Format("Ui.SessionStatistics.Text040",path.RttMicroseconds / 1000d,variation) +
                            Strings.Format("Ui.SessionStatistics.Text041",path.ReceivedPackets,path.ReorderedPackets) +
                            Strings.Format("Ui.SessionStatistics.Text051",path.ReceiverQueueDrops);
                    }
                }
                if (sample.HostQueue is { } queue)
                    network += Strings.Format("Ui.SessionStatistics.Text030",queue.Depth,queue.Dropped);
                double currentRtt = _latestRtt();
                string rtt = !double.IsFinite(currentRtt) || currentRtt < 0 ? Strings.Get("Ui.SessionStatistics.Text406")
                    : currentRtt < 1 ? Strings.Get("Ui.SessionStatistics.Text182") : $"{currentRtt:F1} ms";
                var activePaths = sample.Paths ?? SessionPaths.FromTransport(false, sample.Transport, false, false, false);
                string route = activePaths.Describe(includeTransport: true);
                string compactPath = activePaths.CompactActivePaths();
                ActivePathText.Text = compactPath;
                ActivePathBadge.Visibility = string.IsNullOrEmpty(compactPath) ? Visibility.Collapsed : Visibility.Visible;
                Summary.Text = Strings.Format("Ui.SessionStatistics.Text057", route, rtt);
                string size = sample.VideoWidth > 0 && sample.VideoHeight > 0 ? $"{sample.VideoWidth} × {sample.VideoHeight}" : Strings.Get("Ui.SessionStatistics.Text407");
                string features = _connection.Features.Length == 0 ? Strings.Get("Ui.SessionStatistics.Text281") : string.Join("、", _connection.Features);
                string fps = rate is null ? Strings.Get("Ui.SessionStatistics.Text401") : $"{rate.FramesPerSecond:F1}";
                string traffic = rate is null ? Strings.Get("Ui.SessionStatistics.Text401") : $"{rate.ApplicationMegabitsPerSecond:F3} Mbit/s";
                KpiFpsValue.Text = rate is null ? "—" : $"{rate.FramesPerSecond:F1}";
                KpiFpsSub.Text = size;
                KpiBitrateValue.Text = rate is null ? "—" : $"{rate.ApplicationMegabitsPerSecond:F2} Mb/s";
                KpiBitrateSub.Text = compactPath;
                KpiRttValue.Text = rtt;
                KpiRttSub.Text = sample.Transport;
                var videoLatencyReading = sample.Latency?.Read(LatencyStage.Video, currentOnly: true);
                var audioLatencyReading = sample.Latency?.Read(LatencyStage.Audio, currentOnly: true);
                KpiVideoLatencyValue.Text = LatencyReading.Ms(videoLatencyReading?.Current, estimate: true);
                KpiVideoLatencySub.Text = audioLatencyReading?.Current is double audioMs
                    ? $"{Strings.Get("Latency.Audio")} ≈{audioMs:F0} ms"
                    : Strings.Get("Latency.Audio") + " —";
                AppendHistory(_rttHistory, double.IsFinite(currentRtt) && currentRtt >= 0 ? currentRtt : null);
                AppendHistory(_videoLatencyHistory, videoLatencyReading?.Current);
                AppendHistory(_fpsHistory, rate?.FramesPerSecond);
                AppendHistory(_bitrateHistory, rate?.ApplicationMegabitsPerSecond);
                if (_activeTab == 0) RedrawCharts();
                string transport = sample.Transport + FallbackDescription(sample.Transport == "TCP/TLS" ? sample.Fallback : null);
                string mediaSummary = (sample.Paths is { Preference: not null } details ? details.Details(key => Strings.Get(key)) : route) + "\n" + (sample.AttachmentPaths is { } attachments ? attachments + "\n" : "") +
                    Strings.Format("Ui.SessionStatistics.Text429",transport,rtt,traffic,fps);
                if (sample.Audio is { } audio)
                {
                    string unavailable = Strings.Get("Ui.SessionStatistics.Text328");
                    string audioRate = previousAudio is not null && ReferenceEquals(audio.Stream, previousAudio.Stream)
                        ? string.Format(System.Globalization.CultureInfo.CurrentCulture, "{0:F1} kbit/s",
                            (audio.PayloadBytes - previousAudio.PayloadBytes) * 8d /
                            (1000 * Stopwatch.GetElapsedTime(previousSampleTime, sampleTime).TotalSeconds))
                        : unavailable;
                    mediaSummary += "\n" + Strings.Format("Viewer.AudioStatistics", audio.Codec, audio.Transport, audioRate,
                        audio.BufferedMs, audio.Late, audio.DeviceRecoveries, audio.TransportRecoveries,
                        Format("audio_video_submit_skew"));
                    if (audio.SendQueue is { } sendQueue)
                        mediaSummary += "\n" + Strings.Format("Viewer.AudioSendQueue", sendQueue.Packets, sendQueue.Dropped);
                    if (audio.Datagrams is { } udpAudio)
                    {
                        double observed = (double)udpAudio.Decoded + udpAudio.Evicted + udpAudio.Lost;
                        string loss = observed > 0 ? $"{100d * udpAudio.Lost / observed:F1}%" : unavailable;
                        mediaSummary += "\n" + Strings.Format("Viewer.AudioDatagramStatistics", loss, udpAudio.Reordered,
                            udpAudio.Expired, udpAudio.Duplicate, udpAudio.Plc, udpAudio.Fec, udpAudio.TargetMs);
                        mediaSummary += "\n" + Strings.Format("Audio.DatagramHealth", udpAudio.Lost, udpAudio.Evicted,
                            udpAudio.DirectDecodePercent, udpAudio.Resyncs);
                    }
                }
                previousSampleTime = sampleTime;
                var (mediaFormat, presentedVideo) = _videoPath();
                string codecLabel = presentedVideo is { } pv
                    ? VideoEncoderStatusProtocol.BaseCodec(pv.Codec) switch
                    {
                        MediaCodec.DeflateBgra => "RGB",
                        MediaCodec.Av1 => "AV1",
                        MediaCodec.Hevc => "H.265",
                        MediaCodec.Hevc444 => "H.265 4:4:4",
                        MediaCodec.H264444 => "H.264 4:4:4",
                        _ => "H.264"
                    }
                    : "";
                if (codecLabel.Length > 0)
                {
                    KpiFpsSub.Text = $"{size} · {codecLabel}";
                    ActivePathText.Text = string.IsNullOrEmpty(compactPath) ? codecLabel : $"{compactPath} · {codecLabel}";
                    ActivePathBadge.Visibility = Visibility.Visible;
                }
                var presentedSize = presentedVideo is null ? null : _presentationSize();
                string FormatSize(VideoPixelSize? pixels) => pixels is { } value
                    ? $"{value.Width} × {value.Height}" : Strings.Get("Ui.SessionStatistics.Text328");
                string sizes = Strings.Format("Viewer.VideoPipelineSizes", FormatSize(presentedVideo?.CaptureSize),
                    presentedVideo is { } video ? FormatSize(new(video.Width, video.Height)) : FormatSize(null),
                    FormatSize(presentedSize));
                string videoDetails = Strings.Format("Ui.SessionStatistics.Text384",size,_connection.InputVersion,_connection.DisplayVersion,_connection.VideoVersion) +
                    Strings.Format("Ui.SessionStatistics.Text130",features) + "\n" + mediaFormat + "\n" + sizes + "\n";
                string header =
                    Strings.Format("Ui.SessionStatistics.Text499",DateTimeOffset.UtcNow,_connection.ConnectedAt.UtcDateTime) +
                    Strings.Format("Ui.SessionStatistics.Text374",_connection.ActivityId,BuildIdentity.Display,RuntimeInformation.ProcessArchitecture,_localOs) +
                    mediaSummary +
                    Strings.Format("Ui.SessionStatistics.Text477",_connection.Endpoint,_connection.Login) +
                    videoDetails;
                string FormatMetrics()=>Strings.Format("Ui.SessionStatistics.Text177",network,sample.Received,pipeline.Frames,sample.GpuFrames,sample.CpuFrames,sample.ControlDepth,sample.CoalescedMoves,sample.DroppedPointerMoves,pipeline.Dropped,pipeline.QueueDepth,(pipeline.Frames+(double)pipeline.Dropped>0?(pipeline.Dropped*100d/(pipeline.Frames+(double)pipeline.Dropped)).ToString("F1")+"%":Strings.Get("Ui.SessionStatistics.Text406")),sample.ReadbackBytes/1048576d,sample.RendererGenerations,(pipeline.CpuPercent is{} cpu?cpu.ToString("F1")+"%":Strings.Get("Ui.SessionStatistics.Text328")),(pipeline.WorkingSetBytes is{} memory?(memory/1048576d).ToString("F1")+" MiB":Strings.Get("Ui.SessionStatistics.Text328")),Format("control_rtt"),Format("input_queue"),Format("control_queue"),Format("capture"),Format("encode"),Format("decode"),Format("render_submit"),Format("gpu_draw_submit"),Format("present_call"),Format("decode_to_render_submit"),Format("frame_interval"),PipelineMetrics.SampleLimit,pipeline.InvalidSamples);
                string Mean(string stage) => pipeline.Stages.FirstOrDefault(value => value.Name == stage)
                    ?.RecentMeanMilliseconds is double ms ? $"{ms:F1} ms" : Strings.Get("Ui.SessionStatistics.Text328");
                UpdateLatency(sample.Latency);
                UpdateNetworkDiagnostics(sample.NetworkDiagnostics, activePaths, currentRtt, rtt, sample.Network, sample.Transport == "TCP/TLS" ? sample.Fallback : null);
                LatencySummary.Text = Strings.Format("Viewer.ConnectionAverageLatencies",
                    Mean("video_submit_latency"), Mean("control_rtt"), Mean("audio_output_queue"));
                ReportText.Text = header;
                string stages = sample.Latency is not { } measured ? "" :
                    Strings.Get("Latency.Stages") + " · " + Strings.Get("Latency.Mean") + " / P95\n" +
                    string.Join("\n", Enum.GetValues<LatencyStage>().Skip(4).Select(stage =>
                    {
                        var row = measured.Row(stage, Strings.Get);
                        return $"{row[0]}   {row[2]} / {row[3]}";
                    })) + "\n\n";
                string performance = stages + Strings.Format("Viewer.PerformanceRecovery", sample.KeyframeRequests, Format("video_submit_latency")) +
                    "\n\n" + FormatMetrics();
                PerformanceDetails.Visibility = Visibility.Visible;
                PerformanceText.Text = performance;
                string networkTrace = sample.NetworkDiagnostics is { } diag && diag.Events.Count > 0
                    ? "\n\n" + Strings.Get("NetworkDiag.Title") + "\n" + diag.FormatTimeline()
                    : "";
                DiagnosticReport = header + performance + networkTrace;
                // Build from the metrics, not by removing localized lines from the full report.
                // No endpoint, login, activity ID, local system description or timestamps.
                _shareReportText = mediaSummary + videoDetails + performance + networkTrace;
                ShareReportButton.IsEnabled = true;
                _bundleSample = new(pipeline, sample.Received, sample.GpuFrames, sample.CpuFrames,
                    sample.ReadbackBytes, sample.VideoWidth, sample.VideoHeight, sample.Paths, sample.HostQueue,
                    sample.Network, double.IsFinite(currentRtt) && currentRtt >= 0 ? currentRtt : null, presentedVideo, sample.KeyframeRequests, presentedSize);
                ExportBundleButton.IsEnabled = !_exportingBundle;
                Updates++;await Task.Delay(500,_lifetime.Token);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception e){DiagnosticReport="";ActivePathBadge.Visibility=Visibility.Collapsed;NetworkTimelineCard.Visibility=Visibility.Collapsed;NetworkCapabilitiesPanel.Visibility=Visibility.Collapsed;NetworkFallbackBanner.Visibility=Visibility.Collapsed;PerformanceDetails.Visibility=Visibility.Collapsed;UpdateLatency(null);LatencySummary.Text="";_shareReportText=null;_bundleSample=null;ShareReportButton.IsEnabled=ExportBundleButton.IsEnabled=false;LocalizedText.Bind(Summary,"Text","Ui.SessionStatistics.Text423");LocalizedText.Bind(ReportText,"Text","Ui.SessionStatistics.Text424");_=Task.Run(()=>ViewerSessionLog.Record("statistics-unavailable",e));}
    }
}
