using RelaxDesk.SharedUI;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private readonly DirectoryPreferences _directoryPreferences = new(host: true);
    private DeviceDirectorySettings? _directorySettings;
    private CancellationTokenSource? _directoryRun;
    private string? _sharingFingerprint;
    private string? _publishedDeviceId;

    private void ConfigureDirectoryPresence()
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

    private void DirectoryListening(string? fingerprint)
    {
        if (fingerprint == _sharingFingerprint) return;
        _sharingFingerprint = DeviceDirectoryProtocol.IsHash(fingerprint) ? fingerprint : null;
        RestartDirectoryPresence();
    }

    private void RestartDirectoryPresence()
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

    private async Task PublishDirectory(DeviceDirectorySettings settings, string fingerprint, IPEndPoint endpoint, CancellationTokenSource cancellation)
    {
        using (cancellation)
        using (var client = new DeviceDirectoryClient(settings))
        {
            try
            {
                Task? guest = null;
                var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Task presence = DeviceDirectoryPresence.Run(client, WindowsDeviceKey.OpenDirectoryHost, fingerprint, state =>
                {
                    if (_directoryRun != cancellation || cancellation.IsCancellationRequested) return;
                    if (state.Online) registered.TrySetResult();
                    if (state.Online && state.DeviceId is { } deviceId && guest is null &&
                        Environment.GetEnvironmentVariable("RELAXDESK_ACCEPT_GUEST_P2P") == "1")
                    {
                        // Explicit opt-in permits network address exchange only. The Host still authenticates each session.
                        guest = Task.Run(() => GuestDirectHost.Serve(new(settings, deviceId, fingerprint), endpoint,
                            WindowsDeviceKey.OpenDirectoryHost, _ => Task.FromResult(true), cancellation.Token));
                    }
                    ShowDirectoryState(state.Online ? "Directory.Online" : "Directory.Unavailable",
                        state.Online ? state.DeviceId : null);
                }, cancellation.Token);
                async Task StartRelay()
                {
                    try { await registered.Task.WaitAsync(cancellation.Token); }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
                    await DeviceRelayHost.Run(client, settings, endpoint, WindowsDeviceKey.OpenDirectoryHost, cancellation.Token,
                        sockets: null, process: Host.RelayProcess());
                }
                Task relay = StartRelay();
                await Task.WhenAny(presence, relay);
                await cancellation.CancelAsync();
                try { await Task.WhenAll(presence, relay); }
                finally
                {
                    if (guest is not null)
                        try { await guest; } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                }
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

    private void ShowDirectoryState(string key, string? id = null)
    {
        if (_publishedDeviceId != id || _sharingFingerprint is null) _connectionQrWindow?.Close();
        _publishedDeviceId = id;
        UpdateAccessOptions();
        connectionQrButton.IsEnabled = _sharingFingerprint is not null && Host.ListeningEndpoint is not null;
        copyDirectoryId.Visibility = id is null ? Visibility.Collapsed : Visibility.Visible;
        LocalizedText.Bind(directoryStatus, "Text", key, id);
    }
}
