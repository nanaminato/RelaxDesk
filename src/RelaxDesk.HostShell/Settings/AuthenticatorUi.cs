using System.IO;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;
using OtpNet;
using QRCoder;
using RelaxDesk.Core;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows;

namespace RelaxDesk.HostShell;

internal sealed partial class HostWindow
{
    private bool CanChangeAuthenticator => !Host.Running && !RestartPending && !sharingRequested && !stoppingSharing;

    private void RefreshAuthenticator()
    {
        try
        {
            trustedDeviceSettings.Authenticator.IsChecked =
                new WindowsTotpPolicyStore().ReadPolicy().Policy == DeviceAdmissionPolicy.TotpForNewDevices;
        }
        catch (Exception error) when (IsTrustStorageError(error) || error is CryptographicException)
        {
            trustedDeviceSettings.Authenticator.IsChecked = null;
        }
    }

    private void ChangeAuthenticator()
    {
        if (!CanChangeAuthenticator)
        {
            trustNotice.Text = Strings.Get("Admission.StopBeforeTotpSettings");
            RefreshAuthenticator();
            return;
        }

        try
        {
            var store = new WindowsTotpPolicyStore();
            if (trustedDeviceSettings.Authenticator.IsChecked == true)
                EnableAuthenticator(store);
            else
                store.Disable();
        }
        catch (Exception error) when (IsTrustStorageError(error) || error is CryptographicException)
        {
            trustNotice.Text = Strings.Get("Admission.TotpSaveFailed");
        }
        finally { RefreshAuthenticator(); }
    }

    private void EnableAuthenticator(WindowsTotpPolicyStore store)
    {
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
            var dialog = new AuthenticatorWindow(image, setupKey)
            {
                Owner = requestWindow?.IsVisible == true ? requestWindow : this
            };
            dialog.Enable.Click += (_, _) =>
            {
                try
                {
                    if (CanChangeAuthenticator && store.Bind(seed, dialog.Code.Text))
                    {
                        dialog.DialogResult = true;
                        return;
                    }
                }
                catch (Exception error) when (IsTrustStorageError(error) || error is CryptographicException)
                {
                }
                dialog.ShowSaveError();
            };
            dialog.ShowDialog();
            dialog.Code.Clear();
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }
}
