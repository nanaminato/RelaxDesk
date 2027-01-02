using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Presentation;
using System.Net.Sockets;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class StatisticsWindow
{
    private sealed class Topology : Canvas
    {
        private readonly AppearancePalette _palette;
        private readonly string _endpoint;
        private SessionPaths? _paths;

        internal Topology(AppearancePalette palette, string endpoint)
        {
            _palette = palette;
            _endpoint = endpoint;
            Height = 164;
            SizeChanged += (_, _) => Draw();
        }

        internal void ShowPaths(SessionPaths paths)
        {
            if (_paths == paths) return;
            _paths = paths;
            Draw();
        }

        private void Draw()
        {
            Children.Clear();
            if (_paths is not { } paths || Bounds.Width < 200) return;
            double width = Bounds.Width, center = width / 2, middle = Height / 2;
            double side = Math.Clamp(width * .22, 78, 114);
            double gap = width - side * 2;
            var surface = Brush.Parse(_palette.Surface);
            var outline = Brush.Parse(_palette.Border);
            var warning = Brush.Parse("#D68916");
            static bool Relay(SessionPath path) => path is SessionPath.Relay or SessionPath.RelayQuic;
            var video = SessionPaths.CompactLabel(paths.Video, paths.VideoFamily);
            var control = SessionPaths.CompactLabel(paths.Control, paths.ControlFamily);
            bool shared = video == control;
            bool viaRelay = Relay(paths.Video) || Relay(paths.Control);
            double relayY = shared ? middle + 12 : Height - 30;

            void Place(Control item, double x, double y)
            {
                SetLeft(item, x);
                SetTop(item, y);
                Children.Add(item);
            }
            void Node(double x, double y, double w, string glyph, string key, string? detail, IBrush border)
            {
                var content = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
                var title = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 5 };
                title.Children.Add(new TextBlock
                {
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12,
                    Text = glyph, VerticalAlignment = VerticalAlignment.Center
                });
                title.Children.Add(new TextBlock { Text = Strings.Get(key), FontWeight = FontWeight.SemiBold,
                    MaxWidth = w - 26, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
                content.Children.Add(title);
                if (detail is not null) content.Children.Add(new TextBlock
                {
                    Text = detail, Foreground = Brush.Parse(_palette.Secondary), FontSize = 11,
                    TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
                });
                double h = detail is null ? 48 : 64;
                var node = new Border { Background = surface, BorderBrush = border, BorderThickness = new(1),
                    CornerRadius = new(8), Width = w, Height = h, Child = content, Padding = new(4, 2) };
                ToolTip.SetTip(node, Strings.Get(key) + (detail is null ? "" : "\n" + detail));
                Place(node, x, y - h / 2);
            }
            void Link(SessionPath path, string lane, string label, double offset)
            {
                var color = Relay(path) ? warning : Brush.Parse(path is SessionPath.PeerTcp or SessionPath.PeerQuic
                    ? _palette.Accent : "#15966D");
                double edge = middle + offset;
                double apex = viaRelay ? Relay(path) ? relayY : 26 : edge;
                var geometry = new StreamGeometry();
                using (var ctx = geometry.Open())
                {
                    ctx.BeginFigure(new(side, edge), false);
                    ctx.CubicBezierTo(new(side + gap / 4, edge), new(side + gap / 4, apex), new(center, apex));
                    ctx.CubicBezierTo(new(width - side - gap / 4, apex), new(width - side - gap / 4, edge), new(width - side, edge));
                    ctx.EndFigure(false);
                }
                Place(new Avalonia.Controls.Shapes.Path { Data = geometry, Stroke = color, StrokeThickness = 2 }, 0, 0);
                string text = Strings.Get(lane) + " · " + label;
                var badge = new Border
                {
                    Background = surface, BorderBrush = color, BorderThickness = new(1), CornerRadius = new(12),
                    MaxWidth = gap - 8, Padding = new(7, 3), Child = new TextBlock
                    {
                        Text = text, FontSize = 11, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
                    }
                };
                ToolTip.SetTip(badge, text);
                badge.Measure(new Size(gap - 8, 36));
                double y = Relay(path) ? relayY - 42 : apex;
                if (!shared && Relay(paths.Video) && Relay(paths.Control)) y = relayY - (lane == "NetworkDiag.LaneVideo" ? 74 : 42);
                Place(badge, center - badge.DesiredSize.Width / 2, y - badge.DesiredSize.Height / 2);
            }
            if (shared) Link(paths.Video, "NetworkDiag.LaneBoth", video, 0);
            else
            {
                Link(paths.Video, "NetworkDiag.LaneVideo", video, Relay(paths.Video) ? 16 : -22);
                Link(paths.Control, "NetworkDiag.LaneControl", control, Relay(paths.Video) ? -16 : 22);
            }
            if (viaRelay)
            {
                var relayWidth = Math.Min(gap - 12, 106);
                Node(center - relayWidth / 2, relayY, relayWidth, "\uE753", "NetworkDiag.NodeRelay", null, warning);
            }
            var family = paths.VideoFamily switch
            {
                AddressFamily.InterNetwork => "IPv4", AddressFamily.InterNetworkV6 => "IPv6", _ => null
            };
            Node(0, middle, side, "\uE7F4", "NetworkDiag.NodeLocal", family, outline);
            Node(width - side, middle, side, "\uE7F8", "NetworkDiag.NodeRemote", _endpoint, outline);
        }
    }
}
