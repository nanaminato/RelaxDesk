using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Presentation;
using RelaxDesk.SharedUI;
using RelaxDesk.Windows.Audio;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    internal static void VerifyLocalization(Application app,string output)
    {
        var manager=LocalizationManager.Current;string original=manager.CurrentLanguageCode;
        string missingPackage = Path.Combine(Path.GetTempPath(), $"RelaxDesk-missing-package-{Guid.NewGuid():N}");
        var window=new HostWindow(Path.Combine(missingPackage, "Host", "RelaxDesk.Host.exe")) { ShowActivated=false };int checks=0;
        void Check(bool value){if(!value)throw new IOException($"Host localization check {checks+1}");checks++;}
        window.Loaded+=async(_,_)=>
        {
            try
            {
                Directory.CreateDirectory(output);window.ShowPage(true);
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while(!window.DisplayEnumerationFinished)await Task.Delay(20,timeout.Token);
                while(!window.serviceSettings.InstallMicrophone.IsEnabled)await Task.Delay(20,timeout.Token);
                await window.RunMicrophoneMaintenance(uninstall: false).WaitAsync(timeout.Token);
                Check(!window.ServiceSetupBusy);
                const string sessionId = "0123456789abcdef0123456789abcdef";
                window.Changed(new("native-approval-request", SessionId: sessionId));
                window.Changed(new("streaming", SessionId: sessionId));
                Check(window.detail.Text == manager.Get("Ui.HostWindow.Text456"));
                window.Changed(new("session-ended", SessionId: sessionId));
                window.Changed(new("approved", SessionId: sessionId));
                window.Changed(new("streaming", SessionId: sessionId));
                Check(window._displayedSessionId == sessionId);
                Check(window.detail.Text == manager.Get("Ui.HostWindow.Text180"));
                foreach(string code in new[]{"en","ja","fr","es","zh-CN"})
                {
                    manager.SetLanguage(code,persist:false);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Check(window.Title==manager.Get("Host.WindowTitle"));
                    Check(window.detail.Text==manager.Get("Ui.HostWindow.Text180"));
                    Check(window.PageTitle.Text==manager.Get("Host.PageTitleSettings"));
                    Check(Equals(window.serviceSettings.InstallService.Content,manager.Get("Ui.ServiceSettingsView.Text173")));
                    Check(Equals(window.serviceSettings.InstallMicrophone.Content, manager.Get("Host.Microphone.Install")));
                    Check(Equals(window.serviceSettings.RemoveMicrophone.Content, manager.Get("Host.Microphone.Remove")));
                    Check(window.serviceSettings.MicrophoneMaintenanceStatus.Text == manager.Get(VirtualMicrophoneDevice.PlatformSupported
                        ? "Host.Microphone.PackageUnavailable" : "Host.Microphone.PlatformUnsupported"));
                    Check(Equals(window._trustedDeviceSettings.Forget.Content,manager.Get("Ui.HostTrustedDevices.Text245")));
                    Check(window.loginOverview.Text==(window._loginSettings.UserName.Text.Length==0
                        ?manager.Get("Ui.HostLoginUi.Text186"):manager.Format("Ui.HostLoginUi.Text383",window._loginSettings.UserName.Text)));
                    if(window.SelectedDisplay is null)Check(window.displayOverview.Text==manager.Get("Ui.DisplaySettings.Text081"));
                    var root=(FrameworkElement)window.Content;
                    var bitmap=new RenderTargetBitmap((int)root.ActualWidth,(int)root.ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(root);
                    var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file=File.Create(Path.Combine(output,$"settings-{code}.png"));encoder.Save(file);
                }
                window.VerifyServiceDialogs(app, output);
                Console.WriteLine($"PASS {checks} Host localization checks: live navigation/service/device controls in five languages; no sharing or service installation");
            }
            catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}
            finally{manager.SetLanguage(original,persist:false);window.Close();}
        };
        app.Run(window);
    }

    private void VerifyServiceDialogs(Application app, string output)
    {
        static double Luminance(Brush brush)
        {
            static double Linear(double value) => value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
            var c = ((SolidColorBrush)brush).Color;
            return .2126 * Linear(c.R / 255d) + .7152 * Linear(c.G / 255d) + .0722 * Linear(c.B / 255d);
        }

        double minimum = double.MaxValue;
        void Contrast(Button button, Brush background)
        {
            double a = Luminance(button.Foreground), b = Luminance(background);
            double ratio = (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
            if (ratio < 4.5) throw new IOException($"Low button contrast for {button.Content}: {ratio:F2}");
            minimum = Math.Min(minimum, ratio);
        }

        // Render the real confirmation offline. Never invoke the service backend or request elevation.
        foreach (var theme in Enum.GetValues<AppearanceTheme>())
        {
            DesktopAppearance.Apply(app, theme);
            foreach (var language in new[] { "en", "ja", "fr", "es", "zh-CN" })
            foreach (bool remove in new[] { false, true })
            {
                LocalizationManager.Current.SetLanguage(language, persist: false);
                var dialog = CreateServiceConfirmation(remove, true, "S-1-5-21-1000-2000-3000-1001", Core.BuildIdentity.Version);
                try
                {
                    var root = (Grid)dialog.Content;
                    root.Measure(new Size(dialog.Width - 16, double.PositiveInfinity));
                    root.Arrange(new Rect(0, 0, dialog.Width - 16, root.DesiredSize.Height));
                    root.UpdateLayout();
                    var actions = (StackPanel)((Border)root.Children[2]).Child;
                    var confirm = (Button)actions.Children[0];
                    var cancel = (Button)actions.Children[1];
                    if (confirm.Content is not string { Length: > 0 } caption ||
                        caption != Strings.Get(remove ? "Service.ConfirmUninstall" : "Service.ConfirmInstall") ||
                        !cancel.IsCancel || !cancel.IsDefault || confirm.IsDefault ||
                        actions.DesiredSize.Width > root.ActualWidth - 48)
                        throw new IOException($"Service actions invalid or clipped for {language}");

                    foreach (var button in new[] { confirm, cancel })
                    {
                        var chrome = (Border)button.Template.FindName("Chrome", button);
                        Contrast(button, chrome.Background);
                        string prefix = button == cancel ? "Control" : remove ? "DangerSurface" : "ControlAccent";
                        Contrast(button, (Brush)button.FindResource(prefix + "Hover"));
                        Contrast(button, (Brush)button.FindResource(prefix + "Pressed"));
                    }
                    var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(root);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(output, $"service-{(remove ? "remove" : "install")}-{theme}-{language}.png"));
                    encoder.Save(file);
                }
                finally { dialog.Close(); }
            }
        }
        Console.WriteLine($"PASS service dialog buttons in four themes and five languages, minimum contrast {minimum:F2}:1");
    }
}
