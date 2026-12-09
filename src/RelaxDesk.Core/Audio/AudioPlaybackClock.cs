namespace RelaxDesk.Core.Audio;

public enum AudioTiming { Wait,Play,Drop }

// Correlates the Host's shared QPC timeline with local video submission time.
// This is not a hardware Present/speaker timestamp or physical sync proof.
public sealed class AudioPlaybackClock
{
    private readonly object _sync=new();
    private bool _anchored;
    private long _video,_local;
    private bool _videoPaused, _awaitingVideo;
    public void SetVideoPaused(bool paused)
    {
        lock (_sync)
        {
            _videoPaused = paused;
            _awaitingVideo = true;
            _anchored = false;
        }
    }

    public void Presented(long host100Ns,long local100Ns)
    {
        if(host100Ns<0||local100Ns<0)throw new ArgumentOutOfRangeException();
        lock(_sync){if(_videoPaused||_anchored&&host100Ns<=_video)return;_video=host100Ns;_local=local100Ns;_anchored=true;_awaitingVideo=false;}
    }
    // Positive values mean the audio source timeline is ahead at submission.
    public double? EstimateSubmissionSkewMs(long audio100Ns, long local100Ns)
    {
        lock (_sync)
            return _anchored ? ((double)audio100Ns - _video - ((double)local100Ns - _local)) / 10_000d : null;
    }

    public AudioTiming Decide(long audio100Ns, long local100Ns) => Decide(audio100Ns, local100Ns, out _);

    public AudioTiming Decide(long audio100Ns, long local100Ns, out double skewMs)
    {
        skewMs = double.NaN;
        if(audio100Ns<0||local100Ns<0)throw new ArgumentOutOfRangeException();
        lock(_sync)
        {
            if(_awaitingVideo)return AudioTiming.Play;
            if(!_anchored)return AudioTiming.Wait;
            double difference=(double)audio100Ns-_video-((double)local100Ns-_local);
            skewMs = difference / 10_000d;
            if(difference>50_000_000)throw new InvalidDataException("Audio timeline outside video session");
            return difference< -1_500_000?AudioTiming.Drop:difference>500_000?AudioTiming.Wait:AudioTiming.Play;
        }
    }
}
