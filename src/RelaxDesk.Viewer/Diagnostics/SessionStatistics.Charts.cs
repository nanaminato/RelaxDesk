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

internal sealed partial class SessionStatisticsWindow
{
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

    private void UpdateNetworkDiagnostics(NetworkDiagnosticSnapshot? diagnostics, SessionPaths activePaths, double controlRttMs, string rttText, VideoNetworkStatistics? network, double? lossPercent, string? fallbackReason)
    {
        _lastTopologyPaths = activePaths;
        _lastTopologyRtt = rttText;
        NetworkRttText.Text = $"RTT {rttText} · {PacketLossDisplay.Format(lossPercent, Strings.Get)}";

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
}
