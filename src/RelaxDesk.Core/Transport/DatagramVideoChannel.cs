using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Core.Transport;

// Datagram authentication, connection binding, pacing and socket lifetime are
// owned by the transport supplying these delegates.
public sealed partial class DatagramVideoChannel : IVideoFrameChannel
{
    private static readonly byte[] Heartbeat = [0x52, 0x44, 0x48, 0x31]; // RDH1
    private const uint HeartbeatMagic = 0x31484452; // RDH1
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMilliseconds(750);
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(3);
    private const uint Magic = 0x31464452; // RDF1
    public const string RepairCapability = "video-key-xor8-v1";
    public const string PredictionCapability = "video-prediction-xor8-lab-v1";
    public const string StripeCapability = "video-prediction-stripe2-lab-v1";
    public const string StripeBudget3Capability = "video-prediction-stripe2-3-v1";
    public const string StripeBudget6Capability = "video-prediction-stripe2-6-v1";
    public static bool IsPredictionCapability(string capability) => capability is
        PredictionCapability or StripeCapability or StripeBudget3Capability or StripeBudget6Capability;

    public static string? StripedBudgetCapability(int budgetPercent) => budgetPercent switch
    {
        3 => StripeBudget3Capability,
        6 => StripeBudget6Capability,
        _ => null
    };
    public static int ParseStripedBudgetCapability(string? capability) => capability switch
    {
        StripeBudget3Capability => 3,
        StripeBudget6Capability => 6,
        _ => 0
    };
    private const uint StripeData = 0x33464452; // RDF3
    private const uint StripeParity = 0x33584452; // RDX3
    public bool StripedRepair { get; init; }
    public long RepairedPairs { get; private set; }
    private const uint PredictionMagic = 0x32584452; // RDX2, independent opt-in
    public bool PredictionRepair { get; init; }
    public int PredictionBudgetPercent { get; init; } = 6;
    internal Action<long, bool>? PredictionRepaired { get; init; }
    public long RepairedPredictions { get; private set; }
    // Single writer. Includes fragment headers and all repair datagrams, excludes heartbeats.
    public long LastWriteBytes { get; private set; }
    public long PredictionParityBytes { get; private set; }
    private long _repairCredit;
    private const uint RepairMagic = 0x31584452; // RDX1
    private const int GroupSize = 8;
    private const int RepairLanes = 8;
    public bool KeyFrameRepair { get; init; }
    public long RepairedFragments { get; private set; }

    private static void Xor(Span<byte> target, ReadOnlySpan<byte> source)
    {
        int offset = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int width = Vector<byte>.Count;
            for (; offset + width <= source.Length; offset += width)
            {
                var result = new Vector<byte>(target.Slice(offset, width)) ^ new Vector<byte>(source.Slice(offset, width));
                result.CopyTo(target.Slice(offset, width));
            }
        }
        for (; offset + 8 <= source.Length; offset += 8)
            BinaryPrimitives.WriteUInt64LittleEndian(target[offset..],
                BinaryPrimitives.ReadUInt64LittleEndian(target[offset..]) ^ BinaryPrimitives.ReadUInt64LittleEndian(source[offset..]));
        for (; offset < source.Length; offset++) target[offset] ^= source[offset];
    }

    private sealed class RepairGroup
    {
        public readonly byte[] Bytes;
        public readonly int Size;
        public bool HasParity;
        public bool Prediction;

        public RepairGroup(int size)
        {
            Size = size;
            Bytes = ArrayPool<byte>.Shared.Rent(size);
            Bytes.AsSpan(0, size).Clear();
        }

        public void Return() => ArrayPool<byte>.Shared.Return(Bytes, clearArray: false);
    }
    private const int HeaderSize = 20;
    private const int MaxFrameBytes = 8 * 1024 * 1024;
    private const int MaxPending = 4;
    private static readonly TimeSpan AssemblyLifetime = TimeSpan.FromMilliseconds(150);
    private const int ProgressFrameBytes = 64 * 1024;
    private static readonly TimeSpan LargeFrameIdleLimit = TimeSpan.FromMilliseconds(350);

    // The receiver keeps a partial large frame alive for this long between
    // fragments. Don't abandon a burst on a shorter sender-side credit timer.
    // The first fragment and heartbeats retain fast path-failure detection.
    public static TimeSpan PartialFrameGrace(ReadOnlySpan<byte> packet) =>
        packet.Length >= HeaderSize &&
        BinaryPrimitives.ReadUInt32LittleEndian(packet) is Magic or RepairMagic or PredictionMagic or StripeData or StripeParity &&
        BinaryPrimitives.ReadInt32LittleEndian(packet[12..]) is >= ProgressFrameBytes and <= MaxFrameBytes &&
        BinaryPrimitives.ReadInt32LittleEndian(packet[16..]) > 0
            ? LargeFrameIdleLimit : TimeSpan.Zero;
    private static readonly TimeSpan LowBandwidthIdleLimit = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan LargeFrameLifetime = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan MaxLowBandwidthLifetime = TimeSpan.FromMilliseconds(4500);
    private const double LowBandwidthThresholdBps = 2_500_000d;

    // A live, slow datagram-only connection can still be delivering a key
    // after the ordinary write deadline. Never delay a standby handoff or
    // extend the per-fragment credit watchdog.
    public static TimeSpan KeyWriteLimit(int bytes, bool hasStandby, bool firstFrame) =>
        !hasStandby && !firstFrame && bytes >= ProgressFrameBytes
            ? MaxLowBandwidthLifetime
            : RelayVideoBudget.WriteLimit(bytes, reliableKeyFrame: false);

    private enum RetirementReason { Expired, Capacity, NewerFrameCompleted }

    private sealed class Assembly(int bytes, int fragments, long started, MediaFrame? frame)
    {
        private const int FragmentsPerBlock = 8;
        public readonly int Length = bytes;
        public MediaFrame? Frame { get; private set; } = frame;
        // Allocate a block only when one of its fragments arrives before the header.
        private byte[]?[]? _earlyBlocks = frame is null ? new byte[(fragments + FragmentsPerBlock - 1) / FragmentsPerBlock][] : null;
        public readonly bool[] Received = new bool[fragments];
        public Dictionary<int, RepairGroup>? Groups;
        public int Repaired;
        public bool Striped;
        public readonly long Started = started;
        public long LastProgress = started;
        public int Contiguous, Highest;
        public bool Expired(TimeProvider clock, double observedBitsPerSecond = 0)
        {
            // A 1 MiB intra frame alone needs ~420 ms at 20 Mbit/s. Do not
            // extend on duplicates, or hold back newer complete frames.
            if (Length < ProgressFrameBytes) return clock.GetElapsedTime(Started) >= AssemblyLifetime;
            long now = clock.GetTimestamp();
            bool lowBandwidth = observedBitsPerSecond is > 0 and < LowBandwidthThresholdBps;
            TimeSpan idleLimit = lowBandwidth ? LowBandwidthIdleLimit : LargeFrameIdleLimit;
            TimeSpan totalLimit = lowBandwidth
                ? TimeSpan.FromMilliseconds(Math.Clamp(Length * 8d / observedBitsPerSecond * 2500d,
                    LargeFrameLifetime.TotalMilliseconds, MaxLowBandwidthLifetime.TotalMilliseconds))
                : LargeFrameLifetime;
            return clock.GetElapsedTime(LastProgress, now) >= idleLimit ||
                clock.GetElapsedTime(Started, now) >= totalLimit;
        }
        public int Count;

        public void SetHeader(MediaFrame header, int fragmentBytes)
        {
            Frame = header;
            if (_earlyBlocks is not { } staged) return;
            for (int index = 1; index < Received.Length; index++)
            {
                if (!Received[index]) continue;
                var block = staged[index / FragmentsPerBlock]!;
                int offset = (index % FragmentsPerBlock) * fragmentBytes;
                Copy(block.AsSpan(offset, Math.Min(fragmentBytes, block.Length - offset)), index, fragmentBytes);
            }
            _earlyBlocks = null;
        }

        public void Copy(ReadOnlySpan<byte> source, int index, int fragmentBytes)
        {
            if (Frame is not { } target)
            {
                int blockIndex = index / FragmentsPerBlock;
                int blockBytes = FragmentsPerBlock * fragmentBytes;
                var block = _earlyBlocks![blockIndex] ??= new byte[Math.Min(blockBytes, Length - blockIndex * blockBytes)];
                source.CopyTo(block.AsSpan((index % FragmentsPerBlock) * fragmentBytes));
                return;
            }
            int offset = index * fragmentBytes;
            if (offset == 0) { source = source[MediaProtocol.HeaderSize..]; offset = MediaProtocol.HeaderSize; }
            offset -= MediaProtocol.HeaderSize;
            if (offset < target.Metadata.Length)
            {
                int count = Math.Min(source.Length, target.Metadata.Length - offset);
                source[..count].CopyTo(target.Metadata.AsSpan(offset));
                source = source[count..];
                offset += count;
            }
            if (!source.IsEmpty) source.CopyTo(target.Data.AsSpan(offset - target.Metadata.Length));
        }
    }

    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> _send;
    private readonly Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> _receive;
    private readonly bool _displayGeneration, _videoGeneration;
    private readonly TimeProvider _clock;
    private readonly int _fragmentBytes;
    private readonly bool _detectSilence;
    private readonly bool _udpOnly;
    private readonly Action? _missingTailDetected;
    internal Action? LargeFrameLost { get; init; }
    internal RelayFrameLoss? RelayLoss { get; init; }
    internal bool PreferReliableMedia { get; private set; }
    private long? _lastMinorLoss;
    private readonly Action<string>? _recoveryDiagnostic;
    private static long _nextPath;
    private readonly long _path = Interlocked.Increment(ref _nextPath);
    private sealed record Retirement(int Bytes, long At, List<int> Missing);
    private Dictionary<long, Retirement>? _retirements;
    private int _sendSamples, _incompleteSamples, _completeSamples, _lateSamples, _repairSamples;
    private long _receivedFragments;
    private readonly byte[] _heartbeatProbe = new byte[12];
    private readonly SortedList<long, Assembly> _pending = new(MaxPending);
    // The timer thread must never enumerate the media reader's pending list.
    // Only fresh, distinct fragments of an identified large AVC key buy time.
    internal bool TrackAvcKeyProgress { get; init; }
    private Assembly? _receivingKey;
    internal bool ReceivingAvcKey
    {
        get
        {
            var key = Volatile.Read(ref _receivingKey);
            if (key is null) return false;
            long last = Volatile.Read(ref key.LastProgress);
            long now = _clock.GetTimestamp();
            return _clock.GetElapsedTime(last, now) < TimeSpan.FromMilliseconds(100) &&
                _clock.GetElapsedTime(key.Started, now) < TimeSpan.FromMilliseconds(600);
        }
    }
    private long _retiredSequence, _lastSentSequence;
    private long _lastDelivered, _delivered, _missing, _discardedAssemblies;
    private long? _lastTailProbe;
    private long _lastArrival, _lastMediaTimestamp;
    private double _arrivalJitter = double.NaN;
    private double _observedBitsPerSecond;
    private int _depth;

    public DatagramVideoStatistics ReadStatistics()
    {
        double jitter = Volatile.Read(ref _arrivalJitter);
        return new(Interlocked.Read(ref _delivered), Interlocked.Read(ref _missing), Volatile.Read(ref _depth),
            double.IsNaN(jitter) ? null : jitter, Interlocked.Read(ref _discardedAssemblies));
    }

    public DatagramVideoChannel(int datagramBytes,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> send,
        Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> receive,
        bool displayGeneration = false, bool videoGeneration = false, TimeProvider? clock = null, bool detectSilence = false,
        Action? missingTailDetected = null, Action<string>? recoveryDiagnostic = null, bool udpOnly = false)
    {
        if (datagramBytes is < QuicMediaAttachment.MinDatagramBytes or > QuicMediaAttachment.MaxDatagramBytes) throw new ArgumentOutOfRangeException(nameof(datagramBytes));
        _fragmentBytes = datagramBytes - HeaderSize;
        _send = send;
        _receive = receive;
        _displayGeneration = displayGeneration;
        _videoGeneration = videoGeneration;
        _clock = clock ?? TimeProvider.System;
        _detectSilence = detectSilence;
        _udpOnly = udpOnly;
        _missingTailDetected = missingTailDetected;
        _recoveryDiagnostic = recoveryDiagnostic;
    }

    internal void ReportRecoveryRead(string result)
    {
        if (_recoveryDiagnostic is not { } report) return;
        report($"quic_video_receive result={result} received_datagrams={_receivedFragments} complete_frames={_delivered} discarded_assemblies={_discardedAssemblies} pending_assemblies={_pending.Count}");
        foreach (var (sequence, assembly) in _pending)
            report($"quic_video_pending frame={sequence} received={assembly.Count} expected={assembly.Received.Length} header={assembly.Frame is not null}");
    }

    public string TransportName => "UDP";

    public async Task Write(MediaFrame frame, CancellationToken cancellation)
    {
        long length = (long)MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length;
        if (frame.Codec == MediaCodec.DeflateBgraDelta)
            throw new InvalidDataException("RGB deltas require ordered reliable delivery");
        if (length > MaxFrameBytes) throw new DatagramFrameSizeException();
        int headerOffset = HeaderSize + _fragmentBytes;
        byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(headerOffset + MediaProtocol.HeaderSize);
        bool trace = _recoveryDiagnostic is not null && _sendSamples < 8 && (frame.KeyFrame || !MediaProtocol.IsStandardVideo(frame.Codec));
        int submitted = 0;
        // Stripe up to eight existing XOR groups. Consecutive wire losses
        // then affect different groups without changing the receiver format.
        const int lanes = RepairLanes;
        int fragments = (int)((length + _fragmentBytes - 1) / _fragmentBytes);
        // Negotiated sessions reserve 3 or 6% from their encoder target. Charge exact parity bytes
        // against actual payload. Bound carry to one full group plus one packet.
        bool protectPrediction = false;
        if (PredictionRepair && PredictionBudgetPercent is 3 or 6 && KeyFrameRepair && MediaProtocol.IsStandardVideo(frame.Codec))
        {
            long charge = headerOffset * (100L - PredictionBudgetPercent);
            _repairCredit = Math.Min((StripedRepair ? 3 : 2) * charge, _repairCredit + (long)frame.Data.Length * PredictionBudgetPercent);
            long cost = StripedRepair ? 2 * charge : charge;
            bool eligible = StripedRepair ? fragments is >= 4 and <= 2 * GroupSize : fragments is >= 2 and <= GroupSize;
            if (!frame.KeyFrame && eligible && _repairCredit >= cost)
            {
                protectPrediction = true;
                _repairCredit -= cost;
            }
        }
        bool striped = protectPrediction && StripedRepair;
        byte[]? parity = KeyFrameRepair && (frame.KeyFrame || protectPrediction) && MediaProtocol.IsStandardVideo(frame.Codec) && length > _fragmentBytes
            ? System.Buffers.ArrayPool<byte>.Shared.Rent(headerOffset * lanes) : null;
        try
        {
            MediaProtocol.WriteHeader(frame, datagram.AsSpan(headerOffset));
            BinaryPrimitives.WriteUInt32LittleEndian(datagram, striped ? StripeData : Magic);
            BinaryPrimitives.WriteInt64LittleEndian(datagram.AsSpan(4), frame.Sequence);
            BinaryPrimitives.WriteInt32LittleEndian(datagram.AsSpan(12), (int)length);
            int stripe = parity is null ? 1 : lanes * GroupSize;
            for (int first = 0; first < fragments; first += stripe)
            {
                int groups = striped ? 2 : Math.Min(lanes, (fragments - first + GroupSize - 1) / GroupSize);
                int columns = parity is null ? 1 : GroupSize;
                for (int column = 0; column < columns; column++)
                for (int lane = 0; lane < (parity is null ? 1 : groups); lane++)
                {
                    int index = striped ? column * 2 + lane : first + lane * GroupSize + column;
                    if (index >= fragments) continue;
                    int offset = index * _fragmentBytes;
                    cancellation.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(_fragmentBytes, length - offset);
                    BinaryPrimitives.WriteInt32LittleEndian(datagram.AsSpan(16), offset / _fragmentBytes);
                    int skip = offset;
                    var remaining = datagram.AsSpan(HeaderSize, count);
                    remaining = CopyPart(datagram.AsSpan(headerOffset, MediaProtocol.HeaderSize), remaining, ref skip);
                    remaining = CopyPart(frame.Metadata, remaining, ref skip);
                    if (!remaining.IsEmpty) frame.Data.AsSpan(skip, remaining.Length).CopyTo(remaining);
                    if (parity is not null)
                    {
                        var block = parity.AsSpan(lane * headerOffset, headerOffset);
                        if (column == 0)
                        {
                            datagram.AsSpan(0, HeaderSize).CopyTo(block);
                            BinaryPrimitives.WriteUInt32LittleEndian(block, striped ? StripeParity :
                                protectPrediction ? PredictionMagic : RepairMagic);
                            block[HeaderSize..].Clear();
                        }
                        Xor(block[HeaderSize..], datagram.AsSpan(HeaderSize, count));
                    }
                    await _send(datagram.AsMemory(0, HeaderSize + count), cancellation);
                    ++submitted;
                }
                if (parity is not null)
                    for (int lane = 0; lane < groups; lane++)
                    {
                        // Alternate lanes across the last data / first parity boundary too.
                        int sendLane = striped ? (lane + fragments) % 2 : lane;
                        await _send(parity.AsMemory(sendLane * headerOffset, headerOffset), cancellation);
                        if (protectPrediction) PredictionParityBytes += headerOffset;
                    }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(datagram, clearArray: false);
            if (parity is not null) ArrayPool<byte>.Shared.Return(parity, clearArray: false);
            if (trace)
            {
                ++_sendSamples;
                _recoveryDiagnostic!($"quic_video_send frame={frame.Sequence} bytes={length} submitted={submitted} expected={(length + _fragmentBytes - 1) / _fragmentBytes}");
            }
        }
        int repairs = parity is null ? 0 : striped ? 2 : (fragments + GroupSize - 1) / GroupSize;
        LastWriteBytes = length + (long)fragments * HeaderSize + (long)repairs * headerOffset;
        Interlocked.Exchange(ref _lastSentSequence, frame.Sequence);
    }

    private static Span<byte> CopyPart(ReadOnlySpan<byte> source, Span<byte> destination, scoped ref int skip)
    {
        if (destination.IsEmpty) return destination;
        if (skip >= source.Length)
        {
            skip -= source.Length;
            return destination;
        }
        int bytes = Math.Min(destination.Length, source.Length - skip);
        source.Slice(skip, bytes).CopyTo(destination);
        skip = 0;
        return destination[bytes..];
    }

    public ValueTask SendHeartbeat(CancellationToken cancellation)
    {
        long latest = Interlocked.Read(ref _lastSentSequence);
        if (latest <= 0) return _send(Heartbeat, cancellation);
        BinaryPrimitives.WriteUInt32LittleEndian(_heartbeatProbe, HeartbeatMagic);
        BinaryPrimitives.WriteInt64LittleEndian(_heartbeatProbe.AsSpan(4), latest);
        return _send(_heartbeatProbe, cancellation);
    }

    public async Task<MediaFrame> Read(CancellationToken cancellation)
    {
        try { return await ReadUntilDeadline(cancellation, SilenceLimit); }
        catch (DatagramSilenceException) when (_udpOnly && !cancellation.IsCancellationRequested)
        {
            // Forced UDP has no standby TCP stream. Preserve the authenticated association
            // and reassembly cursor for one bounded retry, even for a static desktop.
            _missingTailDetected?.Invoke();
            return await ReadUntilDeadline(cancellation, TimeSpan.FromSeconds(5));
        }
    }

    private async Task<MediaFrame> ReadUntilDeadline(CancellationToken cancellation, TimeSpan deadline)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_held is not null) return Deliver(ReleaseSuccessor());
        using var silence = _detectSilence ? CancellationTokenSource.CreateLinkedTokenSource(cancellation) : null;
        silence?.CancelAfter(deadline);
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            ReadOnlyMemory<byte> message;
            try
            {
                if (_held is not null)
                {
                    var resumed = await WaitForPredecessor(silence?.Token ?? cancellation, silence);
                    RecordHold(resumed);
                    return Deliver(resumed);
                }
                message = await _receive(silence?.Token ?? cancellation);
            }
            catch (OperationCanceledException) when (silence?.IsCancellationRequested == true && !cancellation.IsCancellationRequested)
            {
                ReportRecoveryRead("silence");
                throw new DatagramSilenceException();
            }
            while (_pending.Count != 0 && _pending.GetValueAtIndex(0).Expired(_clock, _observedBitsPerSecond))
                RetireThrough(_pending.GetKeyAtIndex(0), RetirementReason.Expired);
            if (IsHeartbeat(message.Span, out long latestSent))
            {
                // A live sender with undeliverable frames must not keep a broken video path alive.
                if (latestSent <= _lastDelivered) silence?.CancelAfter(SilenceLimit);
                // Expired fragments advance the retirement watermark, not playback.
                // Retry a lost refresh on a later heartbeat without extending the deadline.
                if (latestSent > _lastDelivered && _pending.Count == 0 &&
                    (_lastTailProbe is not long prior || _clock.GetElapsedTime(prior) >= TimeSpan.FromMilliseconds(600)))
                {
                    _lastTailProbe = _clock.GetTimestamp();
                    _recoveryDiagnostic?.Invoke($"quic_tail_refresh sent={latestSent} delivered={_lastDelivered} retired={_retiredSequence}");
                    _missingTailDetected?.Invoke();
                }
                continue;
            }
            cancellation.ThrowIfCancellationRequested();
            if (_recoveryDiagnostic is not null) ++_receivedFragments;
            var frame = Add(message.Span);
            if (frame is not null) return Deliver(frame);
        }
    }

    private MediaFrame Deliver(MediaFrame frame)
    {
        if (ReorderBudget is not null) ObserveContinuity(frame);
        if (_lastDelivered != 0) Interlocked.Add(ref _missing, frame.Sequence - _lastDelivered - 1);
        long arrival = _clock.GetTimestamp();
        if (_lastDelivered != 0 && frame.Sequence - _lastDelivered == 1 && frame.Timestamp100Ns > _lastMediaTimestamp)
        {
            double receiveInterval = _clock.GetElapsedTime(_lastArrival, arrival).TotalMilliseconds;
            double sourceInterval = (frame.Timestamp100Ns - _lastMediaTimestamp) / 10_000d;
            double sample = Math.Abs(receiveInterval - sourceInterval);
            Volatile.Write(ref _arrivalJitter, double.IsNaN(_arrivalJitter) ? sample : _arrivalJitter + (sample - _arrivalJitter) / 16);
        }
        if (RelayLoss is not null)
            PreferReliableMedia = RelayLoss.Observe(_clock, arrival, _discardedAssemblies);
        _lastArrival = arrival;
        _lastMediaTimestamp = frame.Timestamp100Ns;
        _lastDelivered = frame.Sequence;
        _lastTailProbe = null;
        Interlocked.Increment(ref _delivered);
        if (_recoveryDiagnostic is not null && _completeSamples < 8)
        {
            ++_completeSamples;
            _recoveryDiagnostic($"quic_video_complete frame={frame.Sequence} key={frame.KeyFrame} path={_path} display={frame.DisplayGeneration} video={frame.VideoGeneration}");
        }
        return frame;
    }

    private static bool IsHeartbeat(ReadOnlySpan<byte> message, out long latestSequence)
    {
        latestSequence = 0;
        if (message.Length is not (4 or 12) || BinaryPrimitives.ReadUInt32LittleEndian(message) != HeartbeatMagic)
            return false;
        if (message.Length == 12)
        {
            latestSequence = BinaryPrimitives.ReadInt64LittleEndian(message[4..]);
            if (latestSequence <= 0) return false;
        }
        return true;
    }

    private MediaFrame? Add(ReadOnlySpan<byte> message)
    {
        if (message.Length < HeaderSize || message.Length > HeaderSize + _fragmentBytes) return default;
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(message);
        bool striped = StripedRepair && PredictionRepair && KeyFrameRepair && magic is StripeData or StripeParity;
        bool prediction = striped ? magic == StripeParity : PredictionRepair && !StripedRepair && magic == PredictionMagic;
        bool parity = KeyFrameRepair && (magic == RepairMagic || prediction);
        if (!parity && magic != Magic && !striped) return default;

        long sequence = BinaryPrimitives.ReadInt64LittleEndian(message[4..]);
        int bytes = BinaryPrimitives.ReadInt32LittleEndian(message[12..]);
        int index = BinaryPrimitives.ReadInt32LittleEndian(message[16..]);
        if (sequence <= 0 || bytes is <= MediaProtocol.HeaderSize or > MaxFrameBytes) return default;
        int fragments = (bytes + _fragmentBytes - 1) / _fragmentBytes;
        if (index < 0 || index >= fragments) return default;
        int offset = index * _fragmentBytes;
        if (striped)
        {
            if (fragments is < 4 or > 2 * GroupSize || parity && index > 1) return default;
        }
        else
        {
            if (parity && (fragments == 1 || index % GroupSize != 0)) return default;
            if (prediction && fragments > GroupSize) return default;
        }
        if (message.Length != HeaderSize + (parity ? _fragmentBytes : Math.Min(_fragmentBytes, bytes - offset))) return default;
        if (parity && sequence <= _retiredSequence) return default;

        if (sequence <= _retiredSequence)
        {
            if (!parity) _adaptive?.Late(sequence, index, NowMs);
            if (_retirements is not null && _retirements.TryGetValue(sequence, out var sample) &&
                sample.Bytes == bytes && sample.Missing.Remove(index) && sample.Missing.Count == 0)
            {
                _retirements.Remove(sequence);
                double delay = _clock.GetElapsedTime(sample.At).TotalMilliseconds;
                _recoveryDiagnostic!(FormattableString.Invariant(
                    $"quic_video_late_coverage frame={sequence} path={_path} all_missing_seen=True delay_ms={delay:F3}"));
            }
            if (_recoveryDiagnostic is not null && _lateSamples < 32)
            {
                ++_lateSamples;
                _recoveryDiagnostic($"quic_video_retired_fragment frame={sequence} index={index} expected={fragments}");
            }
            return default;
        }

        if (!_pending.TryGetValue(sequence, out var assembly))
        {
            if (fragments == 1)
            {
                if (_pending.Count == MaxPending && sequence <= _pending.GetKeyAtIndex(0)) return default;
                var single = MediaProtocol.ReadDatagramFrame(message[HeaderSize..], sequence, _displayGeneration, _videoGeneration);
                if (ReorderBudget is not null && TryHold(single, null)) return null;
                RetireThrough(sequence, RetirementReason.NewerFrameCompleted);
                return single;
            }
            if (_pending.Count == MaxPending)
            {
                long oldest = _pending.GetKeyAtIndex(0);
                if (sequence <= oldest) return default;
                RetireThrough(oldest, RetirementReason.Capacity);
            }
            var frame = !parity && index == 0 ? ReadHeader(message[HeaderSize..], sequence, bytes) : null;
            _pending.Add(sequence, assembly = new Assembly(bytes, fragments, _clock.GetTimestamp(), frame) { Striped = striped });
            Volatile.Write(ref _depth, _pending.Count);
        }
        if (assembly.Length != bytes || assembly.Striped != striped) return default;
        // A complete successor may still occupy a slot during a predecessor
        // hold. Its remaining parity packets must not complete it a second time.
        if (assembly.Count == fragments) return default;
        // A newer sequence can arrive first and expire before a lower one.
        // Keep its slot until the prefix expires or a frame advances the watermark.
        if (assembly.Expired(_clock, _observedBitsPerSecond)) return default;
        if (!parity)
        {
            if (assembly.Received[index]) return default;
            StoreFragment(assembly, sequence, index, message[HeaderSize..]);
        }
        if (KeyFrameRepair && assembly.Count < fragments &&
            (assembly.Frame?.KeyFrame != false || striped || PredictionRepair && !StripedRepair && fragments <= GroupSize))
        {
            int start = striped ? index % 2 : index - index % GroupSize;
            var groups = assembly.Groups ??= new();
            if (!groups.TryGetValue(start, out var group)) groups[start] = group = new(_fragmentBytes);
            if (parity && group.HasParity) return default;
            if (PredictionRepair && parity && assembly.Frame is { } known && known.KeyFrame == prediction) return default;
            if (parity) group.Prediction = prediction;
            group.HasParity |= parity;
            Xor(group.Bytes, message[HeaderSize..]);
            if (group.HasParity)
            {
                int missing = -1;
                int end = striped ? fragments : Math.Min(start + GroupSize, fragments);
                for (int i = start; i < end; i += striped ? 2 : 1)
                {
                    if (assembly.Received[i]) continue;
                    if (missing >= 0) return default;
                    missing = i;
                }
                if (missing >= 0)
                {
                    int size = Math.Min(bytes - missing * _fragmentBytes, _fragmentBytes);
                    StoreFragment(assembly, sequence, missing, group.Bytes.AsSpan(0, size));
                    if (PredictionRepair && assembly.Frame is { } header && (group.Prediction == header.KeyFrame ||
                        group.Prediction && !MediaProtocol.IsStandardVideo(header.Codec)))
                        throw new InvalidDataException("Inconsistent video parity type");
                    RepairedFragments++;
                    assembly.Repaired++;
                }
            }
        }
        if (assembly.Count != fragments) return default;
        if (striped && (assembly.Frame!.KeyFrame || !MediaProtocol.IsStandardVideo(assembly.Frame.Codec)))
            throw new InvalidDataException("Invalid striped video header");
        if (PredictionRepair && assembly.Repaired > 0 && !assembly.Frame!.KeyFrame)
        {
            RepairedPredictions++;
            if (assembly.Repaired == 2) RepairedPairs++;
            PredictionRepaired?.Invoke(sequence, assembly.Repaired == 2);
        }
        double assemblySeconds = _clock.GetElapsedTime(assembly.Started).TotalSeconds;
        if (assembly.Length >= ProgressFrameBytes && assemblySeconds >= 0.05)
        {
            double frameBps = assembly.Length * 8d / assemblySeconds;
            _observedBitsPerSecond = _observedBitsPerSecond == 0
                ? frameBps : 0.4 * frameBps + 0.6 * _observedBitsPerSecond;
        }
        if (assembly.Repaired > 0 && _recoveryDiagnostic is not null && _repairSamples < 16)
        {
            ++_repairSamples;
            _recoveryDiagnostic($"quic_video_reassembled frame={sequence} repaired={assembly.Repaired} fragments={fragments}");
        }
        if (ReorderBudget is not null && TryHold(assembly.Frame!, assembly)) return null;
        RetireThrough(sequence, RetirementReason.NewerFrameCompleted);
        return assembly.Frame;
    }

    private void StoreFragment(Assembly assembly, long sequence, int index, ReadOnlySpan<byte> payload)
    {
        if (index == 0 && assembly.Frame is null)
            assembly.SetHeader(ReadHeader(payload, sequence, assembly.Length), _fragmentBytes);
        assembly.Copy(payload, index, _fragmentBytes);
        assembly.LastProgress = _clock.GetTimestamp();
        assembly.Received[index] = true;
        assembly.Count++;
        if (!TrackAvcKeyProgress || assembly.Length < ProgressFrameBytes ||
            assembly.Frame is not { Codec: MediaCodec.H264, KeyFrame: true })
            return;
        // Data is interleaved across eight XOR groups. Don't suppress a
        // retry on the first few shards, or when a previous stripe has holes.
        const int stripe = RepairLanes * GroupSize;
        assembly.Highest = Math.Max(assembly.Highest, index);
        while (assembly.Contiguous < assembly.Received.Length && assembly.Received[assembly.Contiguous])
            assembly.Contiguous++;
        if (sequence == _pending.GetKeyAtIndex(_pending.Count - 1))
        {
            bool progressing = assembly.Contiguous >= stripe && assembly.Highest - assembly.Contiguous < stripe;
            Volatile.Write(ref _receivingKey, progressing ? assembly : null);
        }
    }

    private MediaFrame ReadHeader(ReadOnlySpan<byte> fragment, long sequence, int bytes)
    {
        var parsed = MediaProtocol.ReadDatagramParsedHeader(fragment, sequence, bytes, _displayGeneration, _videoGeneration);
        if (parsed.Codec == MediaCodec.DeflateBgraDelta)
            throw new InvalidDataException("Unexpected RGB delta datagram");
        return parsed.CreateFrame(parsed.MetadataLength == 0 ? [] : new byte[parsed.MetadataLength], new byte[parsed.PayloadLength]);
    }

    private void RetireThrough(long sequence, RetirementReason reason)
    {
        _retiredSequence = sequence;
        bool largeLoss = false;
        bool minorLoss = false;
        while (_pending.Count != 0 && _pending.GetKeyAtIndex(0) <= sequence)
        {
            var assembly = _pending.GetValueAtIndex(0);
            if (_receivingKey == assembly) Volatile.Write(ref _receivingKey, null);
            if (assembly.Count < assembly.Received.Length)
            {
                Interlocked.Increment(ref _discardedAssemblies);
                if (assembly.Length >= ProgressFrameBytes)
                {
                    // A missing header leaves frame type unknown. Repair parity
                    // still identifies a key frame. Never relax retirement itself.
                    if (reason == RetirementReason.NewerFrameCompleted &&
                        assembly.Count == assembly.Received.Length - 1 &&
                        _clock.GetElapsedTime(assembly.Started) < LargeFrameIdleLimit &&
                        assembly.Frame?.KeyFrame != true &&
                        assembly.Groups?.Values.Any(group => group.HasParity) != true)
                        minorLoss = true;
                    else largeLoss = true;
                }
                if (_recoveryDiagnostic is not null && _incompleteSamples < 12)
                {
                    ++_incompleteSamples;
                    long ageMs = (long)_clock.GetElapsedTime(assembly.Started).TotalMilliseconds;
                    long id = _pending.GetKeyAtIndex(0);
                    int count = assembly.Received.Length - assembly.Count;
                    // Only the first twelve losses per path, never retain a payload or a bitmap.
                    var missing = new List<int>(4);
                    for (int i = 0; i < assembly.Received.Length && missing.Count < 4; i++)
                        if (!assembly.Received[i]) missing.Add(i);
                    long at = _clock.GetTimestamp();
                    if (count <= missing.Count)
                        (_retirements ??= new()).Add(id, new(assembly.Length, at, missing));
                    _recoveryDiagnostic($"quic_video_incomplete frame={id} received={assembly.Count} expected={assembly.Received.Length} header={assembly.Frame is not null} reason={reason} age_ms={ageMs} retired_through={sequence} first_missing={missing[0]} last_missing={Array.LastIndexOf(assembly.Received, false)} path={_path} display={assembly.Frame?.DisplayGeneration} video={assembly.Frame?.VideoGeneration} retired_ticks={at} missing={count} indices={string.Join(',', missing)} late_coverage=unknown");
                }
            }
            if (assembly.Groups is { } groups)
            {
                foreach (var group in groups.Values) group.Return();
                groups.Clear();
            }
            _pending.RemoveAt(0);
        }
        Volatile.Write(ref _depth, _pending.Count);
        if (minorLoss)
        {
            long now = _clock.GetTimestamp();
            if (_lastMinorLoss is long previous && _clock.GetElapsedTime(previous, now) <= TimeSpan.FromSeconds(1))
                largeLoss = true;
            _lastMinorLoss = now;
        }
        if (largeLoss) LargeFrameLost?.Invoke();
    }
}

public sealed class DatagramSilenceException() : IOException("No complete video frame or heartbeat arrived before the media deadline");
public sealed class DatagramFrameSizeException() : IOException("Video frame exceeds the datagram channel limit");
