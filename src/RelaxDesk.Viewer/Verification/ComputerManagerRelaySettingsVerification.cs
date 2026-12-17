using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Viewer.Devices;

public sealed partial class ComputerManagerWindow
{
    internal static async Task VerifyRelaySettingsAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "relaxdesk-relay-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        ComputerManagerWindow? window = null;
        try
        {
            window = new ComputerManagerWindow(root, periodicStatusRefresh: false);
            window.Show();
            await UntilRelaySettings(() => window._collection is not null);
            var server = new DeviceDirectorySettings(new Uri("https://settings.example/"), Guid.NewGuid());
            await window.Write(() => window._library.RememberDirectory(server));
            window.settings.IsChecked = true;
            window.Render();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (window.settingsPanel.Visibility != Visibility.Visible ||
                window.relaySettingsPanel.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Settings did not open on its main page");
            window.relayAdmin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (!window._relaySubpage || window.relaySettingsPanel.Visibility != Visibility.Visible ||
                window.settingsPanel.Visibility != Visibility.Collapsed || window.relayHeading.Visibility != Visibility.Visible ||
                window.relaySettingsHost.Content is not RelayServersView embedded)
                throw new InvalidOperationException("Relay servers did not open as an embedded Settings subpage");
            if (window.heading.Visibility != Visibility.Collapsed ||
                window.relayHeadingCurrent.Text != Strings.Get("Directory.ServerManagerTitle") ||
                window.relaySettingsLink.Content?.ToString() != Strings.Get("Devices.Settings") ||
                window.relaySettingsLink.ToolTip?.ToString() != Strings.Get("Directory.BackToSettings") ||
                window.relaySettingsLink.Style != (Style)window.FindResource("SettingsBreadcrumbButton"))
                throw new InvalidOperationException("Relay settings subpage navigation was not labelled");
            var row = RelaySettingsDescendants<Button>(embedded)
                .FirstOrDefault(button => button.Tag is DeviceDirectorySettings item && DeviceDirectoryCatalog.Same(item, server));
            if (row is null) throw new InvalidOperationException("Settings Relay list row was not interactive");
            Exception? dialogFailure = null;
            var dialogFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = window.Dispatcher.BeginInvoke(new Action(async () =>
            {
                RelayServerEditorWindow? dialog = null;
                try
                {
                    await UntilRelaySettings(() => (dialog = Application.Current.Windows.OfType<RelayServerEditorWindow>()
                        .FirstOrDefault(candidate => candidate.IsVisible)) is not null);
                    if (dialog!.Owner != window) throw new InvalidOperationException("Server details dialog is not owned by Settings");
                    await UntilRelaySettings(() => dialog.View.IsLoaded);
                    dialog.Close();
                }
                catch (Exception error) { dialogFailure = error; }
                finally
                {
                    if (dialog is { IsVisible: true }) dialog.Close();
                    dialogFinished.TrySetResult(true);
                }
            }), DispatcherPriority.ApplicationIdle);
            row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dialogDone = await Task.WhenAny(dialogFinished.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            if (dialogDone != dialogFinished.Task || dialogFailure is not null)
                throw new InvalidOperationException("Settings Relay list did not open server details as a dialog", dialogFailure);
            window.relaySettingsLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (window._relaySubpage || window.relaySettingsPanel.Visibility != Visibility.Collapsed ||
                window.settingsPanel.Visibility != Visibility.Visible || window.relayHeading.Visibility != Visibility.Collapsed ||
                window.relaySettingsHost.Content is not null || window.heading.Text != Strings.Get("Devices.Settings"))
                throw new InvalidOperationException("Back navigation did not restore the main Settings page");
            window.relayAdmin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.all.IsChecked = true;
            window.all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (window.relaySettingsPanel.Visibility != Visibility.Collapsed || window._relaySubpage)
                throw new InvalidOperationException("Device navigation did not leave the Relay Settings subpage");
            window.all.IsChecked = false;
            window.settings.IsChecked = true;
            window.settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (window.relaySettingsPanel.Visibility != Visibility.Collapsed ||
                window.settingsPanel.Visibility != Visibility.Visible ||
                window.relayHeading.Visibility != Visibility.Collapsed ||
                window.heading.Text != Strings.Get("Devices.Settings"))
                throw new InvalidOperationException("Returning to Settings did not show its main page");
            window.Close();
            await UntilRelaySettings(() => !window.IsVisible);
        }
        finally
        {
            if (window is not null && window.IsVisible) window.Close();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task UntilRelaySettings(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 300 && !condition(); attempt++) await Task.Delay(10);
        if (!condition()) throw new InvalidOperationException("Relay Settings page state did not settle");
    }

    private static IEnumerable<T> RelaySettingsDescendants<T>(DependencyObject source) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(source); i++)
        {
            var child = VisualTreeHelper.GetChild(source, i);
            if (child is T typed) yield return typed;
            foreach (var nested in RelaySettingsDescendants<T>(child)) yield return nested;
        }
    }
}
