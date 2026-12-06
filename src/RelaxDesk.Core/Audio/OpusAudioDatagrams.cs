using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RelaxDesk.Core;

public sealed class OpusAudioDatagrams
{
    public const string Capability = "system-audio-datagram-v2";
    const uint Magic = 0x31424452; // RDB1
    const int HeaderBytes = 32;
    const long FrameDuration = 200_000; // 20 ms in 100 ns units
    const int Capacity = 10;
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    static readonly TimeSpan Starvation = TimeSpan.FromMilliseconds(60);
    static readonly TimeSpan MaximumAge = TimeSpan.FromMilliseconds(200);
    static readonly TimeSpan Period = TimeSpan.FromMilliseconds(20);
    readonly object sync = new();
    readonly SemaphoreSlim activity = new(0, 1);
    readonly SortedDictionary<long, (Packet Packet, long Arrival)> pending = new();
    readonly ulong streamId;
    readonly int budget;
    readonly SemaphoreSlim probes = new(0, 1);
    OpusAudioDatagrams? successor;
    long latestProbe, sourceClockSequence, sourceClockTimestamp;
    double sourcePacketMs = 20;
    readonly IQuicDatagrams carrier;
    readonly byte[] sendBuffer;
    readonly byte[] heartbeat = new byte[HeaderBytes];
    readonly TimeProvider clock;
    long lastArrival, lastArrivalMedia, lastMediaSequence, lastMediaTimestamp, expected, firstArrival, previousTimestamp;
    long start, lastPlayed, losses, duplicates, reordered, expired;
    double jitterMs, targetMs = 40, appliedTargetMs = 40;
    TimeSpan slotInterval = Period;
    bool haveArrival, started, playing, retired;

    public readonly record struct Packet(long Sequence, long Timestamp, bool Discontinuity, byte[] Payload, byte[]? Repair = null);
    public readonly record struct Statistics(long Lost, long Duplicate, long Reordered, long Expired, double TargetMs, int BufferedMs);

    public OpusAudioDatagrams(IQuicDatagrams carrier, int budget, string ticket, TimeProvider? clock = null)
    {
        if (!QuicDatagramAttachment.ValidBudget(budget)) throw new ArgumentOutOfRangeException(nameof(budget));
        this.carrier = carrier;
        this.budget = budget;
        MaximumPayloadBytes = Math.Min(budget - HeaderBytes, SystemAudioFormat.MaximumOpusBytes);
        this.clock = clock ?? TimeProvider.System;
        streamId = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.ASCII.GetBytes(ticket)));
        sendBuffer = new byte[budget];
        WritePrefix(sendBuffer);
        WritePrefix(heartbeat);
    }

    public static bool CanCarry(int budget, int bitrate) => bitrate != 0 &&
        budget >= (bitrate == 256_000 ? 768 : QuicMediaAttachment.MinDatagramBytes);

    public OpusAudioDatagrams CreateGeneration(string ticket) => new(carrier, budget, ticket, clock);

    internal void RouteTo(OpusAudioDatagrams path) => Volatile.Write(ref successor, path);

    public async ValueTask SendProbe(int number, CancellationToken ct)
    {
        byte[] probe = new byte[HeaderBytes + MaximumPayloadBytes];
        WritePrefix(probe);
        BinaryPrimitives.WriteInt64LittleEndian(probe.AsSpan(12), number);
        BinaryPrimitives.WriteUInt32LittleEndian(probe.AsSpan(28), 2);
        await carrier.SendAsync(probe, ct);
    }

    internal async Task WaitForProbe(int number, CancellationToken ct)
    {
        while (Interlocked.Read(ref latestProbe) < number)
        {
            if (!await probes.WaitAsync(AudioRecoveryProtocol.ProbeTimeout, ct))
                throw new IOException("Audio datagram probe expired");
        }
    }

    public int MaximumPayloadBytes { get; }

    void WritePrefix(Span<byte> data)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(data, Magic);
        BinaryPrimitives.WriteUInt64LittleEndian(data[4..], streamId);
    }

    public ValueTask SendHeartbeat(CancellationToken ct) => carrier.SendAsync(heartbeat, ct);

    public ValueTask Send(ReadOnlyMemory<byte> opus, long sequence, long timestamp, bool discontinuity, CancellationToken ct)
    {
        if (sequence <= 0 || timestamp < 0 || opus.IsEmpty || opus.Length > MaximumPayloadBytes)
            throw new InvalidDataException("Invalid audio datagram");
        BinaryPrimitives.WriteInt64LittleEndian(sendBuffer.AsSpan(12), sequence);
        BinaryPrimitives.WriteInt64LittleEndian(sendBuffer.AsSpan(20), timestamp);
        BinaryPrimitives.WriteUInt32LittleEndian(sendBuffer.AsSpan(28), discontinuity ? 1u : 0u);
        opus.Span.CopyTo(sendBuffer.AsSpan(HeaderBytes));
        return carrier.SendAsync(sendBuffer.AsMemory(0, HeaderBytes + opus.Length), ct);
    }

    // The video channel remains the sole reader of the native receive buffer.
    public async ValueTask<ReadOnlyMemory<byte>> ReceiveVideo(CancellationToken ct)
    {
        while (true)
        {
            var data = await carrier.ReceiveAsync(ct);
            if (!Dispatch(data.Span)) return data;
        }
    }

    internal async Task DrainAfterVideoFallback(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var data = await carrier.ReceiveAsync(ct);
                Dispatch(data.Span);
            }
        }
        catch (Exception error) when (QuicDatagramAttachment.Recoverable(error) || error is ObjectDisposedException)
        {
            Retire();
            Volatile.Read(ref successor)?.Retire();
        }
    }

    internal bool Dispatch(ReadOnlySpan<byte> data)
    {
        if (data.Length < sizeof(uint) || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic) return false;
        var route = Volatile.Read(ref successor);
        if (route is not null) return route.Dispatch(data);
        if (data.Length < HeaderBytes || data.Length > HeaderBytes + MaximumPayloadBytes ||
            BinaryPrimitives.ReadUInt64LittleEndian(data[4..]) != streamId) return true;
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(data[12..]);
        long timestamp = BinaryPrimitives.ReadInt64LittleEndian(data[20..]);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data[28..]);
        bool empty = data.Length == HeaderBytes;
        if (flags == 2 && data.Length == HeaderBytes + MaximumPayloadBytes)
        {
            lock (sync)
            {
                if (!retired && timestamp == 0 && sequence == latestProbe + 1 && sequence <= AudioRecoveryProtocol.ProbeCount)
                {
                    Interlocked.Exchange(ref latestProbe, sequence);
                    if (probes.CurrentCount == 0) probes.Release();
                }
            }
            return true;
        }
        if (empty ? sequence != 0 || timestamp != 0 || flags != 0 : sequence <= 0 ||
            sequence == long.MaxValue || timestamp < 0 || timestamp > long.MaxValue - FrameDuration || flags > 1) return true;
        lock (sync)
        {
            if (retired) return true;
            long now = clock.GetTimestamp();
            if (empty)
            {
                lastArrival = now;
                haveArrival = true;
                return true;
            }
            if (pending.ContainsKey(sequence)) { duplicates++; return true; }
            if (sequence < expected) { expired++; return true; }
            if (sequence < lastMediaSequence) reordered++;
            else
            {
                if (flags == 0 && sequence == lastMediaSequence + 1 && lastMediaSequence != 0 && timestamp >= lastMediaTimestamp)
                {
                    double arrival = clock.GetElapsedTime(lastArrivalMedia, now).TotalMilliseconds;
                    double media = (timestamp - lastMediaTimestamp) / 10000d;
                    jitterMs += (Math.Abs(arrival - media) - jitterMs) / 16;
                    double desired = Math.Clamp(20 + 4 * jitterMs, 20, 120);
                    targetMs += Math.Clamp(desired - targetMs, -0.25, 4);
                }
                ObserveSourceClock(sequence, timestamp, flags == 1);
                lastArrivalMedia = now;
                lastMediaSequence = sequence;
                lastMediaTimestamp = timestamp;
            }
            lastArrival = now;
            haveArrival = true;
            if (pending.Count == 0)
            {
                firstArrival = now;
                if (activity.CurrentCount == 0) activity.Release();
                if (playing && clock.GetElapsedTime(lastPlayed, now) >= Starvation)
                    playing = false;
            }
            if (pending.Count >= Capacity)
            {
                pending.Remove(pending.First().Key);
                expired++;
            }
            pending.Add(sequence, (new(sequence, timestamp, flags == 1, data[HeaderBytes..].ToArray()), now));
        }
        return true;
    }

    void ObserveSourceClock(long sequence, long timestamp, bool boundary)
    {
        if (boundary || sourceClockSequence == 0 || timestamp < sourceClockTimestamp)
        {
            sourceClockSequence = sequence;
            sourceClockTimestamp = timestamp;
            sourcePacketMs = 20;
            return;
        }
        long packets = sequence - sourceClockSequence;
        if (packets < 100) return;
        double measuredMs = (timestamp - sourceClockTimestamp) / (10_000d * packets);
        if (Math.Abs(measuredMs - 20) <= 0.06)
            sourcePacketMs += (Math.Clamp(measuredMs, 19.96, 20.04) - sourcePacketMs) * 0.25;
        sourceClockSequence = sequence;
        sourceClockTimestamp = timestamp;
    }

    public Statistics ReadStatistics()
    {
        lock (sync) return new(losses, duplicates, reordered, expired, targetMs, pending.Count * 20);
    }

    public void Retire()
    {
        lock (sync)
        {
            retired = true;
            pending.Clear();
            if (activity.CurrentCount == 0) activity.Release();
        }
    }

    public async ValueTask<Packet> Read(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan wait;
            bool noPackets;
            lock (sync)
            {
                long now = clock.GetTimestamp();
                if (!started) { start = now; started = true; }
                TimeSpan remaining = Timeout - clock.GetElapsedTime(haveArrival ? lastArrival : start, now);
                if (retired || remaining <= TimeSpan.Zero)
                    throw new IOException("Audio datagram path stopped receiving packets");
                if (TryTake(now, out Packet packet)) return packet;

                noPackets = pending.Count == 0;
                wait = noPackets ? remaining : playing
                    ? slotInterval - clock.GetElapsedTime(lastPlayed, now)
                    : TimeSpan.FromMilliseconds(targetMs) - clock.GetElapsedTime(firstArrival, now);
            }
            if (noPackets) await activity.WaitAsync(wait, ct);
            else await Task.Delay(wait < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : wait, clock, ct);
        }
    }

    internal bool TryTake(long now, out Packet packet)
    {
        packet = default;
        while (pending.Count != 0 && clock.GetElapsedTime(pending.First().Value.Arrival, now) > MaximumAge)
        {
            pending.Remove(pending.First().Key);
            expired++;
        }
        if (pending.Count == 0)
        {
            if (playing && clock.GetElapsedTime(lastPlayed, now) >= Starvation)
                playing = false;
            return false;
        }

        if (playing ? clock.GetElapsedTime(lastPlayed, now) < slotInterval :
            clock.GetElapsedTime(firstArrival, now).TotalMilliseconds < targetMs)
            return false;

        var first = pending.First();
        bool reset = !playing || first.Value.Packet.Discontinuity || first.Key - expected > 3 ||
            first.Value.Packet.Timestamp < previousTimestamp;
        if (!reset && first.Key > expected)
        {
            previousTimestamp += FrameDuration;
            packet = new(expected, previousTimestamp, false, [], first.Key == expected + 1 ? first.Value.Packet.Payload : null);
            expected++;
            losses++;
        }
        else
        {
            pending.Remove(first.Key);
            if (reset && expected > 0 && !first.Value.Packet.Discontinuity) losses += first.Key - expected;
            packet = first.Value.Packet with { Discontinuity = reset };
            expected = first.Key + 1;
            previousTimestamp = first.Value.Packet.Timestamp;
        }
        lastPlayed = playing && clock.GetElapsedTime(lastPlayed, now) < 2 * Period
            ? lastPlayed + (long)(slotInterval.TotalSeconds * clock.TimestampFrequency) : now;

        // Change playout lead gradually while the endpoint consumes its own queue.
        // Resume a new burst at the current target after a silence or starvation.
        if (!playing) appliedTargetMs = targetMs;
        double adjustment = Math.Clamp(targetMs - appliedTargetMs, -0.25, 0.25);
        appliedTargetMs += adjustment;
        slotInterval = TimeSpan.FromMilliseconds(sourcePacketMs + adjustment);
        playing = true;
        return true;
    }
}
