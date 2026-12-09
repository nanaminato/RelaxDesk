using System.Runtime.InteropServices;
using System.Net;
using System.Windows;
using RelaxDesk.Core;
using RelaxDesk.SharedUI;
using RelaxDesk.Windows;

namespace RelaxDesk.HostShell;

internal sealed partial class HostWindow
{
    readonly DirectoryPreferences _directoryPreferences = new(host: true);
    DeviceDirectorySettings? _directorySettings;
    CancellationTokenSource? _directoryRun;
    string? _sharingFingerprint;
    string? _publishedDeviceId;

    void ConfigureDirectoryPresence()
    {
        connectionQrButton.Click += (_, _) => ShowConnectionQr();
        _directorySettings = _directoryPreferences.Read();
        ShowDirectoryState(_directorySettings is null ? "Directory.DirectOnly" : "Directory.Waiting");
        openDirectorySettings.Click += (_, _) => new DeviceDirectoryWindow(this, _directoryPreferences.Write, _directorySettings,
            viewer: false, saved: settings =>
            {
                if (_directorySettings == settings) return;
                _directorySettings = settings;
                RestartDirectoryPresence();
            }).ShowDialog();
        copyDirectoryId.Click += (_, _) =>
        {
            if (_publishedDeviceId is not { } id) return;
            try { Clipboard.SetText(id); }
            catch (ExternalException) { ShowDirectoryState("Directory.CopyFailed", id); }
        };
        Closed += (_, _) => DirectoryListening(null);
    }

    void DirectoryListening(string? fingerprint)
    {
        if (fingerprint == _sharingFingerprint) return;
        _sharingFingerprint = DeviceDirectoryProtocol.IsHash(fingerprint) ? fingerprint : null;
        RestartDirectoryPresence();
    }

    void RestartDirectoryPresence()
    {
        _directoryRun?.Cancel();
        _directoryRun = null;
        if (_directorySettings is null) { ShowDirectoryState("Directory.DirectOnly"); return; }
        if (_sharingFingerprint is not { } fingerprint || Host.ListeningEndpoint is not { } endpoint)
        { ShowDirectoryState("Directory.Waiting"); return; }
        ShowDirectoryState("Directory.Registering");
        var cancellation = new CancellationTokenSource();
        _directoryRun = cancellation;
        _ = PublishDirectory(_directorySettings, fingerprint, endpoint, cancellation);
    }

    async Task PublishDirectory(DeviceDirectorySettings settings, string fingerprint, IPEndPoint endpoint, CancellationTokenSource cancellation)
    {
        using (cancellation)
        using (var client = new DeviceDirectoryClient(settings))
        {
            try
            {
                Task presence = DeviceDirectoryPresence.Run(client, WindowsDeviceKey.OpenDirectoryHost, fingerprint, state =>
                {
                    if (_directoryRun != cancellation || cancellation.IsCancellationRequested) return;
                    ShowDirectoryState(state.Online ? "Directory.Online" : "Directory.Unavailable",
                        state.Online ? state.DeviceId : null);
                }, cancellation.Token);
                Task relay = DeviceRelayHost.Run(client, settings, endpoint, WindowsDeviceKey.OpenDirectoryHost, cancellation.Token);
                await Task.WhenAny(presence, relay);
                await cancellation.CancelAsync();
                await Task.WhenAll(presence, relay);
            }
            finally
            {
                if (_directoryRun == cancellation)
                {
                    _directoryRun = null;
                    ShowDirectoryState("Directory.Unavailable");
                }
            }
        }
    }

    void ShowDirectoryState(string key, string? id = null)
    {
        if (_publishedDeviceId != id || _sharingFingerprint is null) _connectionQrWindow?.Close();
        _publishedDeviceId = id;
        connectionQrButton.IsEnabled = _sharingFingerprint is not null && Host.ListeningEndpoint is not null;
        copyDirectoryId.Visibility = id is null ? Visibility.Collapsed : Visibility.Visible;
        LocalizedText.Bind(directoryStatus, "Text", key, id);
    }
}
