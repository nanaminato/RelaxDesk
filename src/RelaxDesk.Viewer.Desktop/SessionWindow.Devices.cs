using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Transport;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private static bool CredentialError(Exception e) =>
        e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or
            CryptographicException or System.ComponentModel.Win32Exception or System.Security.SecurityException;

    private void RefreshDevices()
    {
        _selectedLogin = null;
        _password.PlaceholderText = null;
        try
        {
            _entries = _library.Load();
            if (_managerPage is not null) _list = _library.ListView;
            _loadingMode = true;
            try { _previewMode.SelectedIndex = (int)_library.ThumbnailMode; }
            finally { _loadingMode = false; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or NotSupportedException)
        {
            _entries = [];
            _status.Text = Strings.Get("Desktop.LibraryError");
        }
        if (_managerPage is not null) ShowDevices();
    }

    private void ShowDevices()
    {
        ClearWallpapers();
        _devices.Children.Clear();
        _badges.Clear();
        var query = _search.Text?.Trim() ?? "";
        foreach (var entry in VisibleDevices(query))
        {
            var label = entry.Address;
            void UpdateLabel(string name, bool favorite)
            {
                try { _library.UpdateLabel(entry, name, favorite); }
                catch (InvalidDataException) { _status.Text = Strings.Get("Devices.NameRequired"); }
                catch (Exception error) when (CredentialError(error)) { _status.Text = Strings.Get("Devices.StorageError"); }
                RefreshDevices();
            }
            var rename = new MenuItem { Header = Strings.Get("Devices.Rename"), Icon = Glyph("\uE8AC", 15) };
            rename.Click += async (_, _) =>
            {
                var name = new TextBox { Text = entry.Name, MaxLength = 96, PlaceholderText = Strings.Get("Devices.Name") };
                if (await Prompt(Strings.Get("Devices.Rename"), "", name, CancellationToken.None, Strings.Get("Devices.Save")))
                    UpdateLabel(name.Text ?? "", entry.Favorite);
            };
            var favorite = new MenuItem { Header = Strings.Get(entry.Favorite ? "Devices.Unfavorite" : "Devices.Favorite"), Icon = Glyph(entry.Favorite ? "\uE735" : "\uE734", 15) };
            favorite.Click += (_, _) => UpdateLabel(entry.Name, !entry.Favorite);
            MenuItem? forget = null;
            var remove = new MenuItem { Header = Label("Delete"), Icon = Glyph("\uE74D", 15) };
            remove.Click += async (_, _) =>
            {
                if (!await Prompt(Strings.Get("Desktop.Revoke"), entry.Address, null, CancellationToken.None, Strings.Get("Desktop.Remove"))) return;
                try { _library.Forget(entry); }
                catch (Exception e) when (CredentialError(e))
                { _status.Text = Strings.Get("Desktop.RevokeError"); }
                RefreshDevices();
            };
            if (_library.HasPassword(entry))
            {
                forget = new MenuItem { Header = Strings.Get("Desktop.Forget"), Icon = Glyph("\uE72E", 15) };
                forget.Click += async (_, _) =>
                {
                    if (!await Prompt(Strings.Get("Desktop.ForgetHint"), label, null, CancellationToken.None, Strings.Get("Desktop.DeletePassword"))) return;
                    try { _library.SetPassword(entry, null); }
                    catch (Exception e) when (CredentialError(e)) { _status.Text = Strings.Get("Desktop.ForgetError"); }
                    RefreshDevices();
                };
            }
            AddTile(entry, rename, favorite, forget, remove);
        }
        UpdateManagerLayout();
    }

    private void SelectDevice(SavedComputer entry)
    {
        _resetPin.IsEnabled = entry.VerifiedHostFingerprint is not null;
        _pendingReset = false;
        _computerName.Text = entry.Name;
        _family.SelectedIndex = (int)entry.AddressPreference;
        _path.SelectedIndex = (int)entry.PathPreference;
        _additional.Text = string.Join(Environment.NewLine, (entry.AdditionalEndpoints ?? []).Select(e => e.ToString()));
        _required.Text = entry.RequiredDirectEndpoint?.ToString();
        SetRelay(entry.Relay);
        _aliases.Clear();
        _aliases.AddRange(entry.AdditionalDirectoryAliases ?? []);
        _aliasPanel.IsVisible = _editing && entry.VerifiedHostFingerprint is not null;
        RefreshAliases();
        _routes.IsExpanded = entry.PathPreference != ConnectionPathPreference.Automatic || entry.AdditionalEndpoints is { Length: > 0 };
        _credentials.IsExpanded = !_editing;
        _host.Text = entry.Endpoint?.Address ?? "";
        _port.Text = (entry.Endpoint?.Port ?? 48200).ToString();
        _selectedLogin = entry;
        ShowRecentDirect(entry, ApprovedDirectPathCache.Desktop.Find);
        LoadDraft(entry.Preferences);
        _savePassword.IsChecked = _library.HasPassword(entry) && (_editing || !entry.CredentialId.HasValue);
        UpdatePendingHint();
        _password.PlaceholderText = _library.HasPassword(entry) ? Strings.Get("Desktop.SavedHint") : null;
        _user.Text = entry.UserName;
        _password.Text = "";
        _remember.IsChecked = true;
    }

}
