using System.Runtime.InteropServices;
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
        if (sharingFingerprint is not { } fingerprint) { ShowDirectoryState("Directory.Waiting"); return; }
        ShowDirectoryState("Directory.Registering");
        var cancellation = new CancellationTokenSource();
        directoryRun = cancellation;
        _ = PublishDirectory(directorySettings, fingerprint, cancellation);
    }

    async Task PublishDirectory(DeviceDirectorySettings settings, string fingerprint, CancellationTokenSource cancellation)
    {
        using (cancellation)
        using (var client = new DeviceDirectoryClient(settings.Origin, settings.ServerId))
        {
            try
            {
                await DeviceDirectoryPresence.Run(client, WindowsDeviceKey.OpenDirectoryHost, fingerprint, presence =>
                {
                    if (directoryRun != cancellation || cancellation.IsCancellationRequested) return;
                    ShowDirectoryState(presence.Online ? "Directory.Online" : "Directory.Unavailable",
                        presence.Online ? presence.DeviceId : null);
                }, cancellation.Token);
            }
            finally
            {
                if (directoryRun == cancellation) directoryRun = null;
            }
        }
    }

    void ShowDirectoryState(string key, string? id = null)
    {
        publishedDeviceId = id;
        copyDirectoryId.Visibility = id is null ? Visibility.Collapsed : Visibility.Visible;
        LocalizedText.Bind(directoryStatus, "Text", key, id);
    }
}
