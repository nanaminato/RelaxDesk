using System.Collections.Concurrent;
using System.Diagnostics;
using Android.Views;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Mobile.Media;
using CoreRemoteInput = RelaxDesk.Core.Input.RemoteInput;

namespace RelaxDesk.Mobile;

/// <summary>
/// Manages a continuous authenticated RelaxDesk v5 remote desktop session on Android:
/// decoupled network receive -> bounded video queue -> hardware MediaCodec -> Surface,
/// plus serialized low-latency input, heartbeat RTT measurement, and independent cursor updates.
/// </summary>
internal sealed partial class RemoteDesktopSession : IDisposable
{
    readonly AndroidPipelineTelemetry telemetry = new();
    readonly AndroidPipelineDiagnostics diagnostics = new();
    readonly BandwidthCoordinator bandwidth = new();
    readonly OutgoingControlQueue controlQueue = new(256);
    readonly PressedRemoteInputs pressedInputs = new();
    readonly PointerMetadataParser pointerParser = new();
    readonly ConcurrentDictionary<long, (long Timestamp, long QueuedSequence)> pendingPings = new();
    readonly AndroidVideoRecovery videoRecovery = new();
    public bool CanSendInput => videoRecovery.CanSendInput && sessionCts is { IsCancellationRequested: false };
    readonly NetworkChangeProbe networkProbe = new();
    readonly object inputLock = new();
    readonly object surfaceLock = new();
    public Func<global::Android.Views.Display?> HdrDisplay { get; init; } = () => null;
    public bool ForceSdr { get; init; }
    volatile bool presentedHdr;
    Surface? currentSurface;

    BoundedAvcQueue? videoQueue;
    LiveVideoDecoder? decoder;
    AndroidAudioPlayer? audioPlayer;
    readonly object audioLock = new();
    string? audioPathStatus;
    CancellationTokenSource? sessionCts;
    bool audioMuted;
    long sequence;
    long activeDisplayGeneration;
    volatile AndroidDisplaySession? hostDisplay;
    public DisplaySessionInfo? ReadyDisplay => hostDisplay?.ReadyDisplay;
    public event Action? ResolutionFailed;

    public bool ChangeHostResolution(long generation, DesktopSize mode)
    {
        if (ReadyDisplay is not { Resolution: { } menu } state || state.Generation != generation ||
            Volatile.Read(ref activeDisplayGeneration) != generation || !menu.Modes.Contains(mode)) return false;
        ReleaseAllInputs();
        return controlQueue.TryWrite(menu.Change(mode, generation, Interlocked.Increment(ref sequence)));
    }
    long lastKeyFrameRequestTimestamp;
    int disposed;
    int supportsVideoPause;
    int videoPaused;
    long acknowledgedVideoPause;

    internal volatile SessionTransfers? Transfers;
    NetworkMode preferredTransport;
    QuicSendStatistics? hostVideoSend;
    public string PacketLoss => RelaxDesk.Core.Diagnostics.PacketLossDisplay.Format(Volatile.Read(ref hostVideoSend), AndroidStrings.Get);
    string sessionPathStatus = "";
    public string SessionPathStatus => Volatile.Read(ref sessionPathStatus);

    SessionPaths UpdateSessionPaths(SessionClient client)
    {
        var paths = client.ReadSessionPaths();
        Volatile.Write(ref hostVideoSend, client.HostVideoSend);
        bandwidth.SetPath(videoPaused == 0, sharedMedium: true, client.FilePath == SessionPath.Relay);
        string status = client.ReadConfirmedPaths()?.CompactActivePaths() ?? "";
        if (TransportStatus.VideoReason(paths.Video, preferredTransport, client.Network, client.VideoFallback) is { } reason)
            status = string.IsNullOrEmpty(status) ? AndroidStrings.Get(reason) : status + "\n" + AndroidStrings.Get(reason);
        Volatile.Write(ref sessionPathStatus, status);
        return paths;
    }

    public RelaxDesk.Core.Media.MediaLatency Latency { get; private set; } = new();
    public AndroidPipelineTelemetry Telemetry => telemetry;
    public bool AudioMuted { get { lock (audioLock) return audioMuted; } }
    public string? AudioPathStatus { get { lock (audioLock) return audioPathStatus; } }
    public OpusAudioDatagrams.Statistics? AudioStatistics { get { lock (audioLock) return audioPlayer?.Statistics; } }
    public void SetAudioMuted(bool muted)
    {
        lock (audioLock)
        {
            audioMuted = muted;
            if (audioPlayer is not null) audioPlayer.Muted = muted || videoPaused != 0;
        }
    }
    public (int Width, int Height) VideoSize { get; private set; }
    public bool Connected { get; private set; }
    public event Action? Established;
    public event Action<int, int>? VideoSizeChanged;
    public event Action<RemotePointerState>? PointerUpdated;
    public event Action<RemotePointerUpdate>? PointerStyleChanged;
    public event Action<string>? StatusChanged;
    public event Action? FirstFramePresented;
    public event Action? InputsReleased;
    public event Action<byte[], string>? WallpaperThumbnailReceived;
    public event Action<long, string, CancellationToken>? TextInjectionStatusReceived;
    private long _lastTextSequence;
    public long LastTextSequence => Volatile.Read(ref _lastTextSequence);
    public Func<Task>? CaptureBeforeRetry { get; set; }
    public volatile bool InputSuspended;
    int presented;
    public bool RequiresTcpRecovery { get; private set; }
    public bool HasPresentedFrame => Volatile.Read(ref presented) != 0;
    public bool NetworkChangePending => networkProbe.ChangePending;
    public void NotifyNetworkChanged() => networkProbe.Notify();
    public bool SupportsSecureAttention { get; private set; }
    public bool SupportsTextInjectionPolicy { get; private set; }
    readonly object videoSettingsLock = new();
    AndroidVideoSettings? videoSettings;
    AndroidVideoPreferences videoPreferences = new();
    public bool SupportsVideoScaling { get; private set; }
    public SystemAudioQuality AudioQuality { get; init; }
    public AndroidPictureMode PictureMode { get; init; }
    public bool NetworkRecommendations { get; init; } = true;
    public NetworkRefresh? RefreshSuggestion => videoSettings?.Recommendation;
    public void ApplyRefresh(NetworkRefresh offer) => videoSettings?.ApplyRecommendation(offer);
    public void DismissRefresh() => videoSettings?.DismissRecommendation();
    public VideoProfile VideoProfile { get; init; } = new();
    public bool RequestWallpaperThumbnail { get; init; }
    public string? KnownWallpaperSha256 { get; init; }
    public bool OriginalPicture => SignInGrant.HasValue || PictureMode == AndroidPictureMode.RgbLossless;
    long mediaBytes;
    readonly Stopwatch qualityClock = Stopwatch.StartNew();

    public string VideoSettingsStatus
    {
        get
        {
            var settings = videoSettings;
            string text = OriginalPicture ? AndroidStrings.Get("video_original_picture") : settings is null ? "…" :
                $"{settings.Current.FramesPerSecond} FPS · {settings.Current.Bitrate / 1_000_000d:0.##} Mbps" +
                (settings.Pending ? " …" : "");
            if (!OriginalPicture && HasPresentedFrame) text += presentedHdr ? " · HDR" : " · SDR";
            if (settings?.LargeFrameProtection == true && settings.Current.MaximumHeight is int height)
                text += $" · ≤{height}p";
            if (settings?.LimitDescription is { } limits) text += $" · {limits}";
            if (settings?.RuntimeFallbackDescription is { } fallback) text += $" · {fallback}";
            return text;
        }
    }

    public void ConfigureVideo(AndroidVideoPreferences preferences)
    {
        lock (videoSettingsLock)
        {
            videoPreferences = preferences.Validate();
            videoSettings?.Configure(preferences);
        }
    }

    public void AttachSurface(Surface? surface)
    {
        lock (surfaceLock)
        {
            if (ReferenceEquals(currentSurface, surface)) return;
            videoRecovery.SetSurface(surface is { IsValid: true });
            currentSurface = surface;
            decoder?.SetSurface(surface);
        }
        if (surface is not null && sessionCts is not null && videoPaused == 0)
        {
            videoQueue?.RequestRecovery();
            RequestKeyFrame();
        }
    }

    public void SetVideoPaused(bool paused)
    {
        int next = paused ? 1 : 0;
        if (Interlocked.Exchange(ref videoPaused, next) == next) return;
        lock (audioLock) if (audioPlayer is not null) audioPlayer.Muted = paused || audioMuted;
        if (Volatile.Read(ref supportsVideoPause) != 0 && sessionCts is { IsCancellationRequested: false })
        {
            long rev = Interlocked.Increment(ref sequence);
            if (controlQueue.TryWrite(VideoPauseProtocol.Change(rev, paused)) && DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Info("RelaxDesk", $"video_pause requested={paused}");
        }
        if (!paused && Connected)
        {
            videoQueue?.RequestRecovery();
            RequestKeyFrame();
        }
    }

    public bool SendInput(CoreRemoteInput input)
    {
        long gen = Volatile.Read(ref activeDisplayGeneration);
        if (gen <= 0 || InputSuspended || !CanSendInput)
            return false;

        lock (inputLock)
        {
            pressedInputs.Update(input);
        }

        long seq = Interlocked.Increment(ref sequence);
        var packet = InputProtocol.Encode(input, seq, gen);
        if (!controlQueue.TryWrite(packet)) return false;
        videoRecovery.Input();
        return true;
    }

    public void ReleaseAllInputs()
    {
        CoreRemoteInput[] toRelease;
        lock (inputLock)
        {
            if (pressedInputs.Count == 0) return;
            toRelease = pressedInputs.ReleaseAll();
        }
        long gen = Volatile.Read(ref activeDisplayGeneration);
        if (gen <= 0) return;
        foreach (var item in toRelease)
        {
            long seq = Interlocked.Increment(ref sequence);
            controlQueue.TryWrite(InputProtocol.Encode(item, seq, gen));
        }
        InputsReleased?.Invoke();
    }

    public void RequestSdrMapping()
    {
        if (videoQueue?.TryRejectHdr() != true) return;
        if (!controlQueue.TryWrite(new Packet("keyframe-v2", Sequence: Interlocked.Increment(ref sequence), HevcHdr: true)))
            sessionCts?.Cancel();
    }

    public void RequestKeyFrame()
    {
        long now = Stopwatch.GetTimestamp();
        long prev = Interlocked.Read(ref lastKeyFrameRequestTimestamp);
        if (prev != 0 && Stopwatch.GetElapsedTime(prev, now) < TimeSpan.FromMilliseconds(videoQueue?.WaitingForBootstrap == true ? 100 : 250))
            return;
        if (Interlocked.CompareExchange(ref lastKeyFrameRequestTimestamp, now, prev) != prev)
            return;

        long seq = Interlocked.Increment(ref sequence);
        if (controlQueue.TryWrite(new Packet("keyframe-v2", Sequence: seq)) && DiagnosticLogPreference.Enabled)
            global::Android.Util.Log.Info("RelaxDesk", $"keyframe_request waiting={videoQueue?.WaitingForBootstrap}");
    }

    static async Task Observe(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        sessionCts?.Cancel();
        videoQueue?.Complete();
        decoder?.Dispose();
    }
}
