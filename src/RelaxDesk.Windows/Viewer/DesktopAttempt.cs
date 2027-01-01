using System.Diagnostics;
using System.Threading.Channels;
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

internal sealed class DesktopAttempt(SessionClient client, NativeVideoSurface surface, Action<Action> post,
    Action<DisplaySessionInfo?> ready, int frameLimit = 0) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private bool _disposed;
    private readonly AutoResetEvent _redraw = new(false);
    private readonly Channel<Packet> _send = Channel.CreateBounded<Packet>(256);
    private readonly object _order = new();
    private long _sequence;
    private readonly PressedRemoteInputs _held = new();
    private AudioStreamSession? _audio;
    private readonly AccessGate _permissions = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _stopping;
    private double _volume = 1;
    private ViewportOptions _viewport = new();
    private ViewportOptions? _drawnViewport;

    internal void SetZoom(int zoom)
    {
        Release();
        var viewport = new ViewportOptions(zoom);
        if (!viewport.Valid) throw new ArgumentOutOfRangeException(nameof(zoom));
        Volatile.Write(ref _viewport, viewport);
        surface.SetViewport(viewport);
    }

    internal bool RequestQuality(int fps, int bitrate)
    {
        lock (_order)
        {
            if (_stopping || _settings is not { Ready: true } settings) return false;
            if (settings.Current.FramesPerSecond == fps && settings.Current.Bitrate == bitrate) return true;
            Release();
            var request = settings.Request(fps, bitrate);
            Queue(sequence =>
            {
                settings.BindRequestSequence(sequence);
                return new(VideoSettingsProtocol.RequestKind, sequence,
                    VideoVersion: VideoSettingsProtocol.Version, VideoSettings: request);
            });
            return true;
        }
    }

    internal void SetVolume(double volume)
    {
        _volume = Math.Clamp(volume, 0, 1);
        _audio?.SetVolume(_volume, _volume == 0);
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
    internal int Submitted { get; private set; }
    internal PipelineMetrics Metrics { get; } = new();
    internal CancellationToken Token => _stop.Token;
    internal void Redraw() => _redraw.Set();
    internal void SetVisible(bool visible)
    {
        if (!visible) Release();
        _visible = visible;
        Redraw();
    }

    private void Queue(Func<long, Packet> create)
    {
        lock (_order)
            if (!_stopping && !_stop.IsCancellationRequested && !_send.Writer.TryWrite(create(++_sequence))) _stop.Cancel();
    }

    internal void Input(RemoteInput input)
    {
        if (!_attached || _paused || !_visible || _stop.IsCancellationRequested) return;
        lock (_order)
        {
            if (!ReferenceEquals(Volatile.Read(ref _drawnViewport), Volatile.Read(ref _viewport)) ||
                _stopping || !_permissions.InputAuthorized || _display is not { Ready: true } display ||
                _settings is not { Ready: true }) return;
            _held.Update(input);
            Queue(sequence => InputProtocol.Encode(input, sequence, display.Generation));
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
            _send.Writer.TryComplete();
        }
        if (_attached) await Task.WhenAny(_drained.Task, Task.Delay(250));
        if (!_disposed && !_stop.IsCancellationRequested) _stop.Cancel();
    }
    internal void Stop() => _stop.Cancel();
    internal void Select(string id)
    {
        lock (_order)
        {
            if (_display is not { CanSelect: true } display || display.Snapshot.Selected == id ||
                !display.Snapshot.Allowed.Contains(id)) return;
            Release();
            long generation = display.Begin(id);
            Queue(sequence => new("display-select-v2", sequence, DisplayId: id, DisplayGeneration: generation));
        }
    }

    internal async Task Run()
    {
        Token.ThrowIfCancellationRequested();
        if (client.InputVersion != InputProtocol.Version || client.DisplayState is null || client.VideoSettings is null)
            throw new InvalidDataException("Unsupported desktop negotiation");
        _display = new(client.DisplayState, client.DisplayVersion == DisplayProtocol.TopologyVersion);
        _settings = new(client.VideoSettings, initialLimits: client.VideoLimits, allowScaling: client.SupportsVideoScaling);
        surface.SetViewport(_viewport);
        var hwnd = surface.Handle;
        if (hwnd == 0) throw new InvalidOperationException("Missing video target");
        _permissions.Approve(client.Features, client.InputVersion, client.DisplayVersion, client.VideoVersion);
        if (_permissions.Allows(SessionCapabilities.SystemAudio) && client.AudioData is { } stream)
        {
            _audio = new AudioStreamSession(stream, false, () => new WindowsAudio(false)
            {
                PlaybackQueueMeasured = ms => Metrics.Add("audio_output_queue", ms)
            }, Token, synchronizeVideo: true, opusBitrate: client.SystemAudioOpusBitrate, datagrams: client.AudioDatagrams,
                estimatedSkewMeasured: ms => Metrics.Add("audio_video_submit_skew", ms)) { PlaybackMeasured = client.Latency.Audio };
            SetVolume(_volume);
        }
        _attached = true;
        Task[] tasks = [
            Task.Run(Write),
            Task.Run(Read),
            Task.Run(Heartbeat),
            Task.Factory.StartNew(() => Receive(hwnd), Token, TaskCreationOptions.LongRunning, TaskScheduler.Default)
        ];
        try { await await Task.WhenAny(tasks); }
        finally
        {
            _attached = false;
            _stop.Cancel();
            try { await Task.WhenAll(tasks); }
            catch (Exception) when (tasks.All(t => t.IsCompleted)) { /* first terminal task above owns the result */ }
            if (_audio is not null) await _audio.DisposeAsync();
        }
    }

    private async Task Write()
    {
        await foreach (var packet in _send.Reader.ReadAllAsync(Token))
            await client.WriteControl(packet, Token);
        _drained.TrySetResult();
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
                continue;
            }
            switch (packet.Kind)
            {
                case "component-unavailable-v5" when packet.Features is [SessionCapabilities.SystemAudio]:
                    _permissions.RevokeFeature(SessionCapabilities.SystemAudio);
                    _audio?.Stop();
                    break;
                case "pong-v2": client.ObserveControlPong(packet); break;
                case "display-state-v2" or "display-topology-v2":
                    if (packet.DisplayState is not { } state) throw new InvalidDataException();
                    lock (_order)
                    {
                        if (packet.Kind == "display-state-v2") _display!.Receive(state);
                        else _display!.ReceiveTopology(state);
                    }
                    post(() => ready(state));
                    break;
                case "desktop-paused-v2": Release(); _paused = true; break;
                case "desktop-resumed-v2": _paused = false; RequestKeyFrame(); break;
                default:
                    if (packet.Kind.StartsWith("session-", StringComparison.Ordinal)) return;
                    break;
            }
        }
    }

    private void RequestKeyFrame() => Queue(sequence => new("keyframe-v2", sequence));
    private async Task Heartbeat()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(Token))
        {
            Queue(sequence => new("ping-v2", sequence, QueryVideoQueue: true));
            if (_recovery.TryRequest(timer: true)) RequestKeyFrame();
        }
    }

    private bool Accept(MediaFrame frame) => _settings!.Accept(frame, out var height) && _display!.AcceptFrame(frame, height);

    private void Receive(nint hwnd)
    {
        using var decoder = new MediaDecoder(RequestKeyFrame, cancellation: Token) { Recovery = _recovery };
        using var output = new ViewerGpuOutput(hwnd, false, VideoScalingFilter.Automatic, post);
        using var reader = new ViewerMediaReader(client, _redraw, Token);
        var pointer = new CaptureMetadataCodec.NativePointerDecoder();
        surface.SetViewport(_viewport);
        bool retry = false;
        try
        {
            while (!Token.IsCancellationRequested)
            {
                reader.BeginRead();
                bool redraw = reader.WaitForRedraw(retry, _visible && output.Blocked);
                retry = false;
                if (Token.IsCancellationRequested) break;
                if (redraw) Draw(false);
                if (!reader.Completed) continue;
                var frame = reader.Take();
                long receivedAt = Stopwatch.GetTimestamp();
                Received++;
                if (!Accept(frame)) continue;
                if (frame.Codec != MediaCodec.H264 || !client.Capabilities.Contains("h264"))
                    throw new NotSupportedException("H.264 required");
                client.ConfirmVideoPath(frame);
                var metadata = pointer.Decode(frame.Metadata);
                if (!ReferenceEquals(frame.Metadata, metadata)) frame = frame with { Metadata = metadata };
                var decoded = output.Decode(decoder, frame, receivedAt, client.Video.TransportName);
                if (decoded is null) continue;
                Metrics.Add("decode", decoded.DecodeMilliseconds);
                ReadbackBytes += checked((long)decoded.Timing.ReadbackBytes);
                output.ResetForGeneration(decoder);
                output.Initialize();
                Draw(true);
                if (frameLimit > 0 && Received >= frameLimit) return;
            }
        }
        finally { client.CloseVideo(); }

        void Draw(bool fresh)
        {
            if (!_visible || surface.Handle != hwnd || output.Retained is not { } retained || !Accept(retained.Frame)) return;
            var viewport = Volatile.Read(ref _viewport);
            var before = output.Renderer!.Timing.Busy;
            if (!output.Present(viewport, true, out bool first))
            {
                if (output.Renderer.Timing.Busy > before)
                {
                    Busy++;
                    retry = fresh;
                }
                return;
            }
            var frame = retained.Frame;
            if (!_visible || Token.IsCancellationRequested || !Accept(frame)) return;
            Volatile.Write(ref _drawnViewport, viewport);
            if (!first) return;
            surface.SetVideoSize(frame.Width, frame.Height);
            surface.SetHostPointer(CaptureMetadataCodec.UsesHostPointer(frame.Metadata), retained.Metadata);
            long now = Stopwatch.GetTimestamp();
            if (_lastSubmission != 0) Metrics.Add("frame_interval", Stopwatch.GetElapsedTime(_lastSubmission, now).TotalMilliseconds);
            _lastSubmission = now;
            Submitted++;
            Metrics.Frame(frame.Data.Length);
            Metrics.Add("video_submit_latency", Stopwatch.GetElapsedTime(output.ReceivedAt).TotalMilliseconds);
            client.ReportVideoPresentation(frame);
            _audio?.VideoPresented(frame.Timestamp100Ns);
            _settings!.Presented(frame);
            if (_display!.Presented(frame.DisplayGeneration)) post(() => ready(_display.Snapshot));
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _stop.Dispose();
        _redraw.Dispose();
    }
}
