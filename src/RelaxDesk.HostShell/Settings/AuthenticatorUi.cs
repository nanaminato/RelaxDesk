using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using OtpNet;
using QRCoder;
using RelaxDesk.Core;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows;

namespace RelaxDesk.HostShell;

internal sealed partial class HostWindow
{
    private void ConfigureAuthenticator()
    {
        if (Host.Running || RestartPending || sharingRequested || stoppingSharing)
        {
            trustNotice.Text = Strings.Get("Admission.StopBeforeTotpSettings");
            return;
        }

        var store = new WindowsTotpPolicyStore();
        byte[] seed = WindowsTotpPolicyStore.GenerateSeed();
        try
        {
            string setupKey = Base32Encoding.ToString(seed).TrimEnd('=');
            string account = Uri.EscapeDataString(Environment.UserName + "@" + Environment.MachineName);
            string uri = $"otpauth://totp/RelaxDesk:{account}?secret={setupKey}&issuer=RelaxDesk&algorithm=SHA1&digits=6&period=30";
            byte[] png = PngByteQRCodeHelper.GetQRCode(uri, QRCodeGenerator.ECCLevel.M, 5);
            using var imageStream = new MemoryStream(png);
            var image = BitmapFrame.Create(imageStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            CryptographicOperations.ZeroMemory(png);
            var panel = new StackPanel { Margin = new Thickness(20), Width = 400 };
            panel.Children.Add(new TextBlock { Text = Strings.Get("Admission.TotpSetup"), TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new Image { Source = image, Width = 220, Height = 220, Margin = new Thickness(0, 10, 0, 8) });
            panel.Children.Add(new TextBlock { Text = setupKey, HorizontalAlignment = HorizontalAlignment.Center });
            var code = new TextBox { MaxLength = 6, Margin = new Thickness(0, 10, 0, 8) };
            panel.Children.Add(code);
            var everyConnection = new CheckBox { Content = Strings.Get("Admission.TotpEveryConnection") };
            panel.Children.Add(everyConnection);
            var notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
            panel.Children.Add(notice);
            var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            panel.Children.Add(buttons);
            Button AddButton(string key)
            {
                var button = new Button { Content = Strings.Get(key), Margin = new Thickness(0, 0, 8, 0) };
                buttons.Children.Add(button);
                return button;
            }
            var enable = AddButton("Admission.EnableTotp");
            enable.IsDefault = true;
            var disable = AddButton("Admission.DisableTotp");
            AddButton("Admission.Cancel").IsCancel = true;
            var dialog = new Window { Owner = requestWindow?.IsVisible == true ? requestWindow : this,
                Title = Strings.Get("Admission.TotpSettings"), Content = panel, ShowInTaskbar = false,
                SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            bool Apply(Func<bool> change)
            {
                try
                {
                    if (!Host.Running && !RestartPending && change()) return true;
                }
                catch (Exception error) when (IsTrustStorageError(error) || error is CryptographicException)
                {
                }
                notice.Text = Strings.Get("Admission.TotpSaveFailed");
                code.Clear();
                return false;
            }
            enable.Click += (_, _) =>
            {
                var policy = everyConnection.IsChecked == true ? DeviceAdmissionPolicy.TotpForAllDevices : DeviceAdmissionPolicy.TotpForNewDevices;
                if (Apply(() => store.Bind(policy, seed, code.Text))) dialog.DialogResult = true;
            };
            disable.Click += (_, _) =>
            {
                if (Apply(() => { store.Disable(); return true; })) dialog.DialogResult = true;
            };
            dialog.ShowDialog();
            code.Clear();
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }
}
