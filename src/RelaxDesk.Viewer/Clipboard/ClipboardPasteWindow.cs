using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    void ShowClipboardPaste(ClipboardPasteProgress paste, bool sending, CancellationToken session)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!session.IsCancellationRequested && IsVisible)
                new ClipboardPasteWindow(this, paste, sending, session).Show();
        });
    }
}

internal sealed class ClipboardPasteWindow : Window
{
    const int ExtendedStyle = -20, NoActivate = 0x08000000, MouseActivate = 0x0021;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong(nint window, int index, int style);

    readonly ClipboardPasteProgress _paste;
    readonly bool _sending;
    readonly CancellationToken _session;
    readonly DispatcherTimer _timer;
    readonly ProgressBar _bar = new() { Height = 8, Maximum = 100, Margin = new(0, 12, 0, 10) };
    readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap };
    readonly Button _cancel = new() { MinWidth = 94, Padding = new(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 14, 0, 0) };
    long _finishedAt = -1;

    internal ClipboardPasteWindow(Window owner, ClipboardPasteProgress paste, bool sending, CancellationToken session)
    {
        this._paste = paste;
        this._sending = sending;
        this._session = session;
        Owner = owner;
        Title = Text(sending ? "Sending" : "Receiving");
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStyle = WindowStyle.ToolWindow;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SizeToContent = SizeToContent.Height;
        Width = 375;
        var panel = new StackPanel { Margin = new(18) };
        panel.Children.Add(new TextBlock { Text = paste.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(_bar);
        panel.Children.Add(_detail);
        panel.Children.Add(_cancel);
        Content = panel;
        _cancel.Content = Text("Cancel");
        _cancel.Click += (_, _) => { paste.Cancel(); Refresh(); };
        SourceInitialized += (_, _) =>
        {
            nint handle = new WindowInteropHelper(this).Handle;
            SetWindowLong(handle, ExtendedStyle, GetWindowLong(handle, ExtendedStyle) | NoActivate);
            HwndSource.FromHwnd(handle).AddHook(KeepFocus);
        };
        Closing += (_, _) => paste.Cancel();
        Closed += (_, _) => _timer!.Stop();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => Refresh(), Dispatcher);
        _timer.Start();
        Refresh();
    }

    static nint KeepFocus(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != MouseActivate) return 0;
        handled = true;
        return 3; // MA_NOACTIVATE delivers the click without changing focus.
    }

    static string Text(string key) => Strings.Get("Ui.ClipboardPaste." + key);

    void Refresh()
    {
        if (_session.IsCancellationRequested) { if (IsVisible) Close(); return; }
        var state = _paste.Current;
        _bar.Value = _paste.TotalBytes == 0 ? 0 : 100.0 * state.Bytes / _paste.TotalBytes;
        _cancel.IsEnabled = state.State == ClipboardPasteProgress.Phase.Transferring && !state.Cancelling;
        _detail.Text = state.State switch
        {
            ClipboardPasteProgress.Phase.Transferring when state.Cancelling => Text("Cancelling"),
            ClipboardPasteProgress.Phase.Transferring => string.Format(Text("Progress"),
                state.Bytes / 1048576.0, _paste.TotalBytes / 1048576.0, state.BytesPerSecond / 1048576.0),
            ClipboardPasteProgress.Phase.Verifying => Text("Verifying"),
            ClipboardPasteProgress.Phase.Ready => Text(_sending ? "Sent" : "Ready"),
            ClipboardPasteProgress.Phase.Cancelled => Text("Cancelled"),
            _ => Text("Failed")
        };
        if (state is { State: ClipboardPasteProgress.Phase.Transferring, Cancelling: false, BytesPerSecond: > 0 } &&
            _paste.TotalBytes > state.Bytes)
        {
            double seconds = (_paste.TotalBytes - state.Bytes) / state.BytesPerSecond;
            if (seconds < TimeSpan.FromDays(1).TotalSeconds)
                _detail.Text += Environment.NewLine + string.Format(Text("Remaining"), TimeSpan.FromSeconds(Math.Ceiling(seconds)).ToString(@"hh\:mm\:ss"));
        }

        if (state.State is ClipboardPasteProgress.Phase.Transferring or ClipboardPasteProgress.Phase.Verifying) return;
        long now = Environment.TickCount64;
        if (_finishedAt < 0) _finishedAt = now;
        if (now - _finishedAt >= (state.State == ClipboardPasteProgress.Phase.Failed ? 4000 : 1200)) Close();
    }
}
