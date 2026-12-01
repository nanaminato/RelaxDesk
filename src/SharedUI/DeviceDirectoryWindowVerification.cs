using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core;
using RelaxDesk.Core.Localization;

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

        void VerifyForm()
        {
            const string Id = "100000001";
            string hostFingerprint = new('A', 64);
            var settings = new DeviceDirectorySettings(new Uri("https://directory.example/"), Guid.NewGuid());
            var certificate = new DirectoryCertificate(new string('B', 64), DateTime.Today, DateTime.Today.AddDays(1));
            var pinnedSettings = settings with { CertificateSha256 = certificate.Sha256, UseSystemProxy = viewer };
            int confirmations = 0;
            int lookups = 0;
            DeviceDirectorySettings? persisted = null;
            DeviceRelayTarget? selected = null;
            var dialog = new DeviceDirectoryWindow(owner, value => persisted = value, null, viewer,
                lookupDevice: (configuration, id, _) =>
                {
                    if (configuration != pinnedSettings || id != Id) throw new InvalidOperationException("Lookup did not use the confirmed directory certificate");
                    lookups++;
                    return Task.FromResult<DeviceDirectoryEntry?>(new(id, "test-key", hostFingerprint));
                }, selected: viewer ? value => selected = value : null,
                verifyEndpoint: (configuration, _) => Task.FromResult<DirectoryCertificate?>(
                    configuration == pinnedSettings ? null : certificate),
                confirmCertificate: (_, proposed) => proposed == certificate && ++confirmations == 2);
            Exception? failure = null;
            dialog.Loaded += async (_, _) =>
            {
                try
                {
                    if (dialog.origin.IsEnabled) throw new InvalidOperationException("Directory should be disabled by default");
                    dialog.enabled.IsChecked = true;
                    if (!viewer)
                    {
                        if (dialog.useSystemProxy.IsChecked != true || !dialog.useSystemProxy.IsEnabled)
                            throw new InvalidOperationException("Host directory should use the system proxy by default");
                        dialog.useSystemProxy.IsChecked = false;
                    }
                    dialog.origin.Text = "http://directory.example";
                    dialog.namespaceId.Text = settings.ServerId.ToString("D");
                    dialog.save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (dialog.status.Text != Strings.Get("Directory.InvalidSettings") || persisted is not null)
                        throw new InvalidOperationException("Plain HTTP was not rejected by settings");
                    dialog.origin.Text = settings.Origin.AbsoluteUri;
                    if (viewer)
                    {
                        dialog.deviceId.Text = "123";
                        await dialog.Lookup();
                        if (dialog.status.Text != Strings.Get("Directory.InvalidId")) throw new InvalidOperationException("Invalid ID accepted");
                        dialog.deviceId.Text = Id;
                        await dialog.Lookup();
                        if (dialog.status.Text != Strings.Get("Directory.CertificateDeclined") ||
                            lookups != 0 || persisted is not null || dialog.connect.IsEnabled)
                            throw new InvalidOperationException("A declined certificate must stop the lookup");
                        await dialog.Lookup();
                        if (dialog.fingerprint.Text != hostFingerprint || dialog.fingerprint.Visibility != Visibility.Visible)
                            throw new InvalidOperationException("Lookup did not show the fingerprint");
                        if (!dialog.connect.IsEnabled) throw new InvalidOperationException("Online lookup did not enable Relay");
                        await dialog.Lookup();
                        if (confirmations != 2 || lookups != 2)
                            throw new InvalidOperationException("Lookup did not reuse the confirmed directory certificate");
                        dialog.connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    else
                    {
                        await dialog.Save();
                        if (persisted is not null || dialog.status.Text != Strings.Get("Directory.CertificateDeclined"))
                            throw new InvalidOperationException("Declined directory certificate was saved");
                        await dialog.Save();
                    }
                }
                catch (Exception error) { failure = error; dialog.Close(); }
            };
            if (dialog.ShowDialog() != true || persisted != pinnedSettings || confirmations != 2 ||
                (viewer && selected != new DeviceRelayTarget(pinnedSettings, Id, hostFingerprint)))
                throw new InvalidOperationException("Directory did not save settings or hand off the selected Relay target", failure);
        }
    }
}
