using System.Runtime.InteropServices;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Interop;

namespace RelaxDesk.Windows.Media;

public sealed record EncodedVideo(byte[] Data, bool KeyFrame, long Timestamp)
{
    public ulong? OutputQp { get; init; }
}

[StructLayout(LayoutKind.Sequential)]
public struct EncoderBufferStatus
{
    public uint Requested, Readback;
    public int SetHr, ReadHr;
    public uint ReadValid;
}

public enum EncoderBufferStage { Initial, Finalized, Live }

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
    private sealed class Context : ThreadOwned
    {
        public Context(nint prepared) => Handle = prepared;

        public Context(DxgiCaptureBackend? capture, int width, int height, bool hardware, int fps, int bitrate, int gopSeconds,
            VideoRateControlPreference rateControl, int qualityQp, bool hevc, bool av1, bool hdr, int? diagnosticBufferMs)
        {
            nint source = capture?.NativeContext ?? 0;
            int mode = hardware ? 1 : 0;
            int result = diagnosticBufferMs is { } ms
                ? NativeMethods.rd_encoder_create_observed(source, (uint)width, (uint)height, (uint)fps, (uint)bitrate, mode,
                    checked((uint)gopSeconds), (uint)rateControl, checked((uint)qualityQp), hdr ? 3 : av1 ? 2 : hevc ? 1 : 0,
                    0, checked((uint)ms), out Handle)
                : hdr
                ? NativeMethods.rd_hevc_hdr_encoder_create(source, (uint)width, (uint)height, (uint)fps, (uint)bitrate,
                    checked((uint)gopSeconds), (uint)rateControl, checked((uint)qualityQp), out Handle)
                : av1
                ? NativeMethods.rd_av1_encoder_create(source, (uint)width, (uint)height, (uint)fps, (uint)bitrate,
                    checked((uint)gopSeconds), (uint)rateControl, checked((uint)qualityQp), out Handle)
                : hevc
                ? NativeMethods.rd_hevc_encoder_create(source, (uint)width, (uint)height, (uint)fps, (uint)bitrate,
                    checked((uint)gopSeconds), (uint)rateControl, checked((uint)qualityQp), out Handle)
                : qualityQp != 0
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

    // Both preparation and adoption belong to the capture thread. Only the
    // native device snapshot is available to the MTA initialization worker.
    public sealed class Preparation : IDisposable
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        private nint pending;
        private readonly bool detailed;

        public Preparation(DxgiCaptureBackend capture, int width, int height, int fps, int bitrate,
            int gop, VideoRateControlPreference rate, int qp, bool hevc, bool av1 = false, int? diagnosticBufferMs = null)
        {
            detailed = diagnosticBufferMs.HasValue;
            NativeMethods.Check(diagnosticBufferMs is { } ms
                ? NativeMethods.rd_encoder_create_observed(capture.NativeContext, (uint)width, (uint)height,
                    (uint)fps, (uint)bitrate, 1, (uint)gop, (uint)rate, (uint)qp, av1 ? 2 : hevc ? 1 : 0, 1, checked((uint)ms), out pending)
                : NativeMethods.rd_encoder_prepare(capture.NativeContext, (uint)width, (uint)height,
                (uint)fps, (uint)bitrate, (uint)gop, (uint)rate, (uint)qp, av1 ? 2 : hevc ? 1 : 0, out pending));
        }

        public H264Encoder? TryTake(DxgiCaptureBackend capture)
        {
            VerifyOwner();
            ObjectDisposedException.ThrowIf(pending == 0, this);
            int result = NativeMethods.rd_encoder_take(pending, capture.NativeContext, out var handle);
            if (result == 1) return null;
            NativeMethods.Check(result);
            return new H264Encoder(handle, detailed);
        }

        private void VerifyOwner()
        {
            if (owner != Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("Encoder preparation is thread-affine");
        }

        public void Dispose()
        {
            VerifyOwner();
            if (pending != 0) NativeMethods.rd_encoder_cancel_prepare(pending);
            pending = 0;
        }
    }

    private readonly bool _detailed;
    private static long _nextInstance;
    public long Instance { get; } = Interlocked.Increment(ref _nextInstance);

    private H264Encoder(nint prepared, bool detailed)
    {
        _detailed = detailed;
        _context = new Context(prepared);
        Hardware = true;
    }

    private readonly Context _context;
    public bool Hardware { get; }
    public bool HevcHdr { get; }
    public string Name => Marshal.PtrToStringUTF8(NativeMethods.rd_encoder_name(_context.Value)) ?? "unknown";
    public EncodeTiming Timing { get { NativeMethods.Check(NativeMethods.rd_encoder_timing(_context.Value, out var timing)); return timing; } }
    public H264Encoder(DxgiCaptureBackend? capture, int width, int height, bool hardware, int fps = 30, int bitrate = 8_000_000,
        int gopSeconds = 0, VideoRateControlPreference rateControl = VideoRateControlPreference.Auto, int qualityQp = 0, bool hevc = false, bool av1 = false, bool hdr = false,
        int? diagnosticBufferMs = null)
    {
        _detailed = diagnosticBufferMs.HasValue;
        _context = new(capture, width, height, hardware, fps, bitrate, gopSeconds, rateControl, qualityQp, hevc, av1, hdr, diagnosticBufferMs);
        Hardware = hardware;
        HevcHdr = hdr;
    }
    public int? ReadGopFrames() => ReadGopFrames(diagnostic: false);
    public int? ReadGopFrames(bool diagnostic)
    {
        try
        {
            int result = NativeMethods.rd_encoder_gop_frames(_context.Value, out uint frames);
            return result == 0 && frames >= 1 && frames <= (diagnostic ? 65535u : 1440u) ? (int)frames : null;
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    public int? ReadQualityQp()
    {
        try
        {
            int result = NativeMethods.rd_encoder_quality_qp(_context.Value, out uint qp);
            return result == 0 && qp is >= 1 and <= 51 ? (int)qp : null;
        }
        catch (EntryPointNotFoundException) { return null; }
    }
    public bool TrySetBitrate(int bitrate) => SetBitrateStatus(bitrate) == 0;

    public int SetBitrateStatus(int bitrate)
    {
        try { return NativeMethods.rd_encoder_set_bitrate(_context.Value, checked((uint)bitrate)); }
        catch (EntryPointNotFoundException error) { return error.HResult; }
    }

    public EncoderRateControl? ReadRateControl()
    {
        try
        {
            if (NativeMethods.rd_encoder_rate_control(_context.Value, out uint mode, out uint mean, out uint media,
                out int modeStatus, out int bitrateStatus) == 0)
                return new(mode, mean, media, modeStatus, bitrateStatus);
        }
        catch (EntryPointNotFoundException) { }
        return null;
    }

    public EncoderBufferStatus? ReadBuffer(EncoderBufferStage stage) =>
        _detailed && NativeMethods.rd_encoder_buffer(_context.Value, (int)stage, out var status) == 0 ? status : null;

    private EncodedVideo Output(nint data, uint bytes, int key, long time) =>
        new(NativeMethods.Copy(data, bytes), key != 0, time)
        {
            OutputQp = _detailed && NativeMethods.rd_encoder_output_qp(_context.Value, time, out ulong qp) == 0 ? qp : null
        };

    public EncodedVideo? EncodeGpu(long timestamp, bool forceKeyFrame)
    {
        int hr = NativeMethods.rd_encoder_frame(_context.Value, timestamp, forceKeyFrame ? 1 : 0, out var data, out var bytes, out int key, out long time);
        NativeMethods.Check(hr);
        return hr == 1 ? null : Output(data, bytes, key, time);
    }
    public EncodedVideo? EncodeBgra(byte[] pixels, long timestamp, bool forceKeyFrame = false)
    {
        int hr = NativeMethods.rd_encoder_bgra(_context.Value, pixels, (uint)pixels.Length, timestamp, forceKeyFrame ? 1 : 0, out var data, out var bytes, out int key, out long time);
        NativeMethods.Check(hr);
        return hr == 1 ? null : Output(data, bytes, key, time);
    }
    public void Dispose() => _context.Dispose();
}

// GPU decode/color conversion with one explicit readback for WPF Image; CPU decode remains selectable.
public sealed class H264Decoder : IDisposable
{
    private sealed class Context : ThreadOwned
    {
        public Context(int width, int height, bool hardware, bool hevc, bool av1, bool hdr) => NativeMethods.Check(hdr
            ? NativeMethods.rd_hevc_hdr_decoder_create((uint)width, (uint)height, out Handle)
            : av1
            ? NativeMethods.rd_av1_decoder_create((uint)width, (uint)height, hardware ? 1 : 0, out Handle)
            : hevc
            ? NativeMethods.rd_hevc_decoder_create((uint)width, (uint)height, out Handle)
            : NativeMethods.rd_decoder_create((uint)width, (uint)height, hardware ? 1 : 0, out Handle));
        public nint Value { get { Verify(); return Handle; } }
        protected override void Destroy(nint handle) => NativeMethods.rd_decoder_destroy(handle);
    }

    private readonly Context _context;
    private readonly int _size;
    public bool Hardware { get; }
    public H264Decoder(int width, int height, bool hardware = false, bool hevc = false, bool av1 = false, bool hdr = false)
    {
        _size = checked(width * height * 4); _context = new(width, height, hardware, hevc, av1, hdr); Hardware = hardware || hevc;
    }
    public static bool HasHdrOutput(nint window)
    {
        try { return window != 0 && NativeMethods.rd_window_hdr(window) == 0; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return false; }
    }

    public static bool CanDecodeHdr()
    {
        try
        {
            using var decoder = new H264Decoder(640, 360, hardware: true, hevc: true, hdr: true);
            return true;
        }
        catch (Exception error) when (error is ExternalException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    public static bool CanDecodeHevc()
    {
        try
        {
            using var decoder = new H264Decoder(640, 360, hevc: true);
            return true;
        }
        catch (Exception error) when (error is ExternalException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }
    public static bool CanDecodeAv1()
    {
        try
        {
            using var decoder = new H264Decoder(640, 360, hardware: true, av1: true);
            return true;
        }
        catch (Exception error) when (error is ExternalException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    internal void Flush() => NativeMethods.Check(NativeMethods.rd_decoder_flush(_context.Value));
    public DecodeTiming Timing
    {
        get { NativeMethods.Check(NativeMethods.rd_decoder_timing(_context.Value, out var timing)); return timing; }
    }
    public GpuVideoFrame? DecodeGpu(byte[] data, long timestamp)
    {
        int hr = NativeMethods.rd_decoder_gpu_frame(_context.Value, data, (uint)data.Length, timestamp, out var surface);
        NativeMethods.Check(hr); return hr == 1 ? null : new(surface);
    }
    public byte[]? Decode(byte[] data, long timestamp)
    {
        var output = new byte[_size];
        return DecodeInto(data, timestamp, output) ? output : null;
    }

    internal bool DecodeInto(byte[] data, long timestamp, byte[] output)
    {
        if (output.Length != _size) throw new ArgumentException("Unexpected BGRA buffer size", nameof(output));
        int hr = NativeMethods.rd_decoder_frame(_context.Value, data, (uint)data.Length, timestamp, output, (uint)output.Length);
        NativeMethods.Check(hr);
        return hr != 1;
    }
    public void Dispose() => _context.Dispose();
}
