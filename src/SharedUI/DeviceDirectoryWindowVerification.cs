using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.SharedUI;

internal sealed partial class DeviceDirectoryWindow
{
    internal static void Verify(Application app, Window owner, string entryName, bool viewer)
    {
        owner.ShowActivated = false;
        owner.Loaded += (_, _) =>
        {
            try
            {
                if (owner.FindName(entryName) is not Button) throw new InvalidOperationException("Directory entry is missing");
                if (viewer)
                {
                    VerifySavedServers();
                    VerifySaveUsesLookedUpDevice();
                }
                else VerifyHostForm();
                Console.WriteLine($"PASS {(viewer ? "Viewer" : "Host")} WPF directory entry and settings form");
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                Console.Error.WriteLine(error);
            }
            finally { owner.Close(); }
        };
        app.Run(owner);

        void VerifySavedServers()
        {
            var first = new DeviceDirectorySettings(new Uri("https://first.example/"), Guid.NewGuid());
            var second = new DeviceDirectorySettings(first.Origin, Guid.NewGuid(), new string('D', 64)) { UseSystemProxy = false };
            const string id = "100000001";
            string fingerprint = new('E', 64);
            DeviceDirectorySettings? remembered = null;
            DeviceRelayTarget? chosen = null;
            var dialog = new DeviceDirectoryWindow(owner, _ => throw new InvalidOperationException("Used legacy directory storage"),
                first, viewer: true, selected: device => chosen = device, knownServers: [first, second], currentDeviceId: id,
                rememberServer: server => { remembered = server; return Task.CompletedTask; },
                verifyEndpoint: (server, _) => server == second
                    ? Task.FromResult<DirectoryCertificate?>(null) : throw new InvalidOperationException("Used the wrong server UUID"),
                lookupDevice: (server, deviceId, _) => remembered == second && server == second && deviceId == id
                    ? Task.FromResult<DeviceDirectoryEntry?>(new(id, "test-key", fingerprint))
                    : throw new InvalidOperationException("Lookup did not use and automatically save the selected server"),
                accessStatus: (server, _) => Task.FromResult<ViewerAccessState?>(
                    server == second ? ViewerAccessState.Active : ViewerAccessState.Inactive),
                manageServers: true);
            Exception? failure = null;
            dialog.Loaded += async (_, _) =>
            {
                try
                {
                    if (dialog._serverPicker is null || dialog._serverPicker.Items.Count != 2)
                        throw new InvalidOperationException("Saved servers were not offered in the picker");
                    dialog.UpdateLayout();
                    if (dialog._manageServers is not { HorizontalAlignment: HorizontalAlignment.Right } manage ||
                        manage.Parent is not DockPanel header ||
                        !header.Children.OfType<Label>().Any(label => ReferenceEquals(label.Target, dialog._serverPicker)) ||
                        dialog._lookup.HorizontalAlignment != HorizontalAlignment.Right ||
                        manage.ActualWidth >= dialog._serverPicker.ActualWidth ||
                        dialog._lookup.ActualWidth >= dialog._deviceId.ActualWidth)
                        throw new InvalidOperationException("Manage servers and lookup actions are not compact and right aligned");
                    await Until(() => dialog._accessStatus.Text == Strings.Get("Directory.AccessInactive"));
                    dialog._serverPicker.SelectedIndex = 1;
                    if (dialog._useSystemProxy.IsChecked != false)
                        throw new InvalidOperationException("Saved server proxy preference was not restored");
                    await Until(() => dialog._accessStatus.Text == Strings.Get("Directory.AccessActive"));
                    await dialog.Lookup();
                    dialog._connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (chosen is null) dialog.Close();
                }
                catch (Exception error) { failure = error; dialog.Close(); }
            };
            if (dialog.ShowDialog() != true || chosen != new DeviceRelayTarget(second, id, fingerprint))
                throw new InvalidOperationException("Saved server selection did not produce the expected route", failure);
        }

        void VerifyHostForm()
        {
            var settings = new DeviceDirectorySettings(new Uri("https://directory.example/"), Guid.NewGuid());
            var certificate = new DirectoryCertificate(new string('B', 64), DateTime.Today, DateTime.Today.AddDays(1));
            var pinnedSettings = settings with { CertificateSha256 = certificate.Sha256, UseSystemProxy = false };
            int confirmations = 0;
            DeviceDirectorySettings? persisted = null;
            var dialog = new DeviceDirectoryWindow(owner, value => persisted = value, null, viewer: false,
                discover: (address, proxy, _) =>
                {
                    if (address != settings.Origin || proxy) throw new InvalidOperationException("Discovery address or proxy mismatch");
                    return Task.FromResult(++confirmations == 2 ? pinnedSettings : null);
                },
                confirmServer: found => found == pinnedSettings);
            Exception? failure = null;
            dialog.Loaded += async (_, _) =>
            {
                try
                {
                    if (dialog._enabled.Parent is null) throw new InvalidOperationException("Directory enable checkbox is not mounted");
                    if (dialog._origin.IsEnabled) throw new InvalidOperationException("Directory should be disabled by default");
                    dialog._enabled.IsChecked = true;
                    if (dialog._useSystemProxy.IsChecked != true || !dialog._useSystemProxy.IsEnabled)
                        throw new InvalidOperationException("Directory should use the system proxy by default");
                    dialog._useSystemProxy.IsChecked = false;
                    dialog._origin.Text = "http://directory.example";
                    await dialog.Save();
                    if (dialog._status.Text != Strings.Get("Directory.InvalidSettings") || persisted is not null)
                        throw new InvalidOperationException("Plain HTTP was not rejected by settings");
                    dialog._origin.Text = settings.Origin.AbsoluteUri;
                    await dialog.Save();
                    if (persisted is not null || dialog._status.Text != Strings.Get("Directory.CertificateDeclined"))
                        throw new InvalidOperationException("Declined directory certificate was saved");
                    await dialog.Save();
                }
                catch (Exception error) { failure = error; dialog.Close(); }
            };
            if (dialog.ShowDialog() != true || persisted != pinnedSettings || confirmations != 2)
                throw new InvalidOperationException("Directory did not save the confirmed server settings", failure);
        }

        void VerifySaveUsesLookedUpDevice()
        {
            var server = new DeviceDirectorySettings(new Uri("https://save.example/"), Guid.NewGuid());
            const string id = "100000001";
            string fingerprint = new('F', 64);
            void Run(bool lookupFirst)
            {
                DeviceRelayTarget? chosen = null;
                DeviceDirectorySettings? remembered = null;
                int lookups = 0;
                var dialog = new DeviceDirectoryWindow(owner, _ => throw new InvalidOperationException("Used legacy directory storage"),
                    server, viewer: true, selected: device => chosen = device, knownServers: [server],
                    rememberServer: value => { remembered = value; return Task.CompletedTask; },
                    verifyEndpoint: (value, _) => Task.FromResult<DirectoryCertificate?>(null),
                    lookupDevice: (value, deviceId, _) =>
                    {
                        if (value != server || deviceId != id)
                            throw new InvalidOperationException("Lookup used the wrong server or device ID");
                        lookups++;
                        return Task.FromResult<DeviceDirectoryEntry?>(new(id, "test-key", fingerprint));
                    });
                Exception? failure = null;
                dialog.Loaded += async (_, _) =>
                {
                    try
                    {
                        var picker = dialog._serverPicker ?? throw new InvalidOperationException("Viewer server picker missing");
                        picker.ApplyTemplate();
                        dialog.UpdateLayout();
                        if (picker.HorizontalContentAlignment != HorizontalAlignment.Left ||
                            picker.Items[0] is not ComboBoxItem
                            {
                                Content: TextBlock
                                {
                                    HorizontalAlignment: HorizontalAlignment.Left,
                                    TextAlignment: TextAlignment.Left
                                }
                            })
                            throw new InvalidOperationException("Saved server address is not left aligned");
                        if (picker.Template.FindName("Selection", picker) is not ContentPresenter selection ||
                            selection.HorizontalAlignment != HorizontalAlignment.Left)
                            throw new InvalidOperationException("ComboBox selection host is not left aligned");
                        dialog._deviceId.Text = id;
                        if (lookupFirst) await dialog.Lookup();
                        await dialog.Save();
                    }
                    catch (Exception error) { failure = error; dialog.Close(); }
                };
                if (dialog.ShowDialog() != true || chosen != new DeviceRelayTarget(server, id, fingerprint) ||
                    remembered != server || lookups != 1)
                    throw new InvalidOperationException("Save did not keep the looked-up device ID", failure);
            }
            Run(lookupFirst: true);
            Run(lookupFirst: false);
        }

        static async Task Until(Func<bool> condition)
        {
            for (int attempt = 0; attempt < 100 && !condition(); attempt++) await Task.Delay(10);
            if (!condition()) throw new InvalidOperationException("Access status did not settle");
        }
    }
}
