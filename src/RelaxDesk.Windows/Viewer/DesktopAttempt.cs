using System.Threading.Channels;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Transfers;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Core.Transport;
using System.Diagnostics;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Audio;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Viewer;

internal sealed partial class DesktopAttempt(SessionClient client, NativeVideoSurface surface, Action<Action> post,
    Action<DisplaySessionInfo?> ready, int frameLimit = 0, bool syncClipboard = false) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private bool _disposed;
    private readonly AutoResetEvent _redraw = new(false);
    private readonly OutgoingControlQueue _send = new(256);
    private Packet? _lastQueued;
    private readonly object _order = new();
    private long _sequence;
    private readonly ViewerControlWriter _writer = new();
    private Task _probe = Task.CompletedTask;
    private readonly TaskCompletionSource<Exception> _probeFault = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool EnqueueControl(Packet packet)
    {
        lock (_order) return TryQueue(packet);
    }

    private async Task Probe(Packet offer)
    {
        try { await ViewerControlWriter.Probe(client, offer, EnqueueControl, Token); }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        catch (Exception error) { _probeFault.TrySetResult(error); }
    }

    internal NetworkChangeProbe RouteProbe { get; } = new();
    private readonly VideoStallRecovery _stall = new();
    internal int ReorderBudget(MediaFrame frame, ViewerReorder policy) =>
        policy.Budget(frame, _settings, Interlocked.Read(ref _lastSubmission), _paused, _recovery);
    internal bool BootstrapStalled()
    {
        long last = Interlocked.Read(ref _lastSubmission);
        return last != 0 && !_paused && _visible && _recovery.IsStalled(Stopwatch.GetElapsedTime(last));
    }
    private readonly PressedRemoteInputs _held = new();
    private DisplayGpuTarget[] _targets = [];
    private int _frameWidth, _frameHeight;

    internal DisplayWindowRegion[] Regions(DisplaySessionInfo state)
    {
        lock (_order)
        {
            if (!_attached || _display is not { Ready: true } display || display.Generation != state.Generation ||
                _settings is not { Ready: true } settings) return [];
            var snapshot = display.Snapshot;
            if (IsIndependentLayout(snapshot))
                return DisplayWindowLayout.CalculateIndependent(snapshot, settings.Current.MaximumHeight).Take(2).ToArray();
            return DisplayWindowLayout.Calculate(snapshot, settings.Current.MaximumHeight);
        }
    }

    internal DisplayGpuTarget CreateTarget(nint hwnd, DisplayWindowRegion region, Action closed,
        Func<bool> attached, Action presented)
    {
        lock (_order)
            return new(hwnd, region, _frameWidth, _frameHeight, false, closed)
                { Attached = attached, OnFirstPresentation = presented };
    }

    internal void SetTargets(DisplayGpuTarget[] targets)
    {
        Volatile.Write(ref _targets, targets);
        if (!_disposed && !Token.IsCancellationRequested) Redraw();
    }

    internal bool TryWindowInput(DisplayGpuTarget target, RemoteInput input, bool standaloneMove = false)
    {
        lock (_order)
        {
            if (!target.HasPresented || target.Closing || target.Attached?.Invoke() != true || _display?.Generation != target.Region.Generation)
                return false;
            bool current = false;
            foreach (var active in Volatile.Read(ref _targets))
                if (ReferenceEquals(active, target)) { current = true; break; }
            if (!current) return false;
            if (input.Kind == "move")
            {
                var (x, y) = target.Region.MapNormalizedInput(input.X, input.Y);
                input = input with { X = x, Y = y };
            }
            return TryInput(input, standaloneMove);
        }
    }

    internal ViewerMicrophone Microphone { get; } = new();
    internal Action<BitmapThumbnail>? ThumbnailReceived { get; set; }
    internal H264444Codec? Chroma { get; init; }
    internal Hevc444Codec? HevcChroma { get; init; }
    internal AutomaticQualityPreference QualityPreference { get; set; }
    internal int ClipboardFileLimit { get; init; } = RelaxDesk.Core.Clipboard.ClipboardFiles.DefaultMaximumEntries;
    internal int FileRate { get; init; }
    internal bool VerticalSync { get; init; }
    internal VideoScalingFilter ScalingFilter { get; init; }
    internal VideoCodecPreference CodecPreference { get; init; }
    internal bool BitmapDisplay { get; init; }
    internal bool SoftwareOnly { get; init; }
    internal bool AutomaticThumbnail { get; set; }
    private bool _manualThumbnail;

    internal bool RequestThumbnail()
    {
        lock (_order)
        {
            if (ThumbnailReceived is null || !InputReady || BitmapFrames == 0 ||
                client.SignInGrant.HasValue || client.SupportsLockedConsoleSas) return false;
            _manualThumbnail = true;
            Redraw();
            return true;
        }
    }

    internal Action<byte[], string>? WallpaperReceived { get; set; }
    private long _wallpaperRequest;

    internal bool CanCapture => _attached && client.SupportsMicrophone;
    internal bool CanQueryMicrophone => _attached && client.MicrophoneUnavailable is not null;
    private readonly ControlRoundTrip _roundTrip = new();
    private long _lastVideoReceived;

    internal void ToggleMicrophone(Action changed, Action register, Action unregister)
    {
        if (!_attached || Token.IsCancellationRequested) return;
        Microphone.Toggle(client, Token, packet =>
        {
            // MicrophoneControl carries its own monotonically increasing request ID.
            lock (_order) return TryQueue(packet);
        }, changed, register, unregister);
    }

    internal Verification.InputMarkerProbe? MarkerProbe { get; init; }
    internal Action<SessionClient, MediaFrame, bool, string?, VideoSettings?>? FrameForVerification { get; init; }
    internal Action<double>? PongForVerification { get; init; }
    internal Action<SessionPath>? SubmissionForVerification { get; init; }
    internal Action<int, int>? ClipboardLimitExceeded { get; init; }
    internal Action<ClipboardPasteProgress, bool>? PasteStarted { get; init; }
    internal Action? RemoteFilesAvailable { get; init; }
    internal DesktopFiles? Files { get; private set; }
    private Task? _fileRecovery;

    private async Task RecoverFiles(Packet offer, DesktopFiles files)
    {
        try
        {
            var stream = await client.ReattachFile(offer, Token).ConfigureAwait(false);
            await files.Rebind(stream).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or System.Security.Authentication.AuthenticationException or
            System.Net.Sockets.SocketException or OperationCanceledException or ObjectDisposedException or UnauthorizedAccessException)
        {
            files.RecoveryFailed();
            files.Stop();
            if (!Token.IsCancellationRequested) Metrics.Add("file_reattach_failed", 1);
        }
    }

    private readonly AccessGate _filePermissions = new();
    internal Func<IContentClipboard>? ClipboardForVerification { get; init; }
    private ClipboardContentSession? _clipboard;
    private ChannelWriter<Packet>? _clipboardOffers;
    private int _clipboardReattachments;
    internal int ClipboardReattachments => Volatile.Read(ref _clipboardReattachments);
    private Task _servePull = Task.CompletedTask;
    private volatile ILocalFileClipboard? _localFiles;
    internal ILocalFileClipboard? LocalFiles => ClipboardActive && ClipboardFormats.Granted(_permissions).Files &&
        Files?.Enabled == true ? _localFiles : null;
    internal bool ClipboardActive => _clipboard is { Completion.IsCompleted: false } && ClipboardFormats.Granted(_permissions).Any;
    internal string TransportName => _attached ? client.Video.TransportName : "";
    internal string Paths
    {
        get
        {
            if (!_attached) return "";
            if (client.Transport is GuestDirectTransport)
                return Strings.Get("Desktop.Guest") + " · " + Strings.Get("Desktop.Video") + ", " +
                    Strings.Get("Desktop.Control") + (Files is null ? "" : ", " + Strings.Get("Desktop.Files"));
            var paths = client.ReadSessionPaths();
            return $"{Strings.Get("Desktop.Video")} {paths.Video} · {Strings.Get("Desktop.Control")} {paths.Control} · " +
                $"{Strings.Get("Desktop.Files")} {client.FilePath}";
        }
    }
    private volatile AudioStreamSession? _audio;
    internal AudioStreamSession? Playback => _audio is { Completion.IsCompleted: false } sound ? sound : null;
    private readonly AudioPlaybackClock _playbackClock = new();
    private readonly object _audioLock = new();
    private Task _audioRecovery = Task.CompletedTask;
    internal Func<IAudioEndpoint>? AudioSinkForVerification { get; init; }

    private void StartAudio(Stream stream)
    {
        lock (_audioLock)
        {
            if (Token.IsCancellationRequested || !_permissions.Allows(SessionCapabilities.SystemAudio))
            {
                stream.Dispose();
                return;
            }
            _audio = new AudioStreamSession(stream, false, AudioSinkForVerification ?? (() => new WindowsAudio(false)
            {
                PlaybackQueueMeasured = ms => Metrics.Add("audio_output_queue", ms)
            }), Token, synchronizeVideo: true, opusBitrate: client.SystemAudioOpusBitrate, datagrams: client.AudioDatagrams,
                estimatedSkewMeasured: ms => Metrics.Add("audio_video_submit_skew", ms), playbackClock: _playbackClock) { PlaybackMeasured = client.Latency.Audio };
            _audio.SetVolume(_volume, _audioMuted);
        }
    }

    private async Task RecoverAudio(Packet offer)
    {
        Stream? replacement = null;
        try
        {
            replacement = await client.ReattachAudio(offer, Token).ConfigureAwait(false);
            if (replacement is null) return;
            AudioStreamSession? previous;
            lock (_audioLock)
            {
                previous = _audio;
                _audio = null;
            }
            if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
            StartAudio(replacement);
            replacement = null;
        }
        catch (Exception error) when (error is IOException or System.Security.Authentication.AuthenticationException or
            System.Net.Sockets.SocketException or OperationCanceledException or ObjectDisposedException)
        {
            if (!Token.IsCancellationRequested) Metrics.Add("audio_reattach_failed", 1);
        }
        finally { replacement?.Dispose(); }
    }

    private readonly AccessGate _permissions = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _stopping;
    private double _volume = 1;
    private bool _audioMuted;
    private ViewportOptions _viewport = new();
    private ViewportOptions? _drawnViewport;

    internal Action<int, int>? VideoSizeChanged { get; init; }

    internal void SetViewport(ViewportOptions viewport)
    {
        if (!viewport.Valid) throw new ArgumentOutOfRangeException(nameof(viewport));
        Release();
        Volatile.Write(ref _viewport, viewport);
        surface.SetViewport(viewport);
    }

    internal VideoSettings? CurrentQuality => _settings?.Current;
    internal bool QualityReady => _settings?.Ready == true;
    internal bool QualityPending => _settings?.Pending == true;
    internal VideoPolicyLimits QualityLimits => _settings?.Limits ?? VideoPolicyLimits.None;
    internal int? CurrentBitrate => _settings?.Current.Bitrate;
    internal VideoSettings? AutomaticCeiling { get; set; }
    internal int? CurrentMaximumHeight => _settings?.Current.MaximumHeight;
    internal bool AllowResolutionReduction { get; set; }
    private VideoSettings? _qualityGoal;
    private MediaCodec? _presentedCodec;
    private int? _adaptiveHeight;
    private VideoQualityRecovery _lossProtection = new();
    private AutomaticVideoQuality? _automatic;
    private RelayVideoBudget? _relayBudget;
    private long _skipped;
    internal Diagnostics.PresentedVideoPath VideoPath { get; } = new();
    internal bool RequestedH264444 { get; init; }
    private int _keyframeRequests;
    internal int KeyframeRequests => Volatile.Read(ref _keyframeRequests);
    internal (int Width, int Height) PresentationSize => NativeVideoSurface.ClientSize(surface.Handle);
    private long _droppedMoves;
    private int _renderers;
    internal long DroppedMoves => Interlocked.Read(ref _droppedMoves);
    internal int ControlDepth => _send.Depth;
    internal long CoalescedMoves => _send.CoalescedMoves;
    internal int RendererCount => Volatile.Read(ref _renderers);
    internal int FrameWidth => Volatile.Read(ref _frameWidth);
    internal int FrameHeight => Volatile.Read(ref _frameHeight);
    internal PipelineSnapshot ReadStatistics() => Metrics.Snapshot(Interlocked.Read(ref _skipped), 0);

    private static int? LowerLimit(int? first, int? second) =>
        first is null ? second : second is null ? first : Math.Min(first.Value, second.Value);

    private void ApplyAdaptiveTarget(ViewerVideoSettings settings, VideoSettings? target)
    {
        if (target is null || !settings.Ready) return;
        var desired = settings.ApplyKnownHostLimits(target with
        {
            MaximumHeight = LowerLimit(_qualityGoal?.MaximumHeight, target.MaximumHeight)
        });
        ChangeQuality(settings, desired.FramesPerSecond, desired.Bitrate, desired.MaximumHeight);
    }

    internal void LargeFrameLost()
    {
        lock (_order)
        {
            if (!AllowResolutionReduction || !client.SupportsVideoScaling || !MediaProtocol.IsStandardVideo(_presentedCodec) ||
                !_attached || _paused || !_visible ||
                _stopping || _settings is not { } settings || _qualityGoal is null) return;
            _lossProtection.ObservePath(client.VideoTransportRevision);
            ApplyAdaptiveTarget(settings, _lossProtection.OnLargeFrameLoss(settings, Metrics.ReadCounters().ElapsedSeconds));
        }
    }

    internal int? RecommendationGop { get; init; }
    private readonly NetworkRefreshAdvisor _refreshAdvisor = new();

    private bool CanRecommend => RecommendationGop.HasValue && !_paused && _visible && !_stopping &&
        _attached && MediaProtocol.IsStandardVideo(_presentedCodec);

    internal NetworkRefresh? RefreshOffer
    {
        get
        {
            lock (_order)
                return CanRecommend && _settings is { Ready: true } ? _refreshAdvisor.Offer : null;
        }
    }

    internal void ObserveRefresh(ConnectionQualitySample sample)
    {
        lock (_order)
            if (CanRecommend && _settings is { } settings)
                _refreshAdvisor.Observe(sample, settings.Current.GopSeconds(RecommendationGop.GetValueOrDefault()));
    }

    internal bool ResolveRefresh(NetworkRefresh expected, bool apply)
    {
        lock (_order)
        {
            if (RefreshOffer != expected || _settings is not { } settings) return false;
            var current = settings.Current;
            if (apply) ChangeQuality(settings, current.FramesPerSecond, current.Bitrate, current.MaximumHeight, expected);
            _refreshAdvisor.Dismiss();
            return true;
        }
    }

    private void ObserveLink(double rtt)
    {
        var counters = Metrics.ReadCounters();
        var network = client.ReadVideoNetworkStatistics();
        int cpuLimitedHeight = VideoPath.Read()?.Status is { SoftwarePacingLimited: true }
            ? CurrentMaximumHeight ?? (FrameHeight > 0 ? FrameHeight : 0) : 0;
        var sample = new ConnectionQualitySample(counters.ElapsedSeconds, rtt, Received, counters.ApplicationBytes,
            Interlocked.Read(ref _skipped), client.VideoTransportRevision, client.HostVideoQueue, network?.HostSend,
            UsesDatagramVideo: network is not null, Relay: client.ReadSessionPaths().Video is SessionPath.Relay or SessionPath.RelayQuic,
            CpuLimitedHeight: cpuLimitedHeight);
        Files?.ObserveLink(rtt, sample.ViewerDrops + (sample.HostQueue?.Dropped ?? 0));
        lock (_order)
        {
            if (_paused || !_visible || _stopping || _settings is not { } settings || _qualityGoal is null) return;
            ObserveRefresh(sample);
            _lossProtection.ObservePath(sample.TransportRevision);
            var current = settings.Current;
            var cap = settings.ApplyKnownHostLimits(_qualityGoal with { Generation = current.Generation });
            if (!MediaProtocol.IsStandardVideo(_presentedCodec)) return;
            if (sample.Relay && client.SupportsVideoScaling)
            {
                if (!settings.Ready) return;
                var budget = _relayBudget ??= new(startup: false);
                var targetRelay = budget.RestoreQuality(current, cap) ??
                    budget.Observe(sample, current, cap, _automatic is not null && AllowResolutionReduction);
                ApplyAdaptiveTarget(settings, targetRelay);
                return;
            }
            if (_relayBudget is not null && settings.Ready)
            {
                _relayBudget = null;
                _adaptiveHeight = null;
                _lossProtection = new();
                ApplyAdaptiveTarget(settings, cap);
                return;
            }
            if (_lossProtection.Active && !sample.Relay)
            {
                var goal = cap with { MaximumHeight = LowerLimit(cap.MaximumHeight, _adaptiveHeight) };
                var recovery = _lossProtection.Observe(settings, sample) ?? _lossProtection.Pump(settings, sample.Seconds, goal);
                ApplyAdaptiveTarget(settings, recovery);
                if (!_lossProtection.Active && _automatic is not null) _automatic = new(QualityPreference);
                return;
            }
            if (_automatic is null || !settings.Ready) return;
            var target = _automatic.Observe(sample, current with { MaximumHeight = _adaptiveHeight },
                cap.FramesPerSecond, cap.Bitrate, AllowResolutionReduction && client.SupportsVideoScaling);
            if (target is not null) _adaptiveHeight = target.MaximumHeight;
            ApplyAdaptiveTarget(settings, target);
        }
    }

    internal bool RequestWindowHeight(int? height)
    {
        lock (_order)
        {
            if (_stopping || !client.SupportsVideoScaling || _settings is not { Ready: true } settings) return false;
            var current = settings.Current;
            _qualityGoal = (_qualityGoal ?? current) with { MaximumHeight = height };
            height = LowerLimit(height, _adaptiveHeight);
            if (_lossProtection.Active) height = LowerLimit(height, current.MaximumHeight);
            var target = settings.ApplyKnownHostLimits(current with { MaximumHeight = height });
            ChangeQuality(settings, current.FramesPerSecond, current.Bitrate, target.MaximumHeight);
            return true;
        }
    }

    internal bool RequestQuality(int fps, int bitrate, bool automatic = false) =>
        RequestQuality(automatic ? AutomaticCeiling : new(fps, bitrate, 1, CurrentMaximumHeight), automatic);

    internal bool RequestQuality(VideoSettings? desired, bool automatic, bool? allowReduction = null,
        AutomaticQualityPreference? preference = null)
    {
        lock (_order)
        {
            if (_stopping || _settings is not { Ready: true } settings) return false;
            if (desired is null || desired.MaximumHeight is not null && !client.SupportsVideoScaling) return false;
            if (allowReduction.HasValue) AllowResolutionReduction = allowReduction.Value;
            if (preference.HasValue) QualityPreference = preference.Value;
            _lossProtection = new();
            _adaptiveHeight = null;
            _qualityGoal = desired;
            if (automatic) AutomaticCeiling = desired;
            _automatic = automatic ? new(QualityPreference) : null;
            _relayBudget = null;
            var target = settings.ApplyKnownHostLimits(desired with { Generation = settings.Current.Generation });
            ChangeQuality(settings, target.FramesPerSecond, target.Bitrate, target.MaximumHeight);
            return true;
        }
    }

    private void ChangeQuality(ViewerVideoSettings settings, int fps, int bitrate, int? height, NetworkRefresh? refresh = null)
    {
        if (settings.Current.FramesPerSecond == fps && settings.Current.Bitrate == bitrate && settings.Current.MaximumHeight == height &&
            (refresh is null || settings.Current.Refresh == refresh)) return;
        Release();
        var request = settings.Request(fps, bitrate, height, refresh);
        Queue(sequence =>
        {
            settings.BindRequestSequence(sequence);
            return new(VideoSettingsProtocol.RequestKind, sequence,
                VideoVersion: VideoSettingsProtocol.Version, VideoSettings: request);
        });
    }

    internal void SetVolume(double volume, bool muted)
    {
        lock (_audioLock)
        {
            _volume = Math.Clamp(volume, 0, 1);
            _audioMuted = muted;
            _audio?.SetVolume(_volume, _audioMuted);
        }
    }
    private DisplayViewerSession? _display;
    private ViewerVideoSettings? _settings;
    private volatile bool _visible = true;
    private volatile bool _attached;
    private readonly KeyFrameRecovery _recovery = new();
    internal int Received { get; private set; }
    internal long ReadbackBytes { get; private set; }
    internal long Busy { get; private set; }
    private long _lastSubmission;
    private volatile bool _paused;
    private long _resumeAt;

    // A retained frame from before a desktop transition cannot unlock input.
    internal void SetDesktopPaused(bool paused)
    {
        lock (_order)
        {
            if (_paused == paused || !_attached || _stopping) return;
            if (paused) Release();
            else Interlocked.Exchange(ref _resumeAt, Stopwatch.GetTimestamp());
            Volatile.Write(ref _drawnViewport, null);
            _manualThumbnail = false;
            _paused = paused;
            if (!paused) RequestKeyFrame();
        }
    }

    internal int BitmapFrames { get; private set; }
    internal int Submitted { get; private set; }
    internal PipelineMetrics Metrics { get; } = new();
    internal CancellationToken Token => _stop.Token;
    internal void Redraw() => _redraw.Set();
    private long _pauseRevision;
    private long _pauseAcknowledged;
    internal Action<Packet>? PauseAcknowledgedForVerification { get; init; }

    internal void SetDisplayPaused(DisplayWindowRegion region, bool paused)
    {
        lock (_order)
        {
            if (!client.SupportsVideoPause || !_attached || _stopping ||
                _display?.Generation != region.Generation) return;
            Queue(_ => VideoPauseProtocol.Change(++_pauseRevision, paused, region.DisplayId, region.Generation));
        }
    }

    private void SyncVideoPause()
    {
        if (!client.SupportsVideoPause || !_attached || _stopping) return;
        _playbackClock.SetVideoPaused(!_visible);
        if (!_visible) Interlocked.Exchange(ref _lastSubmission, 0);
        else Interlocked.Exchange(ref _resumeAt, Stopwatch.GetTimestamp());
        Queue(_ => VideoPauseProtocol.Change(++_pauseRevision, !_visible));
    }

    internal void SetVisible(bool visible)
    {
        lock (_order)
        {
            if (_visible == visible) return;
            if (!visible)
            {
                Release();
                Volatile.Write(ref _drawnViewport, null);
            }
            _manualThumbnail = false;
            _visible = visible;
            SyncVideoPause();
        }
        Redraw();
    }

    // Under _order. Adjacent moves may coalesce. The newest packet remains
    // a reliable drain marker even when earlier pointer samples were replaced.
    private bool TryQueue(Packet packet)
    {
        if (_stopping || _stop.IsCancellationRequested || !_send.TryWrite(packet)) return false;
        if (packet.Kind == "keyframe-v2") Interlocked.Increment(ref _keyframeRequests);
        _lastQueued = packet;
        return true;
    }

    private void Queue(Func<long, Packet> create)
    {
        lock (_order)
            if (!_stopping && !_stop.IsCancellationRequested && !TryQueue(create(++_sequence))) _stop.Cancel();
    }

    internal Action? PreparePointerModifiers(bool keepHeld, Func<RemoteInput, bool>? target = null,
        Func<int, bool>? localDown = null)
    {
        void Send(RemoteInput input)
        {
            if (target is null) Input(input);
            else if (!target(input) && input.Up) Release();
        }
        lock (_order)
            return RemoteKeyboardKeys.SynchronizePointerModifiers(keepHeld, localDown ?? RemoteKeyboardKeys.IsDown, _held, Send);
    }

    internal volatile bool CaptureReconnectFrame;
    internal sealed record Still(int Width, int Height, byte[] Pixels);
    internal Still? ReconnectFrame { get; private set; }
    internal volatile bool InputBlockedForReconnect;
    internal static Still? SnapshotGpu(D3D11Renderer renderer, GpuVideoFrame surface, nint hwnd)
    {
        var (width, height) = NativeVideoSurface.ClientSize(hwnd);
        return renderer.Snapshot(surface, width, height) is { } pixels ? new(width, height, pixels) : null;
    }
    internal bool InputReady => !InputBlockedForReconnect && _attached && !_paused && _visible && !_stop.IsCancellationRequested &&
        ReferenceEquals(Volatile.Read(ref _drawnViewport), Volatile.Read(ref _viewport)) &&
        !_stopping && _permissions.InputAuthorized && _display is { Ready: true } && _settings is { Ready: true };

    internal void Move(int x, int y) => TryInput(new("move", X: x, Y: y), standaloneMove: true);

    internal void Input(RemoteInput input) => TryInput(input);

    internal bool TryInput(RemoteInput input, bool standaloneMove = false) =>
        QueueInput(input, standaloneMove, null);

    private bool QueueInput(RemoteInput input, bool standaloneMove, string? displayId)
    {
        if (!_attached || _paused || !_visible || _stop.IsCancellationRequested) return false;
        lock (_order)
        {
            if (!InputReady || input.Kind == "sas" && !client.SupportsLockedConsoleSas) return false;
            if (!TryQueue(InputProtocol.Encode(input, ++_sequence, _display!.Generation, displayId)))
            {
                if (!standaloneMove || input.Kind != "move") _stop.Cancel();
                else Interlocked.Increment(ref _droppedMoves);
                return false;
            }
            _held.Update(input);
            return true;
        }
    }

    internal bool TextModes => client.SupportsTextInjectionPolicy;
    internal Action<long, string>? TextStatus { get; init; }

    internal long SendText(string text, string mode)
    {
        lock (_order)
        {
            if (!InputProtocol.TextValid(text) || !TextInjectionProtocol.IsValidMode(mode)) return 0;
            return TryInput(new("text", Text: text, TextMode: TextModes ? mode : null)) ? _sequence : 0;
        }
    }

    internal bool CanWriteClipboardText => InputReady && _clipboard?.CanWriteText == true;

    internal async Task<ClipboardWriteResult> WriteClipboardText(string text)
    {
        if (!CanWriteClipboardText || _clipboard is not { } clipboard) return ClipboardWriteResult.Rejected;
        var result = await clipboard.WriteTextAsync(text);
        return _attached && !_stopping && ReferenceEquals(_clipboard, clipboard) ? result : ClipboardWriteResult.Unknown;
    }

    internal bool CanSendSecureAttention => client.SupportsLockedConsoleSas && InputReady;

    internal bool SendSecureAttention()
    {
        lock (_order)
        {
            if (!CanSendSecureAttention) return false;
            Release();
            return TryInput(new("sas"));
        }
    }

    internal bool SendShortcut(RemoteShortcut shortcut)
    {
        lock (_order)
        {
            Release();
            foreach (var key in RemoteShortcuts.Create(shortcut))
                if (!TryInput(new("key", VirtualKey: key.Code, Up: key.Up)))
                {
                    Release();
                    return false;
                }
            return true;
        }
    }

    internal void Release()
    {
        lock (_order)
        {
            if (_held.Count == 0 || _display is null) return;
            _held.ReleaseAll();
            Queue(sequence => InputProtocol.Encode(new("release"), sequence, _display.Generation));
        }
    }

    internal void ReleaseButtons()
    {
        lock (_order)
            foreach (var button in _held.ReleaseButtons()) Input(button);
    }

    internal async Task Disconnect()
    {
        lock (_order)
        {
            if (_stopping) return;
            Release();
            _stopping = true;
            if (_lastQueued is null) _drained.TrySetResult();
        }
        if (_attached) await Task.WhenAny(_drained.Task, Task.Delay(250));
        if (!_disposed && !_stop.IsCancellationRequested) _stop.Cancel();
    }
    internal void Stop() => _stop.Cancel();
    private long? _resolutionGeneration;
    internal Action? ResolutionFailed { get; init; }

    internal bool ChangeResolution(long generation, DesktopSize mode)
    {
        lock (_order)
        {
            if (!InputReady || _resolutionGeneration.HasValue || _display?.Snapshot is not { Resolution: { } menu } state ||
                state.Generation != generation || !menu.Modes.Contains(mode)) return false;
            Release();
            _resolutionGeneration = generation;
            Queue(sequence => menu.Change(mode, generation, sequence));
            return !_stop.IsCancellationRequested;
        }
    }

    internal bool IsPresented(long generation)
    {
        lock (_order)
            return !_stopping && !_stop.IsCancellationRequested && _display is { Ready: true } display &&
                display.Generation == generation;
    }

    internal bool Select(string id, long generation)
    {
        lock (_order)
        {
            if (_stopping || _stop.IsCancellationRequested || _resolutionGeneration.HasValue ||
                _display is not { CanSelect: true } display ||
                display.Generation != generation || display.Snapshot.Selected == id ||
                !display.Snapshot.Allowed.Contains(id)) return false;
            Release();
            display.Begin(id);
            Queue(sequence => new("display-select-v2", sequence, DisplayId: id, DisplayGeneration: generation));
            return !_stop.IsCancellationRequested;
        }
    }

    internal string FailureStage { get; private set; } = "session-setup";
    private string _mediaFailureStage = "media-read";

    internal async Task Run()
    {
        Token.ThrowIfCancellationRequested();
        if (client.InputVersion != InputProtocol.Version || client.DisplayState is null || client.VideoSettings is null)
            throw new InvalidDataException("Unsupported desktop negotiation");
        _display = new(client.DisplayState, client.DisplayVersion == DisplayProtocol.TopologyVersion);
        _qualityGoal = AutomaticCeiling ?? client.RequestedInitialVideoSettings ?? client.VideoSettings;
        _relayBudget = client.RelayBootstrap && client.SupportsVideoScaling ? new() : null;
        _automatic = AutomaticCeiling is null ? null : new(QualityPreference);
        _settings = new(client.VideoSettings, initialLimits: client.VideoLimits, allowScaling: client.SupportsVideoScaling);
        AddCursorTarget(surface);
        surface.SetViewport(_viewport);
        var hwnd = surface.Handle;
        long generation = surface.Generation;
        if (hwnd == 0) throw new InvalidOperationException("Missing video target");
        _permissions.Approve(client.Features, client.InputVersion, client.DisplayVersion, client.VideoVersion);
        if (_permissions.Allows(SessionCapabilities.SystemAudio) && client.AudioData is { } stream)
            StartAudio(stream);
        _filePermissions.Approve(client.Features);
        if (frameLimit == 0 && ClipboardFormats.Granted(_filePermissions).Files && client.Data is { } files)
            Files = new DesktopFiles(files, Token, () => ClipboardFormats.Granted(_filePermissions).Files, _settings.Current.Bitrate,
                client.SupportsFileRecovery && client.SupportsFileResume, FileRate, ClipboardFileLimit);
        if (syncClipboard && ClipboardFormats.Granted(_permissions).Any && client.ClipboardData is { } data)
        {
            ClipboardFilePull? pull = null;
            ClipboardFileSources? sources = null;
            if (client.RequestClipboardPull && client.ClipboardPullData is not null &&
                Files is { } transfers && ClipboardFormats.Granted(_permissions).Files)
            {
                sources = new ClipboardFileSources(() => ClipboardFileLimit);
                pull = transfers.CreatePull(_permissions, _ => Metrics.Add("clipboard_pull_diagnostic", 1),
                    pasteStarted: paste => post(() => PasteStarted?.Invoke(paste, false)));
            }
            IContentClipboard CreateClipboard()
            {
                var clipboard = ClipboardForVerification?.Invoke() ?? new WindowsTextClipboard(
                    fileSources: sources, remoteFilePull: pull, maxClipboardFiles: () => ClipboardFileLimit,
                    clipboardFileLimitExceeded: (count, limit) => post(() => ClipboardLimitExceeded?.Invoke(count, limit)),
                    remoteFilesReceived: (_, _) =>
                    {
                        if (RemoteFilesAvailable is { } notify && Files?.Enabled == true) post(notify);
                    });
                _localFiles = clipboard as ILocalFileClipboard;
                return clipboard;
            }
            // The control loop must not wait for clipboard I/O. A newer ticket supersedes the previous one.
            var offers = Channel.CreateBounded<Packet>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true
            });
            if (client.SupportsClipboardRecovery) _clipboardOffers = offers.Writer;
            async Task<Stream?> Reattach(CancellationToken token)
            {
                var offer = await offers.Reader.ReadAsync(token);
                if (!ClipboardFormats.Granted(_permissions).Any) return null;
                var replacement = await client.ReattachClipboard(offer, token);
                Interlocked.Increment(ref _clipboardReattachments);
                Metrics.Add("clipboard_reattached", 1);
                return replacement;
            }
            _clipboard = new ClipboardContentSession(data, CreateClipboard, _permissions, Token,
                reattach: client.SupportsClipboardRecovery ? Reattach : null,
                delayedImages: client.SupportsClipboardImagePull,
                pollMilliseconds: pull is null ? 250 : 20,
                textWrites: client.SupportsClipboardTextWrite ? ClipboardWriteRole.Viewer : ClipboardWriteRole.Disabled);
            if (sources is not null && client.ClipboardPullData is { } reverse)
                _servePull = DesktopFiles.ServePull(reverse, sources, _permissions, Token, _clipboard.Completion,
                    paste => post(() => PasteStarted?.Invoke(paste, true)));
        }
        Microphone.Status = client.SupportsMicrophone ? "Microphone.Off" :
            ViewerMicrophone.StatusResource(client.MicrophoneUnavailable);
        if (client.SupportsWallpaperThumbnail && WallpaperReceived is not null &&
            client.SignInGrant is null && !client.SupportsLockedConsoleSas)
            Queue(sequence => WallpaperThumbnailProtocol.Request(_wallpaperRequest = sequence));
        using var networkEvents = frameLimit == 0 ? new ViewerNetworkSubscription(RouteProbe) : null;
        lock (_order)
        {
            _attached = true;
            if (!_visible) SyncVideoPause();
        }
        Task[] tasks = [
            Task.Run(Write),
            Task.Run(Read),
            Task.Run(Heartbeat),
            Task.Factory.StartNew(() => Receive(hwnd, generation), Token, TaskCreationOptions.LongRunning, TaskScheduler.Default)
        ];
        try
        {
            Task terminal = await Task.WhenAny(tasks.Append(_probeFault.Task));
            FailureStage = terminal == tasks[3] ? _mediaFailureStage
                : terminal == tasks[1] || terminal == _probeFault.Task ? "control-read" : "control-write";
            if (terminal != tasks[1])
            {
                var error = terminal == _probeFault.Task ? await _probeFault.Task : terminal.Exception?.GetBaseException();
                if (error is not null)
                    await PreferTerminalNotice(tasks[1], error, terminal == tasks[3], Received, Token);
            }
            await terminal;
        }
        finally
        {
            _attached = false;
            _stop.Cancel();
            try { await Task.WhenAll(tasks); }
            catch (Exception) when (tasks.All(t => t.IsCompleted)) { /* first terminal task above owns the result */ }
            await _probe;
            await _audioRecovery;
            if (_fileRecovery is not null) await _fileRecovery;
            await Microphone.End();
            await _servePull;
            if (Files is not null) await Files.DisposeAsync();
            if (_audio is not null) await _audio.DisposeAsync();
            if (_clipboard is not null) await _clipboard.DisposeAsync();
        }
    }

    private Task Write() => _writer.Run(client, _send, Metrics, Token, sent: packet =>
    {
        lock (_order)
        {
            if (!ReferenceEquals(packet, _lastQueued)) return;
            _lastQueued = null;
            if (_stopping) _drained.TrySetResult();
        }
    });

    // A probe, media stream or writer may fail just before the Host's
    // authenticated takeover notice. Never turn that notice into a retry.
    internal static async Task PreferTerminalNotice(Task control, Exception error, bool media, long received,
        CancellationToken token)
    {
        var failure = new SessionFailure("viewer", media ? "media-read" : "control-write", received, error);
        await ConnectionRecovery.AwaitTerminalNotice(control, failure, token).ConfigureAwait(false);
        if (control.Exception?.GetBaseException() is RemoteSessionEndedException) await control.ConfigureAwait(false);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }

    private readonly HashSet<NativeVideoSurface> _cursorTargets = [];
    private RemoteCursorMode _cursorMode;
    private CaptureMetadata? _cursorShape;
    internal Action<RemoteCursorMode>? CursorForVerification { get; init; }

    internal void AddCursorTarget(NativeVideoSurface target)
    {
        if (!client.SupportsPointerSync) return;
        _cursorTargets.Add(target);
        ApplyCursor(target);
    }

    internal void RemoveCursorTarget(NativeVideoSurface target)
    {
        if (_cursorTargets.Remove(target)) target.ClearDesktopCursor();
    }

    private void ApplyCursor(NativeVideoSurface target)
    {
        var state = _display!.Snapshot;
        var screen = state.Displays.FirstOrDefault(item => item.Id == state.Selected)
            ?? state.Displays.FirstOrDefault(item => item.Primary) ?? state.Displays.FirstOrDefault();
        target.ApplyDesktopCursor(_cursorMode, _cursorShape, screen?.DpiX > 0 ? screen.DpiX : 96,
            screen?.DpiY > 0 ? screen.DpiY : 96);
    }

    private void ReceiveCursor(Packet packet)
    {
        bool display = client.DisplayVersion != 0;
        if (!client.SupportsPointerSync || !PointerProtocol.ValidPacket(packet, display))
            throw new InvalidDataException("Unnegotiated or invalid pointer update");
        var update = packet.Pointer!;
        CaptureMetadata? shape = null;
        if (update.Mode == RemoteCursorMode.Shape)
        {
            try
            {
                var raw = PointerProtocol.ExpandShape(update, display);
                shape = new(0, 0, [], [], 0, 0, true, update.PointerType, (uint)update.Width, (uint)update.Height,
                    (uint)update.Pitch, update.HotspotX, update.HotspotY, raw);
            }
            catch (InvalidDataException) { update = new(RemoteCursorMode.Default, DisplayGeneration: update.DisplayGeneration); }
        }
        post(() =>
        {
            if (!_attached || _disposed || Token.IsCancellationRequested ||
                update.DisplayGeneration != 0 && update.DisplayGeneration != _display!.Generation) return;
            _cursorMode = _paused || _display!.Snapshot.Unavailable ? RemoteCursorMode.Default : update.Mode;
            _cursorShape = _cursorMode == RemoteCursorMode.Shape ? shape : null;
            foreach (var target in _cursorTargets) ApplyCursor(target);
            CursorForVerification?.Invoke(surface.ActiveCursorModeForTest);
        });
    }

    private async Task Read()
    {
        while (!Token.IsCancellationRequested)
        {
            var packet = await client.ReadControl(Token);
            if (ConnectionRecovery.IsExplicitEnd(packet)) throw new RemoteSessionEndedException(packet.EndReason);
            if (VideoSettingsProtocol.IsState(packet.Kind))
            {
                if (_settings!.Receive(packet)) RequestKeyFrame();
                Files?.SetBitrate(_settings.Current.Bitrate);
                continue;
            }
            switch (packet.Kind)
            {
                case VideoPauseProtocol.Acknowledgement when client.SupportsVideoPause:
                    if (!VideoPauseProtocol.ValidResponse(packet) || packet.Sequence <= _pauseAcknowledged ||
                        packet.Sequence > Volatile.Read(ref _pauseRevision))
                        throw new InvalidDataException("Invalid video pause acknowledgement");
                    _pauseAcknowledged = packet.Sequence;
                    PauseAcknowledgedForVerification?.Invoke(packet);
                    break;
                case DisplayVideoChannel.OfferKind:
                case DisplayVideoChannel.UnavailableKind:
                    lock (_order)
                        if (_displayOffers.TryGetValue(packet.Sequence, out var pending)) pending.TrySetResult(packet);
                    break;
                case VideoEncoderStatusProtocol.Kind:
                    if (!VideoEncoderStatusProtocol.Valid(packet))
                        throw new InvalidDataException("Invalid video encoder status");
                    VideoPath.Receive(packet.Sequence, packet.EncoderStatus!.Value);
                    break;
                case ClipboardRecoveryProtocol.OfferKind:
                    if (!client.AcceptClipboardRecoveryOffer(packet))
                        throw new InvalidDataException("Unexpected clipboard recovery offer");
                    if (ClipboardActive) _clipboardOffers?.TryWrite(packet);
                    break;
                case FileRecoveryProtocol.OfferKind:
                    if (!client.SupportsFileRecovery || !FileRecoveryProtocol.IsOffer(packet) || _fileRecovery is not null)
                        throw new InvalidDataException("Unexpected file recovery offer");
                    if (Files is { } files && ClipboardFormats.Granted(_filePermissions).Files)
                        _fileRecovery = RecoverFiles(packet, files);
                    break;
                case AudioRecoveryProtocol.OfferKind:
                    if (client.SupportsAudioRecovery && _audioRecovery.IsCompleted &&
                        AudioRecoveryProtocol.IsOffer(packet, 0) && _permissions.Allows(SessionCapabilities.SystemAudio))
                        _audioRecovery = RecoverAudio(packet);
                    break;
                case "component-unavailable-v5" when packet.Features is [var feature] && client.Features.Contains(feature):
                    _permissions.RevokeFeature(feature);
                    _filePermissions.RevokeFeature(feature);
                    if (!ClipboardFormats.Granted(_filePermissions).Files) Files?.Stop();
                    if (feature == SessionCapabilities.SystemAudio) lock (_audioLock) _audio?.Stop();
                    if (SessionCapabilities.IsClipboard(feature))
                    {
                        SessionCapabilities.RevokeClipboard(_permissions);
                        _clipboard?.Stop();
                    }
                    break;
                case "component-unavailable-v5":
                    throw new InvalidDataException("Invalid component notice");
                case WallpaperThumbnailProtocol.ResponseKind:
                    if (_wallpaperRequest <= 0 || packet.Sequence != _wallpaperRequest ||
                        !WallpaperThumbnailProtocol.ValidResponse(packet))
                        throw new InvalidDataException("Unexpected wallpaper thumbnail response");
                    _wallpaperRequest = 0;
                    if (packet.Data is { } jpeg && packet.Text is { } digest) WallpaperReceived?.Invoke(jpeg, digest);
                    break;
                case MicrophoneControl.Offer or MicrophoneControl.Status:
                    if (Microphone.Accepts(packet, client))
                        post(() => { if (_attached) Microphone.HandleReply(packet); });
                    break;
                case QuicRecoveryProtocol.OfferKind or QuicRecoveryProtocol.IceOfferKind or QuicRecoveryProtocol.RelayOfferKind:
                    if (!client.SupportsQuicRecovery || !_probe.IsCompletedSuccessfully || _probeFault.Task.IsCompleted)
                        throw new InvalidDataException("Unexpected QUIC recovery offer");
                    _probe = Task.Run(() => Probe(packet));
                    break;
                case TcpVideoRebindProtocol.Offer:
                    await client.RebindVideo(packet, Token);
                    break;
                case PointerProtocol.UpdateKind:
                    ReceiveCursor(packet);
                    break;
                case "pong-v2":
                    if (ViewerHeartbeat.Receive(client, packet, _stall, Interlocked.Read(ref _lastVideoReceived),
                        _roundTrip, Metrics, out bool validPong) is { } rtt)
                    {
                        if (validPong)
                        {
                            RouteProbe.Acknowledge(packet.Sequence);
                            PongForVerification?.Invoke(rtt);
                        }
                        ObserveLink(rtt);
                        if (client.SupportsMicrophone) post(() => { if (_attached) Microphone.ObserveQuality(rtt); });
                    }
                    break;
                case TextInjectionProtocol.StatusKind when TextModes:
                    if (!TextInjectionProtocol.ValidStatusPacket(packet, client.SupportsTextInjectionResults))
                        throw new InvalidDataException("Invalid text injection status");
                    post(() => { if (_attached && !_stopping) TextStatus?.Invoke(packet.Sequence, packet.Text!); });
                    break;
                case HostResolutionMenu.Failed:
                    if (packet.DisplayGeneration <= 0 || packet != new Packet(packet.Kind, DisplayGeneration: packet.DisplayGeneration))
                        throw new InvalidDataException("Malformed host resolution result");
                    post(() =>
                    {
                        lock (_order)
                        {
                            if (!_attached || _stopping || _resolutionGeneration != packet.DisplayGeneration) return;
                            _resolutionGeneration = null;
                        }
                        ResolutionFailed?.Invoke();
                    });
                    break;
                case "display-state-v2" or "display-topology-v2":
                    if (packet.DisplayState is not { } state || packet != new Packet(packet.Kind, DisplayState: state))
                        throw new InvalidDataException("Malformed display update");
                    lock (_order)
                    {
                        Release();
                        if (packet.Kind == "display-state-v2") _display!.Receive(state);
                        else _display!.ReceiveTopology(state);
                        _resolutionGeneration = null;
                        if (!state.Unavailable && client.DisplayVersion == DisplayProtocol.TopologyVersion)
                        {
                            Queue(sequence => new("display-configured-v2", sequence, DisplayGeneration: state.Generation));
                            RequestKeyFrame();
                        }
                    }
                    if (state.Unavailable) post(() => { if (_display.Generation == state.Generation) ready(state); });
                    break;
                case "desktop-paused-v2" or "desktop-resumed-v2":
                    if (packet != new Packet(packet.Kind)) throw new InvalidDataException("Malformed desktop transition");
                    SetDesktopPaused(packet.Kind == "desktop-paused-v2");
                    break;
                default:
                    if (packet.Kind.StartsWith("session-", StringComparison.Ordinal)) return;
                    break;
            }
        }
    }

    private long? _lastManualRefresh;

    internal bool RefreshScreen()
    {
        lock (_order)
        {
            if (!_attached || _paused || !_visible || _stopping || Token.IsCancellationRequested ||
                _display is not { Ready: true } || _settings is not { Ready: true }) return false;
            long now = Stopwatch.GetTimestamp();
            if (_lastManualRefresh is long last && Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromSeconds(1))
                return false;
            if (!TryQueue(new("keyframe-v2", ++_sequence))) return false;
            _lastManualRefresh = now;
            return true;
        }
    }

    private void RequestKeyFrame() => Queue(sequence => new("keyframe-v2", sequence));
    private async Task Heartbeat()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        // Count scheduled ticks. Comparing two observed timestamps can miss
        // every fourth tick by a fraction of a millisecond and postpone pings.
        int ticks = 0;
        while (await timer.WaitForNextTickAsync(Token))
        {
            var action = Received == 0 ? NetworkProbeAction.None : RouteProbe.Poll();
            if (action == NetworkProbeAction.Reconnect)
                throw new IOException("Host did not respond after the local network changed");
            if (action == NetworkProbeAction.Ping)
            {
                client.NetworkChanged();
                _stall.CancelProbe();
                Queue(sequence =>
                {
                    RouteProbe.Sent(sequence);
                    _roundTrip.Sent(sequence);
                    return new("ping-v2", sequence, QueryVideoQueue: true);
                });
                ticks = 0;
                continue;
            }
            if (!RouteProbe.ChangePending && ++ticks * timer.Period >= ViewerHeartbeat.Interval(client))
            {
                ticks = 0;
                Queue(sequence =>
                {
                    _roundTrip.Sent(sequence);
                    return new("ping-v2", sequence, QueryVideoQueue: true);
                });
            }
            bool enabled = _visible && !_paused && Submitted != 0 && !RouteProbe.ChangePending;
            if (enabled)
            {
                client.PollVideoBootstrap();
                if (client.Video.TransportName == "UDP" && _recovery.TryRequest(timer: true)) RequestKeyFrame();
            }
            lock (_order)
            {
                switch (_stall.Poll(Environment.TickCount64, enabled, Received, Submitted, _writer.InputPackets, _sequence + 1))
                {
                    case VideoStallAction.Probe:
                        if (!TryQueue(new("ping-v2", ++_sequence, QueryVideoQueue: true,
                            Text: client.CanRebindVideo ? TcpVideoRebindProtocol.Capability : null)))
                            _stall.CancelProbe();
                        break;
                    case VideoStallAction.Refresh:
                        if (!_recovery.Pending || _recovery.TryRequest()) TryQueue(new("keyframe-v2", ++_sequence));
                        break;
                    case VideoStallAction.Rebind:
                        if (client.BeginVideoRebind(_sequence + 1))
                            Queue(sequence => new("keyframe-v2", sequence, Text: TcpVideoRebindProtocol.Capability));
                        break;
                    case VideoStallAction.SlowReply:
                        if (_settings is { Ready: true } stallSettings && MediaProtocol.IsStandardVideo(_presentedCodec))
                        {
                            var current = stallSettings.Current;
                            var lowered = current with
                            {
                                FramesPerSecond = Math.Min(current.FramesPerSecond, 30),
                                Bitrate = Math.Max(1_000_000, current.Bitrate / 2)
                            };
                            if (lowered != current)
                                ChangeQuality(stallSettings, lowered.FramesPerSecond, lowered.Bitrate, lowered.MaximumHeight);
                        }
                        break;
                    case VideoStallAction.Reconnect:
                        throw new VideoStallException();
                }
            }
        }
    }

    private bool Accept(MediaFrame frame) => _settings!.Accept(frame, out var height) && _display!.AcceptFrame(frame, height);

    internal static bool RequiresBitmap(IReadOnlyCollection<string> capabilities) =>
        !capabilities.Contains("h264") || capabilities.Contains("h264-444") ||
        capabilities.Contains(MediaProtocol.Hevc444) || capabilities.Contains(MediaProtocol.HybridTextRefinement);

    private void Receive(nint hwnd, long generation)
    {
        MediaDecoder CreateDecoder(bool hardware) => new(RequestKeyFrame, preferHardware: hardware, cancellation: Token,
            highChroma: Chroma, hevc444: HevcChroma, losslessRgbDelta: client.SupportsLosslessRgbDelta,
            allowChromaSixThreads: client.SupportsH264444SixThreads, chromaShortGop: client.SupportsH264444ShortGop)
            { Recovery = _recovery };
        var decoder = CreateDecoder(!SoftwareOnly);
        DecodedMedia? bitmap = null;
        long bitmapReceived = 0;
        // Keep one presentation path for the base video and its lossless refinements.
        bool bitmapMode = SoftwareOnly || BitmapDisplay || RequiresBitmap(client.Capabilities), bitmapSubmitted = false;
        bool hybridFallback = client.OfferHybridTextRefinement && !client.Capabilities.Contains(MediaProtocol.HybridTextRefinement);
        int recoveries = 0;
        using var output = new ViewerGpuOutput(hwnd, VerticalSync, ScalingFilter, post) { MarkerProbe = MarkerProbe };
        using var reader = new ViewerMediaReader(client, _redraw, Token);
        Func<Packet, bool> enqueueControl = EnqueueControl;
        var codecs = new DesktopCodecPlayback(CodecPreference, codec =>
            Queue(sequence => new("keyframe-v2", sequence, Hevc: codec == MediaCodec.Hevc, Av1: codec == MediaCodec.Av1)));
        var hdr = new DesktopHdrPlayback(() =>
        {
            output.Reset();
            Queue(sequence => new("keyframe-v2", sequence, HevcHdr: true));
        }, H264Decoder.HasHdrOutput);
        bool retry = false;
        try { reader.Run(PrepareWait, () => Draw(false), ProcessFrame, frameLimit: frameLimit, pollMarker: MarkerProbe is null ? null : output.PollMarker); }
        finally
        {
            try { client.CloseVideo(); }
            finally
            {
                try { SaveReconnectFrame(); }
                finally
                {
                    bitmap?.Dispose();
                    output.Reset();
                    decoder.Dispose();
                }
            }
        }

        void SaveReconnectFrame()
        {
            // Only during teardown, while the media thread still owns the retained surface.
            if (!CaptureReconnectFrame || _stopping || !_visible || _paused || client.SignInGrant.HasValue ||
                client.SupportsLockedConsoleSas || client.EndAfterSignIn || !surface.Matches(hwnd, generation)) return;
            try
            {
                if (bitmapMode && bitmapSubmitted && bitmap is not null && Accept(bitmap.Frame))
                {
                    var frame = bitmap.Frame;
                    if ((long)frame.Width * frame.Height <= 16_777_216)
                        ReconnectFrame = new(frame.Width, frame.Height, bitmap.Pixels.AsSpan(0, checked(frame.Width * frame.Height * 4)).ToArray());
                }
                else if (!bitmapMode && output.Submitted && output.Renderer is { } renderer &&
                    output.Retained is { } retained && Accept(retained.Frame))
                {
                    ReconnectFrame = SnapshotGpu(renderer, retained.Surface, hwnd);
                }
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or
                ArgumentException or InvalidOperationException or EntryPointNotFoundException)
            {
                // Snapshot failure must not replace the transport's terminal result.
            }
        }

        ViewerMediaReader.WaitOptions PrepareWait()
        {
            // Service retirements even when a hidden or unavailable desktop produces no frames.
            var targets = Volatile.Read(ref _targets);
            if (targets.Length != 0 && targets.Any(target => target.Closing)) output.UpdateWindows(targets, false);
            long now = Stopwatch.GetTimestamp();
            hdr.CheckOutput(now, hwnd);
            codecs.CheckTimeout(now);
            var options = new ViewerMediaReader.WaitOptions(retry, _visible && output.Blocked || hdr.Pending || codecs.Pending, hdr.Active);
            retry = false;
            return options;
        }

        void ProcessFrame(MediaFrame frame)
        {
            if (!surface.Matches(hwnd, generation)) throw new InvalidOperationException("Video target detached");
            long receivedAt = Stopwatch.GetTimestamp();
            Received++;
            ViewerMediaReader.RecordReceipt(frame, Metrics);
            if (client.ShouldReportRelayProgress())
            {
                lock (_order) TryQueue(new(RelayVideoBudget.Progress, ++_sequence, Revision: frame.Sequence));
            }
            Interlocked.Exchange(ref _lastVideoReceived, frame.Sequence);
            if (!Accept(frame)) { Interlocked.Increment(ref _skipped); return; }
            reader.Validate(frame);
            if (!codecs.Accept(frame.Codec)) return;
            reader.ConfirmPath(frame, enqueueControl);
            if (!hdr.Accept(frame.HevcHdr, bitmapMode, frame.KeyFrame, frame.Data)) return;
            if (!bitmapMode && frame.Codec is MediaCodec.H264444 or MediaCodec.Hevc444 or
                MediaCodec.DeflateBgra or MediaCodec.DeflateBgraTiles or MediaCodec.DeflateBgraDelta)
            {
                output.Reset();
                bitmapMode = true;
            }
            if (bitmapMode)
            {
                if (bitmap is not null && !bitmapSubmitted) Interlocked.Increment(ref _skipped);
                bitmap?.Dispose();
                bitmap = null;
                try { bitmap = decoder.DecodePooled(frame); }
                catch (InvalidDataException)
                {
                    _mediaFailureStage = "cpu-decode";
                    throw;
                }
                catch (System.Runtime.InteropServices.ExternalException) when (frame.Codec is MediaCodec.Hevc or MediaCodec.Av1)
                {
                    codecs.Reject(frame.Codec);
                    return;
                }
                codecs.Decoded(frame.Codec, receivedAt, bitmap is not null);
                if (bitmap is null) return;
                bitmapReceived = receivedAt;
                bitmapSubmitted = false;
                Metrics.Add("decode", bitmap.DecodeMilliseconds);
                ReadbackBytes += checked((long)bitmap.Timing.ReadbackBytes);
            }
            else
            {
                try
                {
                    frame = reader.DecodePointer(frame);
                    bool replacing = output.Retained is not null && !output.Submitted;
                    DecodedSurface? decoded;
                    try { decoded = output.Decode(decoder, frame, receivedAt, client.Video.TransportName); }
                    catch (Exception error) when (!frame.HevcHdr && frame.Codec is MediaCodec.Hevc or MediaCodec.Av1 &&
                        error is System.Runtime.InteropServices.ExternalException or NotSupportedException)
                    {
                        codecs.Reject(frame.Codec);
                        return;
                    }
                    codecs.Decoded(frame.Codec, receivedAt, decoded is not null || frame.HevcHdr);
                    hdr.Decoded(receivedAt, decoded is not null);
                    if (decoded is null) return;
                    if (replacing) Interlocked.Increment(ref _skipped);
                    Metrics.Add("decode", decoded.DecodeMilliseconds);
                    ReadbackBytes += checked((long)decoded.Timing.ReadbackBytes);
                    output.ResetForGeneration(decoder);
                    bool creatingRenderer = output.Renderer is null;
                    output.Initialize();
                    if (creatingRenderer) Interlocked.Increment(ref _renderers);
                }
                catch (Exception error) when (hdr.Active && error is System.Runtime.InteropServices.ExternalException or NotSupportedException)
                { hdr.Reject(); return; }
                catch (System.Runtime.InteropServices.ExternalException) { Recover(); return; }
            }
            Draw(true);
        }

        void Recover()
        {
            output.Reset();
            decoder.Dispose();
            bitmapMode = ++recoveries > 1;
            decoder = CreateDecoder(!bitmapMode);
            Volatile.Write(ref _drawnViewport, null);
            if (_recovery.TryRequest()) RequestKeyFrame();
        }

        void Draw(bool fresh)
        {
            if (_paused || !_visible || !surface.Matches(hwnd, generation) || Token.IsCancellationRequested) return;
            var viewport = Volatile.Read(ref _viewport);
            if (bitmapMode)
            {
                if (bitmap is null || bitmapReceived < Interlocked.Read(ref _resumeAt) || !Accept(bitmap.Frame)) return;
                foreach (var target in Volatile.Read(ref _targets))
                    if (target.Matches(bitmap.Frame) && BitmapOutput.Present(target.Hwnd, bitmap, new(), target.Region.VideoRegion))
                        target.Presented(post);
                long start = Stopwatch.GetTimestamp();
                if (!BitmapOutput.Present(hwnd, bitmap, viewport)) return;
                if (!bitmapSubmitted)
                {
                    Metrics.Add("render_submit", Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    Metrics.Add("decode_to_render_submit", Stopwatch.GetElapsedTime(bitmap.DecodedAt).TotalMilliseconds);
                }
                if (Commit(bitmap.Frame, bitmap.Metadata, viewport, bitmapReceived, !bitmapSubmitted))
                    bitmapSubmitted = true;
                return;
            }
            if (output.Retained is not { } retained || output.ReceivedAt < Interlocked.Read(ref _resumeAt) || !Accept(retained.Frame)) return;
            try { DrawGpu(retained, viewport, fresh); }
            catch (Exception error) when (hdr.Active && error is System.Runtime.InteropServices.ExternalException or NotSupportedException)
            { hdr.Reject(); return; }
            catch (System.Runtime.InteropServices.ExternalException) { Recover(); }
        }

        void DrawGpu(DecodedSurface retained, ViewportOptions viewport, bool fresh)
        {
            var result = output.Draw(viewport, true, Volatile.Read(ref _targets), fresh);
            if (result.First && result.Shown && output.Renderer is { } renderer)
            {
                Metrics.Add("gpu_draw_submit", renderer.Timing.DrawMs);
                Metrics.Add("present_call", renderer.Timing.PresentMs);
            }
            if (result.Busy)
            {
                Busy++;
                retry = fresh;
            }
            if (result.Shown && !Commit(retained.Frame, retained.Metadata, viewport, output.ReceivedAt, result.First) && result.First)
                output.DeferFeedback();
        }

        bool Commit(MediaFrame frame, CaptureMetadata metadata, ViewportOptions viewport, long receivedAt, bool first)
        {
            lock (_order)
            {
                if (receivedAt < _resumeAt || _paused || !_visible || !surface.Matches(hwnd, generation) || Token.IsCancellationRequested || !Accept(frame)) return false;
                Volatile.Write(ref _drawnViewport, viewport);
                if (bitmapMode && bitmap is not null && ThumbnailReceived is { } capture &&
                    (AutomaticThumbnail || _manualThumbnail) && !client.SignInGrant.HasValue &&
                    !client.SupportsLockedConsoleSas && !client.EndAfterSignIn)
                {
                    AutomaticThumbnail = _manualThumbnail = false;
                    capture(BitmapThumbnail.Copy(bitmap));
                }
                if (!first) return true;
                surface.SetVideoSize(frame.Width, frame.Height);
                if (!client.SupportsPointerSync) surface.SetHostPointer(CaptureMetadataCodec.UsesHostPointer(frame.Metadata), metadata);
                long now = Stopwatch.GetTimestamp();
                if (_lastSubmission != 0) Metrics.Add("frame_interval", Stopwatch.GetElapsedTime(_lastSubmission, now).TotalMilliseconds);
                _lastSubmission = now;
                if (bitmapMode) BitmapFrames++;
                Submitted++;
                Metrics.Frame(0);
                Metrics.Add("video_submit_latency", Stopwatch.GetElapsedTime(receivedAt).TotalMilliseconds);
                client.Latency.Presented(frame, receivedAt);
                client.ReportVideoPresentation(frame);
                FrameForVerification?.Invoke(client, frame, !bitmapMode, output.Transport, _settings?.Current);
                if (SubmissionForVerification is { } verify && client.ReadConfirmedPaths() is { } paths)
                    verify(paths.Video);
                _audio?.VideoPresented(frame.Timestamp100Ns);
                if ((_frameWidth != frame.Width || _frameHeight != frame.Height) && VideoSizeChanged is { } changed)
                {
                    int width = frame.Width, height = frame.Height;
                    post(() => { if (_attached && !_stopping) changed(width, height); });
                }
                _frameWidth = frame.Width;
                _frameHeight = frame.Height;
                _settings!.Presented(frame);
                _presentedCodec = frame.Codec;
                if (client.RequestEncoderStatus)
                {
                    string? fallback = hybridFallback ? "Desktop.HybridFallback" : RequestedH264444 && frame.Codec != MediaCodec.H264444
                        ? Chroma is null ? "Viewer.Picture444LocalFallback"
                        : client.Capabilities.Contains("h264-444") || client.Capabilities.Contains(MediaProtocol.Hevc444)
                            ? "Viewer.Picture444RuntimeFallback" : "Viewer.Picture444HostFallback"
                        : null;
                    VideoPath.Present(frame, !bitmapMode, fallback, !bitmapMode || bitmap!.HardwareDecoded,
                        _settings.PresentedRuntimeFallback);
                }
                if (!_display!.Presented(frame.DisplayGeneration)) return true;
                // No key or pointer packet may overtake this generation's ready acknowledgement.
                Queue(sequence => new("display-ready-v2", sequence, DisplayGeneration: frame.DisplayGeneration));
                var state = _display.Snapshot;
                post(() => { if (_display.Generation == state.Generation) ready(state); });
                return true;
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        ReconnectFrame = null;
        foreach (var target in _cursorTargets) target.ClearDesktopCursor();
        _cursorTargets.Clear();
        _stop.Dispose();
        _redraw.Dispose();
    }
}
