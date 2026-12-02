using System.Diagnostics;
using System.Threading.Channels;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

/// <summary>Owns WASAPI and an Opus encoder for one explicitly started microphone stream.</summary>
public sealed class MicrophoneCaptureWorker : IAsyncDisposable
{
    sealed record Settings(string? DeviceId, int Bitrate, double Gain, bool Muted);
    readonly CancellationTokenSource stop;
    readonly Channel<(MicrophoneFrame Frame, Settings Settings, long CapturedAt)> frames = Channel.CreateBounded<(MicrophoneFrame, Settings, long)>(
        new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
    readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Settings settings;
    double peak;
    int disposed, sendStarted;
    readonly TaskCompletionSource sendDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MicrophoneCaptureWorker(string? deviceId, int bitrate, CancellationToken lifetime)
    {
        ValidateBitrate(bitrate);
        settings = new(deviceId, bitrate, 1, false);
        stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var worker = new Thread(Capture) { IsBackground = true, Name = "RelaxDesk microphone" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    public Task Completion => done.Task;
    public double Peak => Volatile.Read(ref peak);
    public void SelectDevice(string? id) => Change(value => value with { DeviceId = id });
    public void SetBitrate(int bitrate)
    {
        ValidateBitrate(bitrate);
        Change(value => value with { Bitrate = bitrate });
    }

    public void SetGain(double gain, bool muted)
    {
        if (!double.IsFinite(gain) || gain is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(gain));
        Change(value => value with { Gain = gain, Muted = muted });
    }

    void Change(Func<Settings, Settings> change)
    {
        Settings previous;
        do { previous = Volatile.Read(ref settings); }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref settings, change(previous), previous), previous));
    }

    static void ValidateBitrate(int bitrate)
    {
        if (bitrate is < 6000 or > 128000) throw new ArgumentOutOfRangeException(nameof(bitrate));
    }

    // stream is supplied by the session attachment. The worker never owns the
    // screen session or a connection shared with unrelated resources.
    public async Task Send(Stream stream, CancellationToken cancellation)
    {
        if (Interlocked.CompareExchange(ref sendStarted, 1, 0) != 0)
            throw new InvalidOperationException("Microphone capture supports one attached stream");
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellation);
            await foreach (var queued in frames.Reader.ReadAllAsync(linked.Token))
            {
                // A switch/mute invalidates frames already queued before the
                // setting change. A write that already began may finish.
                if (!ReferenceEquals(queued.Settings, Volatile.Read(ref settings)) ||
                    Stopwatch.GetElapsedTime(queued.CapturedAt) > TimeSpan.FromMilliseconds(100))
                    continue;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                deadline.CancelAfter(TimeSpan.FromMilliseconds(250));
                await MicrophoneProtocol.Write(stream, queued.Frame, deadline.Token);
            }
        }
        finally
        {
            try { await stop.CancelAsync(); }
            finally { sendDone.TrySetResult(); }
        }
    }

    void Capture()
    {
        WindowsAudio? endpoint = null;
        MicrophoneOpusEncoder? encoder = null;
        var framer = new MicrophonePcmFramer();
        Settings? active = null;
        long sequence = 0, lastCheck = 0;
        int retry = 0;
        Exception? failure = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var requested = Volatile.Read(ref settings);
                try
                {
                    bool deviceChanged = active is null || active.DeviceId != requested.DeviceId;
                    if (deviceChanged) retry = 0;
                    long now = Stopwatch.GetTimestamp();
                    if (endpoint is not null && Stopwatch.GetElapsedTime(lastCheck, now) >= TimeSpan.FromMilliseconds(250))
                    {
                        deviceChanged |= !endpoint.IsDefaultDevice();
                        lastCheck = now;
                    }
                    bool reopen = endpoint is null || deviceChanged;
                    if (reopen)
                    {
                        endpoint?.Dispose();
                        endpoint = null;
                        framer.Reset();
                        endpoint = WindowsAudio.OpenMicrophone(requested.DeviceId);
                        lastCheck = now;
                    }
                    if (encoder is null || reopen || active?.Muted != requested.Muted)
                    {
                        encoder?.Dispose();
                        encoder = null;
                        framer.Reset();
                        encoder = new MicrophoneOpusEncoder(requested.Bitrate);
                    }
                    else if (active?.Bitrate != requested.Bitrate) encoder.SetBitrate(requested.Bitrate);
                    active = requested;
                    if (endpoint!.ReadMicrophone() is { } packet)
                    {
                        retry = 0;
                        Volatile.Write(ref peak, framer.Append(packet.Samples, packet.Timestamp100ns, packet.Discontinuity,
                            requested.Gain, requested.Muted, (samples, timestamp) =>
                            {
                                var frame = new MicrophoneFrame(checked(++sequence), timestamp, encoder.Encode(samples));
                                frames.Writer.TryWrite((frame, requested, Stopwatch.GetTimestamp()));
                            }));
                    }
                    else stop.Token.WaitHandle.WaitOne(4);
                }
                catch (System.Runtime.InteropServices.COMException error) when (unchecked((uint)error.HResult) is
                    0x88890004 or 0x88890010 or 0x80070490)
                {
                    endpoint?.Dispose();
                    endpoint = null;
                    if (++retry > 3) throw;
                    active = requested;
                    Volatile.Write(ref peak, 0);
                    stop.Token.WaitHandle.WaitOne(retry * 100);
                }
            }
        }
        catch (Exception error) { failure = error; }
        finally
        {
            try { endpoint?.Dispose(); }
            catch (Exception error) { failure ??= error; }
            encoder?.Dispose();
            Volatile.Write(ref peak, 0);
            frames.Writer.TryComplete(failure);
            if (failure is null) done.TrySetResult();
            else done.TrySetException(failure);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        int sender = Interlocked.Exchange(ref sendStarted, 2);
        try
        {
            await stop.CancelAsync();
            await Completion;
        }
        finally
        {
            if (sender == 1) await sendDone.Task;
            stop.Dispose();
        }
    }
}
