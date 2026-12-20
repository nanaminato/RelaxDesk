namespace RelaxDesk.Core.Media;

// A temporary path budget. Never persist these recommendations as user preferences.
public sealed class RelayVideoBudget
{
    readonly TimeProvider clock;
    readonly long connectedAt;
    public bool StartupPending { get; private set; }

    public RelayVideoBudget(TimeProvider? time = null, bool startup = true)
    {
        clock = time ?? TimeProvider.System;
        connectedAt = clock.GetTimestamp();
        StartupPending = startup;
    }

    // Called by the session timer once the initial generation has been presented.
    // Always restore target resolution, while bounding the post-startup bitrate step
    // to observed throughput so a 3 Mbit/s relay is not slammed by a 20 Mbit/s IDR.
    public VideoSettings? RestoreQuality(VideoSettings current, VideoSettings ceiling)
    {
        if (!StartupPending || clock.GetElapsedTime(connectedAt) < TimeSpan.FromSeconds(5)) return null;
        StartupPending = false;
        int targetBitrate = ceiling.Bitrate;
        if (startupPressure && DeliveredBitsPerSecond > 0)
            targetBitrate = Math.Clamp((int)(DeliveredBitsPerSecond * 1.25),
                Math.Min(current.Bitrate, ceiling.Bitrate), ceiling.Bitrate);
        else if (ceiling.Bitrate > 4_000_000)
        {
            int observedStep = DeliveredBitsPerSecond > 0 ? (int)(DeliveredBitsPerSecond * 1.5) : 0;
            targetBitrate = Math.Min(ceiling.Bitrate, Math.Max(4_000_000, observedStep));
        }
        startupPressure = false;
        previous = null;
        var target = ceiling with
        {
            Generation = current.Generation,
            FramesPerSecond = Math.Min(current.FramesPerSecond, ceiling.FramesPerSecond),
            Bitrate = targetBitrate
        };
        return target == current ? null : target;
    }

    public void HoldReducedQuality(double seconds)
    {
        StartupPending = false;
        previous = null;
        lastChange = seconds;
        healthy = 0;
    }

    public const string Progress = "relay-video-progress-v1";
    ConnectionQualitySample? previous;
    double floorRtt = double.PositiveInfinity;
    double lastChange = double.NegativeInfinity;
    int healthy;
    bool startupPressure;
    public double DeliveredBitsPerSecond { get; private set; }

    public static bool PublicPeer(System.Net.IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal) return false;
        var ip = address.GetAddressBytes();
        return ip.Length == 16 ? (ip[0] & 0xfe) != 0xfc :
            ip is not ([10, ..] or [192, 168, ..] or [172, >= 16 and <= 31, ..] or [169, 254, ..]);
    }

    // Clarity-first by default: preserve target resolution (e.g. 2K) with conservative
    // initial bitrate and cadence so the first frame fits a 3 Mbit/s relay without blurring.
    // Only cap startup height to 720p when the user explicitly allows resolution reduction.
    public static VideoSettings Initial(VideoSettings ceiling, bool allowResolutionReduction = false) => ceiling with
    {
        Bitrate = Math.Min(ceiling.Bitrate, 1_500_000),
        FramesPerSecond = Math.Min(ceiling.FramesPerSecond, allowResolutionReduction ? 20 : 15),
        MaximumHeight = allowResolutionReduction ? Math.Min(720, ceiling.MaximumHeight ?? 720) : ceiling.MaximumHeight
    };

    public VideoSettings? Observe(ConnectionQualitySample sample, VideoSettings current, VideoSettings ceiling,
        bool allowResolutionReduction = false)
    {
        var prior = previous;
        // High frequency pongs must accumulate a whole measurement interval.
        if (prior != null && sample.TransportRevision == prior.TransportRevision &&
            sample.Seconds - prior.Seconds is >= 0 and < .5) return null;
        previous = sample;
        if (prior is null || prior.TransportRevision != sample.TransportRevision ||
            sample.Seconds - prior.Seconds is < 0.5 or > 12 ||
            sample.MediaBytes < prior.MediaBytes || sample.Frames < prior.Frames)
        {
            floorRtt = sample.RttMilliseconds > 0 ? sample.RttMilliseconds : double.PositiveInfinity;
            healthy = 0;
            DeliveredBitsPerSecond = 0;
            return null;
        }
        double elapsed = sample.Seconds - prior.Seconds;
        double delivered = (sample.MediaBytes - prior.MediaBytes) * 8d / elapsed;
        double fps = (sample.Frames - prior.Frames) / elapsed;
        if (sample.RttMilliseconds > 0) floorRtt = Math.Min(floorRtt, sample.RttMilliseconds);
        bool queued = sample.HostQueue is { } q && prior.HostQueue is { } old &&
            (q.Dropped > old.Dropped || q.BackpressureMilliseconds - old.BackpressureMilliseconds > elapsed * 150);
        bool late = sample.RttMilliseconds > floorRtt + Math.Max(90, floorRtt);
        if (delivered > 0)
            DeliveredBitsPerSecond = DeliveredBitsPerSecond == 0 ? delivered : 0.6 * delivered + 0.4 * DeliveredBitsPerSecond;
        bool pressure = queued || late || sample.ViewerDrops > prior.ViewerDrops + 2;
        if (StartupPending)
        {
            startupPressure |= pressure;
            return null;
        }
        // Align both cadence and bitrate to measured delivery so CBR does not inflate
        // per-frame size when FPS drops. Keep target resolution unless explicitly allowed.
        int cadence = current.FramesPerSecond;
        int bitrate = current.Bitrate;
        int? height = allowResolutionReduction ? current.MaximumHeight : ceiling.MaximumHeight;
        if (pressure)
        {
            healthy = 0;
            if (sample.Seconds - lastChange < 3) return null;
            int sustainable = fps > 0 ? (int)(fps * 0.85) : cadence / 2;
            cadence = Math.Max(5, Math.Min(cadence * 3 / 4, sustainable));
            int reducedBitrate = bitrate * 3 / 4;
            if (DeliveredBitsPerSecond > 0)
                reducedBitrate = Math.Min(reducedBitrate, (int)(DeliveredBitsPerSecond * 0.90));
            bitrate = Math.Clamp(reducedBitrate, Math.Min(VideoSettingsProtocol.MinimumBitrate, ceiling.Bitrate), ceiling.Bitrate);
            if (allowResolutionReduction)
            {
                int? cap = HeightForBitrate(bitrate);
                if (cap is int limit)
                    height = Math.Min(ceiling.MaximumHeight ?? limit, Math.Min(height ?? limit, limit));
            }
        }
        else
        {
            if (fps < 4 || delivered <= 0 || sample.RttMilliseconds <= 0) { healthy = 0; return null; }
            if (++healthy < 2 || sample.Seconds - lastChange < 6) return null;
            cadence += Math.Max(2, cadence / 4);
            bitrate = Math.Min(ceiling.Bitrate, bitrate + Math.Max(250_000, bitrate / 4));
            if (allowResolutionReduction)
            {
                int? cap = HeightForBitrate(bitrate);
                height = cap is int limit ? Math.Min(ceiling.MaximumHeight ?? limit, limit) : ceiling.MaximumHeight;
            }
        }
        var target = ceiling with
        {
            Generation = current.Generation,
            FramesPerSecond = Math.Min(cadence, ceiling.FramesPerSecond),
            Bitrate = Math.Min(bitrate, ceiling.Bitrate),
            MaximumHeight = height
        };
        if (target == current) return null;
        lastChange = sample.Seconds;
        healthy = 0;
        return target;
    }

    private static int? HeightForBitrate(int bitrate) => bitrate switch
    {
        < 1_500_000 => 720,
        < 4_000_000 => 1080,
        _ => null
    };

    public static TimeSpan WriteLimit(int bytes, bool reliableKeyFrame, bool firstFrame = false)
        => TimeSpan.FromMilliseconds(reliableKeyFrame
            ? firstFrame
                ? Math.Clamp(1200 + bytes * 8L / 600, 2500, 6000)
                : Math.Clamp(800 + bytes * 8L / 800, 2000, 4500)
            : 2000);
}

// A WebSocket write may finish long before the Viewer drains the relay.
// Gate capture, never discard an encoded reference frame. Allow a probe
// after 500 ms so a lost report cannot deadlock a quiet session.
public sealed class RelayFrameWindow
{
    long received, reportAt, probeAt;
    public void Report(long sequence, long now)
    {
        if (sequence <= Interlocked.Read(ref received)) return;
        Interlocked.Exchange(ref received, sequence);
        Interlocked.Exchange(ref reportAt, now);
    }

    public static int RecommendedWindow(long lastSendMs) => lastSendMs switch
    {
        >= 120 => 2,
        >= 60 => 3,
        _ => 4
    };

    public bool Wait(long sent, long now) => Wait(sent, now, maxInFlight: 4);

    public bool Wait(long sent, long now, int maxInFlight)
    {
        int window = Math.Clamp(maxInFlight, 1, 4);
        long ack = Interlocked.Read(ref received);
        if (ack <= 0 || sent - ack < window || now - Interlocked.Read(ref reportAt) > 5000) return false;
        if (now - Math.Max(probeAt, Interlocked.Read(ref reportAt)) < 500) return true;
        probeAt = now;
        return false;
    }
}
