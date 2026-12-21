using System.Buffers.Binary;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Core.Transport;

public sealed partial class DatagramVideoChannel
{
    // Null on normal paths. The consumer can veto a hold for decoder or presentation pressure.
    internal Func<MediaFrame, int>? ReorderBudget { get; init; }
    private AdaptiveReorderWindow? _adaptive;
    internal bool AdaptiveReorder { init => _adaptive = value ? new() : null; }
    private int _heldMissing;
    private long NowMs => (long)_clock.GetElapsedTime(0, _clock.GetTimestamp()).TotalMilliseconds;
    private (MediaCodec Codec, int Width, int Height, long Display, int Video)? _continuous;
    private MediaFrame? _held;
    private long _holdStarted;
    private TimeSpan _limit;
    internal int Holds { get; private set; }
    internal int Salvaged { get; private set; }
    internal int TransitVetoes { get; private set; }
    internal double LongestHoldMs { get; private set; }

    private static (MediaCodec, int, int, long, int) StreamOf(MediaFrame f) =>
        (f.Codec, f.Width, f.Height, f.DisplayGeneration, f.VideoGeneration);

    private void ObserveContinuity(MediaFrame frame)
    {
        if (frame.KeyFrame && MediaProtocol.IsStandardVideo(frame.Codec))
        {
            if (_adaptive is not null && _lastStream != StreamOf(frame))
            {
                _lastStream = StreamOf(frame);
                _adaptive = new();
            }
            _continuous = StreamOf(frame);
        }
        else if (frame.Sequence != _lastDelivered + 1 || _continuous != StreamOf(frame))
            _continuous = null;
        if (_continuous is not null) _adaptive?.Delivered(NowMs, frame.Timestamp100Ns);
    }

    private (MediaCodec, int, int, long, int)? _lastStream;
    private bool TryHold(MediaFrame successor, Assembly? completed)
    {
        if (_held is not null || successor.KeyFrame || _continuous is null ||
            successor.Sequence - _lastDelivered != 2 || _continuous != StreamOf(successor) ||
            _pending.Count != (completed is null ? 1 : 2) ||
            !_pending.TryGetValue(_lastDelivered + 1, out var prior) ||
            prior.Frame is not { KeyFrame: false } predecessor || _continuous != StreamOf(predecessor) ||
            prior.Count != prior.Received.Length - 1 ||
            predecessor.Timestamp100Ns <= _lastMediaTimestamp ||
            successor.Timestamp100Ns <= predecessor.Timestamp100Ns) return false;

        int milliseconds = ReorderBudget!(successor);
        if (milliseconds is <= 0 or > 10) return false;
        if (_adaptive is not null)
        {
            long nowMs = NowMs;
            milliseconds = _adaptive.Budget(nowMs, milliseconds);
            if (milliseconds == 0) return false;
            milliseconds = _adaptive.LimitByTransit(nowMs, successor.Timestamp100Ns,
                successor.Timestamp100Ns - predecessor.Timestamp100Ns, milliseconds);
            if (milliseconds == 0) { TransitVetoes++; return false; }
            _heldMissing = Array.IndexOf(prior.Received, false);
        }
        long now = _clock.GetTimestamp();
        // Conservative even for large frames. Don't turn an old assembly into playback backlog.
        long oldest = Math.Min(prior.Started, completed?.Started ?? now);
        var remaining = AssemblyLifetime - _clock.GetElapsedTime(oldest, now);
        if (remaining < TimeSpan.FromMilliseconds(milliseconds)) return false;

        if (completed is null)
        {
            // Single-fragment frames normally bypass the map. Charge the held frame to it too.
            var slot = new Assembly(MediaProtocol.HeaderSize + successor.Metadata.Length + successor.Data.Length, 1, now, successor) { Count = 1 };
            slot.Received[0] = true;
            _pending.Add(successor.Sequence, slot);
            Volatile.Write(ref _depth, _pending.Count);
        }
        _held = successor;
        Holds++;
        _holdStarted = now;
        _limit = TimeSpan.FromMilliseconds(milliseconds);
        return true;
    }

    private MediaFrame ReleaseSuccessor()
    {
        var successor = _held!;
        _held = null;
        RetireThrough(successor.Sequence, RetirementReason.NewerFrameCompleted);
        return successor;
    }

    private void RecordHold(MediaFrame delivered)
    {
        double wait = _clock.GetElapsedTime(_holdStarted).TotalMilliseconds;
        LongestHoldMs = Math.Max(LongestHoldMs, wait);
        bool salvaged = delivered.Sequence == _lastDelivered + 1;
        _adaptive?.Observe(_lastDelivered + 1, _heldMissing, NowMs, wait, salvaged);
        if (salvaged) Salvaged++;
        if (Holds <= 12)
            _recoveryDiagnostic?.Invoke(FormattableString.Invariant(
                $"quic_video_reorder path={_path} frame={delivered.Sequence} display={delivered.DisplayGeneration} video={delivered.VideoGeneration} salvaged={salvaged} wait_ms={wait:F3}"));
    }

    private async Task<MediaFrame> WaitForPredecessor(CancellationToken cancellation, CancellationTokenSource? silence)
    {
        var remaining = _limit - _clock.GetElapsedTime(_holdStarted);
        if (remaining <= TimeSpan.Zero) return ReleaseSuccessor();
        using var timeout = new CancellationTokenSource(remaining, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);
        long successor = _held!.Sequence;
        while (true)
        {
            ReadOnlyMemory<byte> message;
            try
            {
                // The carrier can reuse its buffer on the next receive. Cancel and await this
                // operation in place, never race it against a second receive or retain its memory.
                message = await _receive(linked.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellation.IsCancellationRequested)
            {
                return ReleaseSuccessor();
            }
            cancellation.ThrowIfCancellationRequested();
            bool expired = _clock.GetElapsedTime(_holdStarted) >= _limit;
            if (IsHeartbeat(message.Span, out long latestSent))
            {
                if (latestSent <= _lastDelivered) silence?.CancelAfter(SilenceLimit);
                if (expired) return ReleaseSuccessor();
                continue;
            }
            if (_recoveryDiagnostic is not null) ++_receivedFragments;
            // A completed receive may race timer cancellation. Still consume newer packets.
            if (expired && (message.Length < HeaderSize ||
                BinaryPrimitives.ReadInt64LittleEndian(message.Span[4..]) <= successor))
                return ReleaseSuccessor();

            var frame = Add(message.Span);
            if (frame is not null)
            {
                // On successful repair keep the completed successor for the next Read.
                if (frame.Sequence > successor) _held = null;
                return frame;
            }
            if (expired || _pending.Count > 2) return ReleaseSuccessor();
        }
    }
}
