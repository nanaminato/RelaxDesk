using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Clipboard;
using Phase = RelaxDesk.Windows.Clipboard.ClipboardPasteProgress.Phase;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private abstract class ClipboardWindow : Window
    {
        protected ClipboardWindow(SessionWindow owner)
        {
            RequestedThemeVariant = owner.RequestedThemeVariant;
            FontFamily = owner.FontFamily;
            FontSize = 13;
            ShowActivated = ShowInTaskbar = CanResize = false;
            Topmost = true;
            WindowDecorations = WindowDecorations.None;
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
            Background = Brushes.Transparent;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            SizeToContent = SizeToContent.Height;
            Win32Properties.AddWndProcHookCallback(this, PreventActivation);
        }

        private static nint PreventActivation(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
        {
            if (message != 0x0021) return 0; // WM_MOUSEACTIVATE
            handled = true;
            return 3; // MA_NOACTIVATE
        }

    }

    private sealed partial class PasteWindow : ClipboardWindow
    {
        private readonly ClipboardPasteProgress _paste;
        private readonly bool _sending;
        private readonly CancellationToken _session;
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
        private readonly TextBlock _percent = new() { FontSize = 12, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, Margin = new(10, 0, 0, 0) };
        private readonly ProgressBar _bar = new() { Height = 6, Maximum = 100, Margin = new(0, 12, 0, 10) };
        private readonly TextBlock _detail = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        private readonly Button _cancel = new() { MinWidth = 88, Height = 30, Padding = new(14, 0),
            HorizontalAlignment = HorizontalAlignment.Right, HorizontalContentAlignment = HorizontalAlignment.Center,
            Margin = new(0, 12, 0, 0), Content = LabelFor("Cancel") };
        private readonly TranslateTransform _slide = new();
        private readonly TranslateTransform _float = new();
        private readonly Border _card;
        private readonly TextBlock _icon;
        private readonly Border _badge;
        private long _opened;
        private long? _finished;

        private static string LabelFor(string key) => Strings.Get("Ui.ClipboardPaste." + key);

        internal PasteWindow(SessionWindow owner, ClipboardPasteProgress paste, bool sending, CancellationToken session) : base(owner)
        {
            _paste = paste;
            _sending = sending;
            _session = session;
            var colors = owner._palette;
            Title = LabelFor(sending ? "Sending" : "Receiving");
            Width = 412;
            var icon = _icon = Glyph(sending ? "\uE898" : "\uE896", 15);
            icon.Foreground = _percent.Foreground = Brush.Parse(colors.Accent);
            icon.RenderTransform = _float;
            var badge = _badge = new Border { Width = 34, Height = 34, CornerRadius = new(17),
                Margin = new(0, 0, 12, 0), Background = Brush.Parse(colors.Selection), Child = icon };
            _detail.Foreground = Brush.Parse(colors.Secondary);
            _bar.Foreground = Brush.Parse(colors.Accent);
            var labels = new StackPanel { Children =
            {
                new TextBlock { Text = Title, FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = _detail.Foreground },
                new TextBlock { Text = paste.Name, FontSize = 14, FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush.Parse(colors.Text) }
            }};
            DockPanel.SetDock(_percent, Dock.Right);
            var header = new DockPanel { Children = { badge, _percent, labels } };
            _card = new Border
            {
                Margin = new(12), CornerRadius = new(10), BorderThickness = new(1), Padding = new(18, 16),
                BorderBrush = Brush.Parse(colors.Border), Background = Brush.Parse(colors.Surface),
                BoxShadow = BoxShadows.Parse("0 4 18 0 #38000000"), RenderTransform = _slide,
                Child = new StackPanel { Children = { header, _bar, _detail, _cancel } }
            };
            Content = _card;
            _card.PointerPressed += (_, e) =>
            {
                if (!_cancel.IsPointerOver && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
            };
            _cancel.Click += (_, _) => { paste.Cancel(); Refresh(); };
            _timer.Tick += (_, _) => Refresh();
            Opened += (_, _) => { _opened = Environment.TickCount64; _timer.Start(); Refresh(); };
            Closed += (_, _) =>
            {
                _timer.Stop();
                if (_paste.Current.State is Phase.Transferring or Phase.Verifying) _paste.Cancel();
            };
        }

        private void Refresh()
        {
            if (_session.IsCancellationRequested) { Close(); return; }
            var state = _paste.Current;
            var now = Environment.TickCount64;
            bool transferring = state.State == Phase.Transferring;
            double pct = state.State == Phase.Ready ? 100 : _paste.TotalBytes == 0 ? 0 :
                Math.Clamp(state.Bytes * 100d / _paste.TotalBytes, 0, 100);
            _bar.IsIndeterminate = state.State == Phase.Verifying;
            _bar.Value = pct;
            _percent.Text = _bar.IsIndeterminate ? "" : $"{pct:0}%";
            _cancel.IsEnabled = transferring && !state.Cancelling;
            _detail.Text = state.State switch
            {
                Phase.Transferring when state.Cancelling => LabelFor("Cancelling"),
                Phase.Transferring => Strings.Format("Ui.ClipboardPaste.Progress", state.Bytes / 1048576d,
                    _paste.TotalBytes / 1048576d, state.BytesPerSecond / 1048576d),
                Phase.Ready => LabelFor(_sending ? "Sent" : "Ready"),
                Phase.Verifying => LabelFor("Verifying"),
                Phase.Cancelled => LabelFor("Cancelled"),
                Phase.Paused => LabelFor("Paused"),
                _ => LabelFor("Failed")
            };
            if (_cancel.IsEnabled && state.BytesPerSecond > 0 && state.Bytes < _paste.TotalBytes)
            {
                double seconds = (_paste.TotalBytes - state.Bytes) / state.BytesPerSecond;
                if (seconds < 86400)
                    _detail.Text += Environment.NewLine + Strings.Format("Ui.ClipboardPaste.Remaining",
                        TimeSpan.FromSeconds(Math.Ceiling(seconds)).ToString(@"hh\:mm\:ss"));
            }
            var elapsed = now - _opened;
            _float.Y = transferring ? Math.Sin(elapsed / 180d) * 2 : 0;
            _slide.Y = 16 * Math.Max(0, 1 - elapsed / 200d);
            if (transferring || _bar.IsIndeterminate) return;
            bool ok = state.State == Phase.Ready;
            _bar.Foreground = ok ? Brushes.SeaGreen : Brushes.IndianRed;
            _icon.Text = state.State switch { Phase.Ready => "\uE73E", Phase.Cancelled => "\uE711", _ => "\uE783" };
            _icon.Foreground = ok ? Brushes.SeaGreen : Brushes.IndianRed;
            _badge.Background = ok ? Brush.Parse("#DFF6DD") : Brush.Parse("#FDE7E9");
            _finished ??= now;
            var exit = now - _finished.Value - (state.State == Phase.Failed ? 4000 : 1200);
            if (exit >= 150) Close();
            else if (exit > 0) _slide.Y = exit * 14d / 150;
        }
    }
}
