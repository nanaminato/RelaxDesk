using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Interop;
using System.Globalization;
using System.Runtime.InteropServices;

namespace RelaxDesk.Windows.Media;

/// <summary>
/// Optional dynamic runtime loader for shared FFmpeg libraries (avcodec / avutil / swscale).
/// Enables zero-subprocess in-process encoding/decoding for libx264rgb (H.264 4:4:4) and
/// hardware HEVC 4:4:4 (hevc_nvenc / hevc_qsv) when shared DLLs are deployed alongside the app,
/// without vendoring any GPL source code into RelaxDesk.
/// </summary>
internal static unsafe class AvCodecNative
{
    public const string DirectoryVariable = "RELAXDESK_AVCODEC_DIR";

    // FFmpeg AVPixelFormat constants (stable across FFmpeg 6/7/8/9, libavutil 58-60).
    internal const int AvPixFmtYuv444P = 5;
    internal const int AvPixFmtBgr24 = 3;
    internal const int AvPixFmtNv12 = 23;
    internal const int AvPixFmtBgra = 28;
    internal const int AvPixFmtGbrp = 82;

    internal const int AvErrorEagain = -11;
    internal const int AvErrorEof = -(('E') | ('O' << 8) | ('F' << 16) | (' ' << 24));
    internal const int AvOptSearchChildren = 1;
    internal const int AvPktFlagKey = 0x0001;
    internal const int AvPictureTypeNone = 0;
    internal const int AvPictureTypeI = 1;
    internal const int AvLogQuiet = -8;
    internal const int SwsFastBilinear = 1;

    private static readonly object LoadSync = new();
    private static AvApi? _loaded;
    private static volatile bool _probed;

    internal static bool IsAvailable => TryLoad() is not null;

    internal static string? LoadedVersion => TryLoad()?.VersionLabel;

    internal static AvApi? TryLoad()
    {
        if (_probed) return _loaded;
        lock (LoadSync)
        {
            if (_probed) return _loaded;
            _loaded = LoadCore();
            _probed = true;
            return _loaded;
        }
    }

    internal static bool HasEncoder(string name)
    {
        var api = TryLoad();
        if (api is null) return false;
        nint namePtr = Marshal.StringToCoTaskMemUTF8(name);
        try { return api.FindEncoderByName(namePtr) != 0; }
        finally { Marshal.FreeCoTaskMem(namePtr); }
    }

    internal static bool HasDecoder(string name)
    {
        var api = TryLoad();
        if (api is null) return false;
        nint namePtr = Marshal.StringToCoTaskMemUTF8(name);
        try { return api.FindDecoderByName(namePtr) != 0; }
        finally { Marshal.FreeCoTaskMem(namePtr); }
    }

    private static AvApi? LoadCore()
    {
        string[] searchDirs =
        [
            Environment.GetEnvironmentVariable(DirectoryVariable) ?? "",
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "ffmpeg-shared"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg")
        ];

        (string avcodec, string avutil, string swscale, string swresample)[] candidates =
        [
            ("avcodec-63.dll", "avutil-61.dll", "swscale-10.dll", "swresample-7.dll"),
            ("avcodec-62.dll", "avutil-60.dll", "swscale-9.dll", "swresample-6.dll"),
            ("avcodec-61.dll", "avutil-59.dll", "swscale-8.dll", "swresample-5.dll"),
            ("avcodec-60.dll", "avutil-58.dll", "swscale-7.dll", "swresample-4.dll"),
            ("avcodec.dll", "avutil.dll", "swscale.dll", "swresample.dll")
        ];

        foreach (string dir in searchDirs)
        {
            // The default encoder must not probe the working directory or PATH.
            if (!Path.IsPathFullyQualified(dir)) continue;
            foreach (var (codecName, utilName, swsName, swrName) in candidates)
            {
                if (!TryLoadLibrary(dir, utilName, out nint utilLib)) continue;
                // Preload swresample from the same directory so avcodec's import resolves without PATH.
                TryLoadLibrary(dir, swrName, out nint swrLib);
                if (!TryLoadLibrary(dir, codecName, out nint codecLib))
                {
                    if (swrLib != 0) NativeLibrary.Free(swrLib);
                    NativeLibrary.Free(utilLib);
                    continue;
                }
                if (!TryLoadLibrary(dir, swsName, out nint swsLib))
                {
                    NativeLibrary.Free(codecLib);
                    if (swrLib != 0) NativeLibrary.Free(swrLib);
                    NativeLibrary.Free(utilLib);
                    continue;
                }

                var api = BindApi(codecLib, utilLib, swsLib);
                if (api is not null) return api;

                NativeLibrary.Free(swsLib);
                NativeLibrary.Free(codecLib);
                if (swrLib != 0) NativeLibrary.Free(swrLib);
                NativeLibrary.Free(utilLib);
            }
        }
        return null;
    }

    private static bool TryLoadLibrary(string dir, string fileName, out nint handle)
    {
        handle = 0;
        string full = Path.Combine(dir, fileName);
        return File.Exists(full) && NativeLibrary.TryLoad(full, out handle);
    }

    private static AvApi? BindApi(nint codecLib, nint utilLib, nint swsLib)
    {
        if (!NativeLibrary.TryGetExport(codecLib, "avcodec_version", out nint verPtr)) return null;
        var getVersion = (delegate* unmanaged[Cdecl]<uint>)verPtr;
        uint version = getVersion();
        uint major = version >> 16;
        // Exact x64 AVCodecContext/AVFrame/AVPacket ABI verified against FFmpeg 9.1 (avcodec-63 / avutil-61).
        if (major != 63) return null;

        if (NativeLibrary.TryGetExport(utilLib, "av_log_set_level", out nint logLevelPtr))
            ((delegate* unmanaged[Cdecl]<int, void>)logLevelPtr)(AvLogQuiet);

        bool Get(nint lib, string name, out nint ptr) => NativeLibrary.TryGetExport(lib, name, out ptr);
        if (!Get(codecLib, "avcodec_find_encoder_by_name", out nint findEnc) ||
            !Get(codecLib, "avcodec_find_decoder_by_name", out nint findDec) ||
            !Get(codecLib, "avcodec_alloc_context3", out nint allocCtx) ||
            !Get(codecLib, "avcodec_free_context", out nint freeCtx) ||
            !Get(codecLib, "avcodec_open2", out nint open2) ||
            !Get(codecLib, "avcodec_send_frame", out nint sendFrame) ||
            !Get(codecLib, "avcodec_receive_packet", out nint recvPkt) ||
            !Get(codecLib, "avcodec_send_packet", out nint sendPkt) ||
            !Get(codecLib, "avcodec_receive_frame", out nint recvFrame) ||
            !Get(codecLib, "avcodec_flush_buffers", out nint flush) ||
            !Get(codecLib, "av_packet_alloc", out nint pktAlloc) ||
            !Get(codecLib, "av_packet_free", out nint pktFree) ||
            !Get(codecLib, "av_packet_unref", out nint pktUnref) ||
            !Get(utilLib, "av_frame_alloc", out nint frameAlloc) ||
            !Get(utilLib, "av_frame_free", out nint frameFree) ||
            !Get(utilLib, "av_frame_get_buffer", out nint frameGetBuf) ||
            !Get(utilLib, "av_frame_make_writable", out nint frameWritable) ||
            !Get(utilLib, "av_frame_unref", out nint frameUnref) ||
            !Get(utilLib, "av_opt_set", out nint optSet) ||
            !Get(utilLib, "av_opt_set_int", out nint optSetInt) ||
            !Get(utilLib, "av_opt_set_pixel_fmt", out nint optSetPixFmt) ||
            !Get(utilLib, "av_opt_set_image_size", out nint optSetSize) ||
            !Get(utilLib, "av_opt_set_q", out nint optSetQ) ||
            !Get(swsLib, "sws_getContext", out nint swsGet) ||
            !Get(swsLib, "sws_scale", out nint swsScale) ||
            !Get(swsLib, "sws_freeContext", out nint swsFree))
            return null;

        uint minor = (version >> 8) & 0xFF;
        uint micro = version & 0xFF;
        return new AvApi(utilLib,
            $"libavcodec {major}.{minor}.{micro}",
            (delegate* unmanaged[Cdecl]<nint, nint>)findEnc,
            (delegate* unmanaged[Cdecl]<nint, nint>)findDec,
            (delegate* unmanaged[Cdecl]<nint, nint>)allocCtx,
            (delegate* unmanaged[Cdecl]<nint*, void>)freeCtx,
            (delegate* unmanaged[Cdecl]<nint, nint, nint*, int>)open2,
            (delegate* unmanaged[Cdecl]<nint, nint, int>)sendFrame,
            (delegate* unmanaged[Cdecl]<nint, nint, int>)recvPkt,
            (delegate* unmanaged[Cdecl]<nint, nint, int>)sendPkt,
            (delegate* unmanaged[Cdecl]<nint, nint, int>)recvFrame,
            (delegate* unmanaged[Cdecl]<nint, void>)flush,
            (delegate* unmanaged[Cdecl]<nint>)pktAlloc,
            (delegate* unmanaged[Cdecl]<nint*, void>)pktFree,
            (delegate* unmanaged[Cdecl]<nint, void>)pktUnref,
            (delegate* unmanaged[Cdecl]<nint>)frameAlloc,
            (delegate* unmanaged[Cdecl]<nint*, void>)frameFree,
            (delegate* unmanaged[Cdecl]<nint, int, int>)frameGetBuf,
            (delegate* unmanaged[Cdecl]<nint, int>)frameWritable,
            (delegate* unmanaged[Cdecl]<nint, void>)frameUnref,
            (delegate* unmanaged[Cdecl]<nint, nint, nint, int, int>)optSet,
            (delegate* unmanaged[Cdecl]<nint, nint, long, int, int>)optSetInt,
            (delegate* unmanaged[Cdecl]<nint, nint, int, int, int>)optSetPixFmt,
            (delegate* unmanaged[Cdecl]<nint, nint, int, int, int, int>)optSetSize,
            (delegate* unmanaged[Cdecl]<nint, nint, AvRational, int, int>)optSetQ,
            (delegate* unmanaged[Cdecl]<int, int, int, int, int, int, int, nint, nint, nint, nint>)swsGet,
            (delegate* unmanaged[Cdecl]<nint, byte**, int*, int, int, byte**, int*, int>)swsScale,
            (delegate* unmanaged[Cdecl]<nint, void>)swsFree);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct AvRational(int num, int den)
    {
        public readonly int Num = num;
        public readonly int Den = den;
    }

    internal sealed class AvApi(nint utilLib,
        string versionLabel,
        delegate* unmanaged[Cdecl]<nint, nint> findEncoderByName,
        delegate* unmanaged[Cdecl]<nint, nint> findDecoderByName,
        delegate* unmanaged[Cdecl]<nint, nint> allocContext3,
        delegate* unmanaged[Cdecl]<nint*, void> freeContext,
        delegate* unmanaged[Cdecl]<nint, nint, nint*, int> open2,
        delegate* unmanaged[Cdecl]<nint, nint, int> sendFrame,
        delegate* unmanaged[Cdecl]<nint, nint, int> receivePacket,
        delegate* unmanaged[Cdecl]<nint, nint, int> sendPacket,
        delegate* unmanaged[Cdecl]<nint, nint, int> receiveFrame,
        delegate* unmanaged[Cdecl]<nint, void> flushBuffers,
        delegate* unmanaged[Cdecl]<nint> packetAlloc,
        delegate* unmanaged[Cdecl]<nint*, void> packetFree,
        delegate* unmanaged[Cdecl]<nint, void> packetUnref,
        delegate* unmanaged[Cdecl]<nint> frameAlloc,
        delegate* unmanaged[Cdecl]<nint*, void> frameFree,
        delegate* unmanaged[Cdecl]<nint, int, int> frameGetBuffer,
        delegate* unmanaged[Cdecl]<nint, int> frameMakeWritable,
        delegate* unmanaged[Cdecl]<nint, void> frameUnref,
        delegate* unmanaged[Cdecl]<nint, nint, nint, int, int> optSet,
        delegate* unmanaged[Cdecl]<nint, nint, long, int, int> optSetInt,
        delegate* unmanaged[Cdecl]<nint, nint, int, int, int> optSetPixelFmt,
        delegate* unmanaged[Cdecl]<nint, nint, int, int, int, int> optSetImageSize,
        delegate* unmanaged[Cdecl]<nint, nint, AvRational, int, int> optSetQ,
        delegate* unmanaged[Cdecl]<int, int, int, int, int, int, int, nint, nint, nint, nint> swsGetContext,
        delegate* unmanaged[Cdecl]<nint, byte**, int*, int, int, byte**, int*, int> swsScale,
        delegate* unmanaged[Cdecl]<nint, void> swsFreeContext)
    {
        public nint UtilLibrary { get; } = utilLib;
        public string VersionLabel { get; } = versionLabel;
        public delegate* unmanaged[Cdecl]<nint, nint> FindEncoderByName { get; } = findEncoderByName;
        public delegate* unmanaged[Cdecl]<nint, nint> FindDecoderByName { get; } = findDecoderByName;
        public delegate* unmanaged[Cdecl]<nint, nint> AllocContext3 { get; } = allocContext3;
        public delegate* unmanaged[Cdecl]<nint*, void> FreeContext { get; } = freeContext;
        public delegate* unmanaged[Cdecl]<nint, nint, nint*, int> Open2 { get; } = open2;
        public delegate* unmanaged[Cdecl]<nint, nint, int> SendFrame { get; } = sendFrame;
        public delegate* unmanaged[Cdecl]<nint, nint, int> ReceivePacket { get; } = receivePacket;
        public delegate* unmanaged[Cdecl]<nint, nint, int> SendPacket { get; } = sendPacket;
        public delegate* unmanaged[Cdecl]<nint, nint, int> ReceiveFrame { get; } = receiveFrame;
        public delegate* unmanaged[Cdecl]<nint, void> FlushBuffers { get; } = flushBuffers;
        public delegate* unmanaged[Cdecl]<nint> PacketAlloc { get; } = packetAlloc;
        public delegate* unmanaged[Cdecl]<nint*, void> PacketFree { get; } = packetFree;
        public delegate* unmanaged[Cdecl]<nint, void> PacketUnref { get; } = packetUnref;
        public delegate* unmanaged[Cdecl]<nint> FrameAlloc { get; } = frameAlloc;
        public delegate* unmanaged[Cdecl]<nint*, void> FrameFree { get; } = frameFree;
        public delegate* unmanaged[Cdecl]<nint, int, int> FrameGetBuffer { get; } = frameGetBuffer;
        public delegate* unmanaged[Cdecl]<nint, int> FrameMakeWritable { get; } = frameMakeWritable;
        public delegate* unmanaged[Cdecl]<nint, void> FrameUnref { get; } = frameUnref;
        public delegate* unmanaged[Cdecl]<nint, nint, nint, int, int> OptSet { get; } = optSet;
        public delegate* unmanaged[Cdecl]<nint, nint, long, int, int> OptSetInt { get; } = optSetInt;
        public delegate* unmanaged[Cdecl]<nint, nint, int, int, int> OptSetPixelFmt { get; } = optSetPixelFmt;
        public delegate* unmanaged[Cdecl]<nint, nint, int, int, int, int> OptSetImageSize { get; } = optSetImageSize;
        public delegate* unmanaged[Cdecl]<nint, nint, AvRational, int, int> OptSetQ { get; } = optSetQ;
        public delegate* unmanaged[Cdecl]<int, int, int, int, int, int, int, nint, nint, nint, nint> SwsGetContext { get; } = swsGetContext;
        public delegate* unmanaged[Cdecl]<nint, byte**, int*, int, int, byte**, int*, int> SwsScale { get; } = swsScale;
        public delegate* unmanaged[Cdecl]<nint, void> SwsFreeContext { get; } = swsFreeContext;

        public int SetOption(nint obj, string key, string value)
        {
            nint k = Marshal.StringToCoTaskMemUTF8(key);
            nint v = Marshal.StringToCoTaskMemUTF8(value);
            try { return OptSet(obj, k, v, AvOptSearchChildren); }
            finally { Marshal.FreeCoTaskMem(k); Marshal.FreeCoTaskMem(v); }
        }

        public int SetOptionInt(nint obj, string key, long value)
        {
            nint k = Marshal.StringToCoTaskMemUTF8(key);
            try { return OptSetInt(obj, k, value, AvOptSearchChildren); }
            finally { Marshal.FreeCoTaskMem(k); }
        }

        public int SetPixelFormat(nint obj, string key, int pixFmt)
        {
            nint k = Marshal.StringToCoTaskMemUTF8(key);
            try { return OptSetPixelFmt(obj, k, pixFmt, AvOptSearchChildren); }
            finally { Marshal.FreeCoTaskMem(k); }
        }

        public int SetImageSize(nint obj, string key, int width, int height)
        {
            nint k = Marshal.StringToCoTaskMemUTF8(key);
            try { return OptSetImageSize(obj, k, width, height, AvOptSearchChildren); }
            finally { Marshal.FreeCoTaskMem(k); }
        }

        public int SetRational(nint obj, string key, int num, int den)
        {
            nint k = Marshal.StringToCoTaskMemUTF8(key);
            try { return OptSetQ(obj, k, new AvRational(num, den), AvOptSearchChildren); }
            finally { Marshal.FreeCoTaskMem(k); }
        }
    }

    /// <summary>
    /// Minimal ABI header of AVFrame (x64, FFmpeg 6/7/8/9: data[8] + linesize[8] + extended_data + width + height + nb_samples + format + key_frame/pict_type).
    /// We only read/write data[], linesize[], width, height, format, pts via fixed public top-of-struct fields.
    /// </summary>
    [StructLayout(LayoutKind.Explicit)]
    internal struct AvFrameHead
    {
        [FieldOffset(0)] public fixed ulong Data[8];
        [FieldOffset(64)] public fixed int LineSize[8];
        [FieldOffset(104)] public int Width;
        [FieldOffset(108)] public int Height;
        [FieldOffset(116)] public int Format;
        [FieldOffset(120)] public int PictType;
        [FieldOffset(136)] public long Pts;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct AvCodecContextHead
    {
        [FieldOffset(56)] public long BitRate;
        [FieldOffset(84)] public AvRational TimeBase;
        [FieldOffset(100)] public AvRational Framerate;
        [FieldOffset(112)] public int Width;
        [FieldOffset(116)] public int Height;
        [FieldOffset(136)] public int PixFmt;
        [FieldOffset(200)] public int MaxBFrames;
        [FieldOffset(332)] public int GopSize;
        [FieldOffset(448)] public int RcBufferSize;
        [FieldOffset(464)] public long RcMaxRate;
        [FieldOffset(656)] public int ThreadCount;
    }

    /// <summary>
    /// Minimal ABI header of AVPacket (x64, FFmpeg 5/6/7/8/9: buf, pts, dts, data, size, stream_index, flags).
    /// </summary>
    [StructLayout(LayoutKind.Explicit)]
    internal struct AvPacketHead
    {
        [FieldOffset(0)] public nint Buf;
        [FieldOffset(8)] public long Pts;
        [FieldOffset(16)] public long Dts;
        [FieldOffset(24)] public byte* Data;
        [FieldOffset(32)] public int Size;
        [FieldOffset(36)] public int StreamIndex;
        [FieldOffset(40)] public int Flags;
    }

    internal sealed class InProcessEncoder : IDisposable
    {
        private readonly AvApi _api;
        private readonly string _encoderName;
        private readonly int _targetPixFmt;
        private readonly int _width, _height, _fps, _gop, _maxBitrate;
        private readonly int _threads;
        private readonly nint _gpuConverter;
        private readonly Dictionary<string, string> _extraOptions;
        private nint _ctx;
        private nint _frame;
        private nint _pkt;
        private nint _sws;
        private long _pts;

        private InProcessEncoder(AvApi api, string encoderName, int targetPixFmt, int width, int height,
            int fps, int gop, int maxBitrate, int threads, Dictionary<string, string> extraOptions, nint gpuConverter = 0)
        {
            _gpuConverter = gpuConverter;
            _api = api;
            _encoderName = encoderName;
            _targetPixFmt = targetPixFmt;
            _width = width;
            _height = height;
            _fps = fps;
            _gop = gop;
            _maxBitrate = maxBitrate;
            _threads = threads;
            _extraOptions = extraOptions;
            Open();
        }

        public static InProcessEncoder? TryCreate(string encoderName, int targetPixFmt, int width, int height,
            int fps, int gop, int maxBitrate, int threads, Dictionary<string, string> extraOptions)
        {
            var api = TryLoad();
            if (api is null) return null;
            try { return new(api, encoderName, targetPixFmt, width, height, fps, gop, maxBitrate, threads, extraOptions); }
            catch (IOException) { return null; }
        }

        public static InProcessEncoder? TryOpenQsv(int width, int height, int fps, int bitrate, int gop, bool hevc, nint gpuConverter, bool dynamicRate)
        {
            var options = new Dictionary<string, string>()
            {
                ["async_depth"] = "1", ["forced_idr"] = "1",
                ["adaptive_i"] = "0", ["preset"] = "veryfast", ["int_ref_type"] = "vertical",
                ["int_ref_cycle_size"] = "30", ["int_ref_cycle_dist"] = "180", ["recovery_point_sei"] = "1",
                ["color_primaries"] = "bt709", ["color_trc"] = "bt709", ["colorspace"] = "bt709", ["color_range"] = "tv"
            };
            if (!hevc) options["look_ahead"] = "0";
            // MFX_CODINGOPTION_OFF (32). HRD timing would require a new
            // sequence when the requested target changes.
            if (dynamicRate)
                options["qsv_params"] = "mfxExtCodingOption.NalHrdConformance=32:mfxExtCodingOption.VuiNalHrdParameters=32";
            var api = TryLoad();
            if (api is null) return null;
            try { return new(api, hevc ? "hevc_qsv" : "h264_qsv", AvPixFmtNv12, width, height, fps, gop, bitrate, 1, options, gpuConverter); }
            catch (IOException) { return null; }
        }

        private void Open()
        {
            nint namePtr = Marshal.StringToCoTaskMemUTF8(_encoderName);
            nint codec;
            try { codec = _api.FindEncoderByName(namePtr); }
            finally { Marshal.FreeCoTaskMem(namePtr); }
            if (codec == 0) throw new IOException($"Encoder {_encoderName} not found in libavcodec");

            _ctx = _api.AllocContext3(codec);
            if (_ctx == 0) throw new IOException("Failed to allocate AVCodecContext");

            try
            {
                var ch = (AvCodecContextHead*)_ctx;
                ch->Width = _width;
                ch->Height = _height;
                ch->PixFmt = _targetPixFmt;
                ch->TimeBase = new AvRational(1, Math.Max(1, _fps));
                ch->Framerate = new AvRational(Math.Max(1, _fps), 1);
                ch->GopSize = _gop;
                ch->MaxBFrames = 0;
                ch->ThreadCount = _threads;
                if (_maxBitrate > 0)
                {
                    ch->RcMaxRate = _maxBitrate;
                    ch->RcBufferSize = Math.Max(2_000_000, _maxBitrate / 4);
                }
                if (_targetPixFmt == AvPixFmtNv12)
                {
                    ch->TimeBase = new AvRational(1, 90000);
                    ch->BitRate = ch->RcBufferSize = _maxBitrate;
                }
                foreach (var (k, v) in _extraOptions)
                    if (_api.SetOption(_ctx, k, v) < 0 && _targetPixFmt == AvPixFmtNv12)
                        throw new IOException($"Unsupported QSV option {k}");

                if (_gpuConverter != 0)
                    NativeMethods.Check(NativeMethods.rd_qsv_bind(_gpuConverter, _api.UtilLibrary, _ctx));
                int rc = _api.Open2(_ctx, codec, null);
                if (rc < 0) throw new IOException($"avcodec_open2 failed ({rc}) for {_encoderName}");

                _frame = _api.FrameAlloc();
                _pkt = _api.PacketAlloc();
                if (_frame == 0 || _pkt == 0) throw new IOException("Failed to allocate AVFrame/AVPacket");

                if (_gpuConverter != 0) return; // The native pool supplies each AVFrame.
                var fh = (AvFrameHead*)_frame;
                fh->Width = _width;
                fh->Height = _height;
                fh->Format = _targetPixFmt;
                if (_api.FrameGetBuffer(_frame, 32) < 0) throw new IOException("av_frame_get_buffer failed");

                if (_targetPixFmt == AvPixFmtNv12) return;
                _sws = _api.SwsGetContext(_width, _height, AvPixFmtBgra, _width, _height, _targetPixFmt,
                    SwsFastBilinear, 0, 0, 0);
                if (_sws == 0) throw new IOException("sws_getContext failed");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public (byte[] Data, bool KeyFrame) EncodeBgra(byte[] bgra, bool forceKeyFrame)
        {
            if (_api.FrameMakeWritable(_frame) < 0) throw new IOException("av_frame_make_writable failed");
            var fh = (AvFrameHead*)_frame;
            fixed (byte* srcPtr = bgra)
            {
                byte** srcData = stackalloc byte*[4];
                int* srcStride = stackalloc int[4];
                srcData[0] = srcPtr;
                srcStride[0] = _width * 4;

                byte** dstData = stackalloc byte*[4];
                int* dstStride = stackalloc int[4];
                for (int i = 0; i < 4; i++)
                {
                    dstData[i] = (byte*)fh->Data[i];
                    dstStride[i] = fh->LineSize[i];
                }
                _api.SwsScale(_sws, srcData, srcStride, 0, _height, dstData, dstStride);
            }

            return Submit(forceKeyFrame);
        }

        public EncodedVideo EncodeQsv(nint converter, byte[]? pixels, long timestamp, bool force)
        {
            if (_gpuConverter != 0)
                NativeMethods.Check(NativeMethods.rd_qsv_render(converter, _ctx, _frame, pixels, (uint)(pixels?.Length ?? 0)));
            else
            {
                if (_api.FrameMakeWritable(_frame) < 0) throw new IOException("QSV frame unavailable");
                var fh = (AvFrameHead*)_frame;
                NativeMethods.Check(NativeMethods.rd_nv12_read(converter, pixels, (uint)(pixels?.Length ?? 0),
                    (nint)fh->Data[0], fh->LineSize[0], (nint)fh->Data[1], fh->LineSize[1]));
            }
            var (data, _) = Submit(force);
            // Recovery point SEI can carry AV_PKT_FLAG_KEY without an IDR.
            var (idr, independent, _) = VideoRefreshHeader.Inspect(data, _encoderName == "hevc_qsv");
            if ((force || idr || _pts == 1) && !independent)
                throw new IOException("QSV missing independent video bootstrap");
            return new(data, idr, timestamp);
        }

        private (byte[] Data, bool KeyFrame) Submit(bool forceKeyFrame)
        {
            var fh = (AvFrameHead*)_frame;
            fh->Pts = _targetPixFmt == AvPixFmtNv12 ? _pts++ * 90000 / _fps : _pts++;
            fh->PictType = forceKeyFrame ? AvPictureTypeI : AvPictureTypeNone;

            int send = _api.SendFrame(_ctx, _frame);
            if (send < 0) throw new IOException($"avcodec_send_frame failed ({send})");

            int recv = _api.ReceivePacket(_ctx, _pkt);
            if (recv < 0) throw new IOException($"avcodec_receive_packet failed ({recv})");
            try
            {
                var ph = (AvPacketHead*)_pkt;
                if (_targetPixFmt == AvPixFmtNv12 && ph->Pts != fh->Pts)
                    throw new IOException("QSV reordered the input frame");
                if (ph->Size is <= 0 or > 32 * 1024 * 1024 || ph->Data is null)
                    throw new IOException("Invalid packet size from libavcodec");
                var output = new byte[ph->Size];
                Marshal.Copy((nint)ph->Data, output, 0, ph->Size);
                bool key = (ph->Flags & AvPktFlagKey) != 0;
                return (output, key);
            }
            finally
            {
                _api.PacketUnref(_pkt);
            }
        }

        public void Dispose()
        {
            if (_sws != 0) { _api.SwsFreeContext(_sws); _sws = 0; }
            if (_pkt != 0) { nint p = _pkt; _api.PacketFree(&p); _pkt = 0; }
            if (_frame != 0) { nint f = _frame; _api.FrameFree(&f); _frame = 0; }
            if (_ctx != 0) { nint c = _ctx; _api.FreeContext(&c); _ctx = 0; }
        }
    }

    internal sealed class InProcessDecoder : IDisposable
    {
        private readonly AvApi _api;
        private readonly string _decoderName;
        private nint _ctx;
        private nint _frame;
        private nint _pkt;
        private nint _sws;
        private int _swsWidth, _swsHeight, _swsFormat = -1;

        private InProcessDecoder(AvApi api, string decoderName, int threads)
        {
            _api = api;
            _decoderName = decoderName;
            Open(threads);
        }

        public static InProcessDecoder? TryCreate(string decoderName, int threads = 4)
        {
            var api = TryLoad();
            if (api is null) return null;
            try { return new(api, decoderName, threads); }
            catch (IOException) { return null; }
        }

        private void Open(int threads)
        {
            nint namePtr = Marshal.StringToCoTaskMemUTF8(_decoderName);
            nint codec;
            try { codec = _api.FindDecoderByName(namePtr); }
            finally { Marshal.FreeCoTaskMem(namePtr); }
            if (codec == 0) throw new IOException($"Decoder {_decoderName} not found in libavcodec");

            _ctx = _api.AllocContext3(codec);
            if (_ctx == 0) throw new IOException("Failed to allocate decoder AVCodecContext");
            try
            {
                var ch = (AvCodecContextHead*)_ctx;
                ch->ThreadCount = Math.Clamp(threads, 1, 16);
                _api.SetOption(_ctx, "thread_type", "slice");
                _api.SetOption(_ctx, "flags", "low_delay");
                if (_api.Open2(_ctx, codec, null) < 0) throw new IOException($"Failed to open decoder {_decoderName}");
                _frame = _api.FrameAlloc();
                _pkt = _api.PacketAlloc();
                if (_frame == 0 || _pkt == 0) throw new IOException("Failed to allocate decoder AVFrame/AVPacket");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Reset()
        {
            if (_ctx != 0) _api.FlushBuffers(_ctx);
        }

        public void DecodeIntoBgra(byte[] encoded, int expectedWidth, int expectedHeight, byte[] dstBgra)
        {
            fixed (byte* pktData = encoded)
            {
                var ph = (AvPacketHead*)_pkt;
                ph->Buf = 0;
                ph->Data = pktData;
                ph->Size = encoded.Length;
                ph->Pts = 0;
                ph->Dts = 0;
                ph->StreamIndex = 0;
                ph->Flags = 0;

                int send = _api.SendPacket(_ctx, _pkt);
                if (send < 0) throw new IOException($"avcodec_send_packet failed ({send})");
            }

            int recv = _api.ReceiveFrame(_ctx, _frame);
            if (recv < 0) throw new IOException($"avcodec_receive_frame failed ({recv})");
            try
            {
                var fh = (AvFrameHead*)_frame;
                if (fh->Width != expectedWidth || fh->Height != expectedHeight)
                    throw new InvalidDataException($"Decoded geometry {fh->Width}x{fh->Height} != expected {expectedWidth}x{expectedHeight}");

                if (_sws == 0 || _swsWidth != fh->Width || _swsHeight != fh->Height || _swsFormat != fh->Format)
                {
                    if (_sws != 0) _api.SwsFreeContext(_sws);
                    _sws = _api.SwsGetContext(fh->Width, fh->Height, fh->Format, expectedWidth, expectedHeight, AvPixFmtBgra,
                        SwsFastBilinear, 0, 0, 0);
                    if (_sws == 0) throw new IOException("sws_getContext failed on decode");
                    _swsWidth = fh->Width;
                    _swsHeight = fh->Height;
                    _swsFormat = fh->Format;
                }

                fixed (byte* dstPtr = dstBgra)
                {
                    byte** srcData = stackalloc byte*[4];
                    int* srcStride = stackalloc int[4];
                    for (int i = 0; i < 4; i++)
                    {
                        srcData[i] = (byte*)fh->Data[i];
                        srcStride[i] = fh->LineSize[i];
                    }
                    byte** dstData = stackalloc byte*[4];
                    int* dstStride = stackalloc int[4];
                    dstData[0] = dstPtr;
                    dstStride[0] = expectedWidth * 4;
                    _api.SwsScale(_sws, srcData, srcStride, 0, expectedHeight, dstData, dstStride);
                }
            }
            finally
            {
                _api.FrameUnref(_frame);
            }
        }

        public void Dispose()
        {
            if (_sws != 0) { _api.SwsFreeContext(_sws); _sws = 0; }
            if (_pkt != 0) { nint p = _pkt; _api.PacketFree(&p); _pkt = 0; }
            if (_frame != 0) { nint f = _frame; _api.FrameFree(&f); _frame = 0; }
            if (_ctx != 0) { nint c = _ctx; _api.FreeContext(&c); _ctx = 0; }
        }
    }
}
