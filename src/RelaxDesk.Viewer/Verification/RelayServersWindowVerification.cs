using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Viewer.Connection;

namespace RelaxDesk.Viewer.Devices;

internal sealed partial class RelayServersWindow
{
    internal static void Verify(Application app, Window owner)
    {
        owner.ShowActivated = false;
        owner.Loaded += (_, _) =>
        {
            try
            {
                var first = new DeviceDirectorySettings(new Uri("https://first.example/"), Guid.NewGuid());
                var second = new DeviceDirectorySettings(new Uri("https://second.example/"), Guid.NewGuid(),
                    new string('A', 64)) { UseSystemProxy = false };
                var relay = new DeviceRelayTarget(second, "123456789", new string('A', 64));
                if (!ViewerWindow.TryComputerEndpoint(relay, "", "", out var endpoint) || endpoint is not null ||
                    ViewerWindow.TryComputerEndpoint(null, "", "", out _) ||
                    !ViewerWindow.TryComputerEndpoint(null, "127.0.0.1", "48200", out _))
                    throw new InvalidOperationException("Only the direct method requires a host address");
                var servers = new List<DeviceDirectorySettings> { first, second };
                DeviceDirectorySettings? remembered = null;
                ViewerAccessState? firstState = ViewerAccessState.Inactive;
                var window = new RelayServersWindow(owner, servers,
                    server => { remembered = server; return Task.CompletedTask; },
                    server => { servers.RemoveAll(item => DeviceDirectoryCatalog.Same(item, server)); return Task.FromResult(true); },
                    (server, _) => Task.FromResult<ViewerAccessState?>(
                        DeviceDirectoryCatalog.Same(server, second) ? ViewerAccessState.Active : firstState));
                Exception? failure = null;
                window.Loaded += async (_, _) =>
                {
                    try
                    {
                        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (window._list.Visibility != Visibility.Visible || window._serverRows.Children.Count != 2 ||
                            window._detail.Visibility == Visibility.Visible || window._addPanel.Visibility == Visibility.Visible)
                            throw new InvalidOperationException("Relay manager must open on the saved server list");
                        Click((Button)window._serverRows.Children[0]);
                        await Until(() => window._accessStatus.Text == Strings.Get("Directory.AccessInactive") &&
                            window._invitation.Visibility == Visibility.Visible && window._invite.IsEnabled);
                        window._displayName.Text = "Edited Relay";
                        Click(window._saveSettings);
                        await Until(() => remembered?.DisplayName == "Edited Relay");
                        if (remembered?.ServerId != first.ServerId)
                            throw new InvalidOperationException("Renaming must not replace the server identity");
                        firstState = null;
                        Click(window._refresh);
                        await Until(() => window._accessStatus.Text == Strings.Get("Directory.AccessUnknown") &&
                            window._invitation.Visibility == Visibility.Collapsed);
                        Click(window._back);
                        Click((Button)window._serverRows.Children[1]);
                        await Until(() => window._accessStatus.Text == Strings.Get("Directory.AccessActive") &&
                            window._invitation.Visibility == Visibility.Collapsed);
                        Click(window._checkAgain);
                        await Until(() => window._status.Text == Strings.Get("Directory.AlreadyActive"));
                        Click(window._remove!);
                        await Until(() => window._list.Visibility == Visibility.Visible && window._servers.Count == 1);
                        if (window._serverRows.Children.Count != 1)
                            throw new InvalidOperationException("Removed Relay server still appears in the list");
                    }
                    catch (Exception error) { failure = error; }
                    finally { window.Close(); }
                };
                window.ShowDialog();
                if (failure is not null)
                    throw new InvalidOperationException("Relay server manager verification failed", failure);
                Console.WriteLine("PASS Viewer Relay-only address validation and Relay manager list, edit, status and removal");
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                Console.Error.WriteLine(error);
            }
            finally { owner.Close(); }
        };
        app.Run(owner);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 100 && !condition(); attempt++) await Task.Delay(10);
        if (!condition()) throw new InvalidOperationException("Relay server manager state did not settle");
    }
}
