using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.SharedUI;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Devices;

/// <summary>The single place where the Viewer adds, removes and activates Relay servers.</summary>
internal sealed partial class RelayServersView
{
    private void RefreshAccessStatus(bool reactivation = false)
    {
        _accessQuery?.Cancel();
        _accessQuery = null;
        _accessChecking = false;
        if (Selected is not { } server)
        {
            _accessStatus.Text = "";
            _lastAccessState = null;
            UpdateControls();
            return;
        }
        var cancellation = new CancellationTokenSource();
        _accessQuery = cancellation;
        _accessChecking = true;
        _accessStatus.Text = Strings.Get("Directory.AccessChecking");
        UpdateControls();
        _ = QueryAccessAsync(server, cancellation, reactivation);
    }

    private async Task QueryAccessAsync(DeviceDirectorySettings server, CancellationTokenSource cancellation, bool reactivation)
    {
        try
        {
            var state = await _queryAccessStatus(server, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (Selected is not { } current || !DeviceDirectoryCatalog.Same(current, server)) return;
            _lastAccessState = state;
            _observed[Key(server)] = state;
            if (state is { } verified)
            {
                _confirmed[Key(server)] = (verified, DateTimeOffset.Now);
                if (verified != ViewerAccessState.Inactive) _invite.Clear();
            }
            ShowLastConfirmed(server);
            _accessStatus.Text = Strings.Get(AccessKey(state));
            if (reactivation && state == ViewerAccessState.Active) SetStatus("Directory.AlreadyActive");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException)
        {
            if (!cancellation.IsCancellationRequested)
            {
                _lastAccessState = null;
                _observed[Key(server)] = null;
                _accessStatus.Text = Strings.Get("Directory.ServerChanged");
            }
        }
        catch (Exception)
        {
            if (!cancellation.IsCancellationRequested)
            {
                _lastAccessState = null;
                _observed[Key(server)] = null;
                _accessStatus.Text = Strings.Get("Directory.AccessUnknown");
            }
        }
        finally
        {
            bool current = ReferenceEquals(_accessQuery, cancellation);
            if (current)
            {
                _accessQuery = null;
                _accessChecking = false;
            }
            cancellation.Dispose();
            if (current) UpdateControls();
        }
    }

    private void ShowLastConfirmed(DeviceDirectorySettings server)
    {
        if (_confirmed.TryGetValue(Key(server), out var evidence))
            LocalizedText.Bind(_lastConfirmed, nameof(TextBlock.Text), () => Strings.Format(
                "Directory.LastConfirmed", Strings.Get(AccessShortKey(evidence.State)), evidence.At.ToString("g")));
    }

    private async Task AddServerAsync()
    {
        if (_operation is not null) return;
        if (DeviceDirectorySettings.ParseOrigin(_origin.Text) is not { } origin)
        { SetStatus("Directory.InvalidSettings"); return; }
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        SetStatus("Directory.CheckingEndpoint");
        UpdateControls();
        try
        {
            var found = await DeviceDirectoryClient.Discover(origin, _useSystemProxy.IsChecked == true,
                (address, certificate, _) => Task.FromResult(ConfirmCertificate(address, certificate)), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (found is null) { SetStatus("Directory.CertificateDeclined"); return; }
            var existing = _servers.FirstOrDefault(item => DeviceDirectoryCatalog.Same(item, found));
            if (existing is not null) { ShowDetails(existing); return; }
            if (!ConfirmServer(found)) { SetStatus("Directory.ServerDeclined"); return; }
            try { await _rememberServer(found); }
            catch (Exception error) when (ComputerLibrary.StorageError(error))
            { SetStatus("Directory.SaveFailed"); return; }
            _servers.Insert(0, found);
            ShowDetails(found);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException) { SetStatus("Directory.ServerChanged"); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            AuthenticationException or CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.EndpointFailed"); }
        finally
        {
            _operation = null;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
    }

    private async Task SaveSettingsAsync()
    {
        if (_operation is not null || Selected is not { } server) return;
        string label = _displayName.Text.Trim();
        var updated = server with { DisplayName = label.Length == 0 ? null : label, UseSystemProxy = _detailProxy.IsChecked == true };
        if (updated == server) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        UpdateControls();
        try
        {
            if (updated.UseSystemProxy != server.UseSystemProxy)
            {
                SetStatus("Directory.CheckingEndpoint");
                var certificate = await DeviceDirectoryClient.VerifyEndpoint(updated, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (certificate is not null)
                {
                    if (!ConfirmCertificate(server.Origin, certificate))
                    { SetStatus("Directory.CertificateDeclined"); return; }
                    updated = updated with { CertificateSha256 = certificate.Sha256 };
                    // Confirm the server identity using the replacement certificate before saving anything.
                    if (await DeviceDirectoryClient.VerifyEndpoint(updated, cancellation.Token) is not null)
                    { SetStatus("Directory.EndpointFailed"); return; }
                }
            }
            cancellation.Token.ThrowIfCancellationRequested();
            try { await _rememberServer(updated); }
            catch (Exception error) when (ComputerLibrary.StorageError(error))
            { SetStatus("Directory.SaveFailed"); return; }
            int index = _servers.FindIndex(item => DeviceDirectoryCatalog.Same(item, server));
            _servers[index] = updated;
            _selected = updated;
            SetStatus("Directory.SettingsSaved");
            if (updated.UseSystemProxy != server.UseSystemProxy) RefreshAccessStatus();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException) { SetStatus("Directory.ServerChanged"); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            AuthenticationException or CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.EndpointFailed"); }
        finally
        {
            _operation = null;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
    }

    private bool ConfirmCertificate(Uri origin, DirectoryCertificate certificate) =>
        FluentDialog.Confirm(Window.GetWindow(this), Strings.Format("Directory.CertificatePrompt", origin.AbsoluteUri, certificate.Sha256,
            certificate.NotBefore.ToString("g"), certificate.NotAfter.ToString("g")),
            Strings.Get("Directory.CertificateTitle"), tone: FluentDialogTone.Security);

    private bool ConfirmServer(DeviceDirectorySettings server) =>
        FluentDialog.Confirm(Window.GetWindow(this), Strings.Format("Directory.ConfirmServer", server.Origin.AbsoluteUri, server.ServerId.ToString("D")),
            Strings.Get("Directory.Title"), tone: FluentDialogTone.Question);

    private async Task ActivateAsync()
    {
        if (_operation is not null || _accessChecking || _lastAccessState != ViewerAccessState.Inactive ||
            Selected is not { } server || string.IsNullOrWhiteSpace(_invite.Password)) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        SetStatus("Directory.CheckingEndpoint");
        UpdateControls();
        try
        {
            using var client = new DeviceDirectoryClient(server) { OpenViewerKey = () => WindowsDeviceKey.OpenViewer(server) };
            await client.Redeem(_invite.Password, cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            _invite.Clear();
            SetStatus("Directory.Activated");
        }
        catch (AuthenticationException) { if (!cancellation.IsCancellationRequested) SetStatus("Directory.InviteRejected"); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.Unavailable"); }
        finally
        {
            _operation = null;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
        if (!cancellation.IsCancellationRequested) RefreshAccessStatus();
    }

    private async Task ApproveAsync()
    {
        if (_operation is not null || Selected is not { } server) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        SetStatus("Directory.CheckingEndpoint");
        UpdateControls();
        try
        {
            using var client = new DeviceDirectoryClient(server) { OpenViewerKey = () => WindowsDeviceKey.OpenViewer(server) };
            bool ok = await client.RequestApproval(item =>
            {
                if (cancellation.IsCancellationRequested) return;
                _fingerprint.Text = item.Code + Environment.NewLine + item.Fingerprint;
                _fingerprint.Visibility = Visibility.Visible;
                _fingerprint.BringIntoView();
                SetStatus("Directory.AdminWaiting");
                OpenAdmin(approval: true);
            }, cancellation.Token);
            if (!cancellation.IsCancellationRequested)
                SetStatus(ok ? "Directory.AdminDone" : "Directory.AdminDenied");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            AuthenticationException or CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.Unavailable"); }
        finally
        {
            _operation = null;
            _fingerprint.Visibility = Visibility.Collapsed;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
        if (!cancellation.IsCancellationRequested) RefreshAccessStatus();
    }

    private void OpenAdmin(bool approval = false)
    {
        if (Selected is not { } server) return;
        var page = ViewerAccess.AdminPage(_customAdmin.IsChecked == true ? _management.Text : server.Origin.AbsoluteUri, approval);
        if (page is null) { SetStatus("Directory.InvalidSettings"); return; }
        try
        {
            Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
            DirectoryPreferences.RememberAdmin(server, page);
        }
        catch (Exception error) when (error is Win32Exception or IOException or SecurityException or UnauthorizedAccessException)
        { SetStatus("Directory.Unavailable"); }
    }

    private async Task RemoveAsync()
    {
        if (_operation is not null || _forgetServer is null || Selected is not { } server) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        SetStatus("");
        UpdateControls();
        try
        {
            bool removed = await _forgetServer(server);
            if (!removed)
            {
                SetStatus("Directory.ServerInUse");
                return;
            }
            _servers.RemoveAll(item => DeviceDirectoryCatalog.Same(item, server));
            _confirmed.Remove(Key(server));
            _observed.Remove(Key(server));
            _selected = null;
            if (_editorMode)
            {
                _closeAction?.Invoke();
                return;
            }
            ShowPage(Page.List);
            FocusServerRow();
        }
        catch (Exception error) when (ComputerLibrary.StorageError(error))
        {
            if (!cancellation.IsCancellationRequested) SetStatus("Directory.SaveFailed");
        }
        finally
        {
            _operation = null;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
    }
}
