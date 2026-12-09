using System.Diagnostics;
using System.Threading.Channels;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Audio;

public readonly record struct MicrophoneSendStatistics(long Frames, long OpusBytes, long QueueDrops, long StaleDrops);
public sealed class MicrophoneDeviceUnavailableException(Exception inner)
    : IOException("The microphone input device did not recover", inner);

/// <summary>Owns WASAPI and an Opus encoder for one explicitly started microphone stream.</summary>
public sealed class MicrophoneCaptureWorker : IAsyncDisposable
{
    public static Task RunForSession(SessionClient session, string ticket, string? deviceId, int bitrate,
        double gain, bool muted, Action<MicrophoneCaptureWorker> onStarted, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(onStarted);
        ValidateBitrate(bitrate);
        ValidateGain(gain);
        return session.RunMicrophoneAttachment(ticket, async (stream, lifetime) =>
        {
            lifetime.ThrowIfCancellationRequested();
            await using var capture = new MicrophoneCaptureWorker(new(deviceId, bitrate, gain, muted), lifetime);
            onStarted(capture);
            await capture.Send(stream, lifetime);
        }, cancellation);
    }

    private sealed record Settings(string? DeviceId, int Bitrate, double Gain, bool Muted, long Revision = 0);

    private readonly CancellationTokenSource _stop;
    private readonly Channel<(MicrophoneFrame Frame, Settings Settings, int Epoch, long CapturedAt)> _frames;
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Settings _settings;
    private double _peak;
    private long _peakRevision = -1, _sentRevision = -1;
    private int _disposed, _sendStarted, _captureEpoch, _recovering;
    private int _sentEpoch = -1;
    private long _sentFrames, _opusBytes, _queueDrops, _staleDrops;
    private readonly TaskCompletionSource _sendDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MicrophoneCaptureWorker(string? deviceId, int bitrate, CancellationToken lifetime)
        : this(new Settings(deviceId, bitrate, 1, false), lifetime) { }

    private MicrophoneCaptureWorker(Settings initial, CancellationToken lifetime)
    {
        ValidateBitrate(initial.Bitrate);
        _settings = initial;
        _frames = Channel.CreateBounded<(MicrophoneFrame Frame, Settings Settings, int Epoch, long CapturedAt)>(
            new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true },
            dropped =>
            {
                Array.Clear(dropped.Frame.Opus);
                Interlocked.Increment(ref _queueDrops);
            });
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var worker = new Thread(Capture) { IsBackground = true, Name = "RelaxDesk microphone" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    public Task Completion => _done.Task;
    public double Peak
    {
        get
        {
            var current = Volatile.Read(ref _settings);
            return current.Muted || Recovering || Volatile.Read(ref _peakRevision) != current.Revision
                ? 0 : Volatile.Read(ref _peak);
        }
    }
    public bool Recovering => Volatile.Read(ref _recovering) != 0;
    public bool HasSentCurrentCapture => Volatile.Read(ref _sentEpoch) == Volatile.Read(ref _captureEpoch) &&
        Volatile.Read(ref _sentRevision) == Volatile.Read(ref _settings).Revision;
    public MicrophoneSendStatistics GetSendStatistics() => new(Interlocked.Read(ref _sentFrames),
        Interlocked.Read(ref _opusBytes), Interlocked.Read(ref _queueDrops), Interlocked.Read(ref _staleDrops));
    public void SelectDevice(string? id) => Change(value => value with { DeviceId = id });
    public void SetBitrate(int bitrate)
    {
        ValidateBitrate(bitrate);
        Change(value => value with { Bitrate = bitrate });
    }

    public void SetGain(double gain, bool muted)
    {
        ValidateGain(gain);
        Change(value => value with { Gain = gain, Muted = muted });
    }

    private static void ValidateGain(double gain)
    {
        if (!double.IsFinite(gain) || gain is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(gain));
    }

    private void Change(Func<Settings, Settings> change)
    {
        Settings previous;
        Settings next;
        do
        {
            previous = Volatile.Read(ref _settings);
            next = change(previous);
            if (next == previous) return;
            if (next.DeviceId != previous.DeviceId || next.Gain != previous.Gain || next.Muted != previous.Muted)
                next = next with { Revision = checked(previous.Revision + 1) };
        }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref _settings, next, previous), previous));
    }

    private static void ValidateBitrate(int bitrate)
    {
        if (bitrate is < 6000 or > 128000) throw new ArgumentOutOfRangeException(nameof(bitrate));
    }

    internal static bool CanRecover(int error) => unchecked((uint)error) is
        0x88890004 or // AUDCLNT_E_DEVICE_INVALIDATED
        0x8889000a or // AUDCLNT_E_DEVICE_IN_USE
        0x88890010 or // AUDCLNT_E_SERVICE_NOT_RUNNING
        0x88890026 or // AUDCLNT_E_RESOURCES_INVALIDATED
        0x80070490;   // HRESULT_FROM_WIN32(ERROR_NOT_FOUND)

    // stream is supplied by the session attachment. The worker never owns the
    // screen session or a connection shared with unrelated resources.
    public async Task Send(Stream stream, CancellationToken cancellation)
    {
        if (Interlocked.CompareExchange(ref _sendStarted, 1, 0) != 0)
            throw new InvalidOperationException("Microphone capture supports one attached stream");
        var writeBuffer = new byte[MicrophoneProtocol.HeaderBytes + MicrophoneProtocol.MaximumPacketBytes];
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellation);
            await foreach (var queued in _frames.Reader.ReadAllAsync(linked.Token))
            {
                try
                {
                    // A switch/mute invalidates frames already queued before the
                    // setting change. A write that already began may finish.
                    var current = Volatile.Read(ref _settings);
                    if (queued.Settings.Revision != current.Revision ||
                        queued.Epoch != Volatile.Read(ref _captureEpoch) ||
                        Stopwatch.GetElapsedTime(queued.CapturedAt) > TimeSpan.FromMilliseconds(100) ||
                        IsStaleCapture(queued.Frame.Timestamp100Ns, CaptureClock100Ns()))
                    {
                        Interlocked.Increment(ref _staleDrops);
                        continue;
                    }
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                    deadline.CancelAfter(TimeSpan.FromMilliseconds(250));
                    var frame = queued.Epoch == Volatile.Read(ref _sentEpoch)
                        ? queued.Frame : queued.Frame with { Discontinuity = true };
                    // A frame can have been captured before the Viewer locked or
                    // switched desktops and remained queued until afterward.
                    WindowsSessionAccess.EnsureAllowed();
                    linked.Token.ThrowIfCancellationRequested();
                    try { await MicrophoneProtocol.Write(stream, frame, writeBuffer, deadline.Token); }
                    catch (OperationCanceledException error) when (!linked.IsCancellationRequested && deadline.IsCancellationRequested)
                    {
                        throw new TimeoutException("The microphone attachment stopped accepting audio frames", error);
                    }
                    Interlocked.Increment(ref _sentFrames);
                    Interlocked.Add(ref _opusBytes, queued.Frame.Opus.Length);
                    Volatile.Write(ref _sentRevision, queued.Settings.Revision);
                    Volatile.Write(ref _sentEpoch, queued.Epoch);
                }
                finally { Array.Clear(queued.Frame.Opus); }
            }
        }
        finally
        {
            Array.Clear(writeBuffer);
            try { await _stop.CancelAsync(); }
            finally { _sendDone.TrySetResult(); }
        }
    }

    private void Capture()
    {
        WindowsAudio? endpoint = null;
        MicrophoneOpusEncoder? encoder = null;
        var framer = new MicrophonePcmFramer();
        Settings? active = null;
        long sequence = 0, lastCheck = 0, lastPacket = 0;
        long previousTimestamp = 0;
        int previousSamples = 0;
        long? recoveryStarted = null;
        int retry = 0, packetEpoch = 0;
        Exception? failure = null;
        MicrophonePcmFrame encodeFrame = EncodeFrame;
        using var captureReady = new AutoResetEvent(false);
        WaitHandle[] captureEvents = [_stop.Token.WaitHandle, captureReady];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var requested = Volatile.Read(ref _settings);
                try
                {
                    bool deviceChanged = active is null || active.DeviceId != requested.DeviceId;
                    if (deviceChanged)
                    {
                        retry = 0;
                        recoveryStarted = null;
                    }
                    long now = Stopwatch.GetTimestamp();
                    if (endpoint is not null && Stopwatch.GetElapsedTime(lastCheck, now) >= TimeSpan.FromMilliseconds(250))
                    {
                        deviceChanged |= !endpoint.IsDefaultDevice();
                        lastCheck = now;
                    }
                    bool reopen = endpoint is null || deviceChanged;
                    if (reopen)
                    {
                        Interlocked.Increment(ref _captureEpoch);
                        Volatile.Write(ref _peak, 0);
                        endpoint?.Dispose();
                        endpoint = null;
                        framer.Reset();
                        previousSamples = 0;
                        captureReady.Reset();
                        endpoint = WindowsAudio.OpenMicrophone(requested.DeviceId, captureReady);
                        lastCheck = lastPacket = Stopwatch.GetTimestamp();
                    }
                    bool changedCapture = active?.Revision != requested.Revision;
                    if (changedCapture && !reopen)
                    {
                        Interlocked.Increment(ref _captureEpoch);
                        framer.Reset();
                    }
                    if (encoder is null)
                        encoder = new MicrophoneOpusEncoder(requested.Bitrate);
                    else
                    {
                        if (reopen || changedCapture) encoder.Reset();
                        if (reopen || active?.Bitrate != requested.Bitrate) encoder.SetBitrate(requested.Bitrate);
                    }
                    active = requested;
                    packetEpoch = Volatile.Read(ref _captureEpoch);
                    if (endpoint!.ReadMicrophone() is { } packet)
                    {
                        try
                        {
                            if (_stop.IsCancellationRequested) break;
                            lastPacket = Stopwatch.GetTimestamp();
                            bool discontinuity = packet.Discontinuity || (previousSamples != 0 &&
                                MicrophonePcmFramer.HasTimestampGap(previousTimestamp, previousSamples, packet.Timestamp100Ns));
                            if (discontinuity)
                            {
                                packetEpoch = Interlocked.Increment(ref _captureEpoch);
                                encoder.Reset();
                            }
                            previousTimestamp = packet.Timestamp100Ns;
                            previousSamples = packet.Samples.Length;
                            retry = 0;
                            recoveryStarted = null;
                            Volatile.Write(ref _recovering, 0);
                            Volatile.Write(ref _peak, framer.Append(packet.Samples, packet.Timestamp100Ns, discontinuity,
                                requested.Gain, requested.Muted, encodeFrame));
                            Volatile.Write(ref _peakRevision, requested.Revision);
                        }
                        finally { Array.Clear(packet.Samples); }
                    }
                    else if (Stopwatch.GetElapsedTime(lastPacket) >= TimeSpan.FromSeconds(2))
                        Recover(requested, new TimeoutException("WASAPI stopped supplying microphone packets"));
                    // Poll occasionally so device and gain changes still apply.
                    else WaitHandle.WaitAny(captureEvents, 25);
                }
                catch (System.Runtime.InteropServices.COMException error) when (CanRecover(error.HResult))
                {
                    Recover(requested, error);
                }
            }
        }
        catch (Exception error) { failure = error; }
        finally
        {
            Interlocked.Increment(ref _captureEpoch);
            framer.Reset();
            try { endpoint?.Dispose(); }
            catch (Exception error) { failure ??= error; }
            encoder?.Dispose();
            Volatile.Write(ref _peak, 0);
            Volatile.Write(ref _recovering, 0);
            _frames.Writer.TryComplete(failure);
            if (failure is null) _done.TrySetResult();
            else _done.TrySetException(failure);
        }

        // Called synchronously by the framer after the current settings and epoch are set.
        void EncodeFrame(ReadOnlySpan<short> samples, long timestamp)
        {
            long frameSequence = checked(++sequence);
            if (IsStaleCapture(timestamp, CaptureClock100Ns()))
            {
                Interlocked.Increment(ref _staleDrops);
                return;
            }
            var frame = new MicrophoneFrame(frameSequence, timestamp, encoder!.Encode(samples));
            if (!_frames.Writer.TryWrite((frame, active!, packetEpoch, Stopwatch.GetTimestamp())))
                Array.Clear(frame.Opus);
        }

        void Recover(Settings requested, Exception error)
        {
            Interlocked.Increment(ref _captureEpoch);
            Volatile.Write(ref _recovering, 1);
            Volatile.Write(ref _peak, 0);
            framer.Reset();
            var unavailable = endpoint;
            endpoint = null;
            unavailable?.Dispose();
            active = requested;
            recoveryStarted ??= Stopwatch.GetTimestamp();
            if (_stop.IsCancellationRequested || Volatile.Read(ref _settings).DeviceId != requested.DeviceId)
                return;
            var remaining = TimeSpan.FromSeconds(10) - Stopwatch.GetElapsedTime(recoveryStarted.Value);
            if (remaining <= TimeSpan.Zero)
                throw new MicrophoneDeviceUnavailableException(error);
            retry = Math.Min(retry + 1, 10);
            captureEvents[0].WaitOne(TimeSpan.FromMilliseconds(Math.Min(retry * 100, remaining.TotalMilliseconds)));
        }
    }

    private static long CaptureClock100Ns() =>
        checked((long)(Stopwatch.GetTimestamp() * (10_000_000d / Stopwatch.Frequency)));

    internal static bool IsStaleCapture(long timestamp100Ns, long now100Ns) =>
        now100Ns >= timestamp100Ns && now100Ns - timestamp100Ns > TimeSpan.TicksPerMillisecond * 100;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        int sender = Interlocked.Exchange(ref _sendStarted, 2);
        try
        {
            await _stop.CancelAsync();
            await Completion;
        }
        finally
        {
            if (sender == 1) await _sendDone.Task;
            while (_frames.Reader.TryRead(out var queued)) Array.Clear(queued.Frame.Opus);
            _stop.Dispose();
        }
    }
}
