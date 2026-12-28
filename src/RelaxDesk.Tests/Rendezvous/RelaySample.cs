#if WINDOWS
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Tests.Rendezvous;

// A single approved synthetic Host and Viewer share the Windows QPC clock.
// Record decoded frames, not renderer submissions or input-to-display latency.
internal sealed class RelaySample : IDisposable
{
    private readonly string _mode;
    private readonly MeterListener _meter = new();
    private long _udp, _wss, _last, _lastSequence, _payload;
    private int _quicFrames, _fallbacks, _lossFallbacks;
    private bool _onQuic;
    private double _firstMs, _upgradeMs, _freezeMs;
    private readonly List<double> _age = [];
    private readonly List<double> _input = [];
    private readonly List<long> _missing = [];
    private byte[]? _pixels;

    internal RelaySample(string mode)
    {
        _mode = mode;
        _meter.InstrumentPublished = (item, meter) =>
        {
            if (item.Name is "relaxdesk.relay.forwarded_bytes" or "relaxdesk.relay.udp.forwarded_bytes")
                meter.EnableMeasurementEvents(item);
        };
        _meter.SetMeasurementEventCallback<long>((item, bytes, _, _) =>
        {
            if (item.Name == "relaxdesk.relay.forwarded_bytes") Interlocked.Add(ref _wss, bytes);
            else Interlocked.Add(ref _udp, bytes);
        });
        _meter.Start();
    }

    internal void Observe(SessionClient viewer, MediaFrame frame, long approved)
    {
        if (frame.Sequence <= _lastSequence || frame.Codec != MediaCodec.DeflateBgra)
            throw new IOException($"Unexpected comparison frame {frame.Sequence} {frame.Codec}");
        _pixels ??= new byte[checked(frame.Width * frame.Height * 4)];
        DeflateBgra.Decode(frame, _pixels);
        long now = Stopwatch.GetTimestamp();
        var expected = CodecVerification.Pattern(frame.Width, frame.Height, (int)((frame.Sequence - 1) % 200));
        if (!_pixels.AsSpan().SequenceEqual(expected)) throw new IOException("Comparison frame pixels changed");
        for (long i = _lastSequence + 1; i < frame.Sequence && i <= 180; i++) _missing.Add(i);
        long captured = CaptureMetadataCodec.Decode(frame.Metadata).Timestamp;
        if (captured <= 0 || captured > now) throw new IOException("Missing shared capture clock");
        _age.Add(Stopwatch.GetElapsedTime(captured, now).TotalMilliseconds);
        _payload += frame.Data.Length;
        viewer.ConfirmVideoPath(frame);
        var paths = viewer.ReadConfirmedPaths();
        if (paths is not { Control: SessionPath.Relay, Video: SessionPath.Relay or SessionPath.RelayQuic })
            throw new IOException("Unexpected comparison path");
        if (_last == 0) _firstMs = Stopwatch.GetElapsedTime(approved, now).TotalMilliseconds;
        else
        {
            double gap = Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds;
            if (gap > 250) _freezeMs += gap;
        }
        _last = now;
        _lastSequence = frame.Sequence;
        bool quic = paths.Value.Video == SessionPath.RelayQuic;
        if (quic)
        {
            if (_quicFrames == 0) _upgradeMs = Stopwatch.GetElapsedTime(approved, now).TotalMilliseconds;
            ++_quicFrames;
        }
        if (!quic && _onQuic)
        {
            ++_fallbacks;
            if (viewer.VideoFallback == "udp-persistent-loss") ++_lossFallbacks;
        }
        _onQuic = quic;
    }

    internal async Task Measure(SessionClient viewer, MediaFrame frame, Packet? offer, long approved, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        if (viewer.SupportsQuicRecovery != (_mode == "quic"))
            throw new IOException("Unexpected Relay recovery negotiation");
        long sequence = 3;
        Task<Packet>? probe = null;
        void StartProbe(Packet packet)
        {
            if (_mode != "quic" || packet.Kind != QuicRecoveryProtocol.RelayOfferKind || probe is not null)
                throw new IOException("Unexpected recovery offer during comparison");
            probe = viewer.ProbeQuicRecovery(packet, token);
        }
        if (offer is not null) StartProbe(offer);
        async Task Ping(long display)
        {
            long sent = Stopwatch.GetTimestamp();
            await viewer.WriteControl(InputProtocol.Encode(new("move"), ++sequence, display), token);
            await viewer.WriteControl(new("ping-v2", ++sequence), token);
            while (true)
            {
                var answer = await viewer.ReadControl(token);
                if (answer.Kind == "pong-v2" && answer.Sequence == sequence) break;
                if (answer.Kind == QuicRecoveryProtocol.RelayOfferKind) StartProbe(answer);
            }
            _input.Add(Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
        }

        // A delayed control response must not pause the video reader. One outstanding
        // request at a time keeps a congested connection from queuing input probes.
        Task? ping = null;
        long nextInput = 1;
        while (frame.Sequence < 180)
        {
            if (ping?.IsCompleted == true)
            {
                await ping;
                ping = null;
            }
            if (ping is null && probe?.IsCompleted == true)
            {
                await viewer.WriteControl(await probe, token);
                probe = null;
            }
            if (ping is null && frame.Sequence >= nextInput)
            {
                ping = Ping(frame.DisplayGeneration);
                nextInput = frame.Sequence + 6;
            }
            frame = await viewer.Video.Read(token);
            Observe(viewer, frame, approved);
        }
        if (ping is not null) await ping;
        if (probe is not null || _input.Count == 0 ||
            (_mode == "quic" ? _quicFrames == 0 || _udp == 0 : _quicFrames != 0 || _udp != 0))
            throw new IOException("Incomplete comparison or wrong UDP traffic");
        double seconds = (Stopwatch.GetElapsedTime(approved, _last).TotalMilliseconds - _firstMs) / 1000;
        var statistics = viewer.ReadVideoNetworkStatistics();
        Console.WriteLine("RELAY_SAMPLE " + JsonSerializer.Serialize(new
        {
            mode = _mode, frame.Width, frame.Height, first_ms = _firstMs, upgrade_ms = _upgradeMs,
            decoded = _age.Count, last_sequence = frame.Sequence, quic_frames = _quicFrames, fallbacks = _fallbacks,
            loss_fallbacks = _lossFallbacks,
            fps = (_age.Count - 1) / seconds, freeze_ms = _freezeMs, age_p95_ms = P(_age, .95), age_p99_ms = P(_age, .99),
            inputs = _input.Count, input_p95_ms = P(_input, .95), payload_bytes = _payload,
            missing = _missing, discarded = statistics?.Frames.DiscardedAssemblies, queue_drops = statistics?.Quic?.ReceiverQueueDrops,
            forwarded_wss = Interlocked.Read(ref _wss), forwarded_udp = Interlocked.Read(ref _udp)
        }));
    }

    private static double P(List<double> values, double p) =>
        values.Order().ElementAt((int)Math.Ceiling(values.Count * p) - 1);
    public void Dispose() => _meter.Dispose();
}
#endif
