using RelaxDesk.SharedUI;
using RelaxDesk.Core.Localization;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.HostShell;

internal sealed partial class HostWindow
{
    readonly HostLoginSettings _loginSettings = new();
    TextBox LoginFingerprint => _loginSettings.Fingerprint;
    TextBlock LoginNotice => _loginSettings.Notice;
    Button SaveLogin => _loginSettings.Save;
    bool _savingLogin, _passwordLoginRequest;
    PasswordVerifier? _loginVerifierForTests=null;

    void ConfigureLoginSettings()
    {
        var name = _loginSettings.UserName;
        var password = _loginSettings.Password;
        Loaded += (_, _) =>
        {
            try
            {
                name.Text = PasswordLoginSettings.Read()?.UserName ?? "";
                if(name.Text.Length==0) LocalizedText.Bind(loginOverview,"Text","Ui.HostLoginUi.Text186");
                else LocalizedText.Bind(loginOverview,"Text","Ui.HostLoginUi.Text383",name.Text);
            }
            catch (Exception error) when (IsTrustStorageError(error) || error is System.Security.SecurityException)
            {
                LocalizedText.Bind(loginOverview,"Text","Ui.HostLoginUi.Text293");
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
                SetTrusted(await _deviceTrust.Clear());
                PasswordLoginSettings.Save(verifier);
                LocalizedText.Bind(loginOverview,"Text","Ui.HostLoginUi.Text383",verifier.UserName);
                LocalizedText.Bind(LoginNotice,"Text","Ui.HostLoginUi.Text192");
            }
            catch (Exception error) when (IsTrustStorageError(error) || error is System.Security.SecurityException)
            { LoginNotice.Text = error.Message; }
            finally { _savingLogin = false; UpdateServiceControls(); }
        };
    }
}
