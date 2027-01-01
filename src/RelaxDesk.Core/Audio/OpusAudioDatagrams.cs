using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Audio;

public sealed class OpusAudioDatagrams
{
    public const string Capability = "system-audio-datagram-v2";
    private const uint Magic = 0x31424452; // RDB1
    private const int HeaderBytes = 32;
    private const long FrameDuration = 200_000; // 20 ms in 100 ns units
    private const int Capacity = 10;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Starvation = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan MaximumAge = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(20);
    private readonly object _sync = new();
    private readonly SemaphoreSlim _activity = new(0, 1);
    private readonly (long Sequence, Packet Packet, long Arrival)[] _pending = new (long, Packet, long)[Capacity];
    private int _pendingCount;
    private int _overTargetSlots, _consecutiveRepairs;
    private bool _resyncPending;
    private long _evicted, _resyncs, _decoded, _plc, _fec;
    private readonly ulong _streamId;
    private readonly int _budget;
    private readonly SemaphoreSlim _probes = new(0, 1);
    private OpusAudioDatagrams? _successor;
    private long _latestProbe, _sourceClockSequence, _sourceClockTimestamp;
    private double _sourcePacketMs = 20;
    private readonly IQuicDatagrams _carrier;
    private readonly byte[] _sendBuffer;
    private readonly byte[] _heartbeat = new byte[HeaderBytes];
    private readonly TimeProvider _clock;
    private long _lastArrival, _lastArrivalMedia, _lastMediaSequence, _lastMediaTimestamp, _expected, _firstArrival, _previousTimestamp;
    private long _start, _lastPlayed, _losses, _duplicates, _reordered, _expired;
    private double _jitterMs, _targetMs = 40, _appliedTargetMs = 40;
    private TimeSpan _slotInterval = Period;
    private bool _haveArrival, _started, _playing, _retired;

    public readonly record struct Packet(long Sequence, long Timestamp, bool Discontinuity, byte[] Payload, byte[]? Repair = null);
    public readonly record struct Statistics(long Lost, long Duplicate, long Reordered, long Expired, double TargetMs, int BufferedMs,
        long Evicted, long Resyncs, long Decoded, long Plc, long Fec)
    {
        public double DirectDecodePercent => Decoded * 100d / Math.Max(1, Decoded + Plc + Fec);
    }

    public OpusAudioDatagrams(IQuicDatagrams carrier, int budget, string ticket, TimeProvider? clock = null)
    {
        if (!QuicDatagramAttachment.ValidBudget(budget)) throw new ArgumentOutOfRangeException(nameof(budget));
        _carrier = carrier;
        _budget = budget;
        MaximumPayloadBytes = Math.Min(budget - HeaderBytes, SystemAudioFormat.MaximumOpusBytes);
        _clock = clock ?? TimeProvider.System;
        _streamId = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.ASCII.GetBytes(ticket)));
        _sendBuffer = new byte[budget];
        WritePrefix(_sendBuffer);
        WritePrefix(_heartbeat);
    }

    public static bool CanCarry(int budget, int bitrate) => bitrate != 0 &&
        budget >= (bitrate == 256_000 ? 768 : QuicMediaAttachment.MinDatagramBytes);

    public OpusAudioDatagrams CreateGeneration(string ticket) => new(_carrier, _budget, ticket, _clock);

    internal void RouteTo(OpusAudioDatagrams path) => Volatile.Write(ref _successor, path);

    public async ValueTask SendProbe(int number, CancellationToken ct)
    {
        byte[] probe = new byte[HeaderBytes + MaximumPayloadBytes];
        WritePrefix(probe);
        BinaryPrimitives.WriteInt64LittleEndian(probe.AsSpan(12), number);
        BinaryPrimitives.WriteUInt32LittleEndian(probe.AsSpan(28), 2);
        await _carrier.SendAsync(probe, ct);
    }

    internal async Task WaitForProbe(int number, CancellationToken ct)
    {
        while (Interlocked.Read(ref _latestProbe) < number)
        {
            if (!await _probes.WaitAsync(AudioRecoveryProtocol.ProbeTimeout, ct))
                throw new IOException("Audio datagram probe expired");
        }
    }

    public int MaximumPayloadBytes { get; }

    private void WritePrefix(Span<byte> data)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(data, Magic);
        BinaryPrimitives.WriteUInt64LittleEndian(data[4..], _streamId);
    }

    public ValueTask SendHeartbeat(CancellationToken ct) => _carrier.SendAsync(_heartbeat, ct);

    public ValueTask Send(ReadOnlyMemory<byte> opus, long sequence, long timestamp, bool discontinuity, CancellationToken ct)
    {
        if (sequence <= 0 || timestamp < 0 || opus.IsEmpty || opus.Length > MaximumPayloadBytes)
            throw new InvalidDataException("Invalid audio datagram");
        BinaryPrimitives.WriteInt64LittleEndian(_sendBuffer.AsSpan(12), sequence);
        BinaryPrimitives.WriteInt64LittleEndian(_sendBuffer.AsSpan(20), timestamp);
        BinaryPrimitives.WriteUInt32LittleEndian(_sendBuffer.AsSpan(28), discontinuity ? 1u : 0u);
        opus.Span.CopyTo(_sendBuffer.AsSpan(HeaderBytes));
        return _carrier.SendAsync(_sendBuffer.AsMemory(0, HeaderBytes + opus.Length), ct);
    }

    // The video channel remains the sole reader of the native receive buffer.
    public async ValueTask<ReadOnlyMemory<byte>> ReceiveVideo(CancellationToken ct)
    {
        while (true)
        {
            var data = await _carrier.ReceiveAsync(ct);
            if (!Dispatch(data.Span)) return data;
        }
    }

    internal async Task DrainAfterVideoFallback(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var data = await _carrier.ReceiveAsync(ct);
                Dispatch(data.Span);
            }
        }
        catch (Exception error) when (QuicDatagramAttachment.Recoverable(error) || error is ObjectDisposedException)
        {
            Retire();
            Volatile.Read(ref _successor)?.Retire();
        }
    }

    private bool ContainsPending(long sequence)
    {
        for (int i = 0; i < _pendingCount; i++)
            if (_pending[i].Sequence == sequence) return true;
        return false;
    }

    private void RemoveFirstPending()
    {
        _pendingCount--;
        if (_pendingCount > 0)
            Array.Copy(_pending, 1, _pending, 0, _pendingCount);
        _pending[_pendingCount] = default;
    }

    // Local eviction advances the playout cursor. Never spend another 20 ms
    // concealing a packet we intentionally removed to reduce latency.
    private void EvictOldest()
    {
        var first = _pending[0];
        RecordEviction(first.Sequence, first.Packet.Discontinuity);
        RemoveFirstPending();
    }

    private void RecordEviction(long sequence, bool discontinuity)
    {
        if (_expected > 0 && !discontinuity)
            _losses += sequence - _expected;
        _expected = sequence + 1;
        _resyncPending = true;
        _expired++;
        _evicted++;
    }

    private void InsertPending(long sequence, Packet packet, long arrival)
    {
        int index = _pendingCount;
        while (index > 0 && _pending[index - 1].Sequence > sequence)
        {
            _pending[index] = _pending[index - 1];
            index--;
        }
        _pending[index] = (sequence, packet, arrival);
        _pendingCount++;
    }

    internal bool Dispatch(ReadOnlySpan<byte> data)
    {
        if (data.Length < sizeof(uint) || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic) return false;
        var route = Volatile.Read(ref _successor);
        if (route is not null) return route.Dispatch(data);
        if (data.Length < HeaderBytes || data.Length > HeaderBytes + MaximumPayloadBytes ||
            BinaryPrimitives.ReadUInt64LittleEndian(data[4..]) != _streamId) return true;
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(data[12..]);
        long timestamp = BinaryPrimitives.ReadInt64LittleEndian(data[20..]);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data[28..]);
        bool empty = data.Length == HeaderBytes;
        if (flags == 2 && data.Length == HeaderBytes + MaximumPayloadBytes)
        {
            lock (_sync)
            {
                if (!_retired && timestamp == 0 && sequence == _latestProbe + 1 && sequence <= AudioRecoveryProtocol.ProbeCount)
                {
                    Interlocked.Exchange(ref _latestProbe, sequence);
                    if (_probes.CurrentCount == 0) _probes.Release();
                }
            }
            return true;
        }
        if (empty ? sequence != 0 || timestamp != 0 || flags != 0 : sequence <= 0 ||
            sequence == long.MaxValue || timestamp < 0 || timestamp > long.MaxValue - FrameDuration || flags > 1) return true;
        lock (_sync)
        {
            if (_retired) return true;
            long now = _clock.GetTimestamp();
            if (empty)
            {
                _lastArrival = now;
                _haveArrival = true;
                return true;
            }
            if (ContainsPending(sequence)) { _duplicates++; return true; }
            if (sequence < _expected) { _expired++; return true; }
            if (sequence < _lastMediaSequence) _reordered++;
            else
            {
                if (flags == 0 && sequence == _lastMediaSequence + 1 && _lastMediaSequence != 0 && timestamp >= _lastMediaTimestamp)
                {
                    double arrival = _clock.GetElapsedTime(_lastArrivalMedia, now).TotalMilliseconds;
                    double media = (timestamp - _lastMediaTimestamp) / 10000d;
                    _jitterMs += (Math.Abs(arrival - media) - _jitterMs) / 16;
                    double desired = Math.Clamp(20 + 4 * _jitterMs, 20, 120);
                    _targetMs += Math.Clamp(desired - _targetMs, -1.0, 3);
                }
                ObserveSourceClock(sequence, timestamp, flags == 1);
                _lastArrivalMedia = now;
                _lastMediaSequence = sequence;
                _lastMediaTimestamp = timestamp;
            }
            _lastArrival = now;
            _haveArrival = true;
            switch (_pendingCount)
            {
                case 0:
                {
                    _firstArrival = now;
                    if (_activity.CurrentCount == 0) _activity.Release();
                    if (_playing && _clock.GetElapsedTime(_lastPlayed, now) >= Starvation)
                        _playing = false;
                    break;
                }
                case >= Capacity:
                    if (sequence < _pending[0].Sequence)
                    {
                        RecordEviction(sequence, flags == 1);
                        return true;
                    }
                    EvictOldest();
                    break;
            }

            InsertPending(sequence, new(sequence, timestamp, flags == 1, data[HeaderBytes..].ToArray()), now);
        }
        return true;
    }

    private void ObserveSourceClock(long sequence, long timestamp, bool boundary)
    {
        if (boundary || _sourceClockSequence == 0 || timestamp < _sourceClockTimestamp)
        {
            _sourceClockSequence = sequence;
            _sourceClockTimestamp = timestamp;
            _sourcePacketMs = 20;
            return;
        }
        long packets = sequence - _sourceClockSequence;
        if (packets < 100) return;
        double measuredMs = (timestamp - _sourceClockTimestamp) / (10_000d * packets);
        if (Math.Abs(measuredMs - 20) <= 0.06)
            _sourcePacketMs += (Math.Clamp(measuredMs, 19.96, 20.04) - _sourcePacketMs) * 0.25;
        _sourceClockSequence = sequence;
        _sourceClockTimestamp = timestamp;
    }

    internal void RecordDecode(bool direct, bool fec)
    {
        lock (_sync)
        {
            if (direct) _decoded++;
            else if (fec) _fec++;
            else _plc++;
        }
    }

    public Statistics ReadStatistics()
    {
        lock (_sync) return new(_losses, _duplicates, _reordered, _expired, _targetMs, _pendingCount * 20,
            _evicted, _resyncs, _decoded, _plc, _fec);
    }

    public void Retire()
    {
        lock (_sync)
        {
            _retired = true;
            Array.Clear(_pending, 0, _pendingCount);
            _pendingCount = 0;
            if (_activity.CurrentCount == 0) _activity.Release();
        }
    }

    public async ValueTask<Packet> Read(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan wait;
            bool noPackets;
            lock (_sync)
            {
                long now = _clock.GetTimestamp();
                if (!_started) { _start = now; _started = true; }
                TimeSpan remaining = Timeout - _clock.GetElapsedTime(_haveArrival ? _lastArrival : _start, now);
                if (_retired || remaining <= TimeSpan.Zero)
                    throw new IOException("Audio datagram path stopped receiving packets");
                if (TryTake(now, out Packet packet)) return packet;

                noPackets = _pendingCount == 0;
                wait = noPackets ? remaining : _playing
                    ? _slotInterval - _clock.GetElapsedTime(_lastPlayed, now)
                    : TimeSpan.FromMilliseconds(_targetMs) - _clock.GetElapsedTime(_firstArrival, now);
            }
            if (noPackets) await _activity.WaitAsync(wait, ct);
            else await Task.Delay(wait < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : wait, _clock, ct);
        }
    }

    internal bool TryTake(long now, out Packet packet)
    {
        packet = default;
        while (_pendingCount != 0 && _clock.GetElapsedTime(_pending[0].Arrival, now) > MaximumAge)
            EvictOldest();
        if (_pendingCount == 0)
        {
            _overTargetSlots = 0;
            if (_playing && _clock.GetElapsedTime(_lastPlayed, now) >= Starvation)
                _playing = false;
            return false;
        }

        if (_playing ? _clock.GetElapsedTime(_lastPlayed, now) < _slotInterval :
            _clock.GetElapsedTime(_firstArrival, now).TotalMilliseconds < _targetMs)
            return false;

        // Allow short bursts. After overflow or three persistently overfull
        // slots retain the target lead plus the frame about to be consumed.
        int keep = (int)Math.Ceiling(_targetMs / 20) + 1;
        _overTargetSlots = _pendingCount >= keep + 3 ? _overTargetSlots + 1 : 0;
        if (_resyncPending || _overTargetSlots >= 3)
        {
            while (_pendingCount > keep) EvictOldest();
            _overTargetSlots = 0;
        }

        var first = _pending[0];
        bool stalled = _consecutiveRepairs >= 3 && first.Sequence > _expected;
        bool reset = !_playing || _resyncPending || stalled || first.Packet.Discontinuity || first.Sequence - _expected > 3 ||
            first.Packet.Timestamp < _previousTimestamp;
        if (!reset && first.Sequence > _expected)
        {
            _previousTimestamp += FrameDuration;
            packet = new(_expected, _previousTimestamp, false, [], first.Sequence == _expected + 1 ? first.Packet.Payload : null);
            _expected++;
            _losses++;
            _consecutiveRepairs++;
        }
        else
        {
            RemoveFirstPending();
            if (_resyncPending || stalled) _resyncs++;
            _resyncPending = false;
            _consecutiveRepairs = 0;
            if (reset && _expected > 0 && !first.Packet.Discontinuity) _losses += first.Sequence - _expected;
            packet = first.Packet with { Discontinuity = reset };
            _expected = first.Sequence + 1;
            _previousTimestamp = first.Packet.Timestamp;
        }
        _lastPlayed = _playing && _clock.GetElapsedTime(_lastPlayed, now) < 2 * Period
            ? _lastPlayed + (long)(_slotInterval.TotalSeconds * _clock.TimestampFrequency) : now;

        // Change playout lead gradually while the endpoint consumes its own queue.
        // Resume a new burst at the current target after a silence or starvation.
        if (!_playing) _appliedTargetMs = _targetMs;
        double adjustment = Math.Clamp(_targetMs - _appliedTargetMs, -0.5, 0.25);
        _appliedTargetMs += adjustment;
        _slotInterval = TimeSpan.FromMilliseconds(_sourcePacketMs + adjustment);
        _playing = true;
        return true;
    }
}
