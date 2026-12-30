namespace RelaxDesk.Host.Media;

// Account at media write completion. A 100 ms window spans reporting boundaries.
internal sealed class VideoSendWindow(Action<string> log)
{
    private readonly long[] _buckets = new long[100];
    private long _started, _lastMs, _rolling, _peak, _media, _payload, _lastSequence;
    private int _frames, _maxKey;
    private double _queueMax, _sendMax;
    private string? _path;
    private bool _recovered;

    public void Sent(long nowMs, long sequence, string path, bool recovered, bool key, int bytes, long media,
        double queueMs, double sendMs, long refinementKey)
    {
        if (path != _path || recovered != _recovered)
        {
            Finish(nowMs);
            _path = path;
            _recovered = recovered;
            Array.Clear(_buckets);
            _rolling = 0;
        }
        for (long i = Math.Max(_lastMs + 1, nowMs - 99); i <= nowMs; ++i)
        {
            _rolling -= _buckets[i % 100];
            _buckets[i % 100] = 0;
        }
        _lastMs = nowMs;
        _buckets[nowMs % 100] += media;
        _rolling += media;
        _peak = Math.Max(_peak, _rolling);
        _lastSequence = sequence;
        ++_frames;
        _media += media;
        _payload += bytes;
        if (key) _maxKey = Math.Max(_maxKey, bytes);
        _queueMax = Math.Max(_queueMax, queueMs);
        _sendMax = Math.Max(_sendMax, sendMs);
        if (refinementKey != 0)
            log($"encoder_refinement_sent key={refinementKey} sequence={sequence} path={path} payload_bytes={bytes} media_bytes={media}");
        if (nowMs - _started >= 2000) Finish(nowMs);
    }

    public void Finish(long nowMs)
    {
        if (_frames == 0) return;
        log($"video_send_window path={_path} recovered={_recovered} last_sequence={_lastSequence} frames={_frames} " +
            $"window_ms={nowMs - _started} payload_bytes={_payload} media_bytes={_media} max_key_bytes={_maxKey} " +
            $"peak_100ms_bytes={_peak} max_queue_us={(long)(_queueMax * 1000)} max_send_us={(long)(_sendMax * 1000)}");
        _started = nowMs;
        _frames = _maxKey = 0;
        _queueMax = _sendMax = 0;
        _payload = _media = _peak = 0;
    }
}
