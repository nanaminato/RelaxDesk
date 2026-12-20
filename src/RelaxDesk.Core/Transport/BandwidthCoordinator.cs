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
    long rate = Math.Min(ceiling, 128 * 1024);
    long last = Stopwatch.GetTimestamp(), sampleStart, lastCut, uploadStart, lastGrowth;
    long acked, received, up, down, throughput, resumeOffset, pressureRate;
    double credit, rtt, baseline = double.PositiveInfinity, delay;
    bool interactive = true, shared, relay;
    int depth, highRttSamples;
    long lastFile;
    // Do not charge the uploader for jitter already present with video alone.
    double idleJitter;
    double DelayLimit => interactive ? 14 + Math.Min(idleJitter, 16) : 60;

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
                bool idle = lastFile == 0 || Stopwatch.GetElapsedTime(lastFile).TotalSeconds > 2;
                if (idle)
                    idleJitter += (Math.Min(32, rtt - baseline) - idleJitter) / 4;
                // A single lost ping / pong can cost a full retransmission timeout.
                // Queue-only updates neither count as another RTT nor clear pressure.
                // At low relay rates a single WSS loss can delay several
                // heartbeats despite a nearly empty file stream. Require a
                // longer run before cutting again, never mask a local queue.
                int required = interactive && relay && rate <= 128 * 1024 ? 3 : 2;
                highRttSamples = !idle && rtt > baseline + DelayLimit
                    ? Math.Min(required, highRttSamples + 1) : 0;
                congested = highRttSamples >= required;
            }
            if ((depth > 3 || delay > 8 || congested) &&
                Stopwatch.GetElapsedTime(lastCut).TotalMilliseconds > 300)
            {
                highRttSamples = 0;
                lastCut = Stopwatch.GetTimestamp();
                // Keep the last pressure point for conservative recovery.
                pressureRate = rate;
                rate = Math.Max(16384, rate * 2 / 3);
                credit = 0;
            }
        }
    }

    // A later TCP segment can expose a lost tail to ACK/SACK recovery.
    // Never retransmit input or use the later response as the original RTT.
    public TimeSpan? TcpProbeDelay
    {
        get
        {
            lock (sync)
            {
                if (!interactive || depth != 0 || baseline > 100 || lastFile == 0 ||
                    Stopwatch.GetElapsedTime(lastFile).TotalSeconds > 1) return null;
                return TimeSpan.FromMilliseconds(Math.Max(35, baseline + DelayLimit));
            }
        }
    }

    public void Resume(long offset)
    {
        lock (sync)
        {
            resumeOffset = offset;
            uploadStart = lastGrowth = 0;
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
            if (elapsed >= .5)
            {
                down = Math.Max((long)(received / elapsed), down * 9 / 10);
                received = 0;
                sampleStart = now;
                if (uploadStart == 0 || upload == 0 && Stopwatch.GetElapsedTime(uploadStart, now).TotalSeconds > 2)
                {
                    uploadStart = acked = throughput = 0;
                }
            }
            // Video delivery must not close the file sample before its ACK arrives.
            if (upload <= 0) return;
            elapsed = Stopwatch.GetElapsedTime(uploadStart, now).TotalSeconds;
            if (elapsed < .20) return;
            throughput = (long)(acked / elapsed);
            up = Math.Max(throughput, up * 9 / 10);
            if (acked > 0 && depth < 3 && delay < 8 && rtt <= baseline + DelayLimit - 2)
            {
                if (throughput >= Budget() * .78)
                {
                    double sinceCut = lastCut == 0 ? double.PositiveInfinity : Stopwatch.GetElapsedTime(lastCut, now).TotalSeconds;
                    bool recovering = interactive && sinceCut < 4;
                    if (!recovering || sinceCut > .45 && Stopwatch.GetElapsedTime(lastGrowth, now).TotalSeconds >= .4)
                    {
                        // Double only while ACKs keep pace on a clear link. Near a
                        // previous congestion point probe in much smaller steps.
                        bool nearLimit = interactive && pressureRate > 0 && rate >= pressureRate / 2 && sinceCut < 8;
                        // A relay has a second congestion window. A full doubling
                        // can fill the proxy before the next end-to-end ACK.
                        long step = recovering || nearLimit ? rate / 12 :
                            interactive && relay ? rate / 2 : rate;
                        rate = Math.Min(maximum, rate + Math.Max(2048, step));
                        lastGrowth = now;
                    }
                }
                else if (elapsed < 2 && throughput > 0 && throughput < rate / 2)
                    rate = Math.Max(16384, throughput * 5 / 4);
            }
            acked = 0;
            uploadStart = now;
        }
    }

    long Budget()
    {
        long reserve = interactive && (relay || shared) ? Math.Min(rate / 3, down / (relay ? 4 : 8)) : 0;
        return Math.Max(16384, rate - reserve);
    }

    public int ChunkBytes
    {
        get { lock (sync) return (int)Math.Clamp(Budget() / (interactive ? 160 : 40), 1024, 65536); }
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
            double oversleep = 0;
            while (lane > 0)
            {
                int wait = 1;
                lock (sync)
                {
                    if (queued[0] == 0 && (lane == 1 || queued[1] == 0))
                    {
                        if (lane == 1) break;
                        long budget = Budget(), now = Stopwatch.GetTimestamp();
                        // Coarse timers can wake at 15.6 ms even for a 6 ms delay.
                        // Preserve at most another 10 ms of earned tokens, never
                        // credited in advance and never accumulated while idle.
                        double burst = budget * (interactive ? .010 : .025);
                        if (interactive && down > 0) burst += Math.Min(bytes, 4096);
                        if (interactive && oversleep > .003)
                            burst = Math.Max(burst, budget * (.010 + Math.Min(.010, oversleep)));
                        credit = Math.Min(Math.Max(bytes, burst),
                            credit + Stopwatch.GetElapsedTime(last, now).TotalSeconds * budget);
                        last = now;
                        if (credit >= bytes) { credit -= bytes; lastFile = now; break; }
                        wait = Math.Clamp((int)Math.Ceiling((bytes - credit) * 1000 / budget), 1, 50);
                    }
                }
                long started = Stopwatch.GetTimestamp();
                await Task.Delay(wait, cancellation).ConfigureAwait(false);
                oversleep = Stopwatch.GetElapsedTime(started).TotalSeconds - wait / 1000d;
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
