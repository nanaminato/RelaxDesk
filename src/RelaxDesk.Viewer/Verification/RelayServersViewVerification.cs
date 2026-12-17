using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Viewer.Connection;

namespace RelaxDesk.Viewer.Devices;

internal sealed partial class RelayServersView
{
    internal static void Verify(Application app, Window owner)
    {
        owner.ShowActivated = false;
        owner.Width = 600;
        owner.Height = 820;
        owner.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        owner.Loaded += async (_, _) =>
        {
            RelayServersView? view = null;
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
                view = new RelayServersView(servers,
                    server => { remembered = server; return Task.CompletedTask; },
                    server => { servers.RemoveAll(item => DeviceDirectoryCatalog.Same(item, server)); return Task.FromResult(true); },
                    (server, _) => Task.FromResult<ViewerAccessState?>(
                        DeviceDirectoryCatalog.Same(server, second) ? ViewerAccessState.Active : firstState));
                var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                view.Loaded += (_, _) => loaded.TrySetResult(true);
                owner.Content = view;
                await loaded.Task;
                Exception? failure = null;
                try
                {
                    void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (view._list.Visibility != Visibility.Visible || view._serverRows.Children.Count != 2 ||
                        view._detail.Visibility == Visibility.Visible || view._addPanel.Visibility == Visibility.Visible)
                        throw new InvalidOperationException("Relay manager must open on the saved server list");
                    Click((Button)view._serverRows.Children[0]);
                    await Until(() => view._accessStatus.Text == Strings.Get("Directory.AccessInactive") &&
                        view._invitation.Visibility == Visibility.Visible && view._invite.IsEnabled);
                    view._displayName.Text = "Edited Relay";
                    Click(view._saveSettings);
                    await Until(() => remembered?.DisplayName == "Edited Relay");
                    if (remembered?.ServerId != first.ServerId)
                        throw new InvalidOperationException("Renaming must not replace the server identity");
                    firstState = null;
                    Click(view._refresh);
                    await Until(() => view._accessStatus.Text == Strings.Get("Directory.AccessUnknown") &&
                        view._invitation.Visibility == Visibility.Collapsed);
                    Click(view._back);
                    Click((Button)view._serverRows.Children[1]);
                    await Until(() => view._accessStatus.Text == Strings.Get("Directory.AccessActive") &&
                        view._invitation.Visibility == Visibility.Collapsed);
                    Click(view._checkAgain);
                    await Until(() => view._status.Text == Strings.Get("Directory.AlreadyActive"));
                    Click(view._remove!);
                    await Until(() => view._list.Visibility == Visibility.Visible && view._servers.Count == 1);
                    if (view._serverRows.Children.Count != 1)
                        throw new InvalidOperationException("Removed Relay server still appears in the list");
                }
                catch (Exception error) { failure = error; }
                if (failure is not null)
                    throw new InvalidOperationException("Relay server manager verification failed", failure);
                await ComputerManagerWindow.VerifyRelaySettingsAsync();
                Console.WriteLine("PASS Viewer Relay-only address validation and Relay settings subpage");
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                Console.Error.WriteLine(error);
            }
            finally
            {
                view?.CancelOperations();
                owner.Close();
            }
        };
        app.Run(owner);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 300 && !condition(); attempt++) await Task.Delay(10);
        if (!condition()) throw new InvalidOperationException("Relay server manager state did not settle");
    }
}
