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
        private readonly ClipboardPasteCard _view = new();
        private ProgressBar _bar => _view._bar;
        private TextBlock _percent => _view._percent;
        private TextBlock _detail => _view._detail;
        private Button _cancel => _view._cancel;
        private readonly TranslateTransform _slide = new();
        private readonly TranslateTransform _float = new();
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
            _view._title.Text = Title;
            _view._title.Foreground = _view._detail.Foreground = Brush.Parse(colors.Secondary);
            _view._name.Text = paste.Name;
            _view._name.Foreground = Brush.Parse(colors.Text);
            _view._icon.Text = sending ? "\uE898" : "\uE896";
            _view._icon.Foreground = _view._percent.Foreground = _view._bar.Foreground = Brush.Parse(colors.Accent);
            _view._icon.RenderTransform = _float;
            _view._badge.Background = Brush.Parse(colors.Selection);
            _view._cancel.Content = LabelFor("Cancel");
            _view._card.BorderBrush = Brush.Parse(colors.Border);
            _view._card.Background = Brush.Parse(colors.Surface);
            _view._card.RenderTransform = _slide;
            Content = _view;
            _view._card.PointerPressed += (_, e) =>
            {
                if (!_view._cancel.IsPointerOver && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
            };
            _view._cancel.Click += (_, _) => { paste.Cancel(); Refresh(); };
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
            _view._bar.IsIndeterminate = state.State == Phase.Verifying;
            _view._bar.Value = pct;
            _view._percent.Text = _view._bar.IsIndeterminate ? "" : $"{pct:0}%";
            _view._cancel.IsEnabled = transferring && !state.Cancelling;
            _view._detail.Text = state.State switch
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
            if (_view._cancel.IsEnabled && state.BytesPerSecond > 0 && state.Bytes < _paste.TotalBytes)
            {
                double seconds = (_paste.TotalBytes - state.Bytes) / state.BytesPerSecond;
                if (seconds < 86400)
                    _view._detail.Text += Environment.NewLine + Strings.Format("Ui.ClipboardPaste.Remaining",
                        TimeSpan.FromSeconds(Math.Ceiling(seconds)).ToString(@"hh\:mm\:ss"));
            }
            var elapsed = now - _opened;
            _float.Y = transferring ? Math.Sin(elapsed / 180d) * 2 : 0;
            _slide.Y = 16 * Math.Max(0, 1 - elapsed / 200d);
            if (transferring || _view._bar.IsIndeterminate) return;
            bool ok = state.State == Phase.Ready;
            _view._bar.Foreground = ok ? Brushes.SeaGreen : Brushes.IndianRed;
            _view._icon.Text = state.State switch { Phase.Ready => "\uE73E", Phase.Cancelled => "\uE711", _ => "\uE783" };
            _view._icon.Foreground = ok ? Brushes.SeaGreen : Brushes.IndianRed;
            _view._badge.Background = ok ? Brush.Parse("#DFF6DD") : Brush.Parse("#FDE7E9");
            _finished ??= now;
            var exit = now - _finished.Value - (state.State == Phase.Failed ? 4000 : 1200);
            if (exit >= 150) Close();
            else if (exit > 0) _slide.Y = exit * 14d / 150;
        }
    }
}
