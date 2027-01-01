using System.Runtime.InteropServices;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Interop;

internal static class NativeMethods
{
    private const string Library = "RelaxDesk.Native.dll";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint rd_abi_version();
    internal static void CheckVersion()
    {
        if (rd_abi_version() != 5) throw new BadImageFormatException("RelaxDesk native ABI mismatch; rebuild native and managed outputs together");
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct FrameInfo
    {
        public uint Width, Height;
        public long Timestamp;
        public uint Accumulated, DirtyCount, MoveCount, PointerBytes;
        public int PointerX, PointerY;
        public uint PointerVisible, PointerType, PointerWidth, PointerHeight, PointerPitch;
        public int HotspotX, HotspotY;
    }
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_capture_create(out nint context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl,CharSet=CharSet.Unicode)] internal static extern int rd_capture_create_display(string name,out nint context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_capture_set_frame_rate(nint context, uint framesPerSecond);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_capture_color_status(nint context, out nint json);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_capture_next(nint context, uint timeout, out FrameInfo frame);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_capture_blob(nint context, uint kind, out nint data, out uint bytes);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_capture_copy_pixels(nint context, out ulong pixels);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_capture_pixels(nint context, [Out] byte[] data, uint bytes);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void rd_capture_destroy(nint context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_create_observed(
        nint capture, uint width, uint height, uint fps, uint bitrate, int hardware, uint gop, uint rate, uint qp,
        int codec, int prepare, uint bufferMs, out nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_buffer(
        nint encoder, int stage, out EncoderBufferStatus status);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_output_qp(
        nint encoder, long timestamp, out ulong qp);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_set_bitrate(nint encoder, uint bitrate);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_rate_control(nint encoder,
        out uint mode, out uint meanBitrate, out uint mediaBitrate, out int modeStatus, out int bitrateStatus);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_create(nint capture, uint width, uint height, uint fps, uint bitrate, int hardware, out nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_create_with_gop(nint capture, uint width, uint height, uint fps, uint bitrate, int hardware, uint gopSeconds, out nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_create_profile(nint capture, uint width, uint height, uint fps, uint bitrate, int hardware, uint gopSeconds, uint rateControl, out nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_create_tuned(nint capture, uint width, uint height, uint fps, uint bitrate, int hardware, uint gopSeconds, uint rateControl, uint qualityQp, out nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_quality_qp(nint encoder, out uint qp);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_gop_frames(nint encoder, out uint frames);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_nv12_create(nint capture, uint width, uint height, uint fps, out nint converter);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_vpl_open(nint converter, uint bitrate, uint gop, int hevc);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_vpl_frame(nint converter, byte[]? bgra, uint bytes, int force, out nint data, out uint length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_vpl_rate(nint converter, uint bitrate);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_qsv_bind(nint converter, nint util, nint codec);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_qsv_render(nint converter, nint codec, nint frame, byte[]? bgra, uint bytes);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_nv12_read(nint converter, byte[]? bgra, uint bytes, nint y, int yStride, nint uv, int uvStride);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_frame(nint encoder, long timestamp, int forceKeyframe, out nint data, out uint bytes, out int keyframe, out long outputTime);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_bgra(nint encoder, byte[] bgra, uint bytes, long timestamp, int forceKeyFrame, out nint output, out uint length, out int keyframe, out long outputTime);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void rd_encoder_destroy(nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern nint rd_encoder_name(nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_timing(nint encoder, out EncodeTiming timing);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_capture_retain_hdr(nint capture, int enable);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_hevc_hdr_encoder_create(nint capture, uint width, uint height, uint fps, uint bitrate, uint gopSeconds, uint rateControl, uint qualityQp, out nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_hevc_encoder_create(nint capture, uint width, uint height, uint fps, uint bitrate, uint gopSeconds, uint rateControl, uint qualityQp, out nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_av1_encoder_create(nint capture, uint width, uint height, uint fps, uint bitrate, uint gopSeconds, uint rateControl, uint qualityQp, out nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_prepare(nint capture, uint width, uint height, uint fps, uint bitrate, uint gop, uint rate, uint qp, int codec, out nint pending);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_encoder_take(nint pending, nint capture, out nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void rd_encoder_cancel_prepare(nint pending);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_renderer_input_marker(nint renderer, nint frame, out uint bits);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_renderer_hdr_ramp(nint renderer, [Out] float[] nits, uint count);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_hdr_main10_probe(int encode, out nint bytes, out uint length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_window_hdr(nint hwnd);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_hevc_hdr_decoder_create(uint width, uint height, out nint decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_hevc_decoder_create(uint width, uint height, out nint decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_av1_decoder_create(uint width, uint height, int hardware, out nint decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_decoder_create(uint width, uint height, int hardware, out nint decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_decoder_flush(nint decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_decoder_frame(nint decoder, byte[] data, uint bytes, long timestamp, [Out] byte[] bgra, uint capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void rd_decoder_destroy(nint decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_decoder_gpu_frame(nint decoder, byte[] data, uint bytes, long timestamp, out nint frame);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_decoder_timing(nint decoder, out DecodeTiming timing);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void rd_gpu_frame_destroy(nint frame);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_window_create(nint parent, out nint child);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_window_destroy(nint child);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_renderer_create(nint frame, nint hwnd, out nint renderer);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_renderer_draw(nint renderer, nint frame, byte[] metadata, uint bytes);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_renderer_set_options(nint renderer,int verticalSync,int scalingFilter);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_renderer_set_view(nint renderer,int zoom,double panX,double panY);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_renderer_set_source(nint renderer,int x,int y,int width,int height);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_renderer_present(nint renderer, out RenderTiming timing);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_renderer_diagnostics(nint renderer, out nint json);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_renderer_read_frame(nint renderer, [Out] byte[] bgra, uint capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void rd_renderer_destroy(nint renderer);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void rd_get_live_resources(out NativeResources resources);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_capture_diagnostics(out nint json);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_codec_capabilities(out nint json);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int rd_color_convert_nv12_roundtrip(byte[] srcBgra, uint width, uint height, int hardware, int optimized, [Out] byte[] nv12Out, uint nv12Capacity, [Out] byte[] reconBgraOut, uint bgraCapacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint rd_last_error();
    internal static void Check(int result)
    {
        if (result < 0) throw new ExternalException($"{Marshal.PtrToStringUTF8(rd_last_error())}: HRESULT 0x{result:X8}", result);
    }
    internal static unsafe byte[] Copy(nint data, uint bytes, byte[]? previous = null)
    {
        switch (bytes)
        {
            case > 32 * 1024 * 1024:
                throw new InvalidDataException("Native buffer exceeds cap");
            case 0:
                return [];
        }

        if (data == 0) throw new InvalidDataException("Native buffer is missing");
        if (previous is not null && previous.Length == bytes && new ReadOnlySpan<byte>((void*)data, (int)bytes).SequenceEqual(previous))
            return previous;
        byte[] copy = new byte[bytes];
        Marshal.Copy(data, copy, 0, checked((int)bytes));
        return copy;
    }
}

// COM/MF contexts deliberately have no finalizer: create, use and dispose on a dedicated MTA worker.
internal abstract class ThreadOwned : IDisposable
{
    protected ThreadOwned() => NativeMethods.CheckVersion();
    private readonly int _owner = Environment.CurrentManagedThreadId;
    protected nint Handle;
    protected void Verify()
    {
        if (Environment.CurrentManagedThreadId != _owner) throw new InvalidOperationException("Graphics context is thread-affine");
        ObjectDisposedException.ThrowIf(Handle == 0, this);
    }
    protected abstract void Destroy(nint handle);
    public void Dispose()
    {
        if (Handle == 0) return;
        Verify(); Destroy(Handle); Handle = 0;
        GC.SuppressFinalize(this);
    }
}
