using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RelaxDesk.Core.Connection;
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
                    !ViewerWindow.TryComputerEndpoint(relay, "192.168.1.20", "48200", out var both) ||
                    both != new ConnectionEndpoint("192.168.1.20", 48200) ||
                    ViewerWindow.TryComputerEndpoint(relay, "not a host", "48200", out _) ||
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
                        DeviceDirectoryCatalog.Same(server, second) ? ViewerAccessState.Active : firstState),
                    useEditorDialogs: true);
                var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                view.Loaded += (_, _) => loaded.TrySetResult(true);
                owner.Content = view;
                await loaded.Task;
                void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                async Task WithEditorAsync(Action open, Func<RelayServerEditorWindow, Task> interact)
                {
                    Exception? error = null;
                    var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _ = owner.Dispatcher.BeginInvoke(new Action(async () =>
                    {
                        RelayServerEditorWindow? dialog = null;
                        try
                        {
                            await Until(() => (dialog = Application.Current.Windows.OfType<RelayServerEditorWindow>()
                                .FirstOrDefault(window => window.IsVisible)) is not null);
                            var editorWindow = dialog!;
                            await Until(() => editorWindow.View.IsLoaded);
                            await interact(editorWindow);
                        }
                        catch (Exception exception) { error = exception; }
                        finally
                        {
                            try { if (dialog is { IsVisible: true }) dialog.Close(); }
                            finally { finished.TrySetResult(true); }
                        }
                    }), DispatcherPriority.ApplicationIdle);
                    open();
                    var done = await Task.WhenAny(finished.Task, Task.Delay(TimeSpan.FromSeconds(10)));
                    if (done != finished.Task) throw new InvalidOperationException("Relay editor dialog did not close");
                    if (error is not null) throw new InvalidOperationException("Relay editor dialog verification failed", error);
                }

                if (view._list.Visibility != Visibility.Visible || view._serverRows.Children.Count != 2 ||
                    view._detail.Visibility == Visibility.Visible || view._addPanel.Visibility == Visibility.Visible)
                    throw new InvalidOperationException("Relay manager must open on the saved server list");

                await WithEditorAsync(() => Click(view._newServer), async dialog =>
                {
                    if (dialog.View._page != Page.Add || dialog.View._origin.Text.Length != 0 ||
                        dialog.View._list.Visibility == Visibility.Visible || dialog.View._back.Visibility == Visibility.Visible)
                        throw new InvalidOperationException("Add server did not open in its own dialog");
                    dialog.Close();
                });

                await WithEditorAsync(() => Click((Button)view._serverRows.Children[0]), async dialog =>
                {
                    var editor = dialog.View;
                    await Until(() => editor._accessStatus.Text == Strings.Get("Directory.AccessInactive") &&
                        editor._invitation.Visibility == Visibility.Visible && editor._invite.IsEnabled);
                    if (editor._page != Page.Details || editor._list.Visibility == Visibility.Visible ||
                        editor._back.Visibility == Visibility.Visible)
                        throw new InvalidOperationException("Server details did not open in their own dialog");
                    editor._displayName.Text = "Edited Relay";
                    Click(editor._saveSettings);
                    await Until(() => remembered?.DisplayName == "Edited Relay");
                    if (remembered?.ServerId != first.ServerId)
                        throw new InvalidOperationException("Renaming must not replace the server identity");
                    firstState = null;
                    Click(editor._refresh);
                    await Until(() => editor._accessStatus.Text == Strings.Get("Directory.AccessUnknown") &&
                        editor._invitation.Visibility == Visibility.Collapsed);
                    dialog.Close();
                });
                if (view._servers[0].DisplayName != "Edited Relay")
                    throw new InvalidOperationException("Saved server details were not applied to the list");

                await WithEditorAsync(() => Click((Button)view._serverRows.Children[1]), async dialog =>
                {
                    var editor = dialog.View;
                    await Until(() => editor._accessStatus.Text == Strings.Get("Directory.AccessActive") &&
                        editor._invitation.Visibility == Visibility.Collapsed);
                    Click(editor._checkAgain);
                    await Until(() => editor._status.Text == Strings.Get("Directory.AlreadyActive"));
                    Click(editor._remove!);
                    await Until(() => !dialog.IsVisible);
                });
                await Until(() => view._servers.Count == 1 && view._serverRows.Children.Count == 1);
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
