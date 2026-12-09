using System.IO;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;
using OtpNet;
using QRCoder;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Connection;
using RelaxDesk.HostShell.Settings;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private bool CanChangeAuthenticator => !Host.Running && !RestartPending && !_sharingRequested && !_stoppingSharing;

    private void ConfigureAuthenticator()
    {
        authenticatorEnabled.Click += (_, _) => ChangeAuthenticator(authenticatorEnabled.IsChecked == true);
        openAuthenticatorSettings.Click += (_, _) => ChangeAuthenticator(configure: true);
        Loaded += (_, _) => RefreshAuthenticator();
    }

    private void RefreshAuthenticator()
    {
        try
        {
            authenticatorEnabled.IsChecked =
                new WindowsTotpPolicyStore().ReadPolicy().Policy == DeviceAdmissionPolicy.TotpForNewDevices;
        }
        catch (Exception error) when (IsTrustStorageError(error) || error is CryptographicException)
        {
            authenticatorEnabled.IsChecked = null;
        }
    }

    private void ChangeAuthenticator(bool configure)
    {
        if (!CanChangeAuthenticator)
        {
            authenticatorNotice.Text = Strings.Get("Admission.StopBeforeTotpSettings");
            RefreshAuthenticator();
            return;
        }

        authenticatorNotice.Text = "";
        try
        {
            var store = new WindowsTotpPolicyStore();
            if (configure)
            {
                RefreshAuthenticator();
                EnableAuthenticator(store);
            }
            else
                store.Disable();
        }
        catch (Exception error) when (IsTrustStorageError(error) || error is CryptographicException)
        {
            authenticatorNotice.Text = Strings.Get("Admission.TotpSaveFailed");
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
                Owner = _requestWindow?.IsVisible == true ? _requestWindow : this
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
