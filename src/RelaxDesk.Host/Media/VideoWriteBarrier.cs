using System.Diagnostics;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Host.Media;

// One producer and one sender. Dequeue is too early to signal readiness:
// a large datagram key can still be waiting for QUIC credit at that point.
// Complete on every exit from the sender iteration, including a discarded
// frame. This signal says nothing about delivery or decoder continuity.
internal sealed class VideoWriteBarrier
{
    // Even a small prediction can stall on a sudden loss of send credit.
    public static bool Required(MediaCodec codec, bool reliable, bool secure, long keyAttempt = 0) =>
        codec == MediaCodec.H264 && (!reliable || keyAttempt > 0) && !secure;

    public static bool SamePath(long keyAttempt, long currentAttempt, bool reliable, bool changing) =>
        keyAttempt > 0 ? currentAttempt == keyAttempt : !reliable && !changing;

    // Only the local whole-frame deadline may abandon a partial frame. A
    // negative revision requires an independent frame before predictions.
    public static bool CanRestart(bool hasStandby, bool firstFrame, long sentPauseRevision) =>
        !hasStandby && !firstFrame && sentPauseRevision >= 0;

    // A local fallback write can finish while the Viewer has only received
    // a prefix of the first picture. Do not fill TCP with dependent frames
    // before the negotiated display-ready acknowledgement.
    internal sealed record InitialStandby(long Generation, long StartedMs)
    {
        public bool Waiting(long nowMs, long generation, bool ready, bool interrupted) =>
            !ready && !interrupted && generation == Generation && nowMs - StartedMs is >= 0 and < 10_000;
    }

    private readonly object _sync = new();
    private long _completed, _completedAt;

    // Producer only. Before serialization the sender could absorb up to
    // two frame intervals before capture blocked on a full queue. Keep
    // that tolerance in the congestion signal, without buffering frames.
    // Sustained slow writes exhaust it. Only actual idle time restores it.
    private long _occupied;
    public long QueueWait(long elapsed, long capacityTicks)
    {
        long absorbed = Math.Min(elapsed, Math.Max(0, capacityTicks - _occupied));
        _occupied += absorbed;
        return elapsed - absorbed;
    }

    public void Drain(long idleTicks) => _occupied = Math.Max(0, _occupied - Math.Max(0, idleTicks));

    public void OnNextCapture(long sequence)
    {
        if (_occupied == 0 || Pending(sequence)) return;
        Drain(Stopwatch.GetTimestamp() - Volatile.Read(ref _completedAt));
    }

    public bool Pending(long sequence) => Volatile.Read(ref _completed) < sequence;

    // Return regularly to the outer loop to process pause, path and display changes.
    public void WaitForProgress(long sequence)
    {
        lock (_sync)
            if (Pending(sequence)) Monitor.Wait(_sync, 8);
    }

    // The single sender processes sequence numbers in increasing order.
    // A path switch can bypass a pending write, so a plain boolean is unsafe.
    public readonly struct Completion(VideoWriteBarrier? owner, long sequence) : IDisposable
    {
        public void Dispose()
        {
            if (owner is null) return; // default completion on unpaced paths
            lock (owner._sync)
            {
                Volatile.Write(ref owner._completedAt, Stopwatch.GetTimestamp());
                Volatile.Write(ref owner._completed, sequence);
                Monitor.Pulse(owner._sync);
            }
        }
    }
}
