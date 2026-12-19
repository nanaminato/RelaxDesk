using RelaxDesk.Viewer.Connection;
using System.Windows;
using System.Windows.Media;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Devices;

internal sealed class ComputerSessions
{
    private readonly Dictionary<Guid, Entry> _sessions = [];

    private sealed class Entry(SavedComputer device)
    {
        public SavedComputer Device { get; } = device;
        public ViewerWindow? Window { get; set; }
        public bool Connected { get; set; }
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Completion { get; set; } = Task.CompletedTask;
    }

    internal Action<ViewerWindow>? ConfigureWindowForVerification { get; set; }
    public event Action? Changed;
    public event Action<SavedComputer, string>? Connected;
    public event Action<SavedComputer, ViewerPreferences, ViewerPreferences>? PreferencesChanged;
    public event Action<SavedComputer, string, string>? DisplayChanged;

    public ConnectionPhase Phase(Guid id) => _sessions.TryGetValue(id, out var entry)
        ? entry.Window?.CurrentPhase switch
        {
            ConnectionPhase.Failed => ConnectionPhase.Failed,
            ConnectionPhase.Connected when entry.Connected => ConnectionPhase.Connected,
            _ => ConnectionPhase.Connecting
        }
        : ConnectionPhase.Idle;

    public void Close(Guid id)
    {
        if (!_sessions.TryGetValue(id, out var entry)) return;
        entry.Cancellation.Cancel();
        entry.Window?.Close();
    }

    public Task CloseAll()
    {
        var active = _sessions.Values.ToArray();
        foreach (var entry in active) Close(entry.Device.Id);
        return Task.WhenAll(active.Select(entry => entry.Completion));
    }

    public Task Open(SavedComputer device, Func<CancellationToken, Task<ViewerCredential?>> getCredential,
        Action retry, Action edit, Action<string> notice, Action<DecodedMedia>? thumbnail, Action? credentialAccepted = null,
        ImageSource? previewThumbnail = null, ThumbnailSourceMode thumbnailMode = ThumbnailSourceMode.Off,
        string? knownWallpaperSha256 = null, Action<byte[], string>? wallpaperThumbnail = null)
    {
        var existing = _sessions.Values.FirstOrDefault(entry => entry.Device.Id == device.Id ||
            string.Equals(entry.Device.TrustKey, device.TrustKey, StringComparison.OrdinalIgnoreCase) &&
            entry.Window?.CurrentPhase != ConnectionPhase.Failed);
        if (existing is not null)
        {
            if (existing.Window is { IsVisible: true } current)
            {
                if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
                current.Activate();
            }
            return Task.CompletedTask;
        }
        var entry = new Entry(device);
        _sessions.Add(device.Id, entry);
        Changed?.Invoke();
        entry.Completion = Run();
        return entry.Completion;

        async Task Run()
        {
            ViewerWindow? window = null;
            bool keepFailure = false;
            var cancellation = entry.Cancellation.Token;
            try
            {
                if (await getCredential(cancellation) is not { } credential || cancellation.IsCancellationRequested) return;
                window = new ViewerWindow(null, managed: true);
                entry.Window = window;
                ConfigureWindowForVerification?.Invoke(window);
                window.ThumbnailMode = thumbnailMode;
                window.KnownWallpaperSha256 = knownWallpaperSha256;
                window.WallpaperThumbnailReceived = wallpaperThumbnail;
                window.ThumbnailFrame = thumbnailMode == ThumbnailSourceMode.Automatic ? thumbnail : null;
                window.ManualThumbnailFrame = thumbnailMode != ThumbnailSourceMode.Off ? thumbnail : null;
                window.ManagedConnected = fingerprint =>
                {
                    entry.Connected = true;
                    Connected?.Invoke(device, fingerprint);
                    credentialAccepted?.Invoke();
                    Changed?.Invoke();
                };
                window.ManagedPhaseChanged = _ => Changed?.Invoke();
                window.ManagedPreferencesChanged = (before, after) => PreferencesChanged?.Invoke(device, before, after);
                window.ManagedDisplayChanged = (fingerprint, display) => DisplayChanged?.Invoke(device, fingerprint, display);
                window.Closed += (_, _) => Remove();
                void Replace(Action next)
                {
                    window.Close();
                    next();
                }
                await window.StartComputer(device, credential, () => Replace(retry), () => Replace(edit), previewThumbnail);
                keepFailure = !cancellation.IsCancellationRequested && window.CurrentPhase == ConnectionPhase.Failed;
                if (entry.Connected && !keepFailure && !cancellation.IsCancellationRequested) notice(window.ConnectionMessage);
            }
            finally
            {
                if (!keepFailure)
                {
                    if (window?.IsVisible == true) window.Close();
                    Remove();
                }
            }
        }

        void Remove()
        {
            if (_sessions.TryGetValue(device.Id, out var current) && ReferenceEquals(current, entry))
            {
                _sessions.Remove(device.Id);
                entry.Cancellation.Dispose();
                Changed?.Invoke();
            }
        }
    }
}
