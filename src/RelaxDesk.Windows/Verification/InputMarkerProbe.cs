using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Verification;

// The Viewer and synthetic TLS peer run in one process. The only association
// between input and presentation is the visible code decoded from NV12 luma.
internal sealed class InputMarkerProbe(string client, Func<nint> focus)
{
    internal const int Width = 1280, Height = 720;
    private const int Warmup = 10, Count = 100, Total = Count + Warmup;
    private readonly Channel<(int Id, long Time, long Frame)> _markers = Channel.CreateUnbounded<(int, long, long)>();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _duplicates, _timeouts, _missing;
    private int _last = -1, _requested, _marker, _released, _samples;

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll")]
    private static extern nint GetFocus();
    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hwnd, int message, nint key, nint flags);

    internal void Observed(uint bits, long time, long frame)
    {
        int id = (int)(bits & 255);
        if ((bits >> 8) != (id ^ 255)) throw new InvalidDataException("Marker complement mismatch");
        _samples++;
        if (id == _last) return;
        if (id != _last + 1) throw new InvalidDataException($"Nonconsecutive marker {_last} to {id}");
        _last = id;
        _markers.Writer.TryWrite((id, time, frame));
    }

    private static int Key(int id) => 0x76 + (id & 1); // F7 / F8

    private async Task Receive(Stream control, CancellationToken ct)
    {
        int next = 1;
        bool down = false;
        while (true)
        {
            var packet = await SessionControl.Read(control, ct).ConfigureAwait(false);
            if (packet.Kind == "display-ready-v2" && packet.DisplayGeneration == 1) _ready.TrySetResult();
            if (packet.Kind == "ping-v2") await Wire.Write(control, new("pong-v2", packet.Sequence), ct).ConfigureAwait(false);
            if (packet.Input is not { Kind: "key" } key) continue;
            if (key.VirtualKey != Key(next) || key.Up != down || key.Repeat || key.RepeatCount != 1 ||
                packet.DisplayGeneration != 1 || Volatile.Read(ref _requested) != next)
            {
                if (key.Up == down && key.VirtualKey != Key(next)) _missing++;
                else _duplicates++;
                throw new IOException($"Duplicate or out-of-order input at {next}");
            }
            if (down) Volatile.Write(ref _released, next++);
            else Volatile.Write(ref _marker, next);
            down = !down;
        }
    }

    private void Produce(Stream video, CancellationToken ct)
    {
        // One MTA owns the encoder. Keep rendering while the marker is unchanged
        // so pairing with the next frame instead of its pixels would be wrong.
        const int fps = 60;
        using var encoder = new H264Encoder(null, Width, Height, hardware: true, fps: fps, bitrate: 8_000_000);
        if (!encoder.Hardware) throw new NotSupportedException("Hardware H.264 encoding required");
        byte[] pixels = new byte[Width * Height * 4];
        var metadata = MediaProtocol.EmptyCaptureMetadata();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; !ct.IsCancellationRequested; i++)
        {
            var delay = TimeSpan.FromSeconds((double)i / fps) - Stopwatch.GetElapsedTime(start);
            if (delay > TimeSpan.Zero && ct.WaitHandle.WaitOne(delay)) break;
            if (delay < TimeSpan.FromMilliseconds(-50))
                start = Stopwatch.GetTimestamp() - (long)i * Stopwatch.Frequency / fps;
            int id = Volatile.Read(ref _marker);
            int bits = id | ((id ^ 255) << 8);
            for (int y = 0; y < 32; ++y)
                for (int cell = 0; cell < 16; ++cell)
                    pixels.AsSpan((y * Width + cell * 16) * 4, 64).Fill((byte)((bits >> cell & 1) == 1 ? 255 : 0));
            long timestamp = (long)i * TimeSpan.TicksPerSecond / fps;
            var encoded = encoder.EncodeBgra(pixels, timestamp, i % fps == 0);
            if (encoded is null || encoded.Timestamp != timestamp) throw new IOException("Delayed marker encoder");
            MediaProtocol.Write(video, new(MediaCodec.H264, i + 1, timestamp, Width, Height, encoded.KeyFrame,
                true, 0, 0, metadata, encoded.Data, 1, 1), ct).GetAwaiter().GetResult();
        }
    }

    internal async Task Run(Stream control, Stream video, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = stop.Token;
        var sender = Task.Factory.StartNew(() => Produce(video, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var receiver = Task.Run(() => Receive(control, ct), ct);
        var samples = new List<double>();
        var measure = Measure();
        try
        {
            Task terminal = await Task.WhenAny(sender, receiver, measure);
            await terminal;
            if (!measure.IsCompletedSuccessfully) throw new IOException("Synthetic peer stopped early");
            await Task.Delay(50, token);
            if (receiver.IsCompleted) await receiver;
            if (sender.IsCompleted) await sender;
            if (_released != Total || _last != Total) throw new IOException("Missing response or key release");
            samples.Sort();
            int observed = Volatile.Read(ref _samples);
            Console.WriteLine("input_result " + JsonSerializer.Serialize(new
            {
                client, pid = Environment.ProcessId, renderer = "d3d11", full_frame_readback_bytes = 0,
                count = samples.Count, warmup = Warmup, p95_ms = samples[94], submitted = observed,
                roi_bytes = observed * 768L, timeouts = _timeouts, missing = _missing,
                duplicates = _duplicates, frequency = Stopwatch.Frequency
            }));
        }
        finally
        {
            await stop.CancelAsync();
            if (samples.Count != Count || _duplicates + _missing + _timeouts > 0)
                Console.Error.WriteLine($"input_failed issued={_requested} accepted={_marker} released={_released} observed={_last} timeouts={_timeouts} missing={_missing} duplicates={_duplicates}");
            await Task.WhenAll(sender, receiver, measure).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task Measure()
        {
            await _ready.Task.WaitAsync(ct);
            if ((await _markers.Reader.ReadAsync(ct)).Id != 0) throw new IOException("Initial marker missing");
            nint hwnd = focus();
            await Task.Delay(150, ct);
            for (int id = 1; id <= Total; ++id)
            {
                // Sweep the 60 Hz frame phase instead of firing at the same
                // offset immediately after every preceding submission.
                await Task.Delay(4 + id * 7 % 19, ct);
                if (hwnd == 0 || GetFocus() != hwnd || GetWindowThreadProcessId(hwnd, out uint owner) == 0 ||
                    owner != Environment.ProcessId) throw new IOException("Synthetic target lost keyboard focus");
                Volatile.Write(ref _requested, id);
                int key = Key(id), flags = ((0x41 + (id & 1)) << 16) | 1;
                long start = Stopwatch.GetTimestamp();
                SendMessageW(hwnd, 0x100, key, flags);
                SendMessageW(hwnd, 0x101, key, flags | unchecked((int)0xc0000000));
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    var observed = await _markers.Reader.ReadAsync(deadline.Token);
                    if (observed.Id != id || observed.Time < start) throw new IOException($"Unmatched marker {id}");
                    while (Volatile.Read(ref _released) != id) await Task.Delay(1, deadline.Token);
                    double ms = Stopwatch.GetElapsedTime(start, observed.Time).TotalMilliseconds;
                    if (id > Warmup) samples.Add(ms);
                    Console.WriteLine($"input_sample {id} {start} {observed.Time} {observed.Frame}");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _timeouts++;
                    if (_last < id || _released < id) _missing++;
                    throw new TimeoutException($"Missing marker or release id={id}, peer={_marker}, released={_released}, last={_last}");
                }
            }
        }
    }
}
