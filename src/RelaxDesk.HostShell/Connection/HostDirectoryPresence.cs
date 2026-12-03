using System.Runtime.InteropServices;
using System.Net;
using System.Windows;
using RelaxDesk.Core;
using RelaxDesk.SharedUI;
using RelaxDesk.Windows;

namespace RelaxDesk.HostShell;

internal sealed partial class HostWindow
{
    readonly DirectoryPreferences directoryPreferences = new(host: true);
    DeviceDirectorySettings? directorySettings;
    CancellationTokenSource? directoryRun;
    string? sharingFingerprint;
    string? publishedDeviceId;

    void ConfigureDirectoryPresence()
    {
        connectionQrButton.Click += (_, _) => ShowConnectionQr();
        directorySettings = directoryPreferences.Read();
        ShowDirectoryState(directorySettings is null ? "Directory.DirectOnly" : "Directory.Waiting");
        openDirectorySettings.Click += (_, _) => new DeviceDirectoryWindow(this, directoryPreferences.Write, directorySettings,
            viewer: false, saved: settings =>
            {
                if (directorySettings == settings) return;
                directorySettings = settings;
                RestartDirectoryPresence();
            }).ShowDialog();
        copyDirectoryId.Click += (_, _) =>
        {
            if (publishedDeviceId is not { } id) return;
            try { Clipboard.SetText(id); }
            catch (ExternalException) { ShowDirectoryState("Directory.CopyFailed", id); }
        };
        Closed += (_, _) => DirectoryListening(null);
    }

    void DirectoryListening(string? fingerprint)
    {
        if (fingerprint == sharingFingerprint) return;
        sharingFingerprint = DeviceDirectoryProtocol.IsHash(fingerprint) ? fingerprint : null;
        RestartDirectoryPresence();
    }

    void RestartDirectoryPresence()
    {
        directoryRun?.Cancel();
        directoryRun = null;
        if (directorySettings is null) { ShowDirectoryState("Directory.DirectOnly"); return; }
        if (sharingFingerprint is not { } fingerprint || Host.ListeningEndpoint is not { } endpoint)
        { ShowDirectoryState("Directory.Waiting"); return; }
        ShowDirectoryState("Directory.Registering");
        var cancellation = new CancellationTokenSource();
        directoryRun = cancellation;
        _ = PublishDirectory(directorySettings, fingerprint, endpoint, cancellation);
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
                    if (directoryRun != cancellation || cancellation.IsCancellationRequested) return;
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
                if (directoryRun == cancellation)
                {
                    directoryRun = null;
                    ShowDirectoryState("Directory.Unavailable");
                }
            }
        }
    }

    void ShowDirectoryState(string key, string? id = null)
    {
        if (publishedDeviceId != id || sharingFingerprint is null) connectionQrWindow?.Close();
        publishedDeviceId = id;
        connectionQrButton.IsEnabled = sharingFingerprint is not null && Host.ListeningEndpoint is not null;
        copyDirectoryId.Visibility = id is null ? Visibility.Collapsed : Visibility.Visible;
        LocalizedText.Bind(directoryStatus, "Text", key, id);
    }
}
