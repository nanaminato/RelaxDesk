using RelaxDesk.SharedUI;
using System.Windows.Controls;
using RelaxDesk.Core.Connection;
using RelaxDesk.Windows.Connection;
using RelaxDesk.HostShell.Settings;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private readonly HostLoginSettings _loginSettings = new();
    private TextBox LoginFingerprint => _loginSettings.Fingerprint;
    private TextBlock LoginNotice => _loginSettings.Notice;
    private Button SaveLogin => _loginSettings.Save;
    private bool _savingLogin, _passwordLoginRequest;
    private PasswordVerifier? _loginVerifierForTests=null;

    private void ConfigureLoginSettings()
    {
        var name = _loginSettings.UserName;
        var password = _loginSettings.Password;
        Loaded += (_, _) =>
        {
            try
            {
                name.Text = PasswordLoginSettings.Read()?.UserName ?? "";
                if(name.Text.Length==0) LocalizedText.Bind<TextBlock>(loginOverview,"Text","Ui.HostLoginUi.Text186");
                else LocalizedText.Bind<TextBlock>(loginOverview,"Text","Ui.HostLoginUi.Text383",name.Text);
            }
            catch (Exception error) when (IsTrustStorageError(error) || error is System.Security.SecurityException)
            {
                LocalizedText.Bind<TextBlock>(loginOverview,"Text","Ui.HostLoginUi.Text293");
                LoginNotice.Text = error.Message;
            }
        };
        SaveLogin.Click += async (_, _) =>
        {
            if (Host.Running || RestartPending || _savingLogin) return;
            _savingLogin = true;
            UpdateServiceControls();
            string userName = name.Text.Trim(), secret = password.Password;
            password.Clear();
            try
            {
                var verifier = await Task.Run(() => PasswordVerifier.Create(userName, secret));
                if (!await CanChangeBootTrust(null, LoginNotice)) return;
                SetTrusted(await _deviceTrust.Clear());
                PasswordLoginSettings.Save(verifier);
                LocalizedText.Bind<TextBlock>(loginOverview,"Text","Ui.HostLoginUi.Text383",verifier.UserName);
                LocalizedText.Bind(LoginNotice,"Text","Ui.HostLoginUi.Text192");
            }
            catch (Exception error) when (IsTrustStorageError(error) || error is System.Security.SecurityException)
            { LoginNotice.Text = error.Message; }
            finally { _savingLogin = false; UpdateServiceControls(); }
        };
    }
}
