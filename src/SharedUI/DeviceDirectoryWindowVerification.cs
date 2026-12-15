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
                VerifyForm();
                if (viewer) VerifySavedServers();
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
                    : throw new InvalidOperationException("Lookup did not use and automatically save the selected server"));
            if (dialog._manage is not null || dialog._approve is not null || dialog._activate is null)
                throw new InvalidOperationException("Device lookup must only offer invitation activation");
            var admin = new DeviceDirectoryWindow(owner, _ => { }, first, viewer: true, administration: true,
                knownServers: [first, second], rememberServer: _ => Task.CompletedTask);
            if (admin._manage is null || admin._approve is null || admin._activate is not null ||
                admin._deviceId.Parent is not null || admin.AdminPage() != new Uri(first.Origin, "/admin/") ||
                admin.AdminPage(true) != new Uri(first.Origin, "/admin/#approve"))
                throw new InvalidOperationException("Invalid administration form or default origin");
            admin._customAdmin.IsChecked = true;
            admin._management.Text = "https://console.example:9443";
            if (admin.AdminPage()?.Port != 9443) throw new InvalidOperationException("Custom origin ignored");
            admin._serverPicker!.SelectedIndex = 1;
            if (admin._customAdmin.IsChecked == true) throw new InvalidOperationException("Custom origin leaked across servers");
            admin.Close();
            Exception? failure = null;
            dialog.Loaded += async (_, _) =>
            {
                try
                {
                    dialog._serverPicker!.SelectedIndex = 1;
                    if (dialog._useSystemProxy.IsChecked != false)
                        throw new InvalidOperationException("Saved server proxy preference was not restored");
                    await dialog.Lookup();
                    dialog._connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (chosen is null) dialog.Close();
                }
                catch (Exception error) { failure = error; dialog.Close(); }
            };
            if (dialog.ShowDialog() != true || chosen != new DeviceRelayTarget(second, id, fingerprint))
                throw new InvalidOperationException("Saved server selection did not produce the expected route", failure);
        }

        void VerifyForm()
        {
            const string id = "100000001";
            string hostFingerprint = new('A', 64);
            var settings = new DeviceDirectorySettings(new Uri("https://directory.example/"), Guid.NewGuid());
            var certificate = new DirectoryCertificate(new string('B', 64), DateTime.Today, DateTime.Today.AddDays(1));
            var pinnedSettings = settings with { CertificateSha256 = certificate.Sha256, UseSystemProxy = false };
            int confirmations = 0;
            int lookups = 0;
            DeviceDirectorySettings? persisted = null;
            DeviceRelayTarget? selected = null;
            var dialog = new DeviceDirectoryWindow(owner, value => persisted = value, null, viewer,
                lookupDevice: (configuration, requestedId, _) =>
                {
                    if (configuration != pinnedSettings || requestedId != id) throw new InvalidOperationException("Lookup did not use the confirmed directory certificate");
                    lookups++;
                    return Task.FromResult<DeviceDirectoryEntry?>(new(requestedId, "test-key", hostFingerprint));
                }, selected: viewer ? value => selected = value : null,
                verifyEndpoint: (configuration, _) => configuration == pinnedSettings
                    ? Task.FromResult<DirectoryCertificate?>(null)
                    : throw new InvalidOperationException("Previously confirmed ID or certificate was lost"),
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
                    if (dialog._origin.IsEnabled) throw new InvalidOperationException("Directory should be disabled by default");
                    dialog._enabled.IsChecked = true;
                    if (dialog._useSystemProxy.IsChecked != true || !dialog._useSystemProxy.IsEnabled)
                        throw new InvalidOperationException("Directory should use the system proxy by default");
                    dialog._useSystemProxy.IsChecked = false;
                    dialog._origin.Text = "http://directory.example";
                    dialog._save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (dialog._status.Text != Strings.Get("Directory.InvalidSettings") || persisted is not null)
                        throw new InvalidOperationException("Plain HTTP was not rejected by settings");
                    dialog._origin.Text = settings.Origin.AbsoluteUri;
                    if (viewer)
                    {
                        dialog._deviceId.Text = "123";
                        await dialog.Lookup();
                        if (dialog._status.Text != Strings.Get("Directory.InvalidId")) throw new InvalidOperationException("Invalid ID accepted");
                        dialog._deviceId.Text = id;
                        await dialog.Lookup();
                        if (dialog._status.Text != Strings.Get("Directory.CertificateDeclined") ||
                            lookups != 0 || persisted is not null || dialog._connect.IsEnabled)
                            throw new InvalidOperationException("A declined certificate must stop the lookup");
                        await dialog.Lookup();
                        if (dialog._fingerprint.Text != hostFingerprint || dialog._fingerprint.Visibility != Visibility.Visible)
                            throw new InvalidOperationException("Lookup did not show the fingerprint");
                        if (!dialog._connect.IsEnabled) throw new InvalidOperationException("Online lookup did not enable Relay");
                        await dialog.Lookup();
                        if (confirmations != 2 || lookups != 2)
                            throw new InvalidOperationException("Lookup did not reuse the confirmed directory certificate");
                        dialog._connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    else
                    {
                        await dialog.Save();
                        if (persisted is not null || dialog._status.Text != Strings.Get("Directory.CertificateDeclined"))
                            throw new InvalidOperationException("Declined directory certificate was saved");
                        await dialog.Save();
                    }
                }
                catch (Exception error) { failure = error; dialog.Close(); }
            };
            if (dialog.ShowDialog() != true || persisted != pinnedSettings || confirmations != 2 ||
                (viewer && selected != new DeviceRelayTarget(pinnedSettings, id, hostFingerprint)))
                throw new InvalidOperationException("Directory did not save settings or hand off the selected Relay target", failure);
        }
    }
}
