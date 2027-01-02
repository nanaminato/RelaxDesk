using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Presentation;
using RelaxDesk.Windows.Viewer;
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
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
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
        private readonly SemanticPalette _semantic;
        private DesktopFiles? _manual;
        private long _total;
        private string? _result;
        private bool _preparing;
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
            _total = paste.TotalBytes;
            _semantic = SemanticPalette.For(owner.RequestedThemeVariant == Avalonia.Styling.ThemeVariant.Dark
                ? AppearanceTheme.Dark : AppearanceTheme.Light);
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
            _view._icon.Foreground = _view._percent.Foreground = Brush.Parse(colors.AccentText);
            _bar.Foreground = Brush.Parse(colors.Accent);
            _view._track.Background = Brush.Parse(colors.Background);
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
            _view._cancel.Click += (_, _) => RequestCancel();
            _timer.Tick += (_, _) => Refresh();
            Opened += (_, _) => { _opened = Environment.TickCount64; _timer.Start(); Refresh(); };
            Closed += (_, _) =>
            {
                _timer.Stop();
                if (_paste.Current.State == Phase.Transferring) RequestCancel();
            };
        }

        // Picker transfers use the existing queue, not the virtual clipboard's progress source.
        internal void Track(DesktopFiles files)
        {
            _manual = files;
            _preparing = true;
        }

        internal void RequestCancel()
        {
            if (_session.IsCancellationRequested || _paste.Current is not { State: Phase.Transferring, Cancelling: false }) return;
            _paste.Cancel();
            _manual?.Cancel();
            if (IsVisible) Refresh();
        }

        internal void Complete(Phase outcome, string detail)
        {
            _manual = null;
            _preparing = false;
            _result = detail;
            _paste.Finish(outcome);
            if (IsVisible) Refresh();
        }

        private void ReadQueue()
        {
            if (_manual is null || Environment.TickCount64 - _opened < 100) return;
            var queue = _manual.Status;
            if (queue.Count == 0) return;
            _preparing = false;
            _total = queue.TotalBytes;
            _paste.Report(queue.CompletedBytes, queue.Current?.BytesPerSecond ?? 0);
            if (queue.Current is { } job) _view._name.Text = job.Name;
        }

        private void Refresh()
        {
            if (_session.IsCancellationRequested) { Close(); return; }
            ReadQueue();
            var state = _paste.Current;
            var now = Environment.TickCount64;
            bool transferring = state.State == Phase.Transferring;
            double pct = state.State == Phase.Ready ? 100 : _total == 0 ? 0 :
                Math.Clamp(state.Bytes * 100d / _total, 0, 100);
            _view._bar.IsIndeterminate = _preparing || state.State == Phase.Verifying;
            _view._bar.Value = pct;
            _view._percent.Text = _view._bar.IsIndeterminate ? "" : $"{pct:0}%";
            _view._cancel.IsEnabled = transferring && !state.Cancelling;
            _view._detail.Text = _result ?? state.State switch
            {
                Phase.Transferring when state.Cancelling => LabelFor("Cancelling"),
                Phase.Transferring when _preparing => Strings.Get("Desktop.Preparing"),
                Phase.Transferring => Strings.Format("Ui.ClipboardPaste.Progress", state.Bytes / 1048576d,
                    _total / 1048576d, state.BytesPerSecond / 1048576d),
                Phase.Ready => LabelFor(_sending ? "Sent" : "Ready"),
                Phase.Verifying => LabelFor("Verifying"),
                Phase.Cancelled => LabelFor("Cancelled"),
                Phase.Paused => LabelFor("Paused"),
                _ => LabelFor("Failed")
            };
            if (_view._cancel.IsEnabled && state.BytesPerSecond > 0 && state.Bytes < _total)
            {
                double seconds = (_total - state.Bytes) / state.BytesPerSecond;
                if (seconds < 86400)
                    _view._detail.Text += Environment.NewLine + Strings.Format("Ui.ClipboardPaste.Remaining",
                        TimeSpan.FromSeconds(Math.Ceiling(seconds)).ToString(@"hh\:mm\:ss"));
            }
            var elapsed = now - _opened;
            _float.Y = transferring ? Math.Sin(elapsed / 180d) * 2 : 0;
            _slide.Y = 16 * Math.Max(0, 1 - elapsed / 200d);
            if (transferring || _view._bar.IsIndeterminate) return;
            if (_finished is null)
            {
                bool ok = state.State == Phase.Ready;
                _bar.Foreground = Brush.Parse(ok ? _semantic.SuccessText : _semantic.DangerFill);
                _view._icon.Text = state.State switch { Phase.Ready => "\uE73E", Phase.Cancelled => "\uE711", _ => "\uEA39" };
                _view._icon.Foreground = Brush.Parse(ok ? _semantic.SuccessText : _semantic.DangerText);
                _view._badge.Background = Brush.Parse(ok ? _semantic.StatusSuccessHalo : _semantic.DangerSurface);
                _finished = now;
            }
            var exit = now - _finished.Value - (state.State == Phase.Failed ? 4000 : 1200);
            if (exit >= 150) Close();
            else if (exit > 0) _slide.Y = exit * 14d / 150;
        }
    }
}
