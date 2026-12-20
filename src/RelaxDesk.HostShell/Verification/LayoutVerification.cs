using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Presentation;
using RelaxDesk.HostShell.Settings;
using RelaxDesk.SharedUI;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    internal static void VerifyLayout(Application app, string output)
    {
        var trustFile = Path.Combine(output, $"trusted-fixture-{Guid.NewGuid():N}.json");
        var store = new DeviceTrustStore(trustFile);
        var window = new HostWindow(trustStore: store) { ShowActivated = false };
        window.Loaded += async (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(output);
                window.ShowPage(true);
                var themes = Enum.GetValues<AppearanceTheme>();
                if (window.appearanceSelector.Items.Count != themes.Length ||
                    window.appearanceSelector.Items.OfType<System.Windows.Controls.ComboBoxItem>()
                        .Any(item => item.Content is not string caption || caption.StartsWith("Appearance.", StringComparison.Ordinal)))
                    throw new IOException("Host appearance settings did not offer every theme");
                foreach (var theme in themes)
                {
                    DesktopAppearance.Apply(app, theme);
                    var palette = AppearancePalette.For(theme);
                    if (window.Background is not SolidColorBrush background || background.Color.ToString() != $"#FF{palette.Background[1..]}" ||
                        window.appearanceSelector.Background is not SolidColorBrush surface || surface.Color.ToString() != $"#FF{palette.Surface[1..]}")
                        throw new IOException($"Host settings did not apply the {theme} palette");
                }
                DesktopAppearance.Apply(app, AppearanceTheme.Light);
                window.ShowPage(false);
                if (window.moreListenAddresses.IsExpanded || window.addressChoices.Children.Count is < 1 or > 2 ||
                    window.additionalAddressChoices.IsVisible)
                    throw new IOException("Only the automatic and preferred IPv4 choices should be visible by default");
                window.moreListenAddresses.IsExpanded = true;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var allIpv4 = Enumerable.OfType<System.Windows.Controls.Button>(window.additionalAddressChoices.Children)
                    .Single(button => Equals(button.Content, Strings.Get("Host.ListenAllIPv4")));
                if (!allIpv4.IsVisible) throw new IOException("Additional address choices were not revealed");
                allIpv4.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                if (window.ip.Text != HostListenAddress.AllIPv4)
                    throw new IOException("An expanded address choice did not update the listen address");
                window.ip.Text = HostListenAddress.Automatic;
                window.moreListenAddresses.IsExpanded = false;
                foreach (int width in new[] { 940, 760 })
                foreach (bool settings in new[] { false, true })
                {
                    window.Width = width; window.Height = 540;
                    window.ShowPage(settings);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    if (window.authenticatorEnabled.IsVisible != settings || window.openAuthenticatorSettings.IsVisible != settings)
                        throw new IOException("Authenticator controls must be on the settings page");
                    if (window.MainScroll.ExtentWidth > window.MainScroll.ViewportWidth + 1)
                        throw new IOException("Host page exceeds its horizontal viewport");
                    var root = (FrameworkElement)window.Content;
                    var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(root);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(output, $"host-{width}-{settings}.png")); encoder.Save(file);
                }
                if (window.allowTransferBrowse.IsChecked == true || window.sendToStatus.IsVisible)
                    throw new IOException("File browsing or Send To unexpectedly active");
                window.sendToStatus.Visibility = Visibility.Visible;
                window.transferSettings.BringIntoView();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                if (!window.sendToStatus.IsVisible || window.MainScroll.ExtentWidth > window.MainScroll.ViewportWidth + 1)
                    throw new IOException("Transfer settings exceed the narrow viewport");
                {
                    var root = window.transferSettings;
                    var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                    var visual = new DrawingVisual();
                    using (var dc = visual.RenderOpen())
                    {
                        var area = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
                        dc.DrawRectangle((Brush)root.FindResource("CardSurface"), null, area);
                        dc.DrawRectangle(new VisualBrush(root), null, area);
                    }
                    bitmap.Render(visual);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(output, "settings-transfer.png"));
                    encoder.Save(file);
                }
                window.sendToStatus.Visibility = Visibility.Collapsed;
                window.Width = 940; window.Height = 670;
                window.ShowPage(true);
                foreach (var (button, fileName, expectedVisible, expectedHidden) in new (System.Windows.Controls.Button, string, FrameworkElement, FrameworkElement)[]
                {
                    (window.settingsCatSecurity, "settings-security.png", window.settingsGroupSecurity, window.settingsGroupGeneral),
                    (window.settingsCatSystem, "settings-system.png", window.settingsGroupSystem, window.settingsGroupSecurity)
                })
                {
                    button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    if (!expectedVisible.IsVisible || expectedHidden.IsVisible)
                        throw new IOException($"Settings category filter did not isolate {fileName}");
                    if (window.MainScroll.ExtentWidth > window.MainScroll.ViewportWidth + 1)
                        throw new IOException($"Settings category {fileName} exceeds horizontal viewport");
                    var root = (FrameworkElement)window.Content;
                    var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(root);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(output, fileName)); encoder.Save(file);
                }
                window.ShowPage(true);
                string deviceId = new('A', 64);
                await File.WriteAllTextAsync(trustFile, $"[\"{deviceId}\"]");
                if (!(await store.Load()).SequenceEqual([deviceId]))
                    throw new IOException("Existing fingerprint-only device failed to load");
                await store.UpdateDetails(deviceId, "192.0.2.25", "Android");
                await window.LoadDeviceTrust();
                var expectedLabel = Strings.Format("Host.Device.Row", "Android", "192.0.2.25", deviceId[^8..]);
                if (window.TrustedDeviceLabel(deviceId) != expectedLabel ||
                    window.serviceSettings.LockedAccessDevice.SelectedValue is not string selected || selected != deviceId ||
                    ((TrustedDeviceChoice)window.serviceSettings.LockedAccessDevice.SelectedItem).Label != expectedLabel)
                    throw new IOException("Trust list and locked access selector do not show the same device details");

                using var qr = new MemoryStream(QRCoder.PngByteQRCodeHelper.GetQRCode("RelaxDesk UI preview",
                    QRCoder.QRCodeGenerator.ECCLevel.M, 5));
                var qrImage = BitmapFrame.Create(qr, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var authenticator = new AuthenticatorWindow(qrImage, "EXAMPLE KEY") { Owner = window, ShowActivated = false };
                authenticator.Show();
                try
                {
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    if (!authenticator.Enable.IsDefault || authenticator.Code.MaxLength != 6 ||
                        authenticator.QrCode.Source != qrImage)
                        throw new IOException("Authenticator setup controls are unavailable");

                    authenticator.Code.Text = "000000";
                    authenticator.ShowSaveError();
                    if (!authenticator.ErrorPanel.IsVisible || authenticator.Code.Text.Length != 0)
                        throw new IOException("Authenticator setup error did not clear the code");

                    authenticator.ErrorPanel.Visibility = Visibility.Collapsed;
                    authenticator.UpdateLayout();
                    var root = (FrameworkElement)authenticator.Content;
                    var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(root);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(output, "authenticator.png"));
                    encoder.Save(file);
                }
                finally { authenticator.Close(); }

                Console.WriteLine("PASS Host layout: all four appearance palettes, connection/settings at default and minimum width, bounded horizontal content, authenticator form and error feedback; no sharing started");
            }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            finally { window.Close(); File.Delete(trustFile); }
        };
        app.Run(window);
    }
}
