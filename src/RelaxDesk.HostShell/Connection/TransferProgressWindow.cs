using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.HostShell.Connection;

internal sealed class TransferProgressWindow : Window
{
    private const int ExtendedStyle = -20, NoActivate = 0x08000000, MouseActivate = 0x0021;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(nint window, int index, int style);

    private readonly Action _cancelAction;
    private readonly TextBlock _name = new() { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _bar = new() { Height = 8, Maximum = 100, Margin = new(0, 12, 0, 10) };
    private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _cancel = new() { MinWidth = 94, Padding = new(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 14, 0, 0) };
    private readonly DispatcherTimer _closeTimer;
    private bool _cancelling;
    private bool _terminal;

    internal string RequestId { get; }

    internal TransferProgressWindow(string requestId, string fileName, Action cancelAction)
    {
        RequestId = requestId;
        _cancelAction = cancelAction;
        Title = Text("Receiving");
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStyle = WindowStyle.ToolWindow;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Height;
        Width = 375;

        var workArea = SystemParameters.WorkArea;
        Left = Math.Max(workArea.Left + 16, workArea.Right - Width - 20);
        Top = Math.Max(workArea.Top + 16, workArea.Bottom - 190);

        _name.Text = fileName;
        var panel = new StackPanel { Margin = new(18) };
        panel.Children.Add(_name);
        panel.Children.Add(_bar);
        panel.Children.Add(_detail);
        panel.Children.Add(_cancel);
        Content = panel;

        _cancel.Content = Text("Cancel");
        _cancel.Click += (_, _) =>
        {
            if (_terminal || _cancelling) return;
            _cancelling = true;
            _cancel.IsEnabled = false;
            _detail.Text = Text("Cancelling");
            _cancelAction();
        };

        SourceInitialized += (_, _) =>
        {
            nint handle = new WindowInteropHelper(this).Handle;
            SetWindowLong(handle, ExtendedStyle, GetWindowLong(handle, ExtendedStyle) | NoActivate);
            HwndSource.FromHwnd(handle).AddHook(KeepFocus);
        };

        _closeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _closeTimer.Tick += (_, _) => { _closeTimer.Stop(); Close(); };
        Closing += (_, _) =>
        {
            _closeTimer.Stop();
            if (!_terminal && !_cancelling)
            {
                _cancelling = true;
                _cancelAction();
            }
        };
    }

    private static nint KeepFocus(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != MouseActivate) return 0;
        handled = true;
        return 3; // MA_NOACTIVATE delivers the click without stealing desktop focus.
    }

    private static string Text(string key) => Strings.Get("Ui.ClipboardPaste." + key);

    internal void UpdateProgress(string fileName, long bytes, long totalBytes, double bytesPerSecond, string phase)
    {
        if (!string.IsNullOrEmpty(fileName)) _name.Text = fileName;
        _bar.Value = totalBytes <= 0 ? (phase == "ready" ? 100 : 0) : Math.Clamp(100.0 * bytes / totalBytes, 0, 100);
        _terminal = phase is "ready" or "cancelled" or "failed";
        _cancel.IsEnabled = phase == "transferring" && !_cancelling;
        _detail.Text = phase switch
        {
            "cancelling" => Text("Cancelling"),
            "transferring" => string.Format(Text("Progress"),
                bytes / 1048576.0, totalBytes / 1048576.0, bytesPerSecond / 1048576.0),
            "verifying" => Text("Verifying"),
            "ready" => Text("Ready"),
            "cancelled" => Text("Cancelled"),
            _ => Text("Failed")
        };

        if (phase == "transferring" && !_cancelling && bytesPerSecond > 0 && totalBytes > bytes)
        {
            double seconds = (totalBytes - bytes) / bytesPerSecond;
            if (seconds < TimeSpan.FromDays(1).TotalSeconds)
                _detail.Text += Environment.NewLine + string.Format(Text("Remaining"), TimeSpan.FromSeconds(Math.Ceiling(seconds)).ToString(@"hh\:mm\:ss"));
        }

        if (_terminal && !_closeTimer.IsEnabled)
        {
            _closeTimer.Interval = TimeSpan.FromMilliseconds(phase == "failed" ? 4000 : 1200);
            _closeTimer.Start();
        }
    }
}
