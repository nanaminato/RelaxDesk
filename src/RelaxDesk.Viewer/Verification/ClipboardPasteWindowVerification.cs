using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using RelaxDesk.Viewer.Clipboard;
using RelaxDesk.Windows.Clipboard;

namespace RelaxDesk.Viewer.Verification;

internal static class ClipboardPasteWindowVerification
{
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);

    internal static void Run(Application app)
    {
        var owner = new Window { ShowActivated = false, Width = 400, Height = 200 };
        owner.Show();
        try
        {
            foreach (bool sending in new[] { false, true })
            {
                var paste = new ClipboardPasteProgress("80 MiB.bin", 80 * 1024 * 1024);
                var window = new ClipboardPasteWindow(owner, paste, sending, CancellationToken.None);
                nint foreground = GetForegroundWindow();
                window.Show();
                try
                {
                    nint handle = new WindowInteropHelper(window).Handle;
                    if ((GetWindowLong(handle, -20) & 0x08000000) == 0 || GetForegroundWindow() != foreground ||
                        (int)SendMessage(handle, 0x0021, 0, 0) != 3)
                        throw new InvalidOperationException("Paste window can change foreground focus");
                    var panel = window.Content is Border { Child: StackPanel inner } ? inner : (StackPanel)window.Content;
                    var cancel = panel.Children.OfType<Button>().Single();
                    cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (!paste.Current.Cancelling || cancel.IsEnabled || GetForegroundWindow() != foreground)
                        throw new InvalidOperationException("Paste window cancel did not preserve foreground focus");
                }
                finally { window.Close(); }
            }
            Console.WriteLine("PASS both paste windows show and cancel without activation");
        }
        finally { owner.Close(); }
        app.Shutdown();
    }
}
