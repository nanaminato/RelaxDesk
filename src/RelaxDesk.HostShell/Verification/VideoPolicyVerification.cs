using System.IO;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Connection;
using RelaxDesk.HostShell.Verification;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    internal static void VerifyVideoPolicy(Application app)
    {
        var folder = Directory.CreateTempSubdirectory("relaxdesk-video-policy-");
        string path = Path.Combine(folder.FullName, "host-video-policy.json");
        var store = new HostVideoPolicyStore(path);
        string limitsPath = Path.Combine(folder.FullName, "host-session-limits.json");
        var limitsStore = new HostSessionLimitsStore(limitsPath);
        var window = new HostWindow(videoPolicyStore: store, sessionLimitsStore: limitsStore) { ShowActivated = false };
        window.Loaded += (_, _) =>
        {
            try
            {
                static void Check(bool success, string operation)
                {
                    if (!success) throw new IOException("Host video policy UI: " + operation);
                }

                window.ShowPage(true);
                window.UpdateLayout();
                Check(window.maximumSessionMinutes.IsVisible && window.idleSessionMinutes.IsVisible &&
                    limitsStore.Load() == new HostSessionLimits(), "session limits controls and defaults");
                window.maximumSessionMinutes.Text = "60";
                window.idleSessionMinutes.Text = "5";
                window.saveSessionLimits.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(limitsStore.Load() == new HostSessionLimits(60, 5), "session limits saved");
                window.idleSessionMinutes.Text = "1441";
                window.saveSessionLimits.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(limitsStore.Load() == new HostSessionLimits(60, 5) &&
                    window.sessionLimitsNotice.Text == Strings.Get("Host.SessionLimitsInvalid"), "invalid session limits preserve saved values");
                Check(window.maximumVideoFrameRate.IsVisible && window.saveVideoPolicy.IsVisible, "settings controls visible");
                Check(store.Load() == new VideoPolicy() && window.maximumVideoHeight.SelectedIndex == 0, "empty policy loads");
                File.WriteAllText(path, """{"MaximumFramesPerSecond":30}""");
                Check(store.Load() == new VideoPolicy(30), "existing numeric policy preserves default codec allowances");
                window.maximumVideoFrameRate.Text = "20";
                window.maximumVideoBitrate.Text = "3000000";
                window.maximumVideoHeight.SelectedValue = 1080;
                window.forceSoftwareVideoEncoder.IsChecked = true;
                window.allowH264444.IsChecked = false;
                window.allowRgbLossless.IsChecked = false;
                window.saveVideoPolicy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var expected = new VideoPolicy(20, 3_000_000, 1080, true, false, false);
                Check(store.Load() == expected && window.videoPolicyNotice.Text == Strings.Get("Host.VideoPolicySaved"), "valid policy saved");

                var reopened = new HostWindow(videoPolicyStore: store, sessionLimitsStore: limitsStore) { ShowActivated = false };
                try
                {
                    Check(reopened.maximumSessionMinutes.Text == "60" && reopened.idleSessionMinutes.Text == "5",
                        "saved session limits restored");
                    Check(reopened.maximumVideoFrameRate.Text == "20" && reopened.maximumVideoBitrate.Text == "3000000" &&
                        Equals(reopened.maximumVideoHeight.SelectedValue, 1080) && reopened.forceSoftwareVideoEncoder.IsChecked == true &&
                        reopened.allowH264444.IsChecked == false && reopened.allowRgbLossless.IsChecked == false, "saved policy restored");
                }
                finally { reopened.Close(); }

                window.maximumVideoFrameRate.Text = "145";
                window.saveVideoPolicy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(store.Load() == expected && window.videoPolicyNotice.Text == Strings.Get("Host.VideoPolicyInvalid"),
                    "invalid limit preserves saved policy");

                window.maximumVideoFrameRate.Clear();
                window.maximumVideoBitrate.Clear();
                window.maximumVideoHeight.SelectedIndex = 0;
                window.forceSoftwareVideoEncoder.IsChecked = false;
                window.allowH264444.IsChecked = true;
                window.allowRgbLossless.IsChecked = true;
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    window.saveVideoPolicy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(store.Load() == expected && window.videoPolicyNotice.Text == Strings.Get("Host.VideoPolicySaveFailed"),
                        "failed replacement preserves saved policy");
                }
                window.saveVideoPolicy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(store.Load() == new VideoPolicy(), "clear limits");
                Console.WriteLine("PASS Host video policy WPF controls: default, save, reopen, invalid input, clear, and atomic replacement");
                Console.WriteLine("PASS Host session limits WPF controls: default, save, reopen, and invalid input");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Environment.ExitCode = 1;
            }
            finally
            {
                window.Close();
            }
        };
        try { app.Run(window); }
        finally
        {
            File.Delete(path);
            File.Delete(limitsPath);
            folder.Delete();
        }
    }
}
