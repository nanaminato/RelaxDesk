using System.Diagnostics;

namespace RelaxDesk.Core.Transport;

public enum SendPriority { Control, Media, File }
public readonly record struct BandwidthSnapshot(long UploadEstimate, long DownloadEstimate, long FileRate,
    long Budget, double RttMs, double ControlQueueMs, int ControlDepth, int Waiting, long ResumeOffset);

// A session shares path pressure, not a write lock. Each caller serializes frames on its own
// stream. Admission never waits for a lower-priority stream to finish a socket write.
public sealed class BandwidthCoordinator(long ceiling = 20 * 1024 * 1024)
{
    readonly Lock sync = new();
    readonly int[] queued = new int[3];
    readonly LinkedList<TaskCompletionSource> bulk = new();
    readonly long maximum = ceiling is >= 65536 and <= 1073741824 ? ceiling : throw new ArgumentOutOfRangeException(nameof(ceiling));
    long rate = Math.Min(ceiling, 512 * 1024);
    long last = Stopwatch.GetTimestamp(), sampleStart, lastCut, uploadStart;
    long acked, received, up, down, throughput, resumeOffset;
    double credit, rtt, baseline = double.PositiveInfinity, delay;
    bool interactive = true, shared, relay;
    int depth, highRttSamples;

    public BandwidthSnapshot Snapshot
    {
        get { lock (sync) return new(up, down, throughput, Budget(), rtt, delay, depth, queued.Sum(), resumeOffset); }
    }

    public void SetPath(bool foreground, bool sharedMedium, bool viaRelay)
    {
        lock (sync) (interactive, shared, relay) = (foreground, sharedMedium, viaRelay);
    }

    public void ObserveControl(double queueMs, int queueDepth, double? roundTripMs = null)
    {
        lock (sync)
        {
            delay = Math.Max(0, queueMs);
            depth = queueDepth;
            bool congested = false;
            if (roundTripMs is > 0 and < 60000)
            {
                rtt = roundTripMs.Value;
                baseline = Math.Min(baseline, rtt);
                // A single lost ping / pong can cost a full retransmission timeout.
                // Queue-only updates neither count as another RTT nor clear pressure.
                highRttSamples = rtt > baseline + (interactive ? 20 : 60)
                    ? Math.Min(2, highRttSamples + 1) : 0;
                congested = highRttSamples == 2;
            }
            if ((depth > 3 || delay > 8 || congested) &&
                Stopwatch.GetElapsedTime(lastCut).TotalMilliseconds > 300)
            {
                highRttSamples = 0;
                lastCut = Stopwatch.GetTimestamp();
                rate = Math.Max(16384, rate * 2 / 3);
                credit = 0;
            }
        }
    }

    public void Resume(long offset)
    {
        lock (sync)
        {
            resumeOffset = offset;
            uploadStart = 0;
            acked = 0;
        }
    }
    public void Delivered(long upload, long download)
    {
        lock (sync)
        {
            long now = Stopwatch.GetTimestamp();
            if (sampleStart == 0) sampleStart = now;
            if (upload > 0 && uploadStart == 0) uploadStart = now;
            acked += upload;
            received += download;
            var elapsed = Stopwatch.GetElapsedTime(sampleStart).TotalSeconds;
            if (elapsed < .5) return;
            down = Math.Max((long)(received / elapsed), down * 9 / 10);
            received = 0;
            sampleStart = now;
            if (uploadStart == 0) { throughput = 0; return; }
            elapsed = Stopwatch.GetElapsedTime(uploadStart, now).TotalSeconds;
            if (elapsed < .45) return;
            throughput = (long)(acked / elapsed);
            up = Math.Max(throughput, up * 9 / 10);
            if (acked > 0 && depth < 3 && delay < 8 && rtt <= baseline + (interactive ? 20 : 60))
            {
                if (throughput >= Budget() * .7)
                {
                    // Avoid immediately refilling the queue after a pressure cut.
                    bool recovering = interactive && lastCut != 0 && Stopwatch.GetElapsedTime(lastCut, now).TotalSeconds < 3;
                    long step = recovering ? rate / 10 : interactive ? rate / 2 : rate;
                    rate = Math.Min(maximum, rate + Math.Max(4096, step));
                }
                else if (elapsed < 2 && throughput > 0 && throughput < rate / 2)
                    rate = Math.Max(16384, throughput * 5 / 4);
            }
            acked = 0;
            uploadStart = upload > 0 ? now : 0;
        }
    }

    long Budget()
    {
        long reserve = interactive && (relay || shared) ? Math.Min(rate / 3, down / (relay ? 4 : 8)) : 0;
        return Math.Max(16384, rate - reserve);
    }

    public int ChunkBytes
    {
        get { lock (sync) return (int)Math.Clamp(Budget() / (interactive ? 100 : 40), 1024, 65536); }
    }

    // File stream producers take turns, one complete frame per admission. Control has reserved
    // capacity even when all file slots are occupied. Media waits only for queued control.
    public async Task Send(SendPriority priority, int bytes, Func<Task> write, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(priority)) throw new ArgumentOutOfRangeException(nameof(priority));
        int lane = (int)priority;
        TaskCompletionSource? turn = null;
        if (bytes < 0 || priority == SendPriority.File && bytes > 65536) throw new ArgumentOutOfRangeException(nameof(bytes));
        lock (sync)
        {
            if (queued[lane] >= (lane == 0 ? 256 : 32)) throw new IOException("Send queue full");
            queued[lane]++;
            if (priority == SendPriority.File)
            {
                turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (bulk.Count == 0) turn.SetResult();
                bulk.AddLast(turn);
            }
        }
        Task writing;
        try
        {
            if (turn != null) await turn.Task.WaitAsync(cancellation).ConfigureAwait(false);
            while (lane > 0)
            {
                int wait = 1;
                lock (sync)
                {
                    if (queued[0] == 0 && (lane == 1 || queued[1] == 0))
                    {
                        if (lane == 1) break;
                        long budget = Budget(), now = Stopwatch.GetTimestamp();
                        credit = Math.Min(Math.Max(bytes, budget * (interactive ? .010 : .025)), credit + Stopwatch.GetElapsedTime(last, now).TotalSeconds * budget);
                        last = now;
                        if (credit >= bytes) { credit -= bytes; break; }
                        wait = Math.Clamp((int)Math.Ceiling((bytes - credit) * 1000 / budget), 1, 50);
                    }
                }
                await Task.Delay(wait, cancellation).ConfigureAwait(false);
            }
            cancellation.ThrowIfCancellationRequested();
            writing = write();
        }
        finally
        {
            lock (sync)
            {
                queued[lane]--;
                if (turn != null)
                {
                    bulk.Remove(turn);
                    bulk.First?.Value.TrySetResult();
                }
            }
        }
        await writing.ConfigureAwait(false);
    }
}
