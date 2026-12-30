using System.Diagnostics;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Mobile.Media;

public enum VideoDropReason
{
    None = 0,
    QueueOverflow = 1,
    AwaitingKeyFrame = 2,
    StaleGeneration = 3,
    InvalidBootstrap = 4,
    QueueExpired = 5
}

public readonly record struct QueuedVideoFrame(
    MediaFrame Frame,
    FrameAction Action,
    long EnqueuedTimestamp,
    long RecoveryGeneration = 0);

/// <summary>
/// Bounded, low-latency, dependency-aware video frame queue.
/// Never drops arbitrary P-frames without entering keyframe recovery;
/// prevents unbounded latency growth under network jitter or decoder stalls.
/// </summary>
public sealed class BoundedAvcQueue
{
    readonly object gateLock = new();
    readonly Queue<QueuedVideoFrame> queue;
    readonly SemaphoreSlim signal = new(0);
    readonly AvcFrameGate frameGate;
    readonly int capacity;
    readonly TimeProvider clock;
    readonly TimeSpan maximumResidence;
    readonly Action? onKeyFrameNeeded;
    readonly Action<VideoDropReason>? onFrameDropped;

    bool completed, hevcRejected, av1Rejected, hdrAllowed;
    bool awaitingKeyFrame = true;
    readonly KeyFrameRecovery recovery;
    public bool BootstrapStalled(TimeSpan sincePresentation)
    {
        // Count detection delay, but never trigger just because the desktop was idle.
        lock (gateLock)
            return !completed && awaitingKeyFrame && recovery.IsStalled(sincePresentation);
    }
    public bool WaitingForBootstrap { get { lock (gateLock) return awaitingKeyFrame; } }
    public void NotifyMissingTail() => RequestBootstrap();
    public void PollBootstrap() => RequestBootstrap(timer: true);
    long droppedOverflow;
    long droppedExpired;
    long droppedAwaitingKey;
    long droppedStale;
    long enqueuedCount;
    long recoveryGeneration;

    public BoundedAvcQueue(
        int capacity = 2,
        Action? onKeyFrameNeeded = null,
        Action<VideoDropReason>? onFrameDropped = null,
        TimeSpan? maximumResidence = null, TimeProvider? clock = null, bool allowHevc = false, bool allowAv1 = false,
        bool allowHdr = false)
    {
        if (capacity < 1 || capacity > 8)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Low-latency video queue capacity must be between 1 and 8.");
        this.capacity = capacity;
        frameGate = new(allowHevc, allowAv1);
        hdrAllowed = allowHevc && allowHdr;
        this.clock = clock ?? TimeProvider.System;
        recovery = new(this.clock);
        this.maximumResidence = maximumResidence ?? TimeSpan.FromMilliseconds(50);
        if (this.maximumResidence <= TimeSpan.Zero || this.maximumResidence > TimeSpan.FromMilliseconds(100))
            throw new ArgumentOutOfRangeException(nameof(maximumResidence));
        this.onKeyFrameNeeded = onKeyFrameNeeded;
        this.onFrameDropped = onFrameDropped;
        queue = new Queue<QueuedVideoFrame>(capacity);
    }

    public int Capacity => capacity;
    public int Depth { get { lock (gateLock) return queue.Count; } }
    public long DroppedExpired => Interlocked.Read(ref droppedExpired);
    public long DroppedOverflow => Interlocked.Read(ref droppedOverflow);
    public long DroppedAwaitingKeyFrame => Interlocked.Read(ref droppedAwaitingKey);
    public long DroppedStale => Interlocked.Read(ref droppedStale);
    public long TotalDropped => DroppedOverflow + DroppedAwaitingKeyFrame + DroppedStale + DroppedExpired;
    public long EnqueuedCount => Interlocked.Read(ref enqueuedCount);
    public bool IsCurrent(QueuedVideoFrame frame) => frame.RecoveryGeneration == Volatile.Read(ref recoveryGeneration);

    /// <summary>
    /// Resets continuity (e.g. after Surface recreation or decoder error) and
    /// requires a fresh SPS/PPS/IDR bootstrap frame before decoding resumes.
    /// </summary>
    public void RequestRecovery() => Reset(rejectHevc: false, rejectAv1: false);

    public void RejectHevc() => Reset(rejectHevc: true, rejectAv1: false);

    public void RejectAv1() => Reset(rejectHevc: false, rejectAv1: true);

    // The decoder and the user can withdraw HDR concurrently. Close admission
    // and invalidate queued HDR work under the same lock as TryEnqueue.
    public bool TryRejectHdr() => Reset(rejectHevc: false, rejectAv1: false, rejectHdr: true);

    // A path handoff already carries a candidate bootstrap. Invalidate old
    // decoder work, then let normal admission validate the new IDR before
    // sending another request. A rejected candidate still starts recovery.
    public bool TryEnqueuePathStart(MediaFrame frame, out VideoDropReason dropReason)
    {
        Reset(rejectHevc: false, rejectAv1: false, incoming: true);
        if (TryEnqueue(frame, out dropReason)) return true;
        // AwaitingKeyFrame already requested synchronously in TryEnqueue.
        if (dropReason == VideoDropReason.StaleGeneration) RequestBootstrap();
        return false;
    }

    bool Reset(bool rejectHevc, bool rejectAv1, bool rejectHdr = false, bool incoming = false)
    {
        bool notify = false;
        lock (gateLock)
        {
            if (rejectHdr && (completed || !hdrAllowed)) return false;
            if (rejectHdr || rejectHevc) hdrAllowed = false;
            hevcRejected |= rejectHevc;
            av1Rejected |= rejectAv1;
            Interlocked.Increment(ref recoveryGeneration);
            if (queue.Count > 0)
            {
                Interlocked.Add(ref droppedOverflow, queue.Count);
                for (int i = 0; i < queue.Count; i++) onFrameDropped?.Invoke(VideoDropReason.QueueOverflow);
                queue.Clear();
            }
            if (!awaitingKeyFrame)
            {
                awaitingKeyFrame = true;
                notify = true;
            }
        }
        if (notify && !incoming && !rejectHevc && !rejectAv1 && !rejectHdr) RequestBootstrap();
        return true;
    }

    // Lost bootstrap frames can leave valid deltas arriving indefinitely.
    // Keep the callback outside the queue lock and rate-limit this recovery episode.
    void RequestBootstrap(bool timer = false)
    {
        lock (gateLock)
        {
            if (completed || !awaitingKeyFrame) return;
            if (!recovery.TryRequest(timer)) return;
        }
        onKeyFrameNeeded?.Invoke();
    }

    /// <summary>
    /// Enqueues a newly received frame from the network thread.
    /// Returns true if accepted for decoding, false if dropped.
    /// </summary>
    public bool TryEnqueue(MediaFrame frame, out VideoDropReason dropReason)
    {
        dropReason = VideoDropReason.None;
        bool needKeyNotify = false;

        lock (gateLock)
        {
            if (completed || (frame.HevcHdr && !hdrAllowed) ||
                (hevcRejected && frame.Codec == MediaCodec.Hevc) || (av1Rejected && frame.Codec == MediaCodec.Av1))
            {
                dropReason = VideoDropReason.StaleGeneration;
                return false;
            }

            // A small burst allowance must never become a persistent latency backlog.
            needKeyNotify = ExpireBacklog();
            FrameAction action;
            try
            {
                action = frameGate.Accept(frame);
            }
            catch (InvalidDataException)
            {
                Interlocked.Increment(ref droppedStale);
                dropReason = VideoDropReason.StaleGeneration;
                onFrameDropped?.Invoke(dropReason);
                goto Done;
            }

            if (action == FrameAction.Drop)
            {
                Interlocked.Increment(ref droppedAwaitingKey);
                if (!awaitingKeyFrame)
                {
                    awaitingKeyFrame = true;
                    needKeyNotify = true;
                }
                dropReason = VideoDropReason.AwaitingKeyFrame;
                onFrameDropped?.Invoke(dropReason);
                goto Done;
            }

            // If we are recovering from a previous overflow/surface reset, ignore
            // delta frames until a clean keyframe with SPS/PPS arrives.
            if (awaitingKeyFrame)
            {
                if (!frame.KeyFrame || !AvcFrameGate.HasBootstrap(frame))
                {
                    Interlocked.Increment(ref droppedAwaitingKey);
                    dropReason = VideoDropReason.AwaitingKeyFrame;
                    onFrameDropped?.Invoke(dropReason);
                    goto Done;
                }
                action = FrameAction.Reconfigure;
                awaitingKeyFrame = false;
                recovery.Reset();
                needKeyNotify = false;
            }

            // If a new keyframe arrives while older frames are still queued,
            // evict the stale GOP immediately to snap to lowest latency.
            if (action == FrameAction.Reconfigure && queue.Count > 0)
            {
                Interlocked.Add(ref droppedOverflow, queue.Count);
                for (int i = 0; i < queue.Count; i++)
                    onFrameDropped?.Invoke(VideoDropReason.QueueOverflow);
                queue.Clear();
            }
            else if (queue.Count >= capacity)
            {
                // Queue is full with dependent delta frames: evict the backlog,
                // enter keyframe recovery, and ask the host for a fresh IDR.
                int evicted = queue.Count + 1;
                queue.Clear();
                Interlocked.Add(ref droppedOverflow, evicted);
                awaitingKeyFrame = true;
                needKeyNotify = true;
                dropReason = VideoDropReason.QueueOverflow;
                for (int i = 0; i < evicted; i++) onFrameDropped?.Invoke(dropReason);
                goto Done;
            }

            queue.Enqueue(new QueuedVideoFrame(frame, action, clock.GetTimestamp(), recoveryGeneration));
            Interlocked.Increment(ref enqueuedCount);
            signal.Release();
            return true;
        }

    Done:
        if (needKeyNotify || dropReason == VideoDropReason.AwaitingKeyFrame) RequestBootstrap();
        return false;
    }

    public async ValueTask<QueuedVideoFrame?> DequeueAsync(CancellationToken ct)
    {
        while (true)
        {
            await signal.WaitAsync(ct).ConfigureAwait(false);
            bool expired;
            lock (gateLock)
            {
                expired = ExpireBacklog();
                if (queue.Count > 0)
                    return queue.Dequeue();
                if (completed)
                    return null;
            }
            if (expired) RequestBootstrap();
        }
    }

    public bool TryDequeue(out QueuedVideoFrame item)
    {
        bool expired;
        lock (gateLock)
        {
            expired = ExpireBacklog();
            if (queue.Count > 0)
            {
                item = queue.Dequeue();
                return true;
            }
        }
        if (expired) RequestBootstrap();
        item = default;
        return false;
    }

    // Called under gateLock. Evict the entire dependency chain; never decode a
    // dependent frame after expiry. The next valid SPS/PPS/IDR can start afresh.
    bool ExpireBacklog()
    {
        if (queue.Count == 0 || clock.GetElapsedTime(queue.Peek().EnqueuedTimestamp) < maximumResidence)
            return false;
        int expired = queue.Count;
        queue.Clear();
        Interlocked.Add(ref droppedExpired, expired);
        for (int i = 0; i < expired; i++) onFrameDropped?.Invoke(VideoDropReason.QueueExpired);
        awaitingKeyFrame = true;
        return true;
    }

    public void Complete()
    {
        lock (gateLock)
        {
            if (completed) return;
            completed = true;
            queue.Clear();
        }
        signal.Release();
    }
}
