using System.Runtime.InteropServices;
using RelaxDesk.Core;
namespace RelaxDesk.Windows;

public sealed record EncodedVideo(byte[] Data, bool KeyFrame, long Timestamp);
public readonly record struct EncoderRateControl(uint Mode, uint MeanBitrate, uint MediaBitrate, int ModeStatus, int BitrateStatus);
[StructLayout(LayoutKind.Sequential)]
public struct EncodeTiming
{
    public double UploadSubmitMs, SurfaceSetupMs, ColorSubmitMs, InputWaitMs, SubmitMs, OutputWaitMs, PackMs, TotalMs, GpuUploadMs, GpuColorMs;
    public ulong UploadBytes;
    public uint AcceptedSettings, GpuTimingValid;
}

public sealed class H264Encoder : IDisposable
{
    sealed class Context : ThreadOwned
    {
        public Context(DxgiCaptureBackend? capture, int width, int height, bool hardware, int fps, int bitrate, int gopSeconds,
            VideoRateControlPreference rateControl, int qualityQp)
        {
            nint source = capture?.NativeContext ?? 0;
            int mode = hardware ? 1 : 0;
            int result = qualityQp != 0
                ? NativeMethods.rd_encoder_create_tuned(source, (uint)width, (uint)height, (uint)fps, (uint)bitrate, mode,
                    checked((uint)gopSeconds), (uint)rateControl, checked((uint)qualityQp), out Handle)
                : rateControl != VideoRateControlPreference.Auto
                ? NativeMethods.rd_encoder_create_profile(source, (uint)width, (uint)height, (uint)fps, (uint)bitrate, mode,
                    checked((uint)gopSeconds), (uint)rateControl, out Handle)
                : gopSeconds == 0
                ? NativeMethods.rd_encoder_create(source, (uint)width, (uint)height, (uint)fps, (uint)bitrate, mode, out Handle)
                : NativeMethods.rd_encoder_create_with_gop(source, (uint)width, (uint)height, (uint)fps, (uint)bitrate, mode,
                    checked((uint)gopSeconds), out Handle);
            NativeMethods.Check(result);
        }
        public nint Value { get { Verify(); return Handle; } }
        protected override void Destroy(nint handle) => NativeMethods.rd_encoder_destroy(handle);
    }
    readonly Context context;
    public bool Hardware { get; }
    public string Name => Marshal.PtrToStringUTF8(NativeMethods.rd_encoder_name(context.Value)) ?? "unknown";
    public EncodeTiming Timing { get { NativeMethods.Check(NativeMethods.rd_encoder_timing(context.Value, out var timing)); return timing; } }
    public H264Encoder(DxgiCaptureBackend? capture, int width, int height, bool hardware, int fps = 30, int bitrate = 8_000_000,
        int gopSeconds = 0, VideoRateControlPreference rateControl = VideoRateControlPreference.Auto, int qualityQp = 0)
    {
        context = new(capture, width, height, hardware, fps, bitrate, gopSeconds, rateControl, qualityQp); Hardware = hardware;
    }
    public int? ReadGopFrames()
    {
        try
        {
            int result = NativeMethods.rd_encoder_gop_frames(context.Value, out uint frames);
            return result == 0 && frames is >= 1 and <= 1440 ? (int)frames : null;
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    public int? ReadQualityQp()
    {
        try
        {
            int result = NativeMethods.rd_encoder_quality_qp(context.Value, out uint qp);
            return result == 0 && qp is >= 1 and <= 51 ? (int)qp : null;
        }
        catch (EntryPointNotFoundException) { return null; }
    }
    public bool TrySetBitrate(int bitrate) => SetBitrateStatus(bitrate) == 0;

    public int SetBitrateStatus(int bitrate)
    {
        try { return NativeMethods.rd_encoder_set_bitrate(context.Value, checked((uint)bitrate)); }
        catch (EntryPointNotFoundException error) { return error.HResult; }
    }

    public EncoderRateControl? ReadRateControl()
    {
        try
        {
            if (NativeMethods.rd_encoder_rate_control(context.Value, out uint mode, out uint mean, out uint media,
                out int modeStatus, out int bitrateStatus) == 0)
                return new(mode, mean, media, modeStatus, bitrateStatus);
        }
        catch (EntryPointNotFoundException) { }
        return null;
    }

    public EncodedVideo? EncodeGpu(long timestamp, bool forceKeyFrame)
    {
        int hr = NativeMethods.rd_encoder_frame(context.Value, timestamp, forceKeyFrame ? 1 : 0, out var data, out var bytes, out int key, out long time);
        NativeMethods.Check(hr);
        return hr == 1 ? null : new(NativeMethods.Copy(data, bytes), key != 0, time);
    }
    public EncodedVideo? EncodeBgra(byte[] pixels, long timestamp, bool forceKeyFrame = false)
    {
        int hr = NativeMethods.rd_encoder_bgra(context.Value, pixels, (uint)pixels.Length, timestamp, forceKeyFrame ? 1 : 0, out var data, out var bytes, out int key, out long time);
        NativeMethods.Check(hr);
        return hr == 1 ? null : new(NativeMethods.Copy(data, bytes), key != 0, time);
    }
    public void Dispose() => context.Dispose();
}

// GPU decode/color conversion with one explicit readback for WPF Image; CPU decode remains selectable.
public sealed class H264Decoder : IDisposable
{
    sealed class Context : ThreadOwned
    {
        public Context(int width, int height, bool hardware) => NativeMethods.Check(NativeMethods.rd_decoder_create((uint)width, (uint)height, hardware ? 1 : 0, out Handle));
        public nint Value { get { Verify(); return Handle; } }
        protected override void Destroy(nint handle) => NativeMethods.rd_decoder_destroy(handle);
    }
    readonly Context context;
    readonly int size;
    public bool Hardware { get; }
    public H264Decoder(int width, int height, bool hardware = false)
    {
        size = checked(width * height * 4); context = new(width, height, hardware); Hardware = hardware;
    }
    internal void Flush() => NativeMethods.Check(NativeMethods.rd_decoder_flush(context.Value));
    public DecodeTiming Timing
    {
        get { NativeMethods.Check(NativeMethods.rd_decoder_timing(context.Value, out var timing)); return timing; }
    }
    public GpuVideoFrame? DecodeGpu(byte[] data, long timestamp)
    {
        int hr = NativeMethods.rd_decoder_gpu_frame(context.Value, data, (uint)data.Length, timestamp, out var surface);
        NativeMethods.Check(hr); return hr == 1 ? null : new(surface);
    }
    public byte[]? Decode(byte[] data, long timestamp)
    {
        var output = new byte[size];
        return DecodeInto(data, timestamp, output) ? output : null;
    }

    internal bool DecodeInto(byte[] data, long timestamp, byte[] output)
    {
        if (output.Length != size) throw new ArgumentException("Unexpected BGRA buffer size", nameof(output));
        int hr = NativeMethods.rd_decoder_frame(context.Value, data, (uint)data.Length, timestamp, output, (uint)output.Length);
        NativeMethods.Check(hr);
        return hr != 1;
    }
    public void Dispose() => context.Dispose();
}
