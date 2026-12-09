using RelaxDesk.SharedUI;
using System.ComponentModel;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private ViewerCredentialStore? _credentialStore;
    private bool _loadingCredential;
    private string? _credentialEndpoint;

    private static string RelayStorageKey(DeviceRelayTarget route) =>
        $"relay:{route.Directory.Origin.AbsoluteUri}:{route.Directory.ServerId:D}:{route.DeviceId}";

    private string? CurrentCredentialEndpoint() => _relayTarget is { } route ? RelayStorageKey(route) :
        int.TryParse(port.Text, out int number) && ConnectionHistory.TryEndpoint(host.Text.Trim(), number, out var endpoint)
            ? endpoint.ToString() : null;

    private void ConfigureSavedCredentials()
    {
        if (!App.VerificationMode) _credentialStore = new();
        host.TextChanged += (_, _) => LoadSavedCredential(endpointChanged: true);
        port.TextChanged += (_, _) => LoadSavedCredential(endpointChanged: true);
        loginName.TextChanged += (_, _) => LoadSavedCredential(endpointChanged: false);
        // History clears temporary secrets first; refill from the separate opted-in store.
        recentConnections.SelectionChanged += (_, _) =>
        {
            if (recentConnections.SelectedItem is not null) LoadSavedCredential(endpointChanged: false);
        };
        rememberCredentials.Unchecked += (_, _) =>
        {
            if (_loadingCredential || _credentialStore is null || CurrentCredentialEndpoint() is not { } endpoint) return;
            try
            {
                if (_credentialStore.Read(endpoint)?.UserName == loginName.Text.Trim()) _credentialStore.Delete(endpoint);
            }
            catch (Exception error) when (CredentialError(error)) { LocalizedText.Bind(status,"Text","Ui.SavedCredentials.Text284"); }
        };
        Loaded += (_, _) => LoadSavedCredential(endpointChanged: true);
    }

    private static bool CredentialError(Exception error) => error is Win32Exception or System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private void LoadSavedCredential(bool endpointChanged)
    {
        if (_loadingCredential || _connectionRun is not null) return;
        string? endpoint = CurrentCredentialEndpoint();
        if (endpointChanged && endpoint == _credentialEndpoint) return;
        _loadingCredential = true;
        try
        {
            token.Clear(); rememberCredentials.IsChecked = false;
            var remembered = _preferences.LoginNames.FirstOrDefault(entry => entry.Endpoint == endpoint);
            if (endpointChanged) { _credentialEndpoint = endpoint; loginName.Text = remembered?.UserName ?? ""; }
            if (endpoint is null || _credentialStore?.Read(endpoint) is not { } saved) return;
            if ((!endpointChanged || remembered is not null) && loginName.Text.Trim() != saved.UserName) return;
            loginName.Text = saved.UserName; token.Password = saved.Password; rememberCredentials.IsChecked = true;
        }
        catch (Exception error) when (CredentialError(error)) { LocalizedText.Bind(status,"Text","Ui.SavedCredentials.Text099"); }
        finally { _loadingCredential = false; }
    }

    private void SaveConnectedCredential(ConnectionTarget target, bool remember)
    {
        if (target.UserName is null) return;
        string endpoint = target.Relay is { } route ? RelayStorageKey(route) :
            new ConnectionEndpoint(target.Host, target.Port).ToString();
        if (target.Relay is null)
        {
            _preferences = _preferences with { LoginNames = [new(endpoint, target.UserName), .. _preferences.LoginNames.Where(entry => entry.Endpoint != endpoint).Take(19)] };
            SavePreferences();
        }
        if (_credentialStore is null) return;
        try
        {
            if (remember) _credentialStore.Save(endpoint, target.UserName, target.Token);
            else _credentialStore.Delete(endpoint);
        }
        catch (Exception error) when (CredentialError(error)) { ViewerSessionLog.Record("credential-save-failed", new InvalidOperationException("Windows credential storage unavailable")); }
    }
}
