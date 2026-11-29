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

    readonly ClipboardPasteProgress paste;
    readonly bool sending;
    readonly CancellationToken session;
    readonly DispatcherTimer timer;
    readonly ProgressBar bar = new() { Height = 8, Maximum = 100, Margin = new(0, 12, 0, 10) };
    readonly TextBlock detail = new() { TextWrapping = TextWrapping.Wrap };
    readonly Button cancel = new() { MinWidth = 94, Padding = new(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 14, 0, 0) };
    long finishedAt = -1;

    internal ClipboardPasteWindow(Window owner, ClipboardPasteProgress paste, bool sending, CancellationToken session)
    {
        this.paste = paste;
        this.sending = sending;
        this.session = session;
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
        panel.Children.Add(bar);
        panel.Children.Add(detail);
        panel.Children.Add(cancel);
        Content = panel;
        cancel.Content = Text("Cancel");
        cancel.Click += (_, _) => { paste.Cancel(); Refresh(); };
        SourceInitialized += (_, _) =>
        {
            nint handle = new WindowInteropHelper(this).Handle;
            SetWindowLong(handle, ExtendedStyle, GetWindowLong(handle, ExtendedStyle) | NoActivate);
            HwndSource.FromHwnd(handle).AddHook(KeepFocus);
        };
        Closing += (_, _) => paste.Cancel();
        Closed += (_, _) => timer!.Stop();
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => Refresh(), Dispatcher);
        timer.Start();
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
        if (session.IsCancellationRequested) { if (IsVisible) Close(); return; }
        var state = paste.Current;
        bar.Value = paste.TotalBytes == 0 ? 0 : 100.0 * state.Bytes / paste.TotalBytes;
        cancel.IsEnabled = state.State == ClipboardPasteProgress.Phase.Transferring && !state.Cancelling;
        detail.Text = state.State switch
        {
            ClipboardPasteProgress.Phase.Transferring when state.Cancelling => Text("Cancelling"),
            ClipboardPasteProgress.Phase.Transferring => string.Format(Text("Progress"),
                state.Bytes / 1048576.0, paste.TotalBytes / 1048576.0, state.BytesPerSecond / 1048576.0),
            ClipboardPasteProgress.Phase.Verifying => Text("Verifying"),
            ClipboardPasteProgress.Phase.Ready => Text(sending ? "Sent" : "Ready"),
            ClipboardPasteProgress.Phase.Cancelled => Text("Cancelled"),
            _ => Text("Failed")
        };
        if (state is { State: ClipboardPasteProgress.Phase.Transferring, Cancelling: false, BytesPerSecond: > 0 } &&
            paste.TotalBytes > state.Bytes)
        {
            double seconds = (paste.TotalBytes - state.Bytes) / state.BytesPerSecond;
            if (seconds < TimeSpan.FromDays(1).TotalSeconds)
                detail.Text += Environment.NewLine + string.Format(Text("Remaining"), TimeSpan.FromSeconds(Math.Ceiling(seconds)).ToString(@"hh\:mm\:ss"));
        }

        if (state.State is ClipboardPasteProgress.Phase.Transferring or ClipboardPasteProgress.Phase.Verifying) return;
        long now = Environment.TickCount64;
        if (finishedAt < 0) finishedAt = now;
        if (now - finishedAt >= (state.State == ClipboardPasteProgress.Phase.Failed ? 4000 : 1200)) Close();
    }
}
