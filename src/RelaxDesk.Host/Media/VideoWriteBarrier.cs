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

    private readonly object _sync = new();
    private long _completed;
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
                Volatile.Write(ref owner._completed, sequence);
                Monitor.Pulse(owner._sync);
            }
        }
    }
}
