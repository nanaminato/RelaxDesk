using System.Diagnostics;
using System.Text;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Viewer.Diagnostics;

// GPU submissions can bypass the UI dispatcher. Save bounded batches
// of sequence@elapsed_us for replay, without recording pixels or cross-device times.
internal sealed class BlurPresentationTrace(string group, Action<string> log)
{
    private readonly Lock _gate = new();
    private readonly StringBuilder _samples = new(1024);
    private (long Display, int Video, int Revision, int Width, int Height) _stream;
    private long _origin;
    private int _count;

    public static (VideoSettings Settings, VideoProfile? Profile) Request(string group, VideoSettings settings, VideoProfile? profile)
    {
        if (settings is not { FramesPerSecond: 60, Bitrate: 20_000_000 } || profile is { GopSeconds: not 0 })
            return (settings, profile);
        return group switch
        {
            "C" => (settings, (profile ?? new VideoProfile()) with { GopSeconds = 6 }),
            "D" => (settings with { Bitrate = 40_000_000 }, profile),
            _ => (settings, profile)
        };
    }

    public void Presented(MediaFrame frame, long at, int revision)
    {
        lock (_gate) Append(frame, at, revision);
    }

    private void Append(MediaFrame frame, long at, int revision)
    {
        var stream = (frame.DisplayGeneration, frame.VideoGeneration, revision, frame.Width, frame.Height);
        if (_stream != stream)
        {
            WriteBatch();
            _stream = stream;
        }
        if (_origin == 0) _origin = at;
        if (_count != 0) _samples.Append(',');
        _samples.Append(frame.Sequence).Append('@').Append((long)Stopwatch.GetElapsedTime(_origin, at).TotalMicroseconds);
        if (++_count == 32) WriteBatch();
    }

    public void Flush()
    {
        lock (_gate) WriteBatch();
    }

    private void WriteBatch()
    {
        if (_count == 0) return;
        log($"blur_present group={group} display={_stream.Display} video={_stream.Video} revision={_stream.Revision} " +
            $"size={_stream.Width}x{_stream.Height} samples={_samples}");
        _samples.Clear();
        _count = 0;
    }
}
