using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Devices;

public sealed partial class ComputerManagerWindow
{
    internal static void VerifyConnectionFileImport(Application app, string output)
    {
        string root = Path.Combine(Path.GetFullPath(output), $"connection-import-{Guid.NewGuid():N}");
        var window = new ComputerManagerWindow(root, periodicStatusRefresh: false);
        var store = new SavedComputerStore(Path.Combine(root, "devices.json"));
        string fingerprint = new('A', 64);
        var endpoint = new ConnectionEndpoint("127.0.0.1", 48200);
        var backup = new ConnectionEndpoint("127.0.0.1", 48201);
        var original = new SavedComputer(Guid.NewGuid(), "Import fixture", endpoint, null, "fixture",
            ViewerPreferences.OfficeDefaults, Guid.NewGuid(), true, DateTimeOffset.UtcNow)
        {
            VerifiedHostFingerprint = fingerprint,
            AdditionalEndpoints = [backup],
            PathPreference = ConnectionPathPreference.SpecifiedDirect,
            RequiredDirectEndpoint = backup
        };
        var file = ComputerConnectionFile.Decode(ComputerConnectionFile.From(original, null).Encode());

        async Task Confirm(bool accept)
        {
            Exception? failure = null;
            var interaction = window.Dispatcher.InvokeAsync(() =>
            {
                Window? dialog = null;
                try
                {
                    dialog = window.OwnedWindows.Cast<Window>().Single(candidate => candidate.IsVisible);
                    var panel = (StackPanel)dialog.Content;
                    var preview = (TextBlock)panel.Children.OfType<ScrollViewer>().Single().Content;
                    if (!preview.Text.Contains(backup.ToString(), StringComparison.Ordinal))
                        throw new IOException("Import confirmation omitted the selected alternate route");
                    var input = panel.Children.OfType<TextBox>().Single(box => !box.IsReadOnly);
                    var buttons = panel.Children.OfType<StackPanel>().Single().Children.OfType<Button>().ToArray();
                    if (input.Text.Length != 0)
                        throw new IOException("The file fingerprint prefilled the independent confirmation field");
                    input.Text = new string('B', 64);
                    buttons.Single(button => button.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (!dialog.IsVisible || !panel.Children.OfType<TextBlock>().Any(text =>
                        text.IsVisible && text.Text == Strings.Get("Devices.ConnectionFileMismatch")))
                        throw new IOException("A mismatched Host fingerprint was accepted");
                    if (accept) input.Text = $" {fingerprint.ToLowerInvariant()} ";
                    buttons.Single(button => button.IsDefault == accept).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception error)
                {
                    failure = error;
                    if (dialog?.IsVisible == true) dialog.Close();
                }
            }, DispatcherPriority.ApplicationIdle);
            await window.ImportConnectionFile(file);
            await interaction;
            if (failure is not null) throw failure;
        }

        window.Loaded += async (_, _) =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (window._collection is null) await Task.Delay(20, timeout.Token);
                await Confirm(accept: false);
                if (store.Load() is { Entries.Length: > 0 }) throw new IOException("Cancelled import wrote a device");
                await Confirm(accept: true);
                var imported = store.Load()?.Entries.Single() ?? throw new IOException("Confirmed import did not write a device");
                if (imported.Id == original.Id || imported.CredentialId is not null || imported.Favorite ||
                    imported.VerifiedHostFingerprint != fingerprint || imported.RequiredDirectEndpoint != backup)
                    throw new IOException("Imported device did not preserve route and trust boundaries");
                Console.WriteLine("PASS WPF connection import: route preview, mismatch rejection, cancellation, independent fingerprint and credential-free persistence");
            }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            finally { window.Close(); }
        };
        app.Run(window);
    }
}
