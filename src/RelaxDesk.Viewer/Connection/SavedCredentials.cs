using RelaxDesk.SharedUI;
using System.ComponentModel;
using RelaxDesk.Core;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    ViewerCredentialStore? credentialStore;
    bool loadingCredential;
    string? credentialEndpoint;
    static string RelayStorageKey(DeviceRelayTarget route) =>
        $"relay:{route.Directory.Origin.AbsoluteUri}:{route.Directory.ServerId:D}:{route.DeviceId}";

    string? CurrentCredentialEndpoint() => relayTarget is { } route ? RelayStorageKey(route) :
        int.TryParse(port.Text, out int number) && ConnectionHistory.TryEndpoint(host.Text.Trim(), number, out var endpoint)
            ? endpoint.ToString() : null;

    void ConfigureSavedCredentials()
    {
        if (!App.VerificationMode) credentialStore = new();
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
            if (loadingCredential || credentialStore is null || CurrentCredentialEndpoint() is not { } endpoint) return;
            try
            {
                if (credentialStore.Read(endpoint)?.UserName == loginName.Text.Trim()) credentialStore.Delete(endpoint);
            }
            catch (Exception error) when (CredentialError(error)) { LocalizedText.Bind(status,"Text","Ui.SavedCredentials.Text284"); }
        };
        Loaded += (_, _) => LoadSavedCredential(endpointChanged: true);
    }
    static bool CredentialError(Exception error) => error is Win32Exception or System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException;

    void LoadSavedCredential(bool endpointChanged)
    {
        if (loadingCredential || connectionRun is not null) return;
        string? endpoint = CurrentCredentialEndpoint();
        if (endpointChanged && endpoint == credentialEndpoint) return;
        loadingCredential = true;
        try
        {
            token.Clear(); rememberCredentials.IsChecked = false;
            var remembered = preferences.LoginNames.FirstOrDefault(entry => entry.Endpoint == endpoint);
            if (endpointChanged) { credentialEndpoint = endpoint; loginName.Text = remembered?.UserName ?? ""; }
            if (endpoint is null || credentialStore?.Read(endpoint) is not { } saved) return;
            if ((!endpointChanged || remembered is not null) && loginName.Text.Trim() != saved.UserName) return;
            loginName.Text = saved.UserName; token.Password = saved.Password; rememberCredentials.IsChecked = true;
        }
        catch (Exception error) when (CredentialError(error)) { LocalizedText.Bind(status,"Text","Ui.SavedCredentials.Text099"); }
        finally { loadingCredential = false; }
    }
    void SaveConnectedCredential(ConnectionTarget target, bool remember)
    {
        if (target.UserName is null) return;
        string endpoint = target.Relay is { } route ? RelayStorageKey(route) :
            new ConnectionEndpoint(target.Host, target.Port).ToString();
        if (target.Relay is null)
        {
            preferences = preferences with { LoginNames = [new(endpoint, target.UserName), .. preferences.LoginNames.Where(entry => entry.Endpoint != endpoint).Take(19)] };
            SavePreferences();
        }
        if (credentialStore is null) return;
        try
        {
            if (remember) credentialStore.Save(endpoint, target.UserName, target.Token);
            else credentialStore.Delete(endpoint);
        }
        catch (Exception error) when (CredentialError(error)) { ViewerSessionLog.Record("credential-save-failed", new InvalidOperationException("Windows credential storage unavailable")); }
    }
}
