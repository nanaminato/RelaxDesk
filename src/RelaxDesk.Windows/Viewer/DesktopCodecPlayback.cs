using System.Diagnostics;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Windows.Viewer;

// Media-thread state. Each failed codec is disabled only for this connection.
internal sealed class DesktopCodecPlayback(VideoCodecPreference preference, Action<MediaCodec> requestFallback)
{
    private bool _hevcRejected, _av1Rejected;
    private MediaCodec? _pending;
    private long _since;
    internal bool Pending => _pending.HasValue;

    internal bool Accept(MediaCodec codec)
    {
        if (preference == VideoCodecPreference.Hevc && codec != MediaCodec.Hevc ||
            preference == VideoCodecPreference.Av1 && codec != MediaCodec.Av1 ||
            preference == VideoCodecPreference.H264 && codec != MediaCodec.H264)
            throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
        return codec switch
        {
            MediaCodec.Hevc => !_hevcRejected,
            MediaCodec.Av1 => !_av1Rejected,
            _ => true
        };
    }

    internal void Decoded(MediaCodec codec, long now, bool produced)
    {
        if (produced || codec is not (MediaCodec.Hevc or MediaCodec.Av1)) _pending = null;
        else if (_pending != codec)
        {
            _pending = codec;
            _since = now;
        }
    }

    internal void CheckTimeout(long now)
    {
        if (_pending is { } codec && Stopwatch.GetElapsedTime(_since, now).TotalSeconds >= 2)
            Reject(codec);
    }

    internal void Reject(MediaCodec codec)
    {
        if (!Accept(codec)) return;
        if (preference != VideoCodecPreference.Auto)
            throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
        if (codec == MediaCodec.Hevc) _hevcRejected = true;
        else if (codec == MediaCodec.Av1) _av1Rejected = true;
        else throw new ArgumentOutOfRangeException(nameof(codec));
        _pending = null;
        requestFallback(codec);
    }
}
