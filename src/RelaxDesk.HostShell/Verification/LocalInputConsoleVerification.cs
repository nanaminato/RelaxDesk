using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using RelaxDesk.HostShell.Connection;
using RelaxDesk.Windows.Input;

namespace RelaxDesk.HostShell.Verification;

internal static class LocalInputConsoleVerification
{
    internal static void Run(Application app, string output)
    {
        using var log = new StreamWriter(new FileStream(output, FileMode.CreateNew)) { AutoFlush = true };
        var window = new Window
        {
            Title = "RelaxDesk local input lab", Width = 540, Height = 240,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true
        };
        var label = new TextBlock { Margin = new Thickness(20), TextWrapping = TextWrapping.Wrap };
        var area = new Border { Background = System.Windows.Media.Brushes.White, Child = label, Focusable = true };
        window.Content = area;
        LocalInputHooks? hooks = null;
        string stage = "baseline";
        void Report(string value)
        {
            log.WriteLine(value);
            label.Text += value + Environment.NewLine;
        }
        window.Loaded += (_, _) => Report("Click here and press F8 for baseline. F9 starts confirmation. F11 confirms. F12 restores.");
        window.PreviewKeyDown += (_, e) =>
        {
            if (e.IsRepeat) return;
            switch (e.Key)
            {
                case Key.F8:
                    Report($"key F8 delivered during {stage}");
                    break;
                case Key.F7:
                    Report($"key F7 delivered during {stage}");
                    break;
            }

            if (e.Key != Key.F9 || hooks is not null) return;
            hooks = new LocalInputHooks(TimeSpan.FromSeconds(60), async () =>
            {
                stage = "paused";
                Report("armed");
                await Task.Delay(500);
                if (hooks?.SuppressesPhysicalInput != true || !window.IsActive) return;
                try
                {
                    using var input = new WindowsInputSession();
                    input.Inject(new("key", VirtualKey: 0x76));
                    input.Inject(new("key", VirtualKey: 0x76, Up: true));
                }
                catch (IOException error) { Report($"input injection failed: {error.GetType().Name}"); }
            }, () =>
            {
                hooks?.Dispose();
                hooks = null;
                stage = "restored";
                Report("F12 emergency callback restored input");
            });
            if (hooks.TryStart()) Report("pending");
            else
            {
                hooks.Dispose();
                hooks = null;
                Report("Windows did not install the input hooks");
            }
        };
        area.MouseLeftButtonDown += (_, _) =>
        {
            Keyboard.Focus(area);
            Report($"mouse delivered during {stage}");
        };
        var expiry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        expiry.Tick += (_, _) =>
        {
            if (hooks?.Expired != true) return;
            hooks.Dispose();
            hooks = null;
            stage = "restored";
            Report("expired");
        };
        var deadline = new DispatcherTimer { Interval = TimeSpan.FromMinutes(4) };
        deadline.Tick += (_, _) => window.Close();
        window.Closed += (_, _) => { hooks?.Dispose(); expiry.Stop(); deadline.Stop(); };
        expiry.Start();
        deadline.Start();
        app.Run(window);
    }
}
