#include "codec_internal.h"
#include <mfxdispatcher.h>
#include <mfxvideo.h>
#include <algorithm>
#ifdef RELAXDESK_FFMPEG_FRAMES
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavcodec/qsv.h>
static_assert(LIBAVCODEC_VERSION_MAJOR == 63 && LIBAVUTIL_VERSION_MAJOR == 61);
}
#endif

namespace rd_codec {
static void require_vpl(mfxStatus status, const char* operation) {
    if (status < 0) {
        rd_error = std::string(operation) + " (" + std::to_string(status) + ")";
        throw failure{E_FAIL};
    }
}

struct encoder_context::vpl_encoder {
    mfxLoader loader = nullptr;
    mfxSession session = nullptr;
    mfxFrameAllocator allocator{};
    struct input {
        nv12_input target;
        mfxFrameSurface1 surface{};
        std::atomic<bool> retained{false};
    };
    std::array<input, 4> inputs;
#ifdef RELAXDESK_FFMPEG_FRAMES
    AVQSVContext bridge{};
    decltype(&av_frame_unref) unref = nullptr;
    decltype(&av_buffer_create) wrap = nullptr;
#endif
    bool native = false;
    std::vector<uint8_t> bitstream;
    mfxU64 index = 0;

    ~vpl_encoder() {
        if (native) MFXVideoENCODE_Close(session);
        if (session) MFXClose(session);
        if (loader) MFXUnload(loader);
    }
    void filter(const char* name, mfxU32 value, LUID* adapter = nullptr) {
        auto cfg = MFXCreateConfig(loader);
        if (!cfg) check(E_FAIL, "oneVPL config");
        mfxVariant v{};
        v.Version.Version = MFX_VARIANT_VERSION;
        if (adapter) {
            v.Type = MFX_VARIANT_TYPE_PTR;
            v.Data.Ptr = adapter;
        } else {
            v.Type = MFX_VARIANT_TYPE_U32;
            v.Data.U32 = value;
        }
        require_vpl(MFXSetConfigFilterProperty(cfg, reinterpret_cast<const mfxU8*>(name), v), name);
    }

    void init(encoder_context& e) {
        loader = MFXLoad();
        if (!loader) check(E_NOTIMPL, "oneVPL loader");
        filter("mfxImplDescription.Impl", MFX_IMPL_TYPE_HARDWARE);
        filter("mfxImplDescription.AccelerationMode", MFX_ACCEL_MODE_VIA_D3D11);
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        DXGI_ADAPTER_DESC desc{};
        check(e.capture->graphics.device.As(&dxgi), "oneVPL DXGI device");
        check(dxgi->GetAdapter(&adapter), "oneVPL DXGI adapter");
        check(adapter->GetDesc(&desc), "oneVPL adapter identity");
        filter("mfxExtendedDeviceId.DeviceLUID", 0, &desc.AdapterLuid);
        require_vpl(MFXCreateSession(loader, 0, &session), "oneVPL session");
        auto device = e.capture->graphics.device.Get();
        require_vpl(MFXVideoCORE_SetHandle(session, MFX_HANDLE_D3D11_DEVICE, device), "oneVPL D3D11 device");
        // Only external video-memory inputs. Never silently stage through Lock.
        allocator.pthis = this;
        allocator.Alloc = [](mfxHDL, mfxFrameAllocRequest*, mfxFrameAllocResponse*) { return MFX_ERR_UNSUPPORTED; };
        allocator.Free = [](mfxHDL, mfxFrameAllocResponse*) { return MFX_ERR_NONE; };
        allocator.Lock = [](mfxHDL, mfxMemId, mfxFrameData*) { return MFX_ERR_UNSUPPORTED; };
        allocator.Unlock = allocator.Lock;
        allocator.GetHDL = [](mfxHDL, mfxMemId id, mfxHDL* handle) {
            if (!handle || !id) return MFX_ERR_NULL_PTR;
            reinterpret_cast<mfxHDLPair*>(handle)->first = id;
            return MFX_ERR_NONE;
        };
        require_vpl(MFXVideoCORE_SetFrameAllocator(session, &allocator), "oneVPL allocator");
    }
    // The encoder may align the coded height differently for AVC and HEVC.
    // Keep the visible crop identical to the dimensions rendered by D3D11.
    void allocate(encoder_context& e) {
        mfxVideoParam current{};
        require_vpl(MFXVideoENCODE_GetVideoParam(session, &current), "oneVPL input layout");
        auto& info = current.mfx.FrameInfo;
        if (info.CropW != e.width || info.CropH != e.height || info.Width < e.width || info.Height < e.height ||
            info.FourCC != MFX_FOURCC_NV12 || info.CropX || info.CropY)
            check(E_FAIL, "unsupported oneVPL input layout");
        for (auto& slot : inputs) {
            slot.surface.Info = info;
            D3D11_TEXTURE2D_DESC desc{};
            desc.Width = info.Width;
            desc.Height = info.Height;
            desc.SampleDesc.Count = desc.MipLevels = desc.ArraySize = 1;
            desc.Format = DXGI_FORMAT_NV12;
            desc.BindFlags = D3D11_BIND_RENDER_TARGET;
            check(e.capture->graphics.device->CreateTexture2D(&desc, nullptr, &slot.target.texture), "oneVPL surface");
            slot.surface.Data.MemId = slot.target.texture.Get();
        }
    }

    input& render(encoder_context& e, const uint8_t* pixels, UINT bytes) {
        if (!inputs[0].target.texture) allocate(e);
        for (auto& slot : inputs) {
            if (slot.retained.load() || slot.surface.Data.Locked) continue;
            e.render_nv12(slot.target, pixels, bytes);
            return slot;
        }
        rd_error = "oneVPL pool exhausted";
        throw failure{E_FAIL};
    }
};
} // namespace rd_codec

using rd_codec::encoder_context;
using rd_codec::require_vpl;

RD int32_t rd_vpl_open(void* converter, UINT bitrate, UINT gop, int hevc) {
    if (!converter || bitrate < 100000 || bitrate > 100000000 || !gop || gop > 65535) return E_INVALIDARG;
    return guarded([&] {
        auto& e = *static_cast<encoder_context*>(converter);
        e.lifetime.verify();
        if (e.vpl) check(E_UNEXPECTED, "oneVPL already open");
        auto v = std::make_shared<encoder_context::vpl_encoder>();
        v->init(e);
        mfxVideoParam p{};
        p.AsyncDepth = 1;
        p.IOPattern = MFX_IOPATTERN_IN_VIDEO_MEMORY;
        auto& m = p.mfx;
        m.CodecId = hevc ? MFX_CODEC_HEVC : MFX_CODEC_AVC;
        m.TargetUsage = MFX_TARGETUSAGE_BEST_SPEED;
        m.RateControlMethod = MFX_RATECONTROL_CBR;
        m.BRCParamMultiplier = bitrate > 65535000 ? 2 : 1;
        m.MaxKbps = m.TargetKbps = static_cast<mfxU16>(bitrate / (1000 * m.BRCParamMultiplier));
        m.BufferSizeInKB = m.TargetKbps / 8;
        m.GopPicSize = static_cast<mfxU16>(gop);
        m.GopRefDist = 1;
        auto& info = m.FrameInfo;
        info.FourCC = MFX_FOURCC_NV12;
        info.ChromaFormat = MFX_CHROMAFORMAT_YUV420;
        info.PicStruct = MFX_PICSTRUCT_PROGRESSIVE;
        info.Width = static_cast<mfxU16>((e.width + 15) & ~15u);
        info.Height = static_cast<mfxU16>((e.height + 15) & ~15u);
        info.CropW = static_cast<mfxU16>(e.width);
        info.CropH = static_cast<mfxU16>(e.height);
        info.FrameRateExtN = e.fps;
        info.FrameRateExtD = 1;
        mfxExtCodingOption co{{MFX_EXTBUFF_CODING_OPTION, sizeof(co)}};
        co.NalHrdConformance = co.VuiNalHrdParameters = MFX_CODINGOPTION_OFF;
        co.RecoveryPointSEI = MFX_CODINGOPTION_ON;
        mfxExtCodingOption2 co2{{MFX_EXTBUFF_CODING_OPTION2, sizeof(co2)}};
        co2.IntRefType = MFX_REFRESH_VERTICAL;
        co2.IntRefCycleSize = 30;
        co2.AdaptiveI = MFX_CODINGOPTION_OFF;
        co2.RepeatPPS = MFX_CODINGOPTION_ON;
        mfxExtCodingOption3 co3{{MFX_EXTBUFF_CODING_OPTION3, sizeof(co3)}};
        co3.IntRefCycleDist = 180;
        mfxExtVideoSignalInfo signal{{MFX_EXTBUFF_VIDEO_SIGNAL_INFO, sizeof(signal)}};
        signal.VideoFormat = 5;
        signal.ColourDescriptionPresent = 1;
        signal.ColourPrimaries = signal.TransferCharacteristics = signal.MatrixCoefficients = 1;
        mfxExtBuffer* ext[] = {&co.Header, &co2.Header, &co3.Header, &signal.Header};
        p.ExtParam = ext;
        p.NumExtParam = 4;
        require_vpl(MFXVideoENCODE_Init(v->session, &p), "oneVPL init");
        v->native = true;
        require_vpl(MFXVideoENCODE_GetVideoParam(v->session, &p), "oneVPL read settings");
        if (m.GopRefDist != 1 || m.GopPicSize != gop || m.RateControlMethod != MFX_RATECONTROL_CBR ||
            co2.IntRefType != MFX_REFRESH_VERTICAL || co2.IntRefCycleSize != 30 || co3.IntRefCycleDist != 180)
            check(E_NOTIMPL, "oneVPL incompatible refresh settings");
        const auto capacity = m.BufferSizeInKB * 1000ull * (std::max)(1, int(m.BRCParamMultiplier));
        if (capacity > 32u * 1024 * 1024) check(E_FAIL, "oneVPL bitstream capacity");
        v->bitstream.resize((std::max)(2ull * 1024 * 1024, capacity));
        v->allocate(e);
        e.vpl = std::move(v);
    });
}

RD int32_t rd_vpl_frame(void* converter, const uint8_t* pixels, UINT bytes, int force,
                        const uint8_t** data, UINT* length) {
    if (!converter || !data || !length) return E_INVALIDARG;
    return guarded([&] {
        auto& e = *static_cast<encoder_context*>(converter);
        e.lifetime.verify();
        if (!e.vpl || !e.vpl->native) check(E_INVALIDARG, "oneVPL not open");
        auto& v = *e.vpl;
        auto& input = v.render(e, pixels, bytes);
        input.surface.Data.TimeStamp = v.index++ * 90000 / e.fps;
        mfxBitstream output{};
        output.Data = v.bitstream.data();
        output.MaxLength = static_cast<mfxU32>(v.bitstream.size());
        mfxEncodeCtrl ctrl{};
        if (force) ctrl.FrameType = MFX_FRAMETYPE_I | MFX_FRAMETYPE_IDR | MFX_FRAMETYPE_REF;
        mfxSyncPoint sync{};
        for (int retry = 0; ; ++retry) {
            auto status = MFXVideoENCODE_EncodeFrameAsync(v.session, &ctrl, &input.surface, &output, &sync);
            if (status == MFX_WRN_DEVICE_BUSY && retry < 4 && !sync) { Sleep(1); continue; }
            require_vpl(status, "oneVPL submit");
            break;
        }
        if (!sync || MFXVideoCORE_SyncOperation(v.session, sync, 1000) != MFX_ERR_NONE)
            check(E_FAIL, "oneVPL sync");
        if (!output.DataLength || output.DataOffset > output.MaxLength ||
            output.DataLength > output.MaxLength - output.DataOffset || output.TimeStamp != input.surface.Data.TimeStamp)
            check(E_FAIL, "oneVPL invalid output");
        *data = output.Data + output.DataOffset;
        *length = output.DataLength;
    });
}

// Synchronous sessions only. A rejected reset leaves the Host's keyframe
// rebuild policy in charge. Never allow Reset to silently start a new GOP.
RD int32_t rd_vpl_rate(void* converter, UINT bitrate) {
    if (!converter || bitrate < 100000 || bitrate > 100000000) return E_INVALIDARG;
    return guarded([&] {
        auto& e = *static_cast<encoder_context*>(converter);
        e.lifetime.verify();
        if (!e.vpl) check(E_INVALIDARG, "no VPL session");
        auto session = e.vpl->session;
        mfxVideoParam p{};
        mfxExtCodingOption co{{MFX_EXTBUFF_CODING_OPTION, sizeof(co)}};
        mfxExtCodingOption2 co2{{MFX_EXTBUFF_CODING_OPTION2, sizeof(co2)}};
        mfxExtCodingOption3 co3{{MFX_EXTBUFF_CODING_OPTION3, sizeof(co3)}};
        mfxExtVideoSignalInfo signal{{MFX_EXTBUFF_VIDEO_SIGNAL_INFO, sizeof(signal)}};
        mfxExtEncoderResetOption reset{{MFX_EXTBUFF_ENCODER_RESET_OPTION, sizeof(reset)}};
        reset.StartNewSequence = MFX_CODINGOPTION_OFF;
        mfxExtBuffer* ext[] = {&co.Header, &co2.Header, &co3.Header, &signal.Header, &reset.Header};
        p.ExtParam = ext;
        p.NumExtParam = 4;
        require_vpl(MFXVideoENCODE_GetVideoParam(session, &p), "oneVPL read rate");
        auto scale = (std::max)(1, int(p.mfx.BRCParamMultiplier));
        auto kbps = bitrate / (scale * 1000u);
        if (p.mfx.RateControlMethod != MFX_RATECONTROL_CBR || !kbps || kbps > 65535)
            check(E_NOTIMPL, "oneVPL CBR range");
        p.mfx.TargetKbps = p.mfx.MaxKbps = static_cast<mfxU16>(kbps);
        p.NumExtParam = 5;
        require_vpl(MFXVideoENCODE_Reset(session, &p), "oneVPL continuous reset");
        mfxVideoParam actual{};
        require_vpl(MFXVideoENCODE_GetVideoParam(session, &actual), "oneVPL verify rate");
        if (actual.mfx.RateControlMethod != MFX_RATECONTROL_CBR || actual.mfx.TargetKbps != kbps ||
            actual.mfx.BRCParamMultiplier != p.mfx.BRCParamMultiplier)
            check(E_FAIL, "oneVPL rejected bitrate");
    });
}

#ifdef RELAXDESK_FFMPEG_FRAMES
// No FFmpeg import libraries. Bind to the module validated by AvCodecNative.
// Let FFmpeg borrow our existing oneVPL session and video-memory allocator.
RD int32_t rd_qsv_bind(void* converter, HMODULE util, AVCodecContext* codec) {
    if (!converter || !util || !codec) return E_INVALIDARG;
    return guarded([&] {
        auto& e = *static_cast<encoder_context*>(converter);
        e.lifetime.verify();
        if (e.vpl) check(E_UNEXPECTED, "oneVPL already bound");
        auto v = std::make_shared<encoder_context::vpl_encoder>();
        auto unref = GetProcAddress(util, "av_frame_unref");
        auto wrap = GetProcAddress(util, "av_buffer_create");
        if (!unref || !wrap) check(E_NOTIMPL, "avutil frame API");
        memcpy(&v->unref, &unref, sizeof(unref));
        memcpy(&v->wrap, &wrap, sizeof(wrap));
        v->init(e);
        v->bridge.session = v->session;
        v->bridge.iopattern = MFX_IOPATTERN_IN_VIDEO_MEMORY;
        codec->pix_fmt = AV_PIX_FMT_QSV;
        codec->sw_pix_fmt = AV_PIX_FMT_NV12;
        codec->hwaccel_context = &v->bridge;
        e.vpl = std::move(v);
    });
}

RD int32_t rd_qsv_render(void* converter, AVCodecContext* codec, AVFrame* frame, const uint8_t* pixels, UINT bytes) {
    if (!converter || !codec || !frame) return E_INVALIDARG;
    return guarded([&] {
        auto& e = *static_cast<encoder_context*>(converter);
        e.lifetime.verify();
        if (!e.vpl || !e.vpl->unref || codec->hwaccel_context != &e.vpl->bridge)
            check(E_INVALIDARG, "QSV not bound");
        auto& v = *e.vpl;
        v.unref(frame);
        auto& slot = v.render(e, pixels, bytes);
        frame->format = AV_PIX_FMT_QSV;
        frame->width = e.width;
        frame->height = e.height;
        frame->data[3] = reinterpret_cast<uint8_t*>(&slot.surface);
        frame->buf[0] = v.wrap(frame->data[3], sizeof(slot.surface), [](void* opaque, uint8_t*) {
            static_cast<std::atomic<bool>*>(opaque)->store(false);
        }, &slot.retained, 0);
        if (!frame->buf[0]) check(E_OUTOFMEMORY, "QSV frame reference");
        slot.retained.store(true);
    });
}
#endif
