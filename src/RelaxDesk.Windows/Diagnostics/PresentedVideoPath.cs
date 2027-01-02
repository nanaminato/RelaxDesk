using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Diagnostics;

// Keep only frame metadata. The decoder owns all compressed data and pixel buffers.
internal sealed class PresentedVideoPath
{
    internal readonly record struct FrameInfo(long Sequence, int Generation, MediaCodec Codec, bool Hardware,
        int Width, int Height, bool Gpu, string? Fallback, bool? HardwareDecoded, EncoderFallbackReason RuntimeFallback, bool HevcHdr);

    internal readonly record struct Snapshot(FrameInfo Frame, VideoEncoderStatus? Status)
    {
        internal string CompactLabel()
        {
            var frame = Frame;
            var codec = VideoEncoderStatusProtocol.BaseCodec(frame.Codec);
            return codec switch
            {
                MediaCodec.DeflateBgra => "RGB",
                MediaCodec.Av1 => "AV1",
                MediaCodec.Hevc => frame.HevcHdr ? "H.265 HDR" : "H.265",
                MediaCodec.Hevc444 => "H.265 4:4:4",
                MediaCodec.H264444 => "H.264 4:4:4",
                _ => "H.264"
            };
        }

        internal string Format(bool includeEncoderName = true)
        {
            var frame = Frame;
            var details = Status;
            var codec = VideoEncoderStatusProtocol.BaseCodec(frame.Codec);
            string encoding = codec == MediaCodec.DeflateBgra
                ? Strings.Get("Viewer.PictureLossless")
                : (codec == MediaCodec.Av1 ? "AV1 4:2:0 · " : frame.HevcHdr ? "H.265 Main10 HDR 4:2:0 · " : codec == MediaCodec.Hevc ? "H.265 4:2:0 · " : codec == MediaCodec.Hevc444 ? "H.265 4:4:4 · " : codec == MediaCodec.H264444 ? "H.264 4:4:4 · " : "H.264 4:2:0 · ") + Strings.Get(frame.Hardware ? "Ui.SessionToolbar.Text393" : "Ui.SessionToolbar.Text469");
            string text = encoding + " · " + (frame.Gpu ? Strings.Get("Viewer.DisplayModeGpu") : Strings.Get("Ui.SessionToolbar.Text022"));
            if (frame.HardwareDecoded is bool hardwareDecoded)
                text += " · " + Strings.Get(hardwareDecoded ? "Viewer.HardwareDecodingActive" : "Viewer.SoftwareDecodingActive");
            string? encoderFallback = null;
            string? formatFallback = frame.Fallback;
            if (details is { } info)
            {
                var items = new List<string> { $"{info.Width}×{info.Height}", $"{info.FrameRateLimit} FPS" };
                if (includeEncoderName) items.Insert(0, info.Name);
                if (info.TargetBitrate is int target)
                {
                    string bitrateLabel = info.RateMode == EncoderRateMode.ConstantQuality
                        ? "Viewer.QualityBitrateBudget" : "Viewer.VideoBitrate";
                    items.Add($"{Strings.Get(bitrateLabel)}: {target / 1_000_000d:0.##} Mbps");
                }
                string? rateLabel = info.RateMode switch
                {
                    EncoderRateMode.ConstantBitrate => "CBR",
                    EncoderRateMode.ConstrainedVariableBitrate => Strings.Get("Viewer.PeakVbr"),
                    EncoderRateMode.ConstantQuality => info.Codec == MediaCodec.H264444 ? "CRF" : Strings.Get("Viewer.ConstantQuality"),
                    _ => null
                };
                if (rateLabel is not null) items.Add(rateLabel);
                if (info.QualityQp is int qp) items.Add($"QP {qp}");
                if (info.GopFrames is int gop) items.Add($"GOP {gop}");
                text += Environment.NewLine + string.Join(" · ", items);
                encoderFallback = info.Fallback switch
                {
                    EncoderFallbackReason.HardwareUnavailable => "Viewer.HardwareEncoderUnavailable",
                    EncoderFallbackReason.SoftwareUnavailable => "Viewer.SoftwareEncoderUnavailable",
                    _ => null
                };
                if (info.QualityBudgetExceeded) text += Environment.NewLine + Strings.Get("Viewer.QualityBudgetExceeded");
                else if (info.RateControlAdjusted) text += Environment.NewLine + Strings.Get("Viewer.RateControlAdjusted");
                if (info.GopAdjusted)
                    text += Environment.NewLine + Strings.Get("Viewer.VideoGopAdjusted");
                if (info.SoftwarePacingLimited)
                    text += Environment.NewLine + Strings.Get("Viewer.SoftwareEncodePacingLimited");
                if (info.BitratePacingLimited)
                    text += Environment.NewLine + Strings.Get("Viewer.BitratePacingLimited");
                if (info.Policy.HasFlag(EncoderPolicyApplied.SoftwareOnly))
                    encoderFallback = "Viewer.HostRequiresSoftwareEncoder";
                if (info.Policy.HasFlag(EncoderPolicyApplied.StandardChroma))
                    formatFallback = "Viewer.HostDisallowsH264444";
            }
            switch (frame.RuntimeFallback)
            {
                case EncoderFallbackReason.HardwareFailed:
                    encoderFallback = "Viewer.HardwareEncoderFailed";
                    break;
                case EncoderFallbackReason.HighChromaFailed:
                    formatFallback = "Viewer.Picture444RuntimeFallback";
                    break;
                case EncoderFallbackReason.QualityBudgetExceeded:
                {
                    if (!MediaProtocol.IsStandardVideo(frame.Codec))
                        encoderFallback = "Viewer.SoftwareEncoderUnavailable";
                    else if (details?.QualityBudgetExceeded != true)
                        text += Environment.NewLine + Strings.Get("Viewer.QualityBudgetExceeded");
                    break;
                }
            }

            if (formatFallback is not null) text += Environment.NewLine + Strings.Get(formatFallback);
            if (encoderFallback is not null) text += Environment.NewLine + Strings.Get(encoderFallback);
            return text;
        }
    }

    private readonly object _sync = new();
    private readonly List<(long Sequence, VideoEncoderStatus Status)> _history = new(8);
    private FrameInfo? _frame;

    internal void Present(MediaFrame frame, bool gpu, string? fallback, bool? hardwareDecoded, EncoderFallbackReason runtimeFallback)
    {
        lock (_sync)
            _frame = new(frame.Sequence, frame.VideoGeneration, frame.Codec, frame.HardwareEncoded,
                frame.Width, frame.Height, gpu, fallback, MediaProtocol.IsStandardVideo(frame.Codec) ? hardwareDecoded : null,
                runtimeFallback, frame.HevcHdr);
    }

    internal void Receive(long sequence, VideoEncoderStatus status)
    {
        lock (_sync)
        {
            if (_history.Count > 0 && sequence <= _history[^1].Sequence) return;
            if (_history.Count == 8) _history.RemoveAt(0);
            _history.Add((sequence, status));
        }
    }

    internal Snapshot? Read()
    {
        lock (_sync)
        {
            if (_frame is not { } frame) return null;
            for (int i = _history.Count - 1; i >= 0; i--)
            {
                var entry = _history[i];
                if (entry.Sequence > frame.Sequence) continue;
                var status = entry.Status;
                if (status.VideoGeneration == frame.Generation && status.Codec == VideoEncoderStatusProtocol.BaseCodec(frame.Codec) &&
                    status.Hardware == frame.Hardware && status.Width == frame.Width && status.Height == frame.Height)
                    return new(frame, status);
                // A newer incompatible status supersedes earlier settings.
                break;
            }
            return new(frame, null);
        }
    }

    internal void Reset()
    {
        lock (_sync)
        {
            _frame = null;
            _history.Clear();
        }
    }
}
