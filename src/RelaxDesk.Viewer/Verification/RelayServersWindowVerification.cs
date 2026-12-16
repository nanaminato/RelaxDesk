using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Rendezvous;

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
                var servers = new List<DeviceDirectorySettings> { first, second };
                DeviceDirectorySettings? remembered = null;
                var window = new RelayServersWindow(owner, servers, first,
                    server => { remembered = server; return Task.CompletedTask; },
                    server => { servers.RemoveAll(item => DeviceDirectoryCatalog.Same(item, server)); return Task.FromResult(true); },
                    (server, _) => Task.FromResult<ViewerAccessState?>(
                        server == second ? ViewerAccessState.Active : ViewerAccessState.Inactive));
                Exception? failure = null;
                window.Loaded += async (_, _) =>
                {
                    try
                    {
                        await Until(() => window._accessStatus.Text == Strings.Get("Directory.AccessInactive") &&
                            window._activate.IsEnabled);
                        window._picker.SelectedIndex = 1;
                        await Until(() => window._accessStatus.Text == Strings.Get("Directory.AccessActive") &&
                            !window._activate.IsEnabled);
                        window._remove!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Until(() => window._servers.Count == 1);
                        if (window._picker.Items.Count != 1 || window._picker.SelectedIndex != 0)
                            throw new InvalidOperationException("Removed Relay server still appears in the picker");
                    }
                    catch (Exception error) { failure = error; }
                    finally { window.Close(); }
                };
                window.ShowDialog();
                if (failure is not null)
                    throw new InvalidOperationException("Relay server manager verification failed", failure);
                if (remembered is not null)
                    throw new InvalidOperationException("Relay server manager changed the catalog unexpectedly");
                Console.WriteLine("PASS Viewer Relay server manager selection, status and removal");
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
