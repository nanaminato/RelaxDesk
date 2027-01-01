#include "codec_internal.h"
#include <wmcodecdsp.h>
#include "codec_vs.h"
#include "codec_encode_y.h"
#include "codec_encode_uv.h"
#include <algorithm>
#include <future>

namespace rd_codec {

encoder_context::encoder_context(UINT w, UINT h, UINT rate, UINT requested_gop_seconds, UINT requested_rate_control, UINT requested_qp)
    : width(w), height(h), fps(rate), gop_seconds(requested_gop_seconds), rate_control(requested_rate_control),
      quality_qp(requested_qp == 0 ? 24u : requested_qp) {}

encoder_context::~encoder_context() { stop_transform(); }

void encoder_context::stop_transform() {
    if (event_pump) event_pump->stop();
    if (transform) {
        if (streaming) {
            transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        }
        if (manager_bound) transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, 0);
        if (!activation || FAILED(activation->ShutdownObject())) {
            ComPtr<IMFShutdown> sd;
            if (SUCCEEDED(transform.As(&sd))) sd->Shutdown();
        }
    }
    if (event_pump) event_pump->wait_released();
    event_pump.Reset();
    events.Reset();
    transform.Reset();
    activation.Reset();
    manager.Reset();
    reusable_output_sample.Reset();
    cached_hevc_header.clear();
    cached_hevc_header_flags = 0;
    manager_bound = streaming = false;
}

void encoder_context::resolve_gpu() {
    if (!profile_pending) return;
    D3D11_QUERY_DATA_TIMESTAMP_DISJOINT frequency{};
    UINT64 u0 = 0, u1 = 0, c0 = 0, c1 = 0;
    auto context = capture->graphics.commands.Get();
    // A single non-blocking query may flush submissions, but never waits/spins for GPU completion.
    HRESULT hr = context->GetData(disjoint.Get(), &frequency, sizeof(frequency), 0);
    if (hr != S_OK) return;
    if (frequency.Disjoint || !frequency.Frequency) { profile_pending = false; return; }
    if (context->GetData(upload_start.Get(), &u0, sizeof(u0), 0) != S_OK ||
        context->GetData(upload_end.Get(), &u1, sizeof(u1), 0) != S_OK ||
        context->GetData(color_start.Get(), &c0, sizeof(c0), 0) != S_OK ||
        context->GetData(color_end.Get(), &c1, sizeof(c1), 0) != S_OK) return;
    profile_pending = false;
    timing.gpu_timing_valid = 1;
    timing.gpu_upload_ms = (u1 - u0) * 1000.0 / frequency.Frequency;
    timing.gpu_color_ms = (c1 - c0) * 1000.0 / frequency.Frequency;
}

void encoder_context::begin_timing() {
    timing = {};
    timing.gpu_upload_ms = timing.gpu_color_ms = -1;
    timing.accepted_settings = settings;
    total_start = ticks();
    resolve_gpu();
    profile_open = disjoint && !profile_pending;
    if (profile_open) {
        capture->graphics.commands->Begin(disjoint.Get());
        capture->graphics.commands->End(upload_start.Get());
    }
}

void encoder_context::finish_timing() {
    if (!timing.gpu_timing_valid) resolve_gpu();
    timing.total_ms = elapsed_ms(total_start);
}

void encoder_context::init_hlsl_color() {
    hlsl_color = false;
    auto* dev = capture->graphics.device.Get();
    D3D11_TEXTURE2D_DESC probe{};
    probe.Width = width; probe.Height = height; probe.MipLevels = probe.ArraySize = 1;
    probe.Format = hdr ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12; probe.SampleDesc.Count = 1; probe.BindFlags = D3D11_BIND_RENDER_TARGET;
    ComPtr<ID3D11Texture2D> test_nv12;
    if (FAILED(dev->CreateTexture2D(&probe, nullptr, &test_nv12))) return;
    D3D11_RENDER_TARGET_VIEW_DESC ry{}, ruv{};
    ry.Format = hdr ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_R8_UNORM; ry.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
    ruv.Format = hdr ? DXGI_FORMAT_R16G16_UNORM : DXGI_FORMAT_R8G8_UNORM; ruv.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
    ComPtr<ID3D11RenderTargetView> ty, tuv;
    if (FAILED(dev->CreateRenderTargetView(test_nv12.Get(), &ry, &ty)) ||
        FAILED(dev->CreateRenderTargetView(test_nv12.Get(), &ruv, &tuv))) return;
    if (FAILED(dev->CreateVertexShader(codec_vs_bytecode, sizeof(codec_vs_bytecode), nullptr, &color_vs))) return;
    if (FAILED(dev->CreatePixelShader(codec_encode_y_bytecode, sizeof(codec_encode_y_bytecode), nullptr, &encode_y_ps))) return;
    if (FAILED(dev->CreatePixelShader(codec_encode_uv_bytecode, sizeof(codec_encode_uv_bytecode), nullptr, &encode_uv_ps))) return;
    int cb_data[4] = {static_cast<int>(input_width), static_cast<int>(input_height),
        hdr ? static_cast<int>(width) : 0, hdr ? static_cast<int>(height) : 0};
    D3D11_BUFFER_DESC bd{};
    bd.ByteWidth = 16; bd.Usage = D3D11_USAGE_IMMUTABLE; bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    D3D11_SUBRESOURCE_DATA init{cb_data, 0, 0};
    if (FAILED(dev->CreateBuffer(&bd, &init, &color_cb))) return;
    D3D11_RASTERIZER_DESC rs{};
    rs.FillMode = D3D11_FILL_SOLID; rs.CullMode = D3D11_CULL_NONE; rs.DepthClipEnable = TRUE;
    if (FAILED(dev->CreateRasterizerState(&rs, &color_rs))) return;
    hlsl_color = true;
}

void encoder_context::initialize(capture_context* c, bool hw, UINT bitrate, settings_probe probe) {
    const UINT experiment_ms = buffer_ms;
    hardware = hw;
    capture = c;
    if (hw) {
        if (!capture) {
            synthetic = std::make_unique<capture_context>();
            synthetic->graphics.create();
            capture = synthetic.get();
#ifdef RELAXDESK_QSV_LAB
            if (detailed && !hevc && !av1 && fps == 60 && start_qsv_lab(bitrate)) return;
#endif
        }
        MFT_REGISTER_TYPE_INFO input{MFMediaType_Video, hdr ? MFVideoFormat_P010 : MFVideoFormat_NV12};
        const GUID out_subtype = av1 ? MFVideoFormat_AV1 : (hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264);
        MFT_REGISTER_TYPE_INFO output{MFMediaType_Video, out_subtype};
        IMFActivate** activations = nullptr;
        UINT count = 0;
        check(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
            &input, &output, &activations, &count), av1 ? "enumerate hardware AV1 MFT" : (hevc ? "enumerate hardware HEVC MFT" : "enumerate hardware H264 MFT"));
        struct activation_list {
            IMFActivate** p;
            UINT n;
            ~activation_list() { for (UINT i = 0; i < n; ++i) p[i]->Release(); CoTaskMemFree(p); }
        } list{activations, count};
        HRESULT last = MF_E_TOPO_CODEC_NOT_FOUND;
        // Try every enumerated GPU encoder. Initialization includes the exact capture D3D11 device manager.
        for (UINT i = 0; i < count; ++i) {
            try {
                check(activations[i]->ActivateObject(IID_PPV_ARGS(&transform)), "activate hardware H264");
                activation = activations[i];
                buffer_ms = experiment_ms;
                configure(bitrate, probe);
                WCHAR* friendly = nullptr;
                UINT length = 0;
                if (SUCCEEDED(activations[i]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &friendly, &length))) {
                    int bytes = WideCharToMultiByte(CP_UTF8, 0, friendly, static_cast<int>(length), nullptr, 0, nullptr, nullptr);
                    name.resize(bytes);
                    WideCharToMultiByte(CP_UTF8, 0, friendly, static_cast<int>(length), name.data(), bytes, nullptr, nullptr);
                    CoTaskMemFree(friendly);
                } else {
                    name = av1 ? "Hardware AV1 MFT" : (hevc ? "Hardware HEVC MFT" : "Hardware H264 MFT");
                }
                return;
            } catch (failure e) {
                last = e.hr;
                stop_transform();
            }
        }
        check(last, av1 ? "no compatible D3D11 hardware AV1 encoder" : (hevc ? "no compatible D3D11 hardware HEVC encoder" : "no compatible D3D11 hardware H264 encoder"));
    } else {
        check(CoCreateInstance(CLSID_CMSH264EncoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&transform)), "software H264 encoder");
        configure(bitrate, probe);
    }
}

bool encoder_context::confirms_peak_vbr(UINT bitrate) const {
    return codec_read_uint(transform.Get(), CODECAPI_AVEncCommonRateControlMode) ==
        eAVEncCommonRateControlMode_PeakConstrainedVBR &&
        codec_read_uint(transform.Get(), CODECAPI_AVEncCommonMaxBitRate) == bitrate;
}

bool encoder_context::confirms_quality() const {
    return codec_read_uint(transform.Get(), CODECAPI_AVEncCommonRateControlMode) ==
        eAVEncCommonRateControlMode_Quality && codec_read_qp(transform.Get()) == quality_qp;
}

static constexpr UINT buffer_bytes(UINT bitrate, UINT milliseconds) {
    return std::max<UINT>(65536u, static_cast<UINT>(static_cast<UINT64>(bitrate) * milliseconds / 8000u));
}

static_assert(buffer_bytes(20000000, 750) == 1875000 && buffer_bytes(5000000, 750) == 468750);
static_assert(buffer_bytes(1000000, 500) == 65536 && buffer_bytes(100000000, 1500) == 18750000);
static_assert(buffer_bytes(19999999, 1000) == 19999999 / 8);

void encoder_context::set_buffer(UINT bitrate) {
    buffer.requested = buffer_bytes(bitrate, buffer_ms ? buffer_ms : 1000u);
    buffer.set_hr = codec_property(transform.Get(), CODECAPI_AVEncCommonBufferSize, buffer.requested);
}

rd_buffer_status encoder_context::read_buffer() const {
    auto result = buffer;
    bool valid = false;
    HRESULT hr;
    result.readback = codec_read_uint(transform.Get(), CODECAPI_AVEncCommonBufferSize, &hr, &valid);
    result.read_hr = hr;
    result.read_valid = valid;
    return result;
}

void encoder_context::init_video_input() {
    check(capture->graphics.device.As(&video), "ID3D11VideoDevice");
    check(capture->graphics.commands.As(&video_commands), "ID3D11VideoContext");
    D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
    desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    desc.InputWidth = desc.OutputWidth = width;
    desc.InputHeight = desc.OutputHeight = height;
    ID3D11Texture2D* cap_tex = (hdr && capture->linear_hdr) ? capture->linear_hdr.Get() : capture->texture.Get();
    if (!cap_tex && capture->linear_hdr) {
        capture->ensure_sdr_texture();
        cap_tex = capture->texture.Get();
    }
    if (cap_tex) {
        D3D11_TEXTURE2D_DESC texture{};
        cap_tex->GetDesc(&texture);
        desc.InputWidth = texture.Width;
        desc.InputHeight = texture.Height;
    }
    if (desc.InputWidth < width || desc.InputHeight < height) check(E_INVALIDARG, "GPU encoder cannot upscale capture");
    input_width = desc.InputWidth;
    input_height = desc.InputHeight;
    desc.InputFrameRate = desc.OutputFrameRate = {fps, 1};
    desc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
    check(video->CreateVideoProcessorEnumerator(&desc, &enumerator), "video processor enumerator");
    check(video->CreateVideoProcessor(enumerator.Get(), 0, &processor), "video processor BGRA to NV12");
    if (hdr || (input_width == width && input_height == height)) init_hlsl_color();
    if (hdr && !hlsl_color) check(MF_E_UNSUPPORTED_D3D_TYPE, "P010 render targets unavailable");
    D3D11_QUERY_DESC query{D3D11_QUERY_TIMESTAMP_DISJOINT, 0};
    check(capture->graphics.device->CreateQuery(&query, &disjoint), "encode disjoint query");
    query.Query = D3D11_QUERY_TIMESTAMP;
    for (auto target : {std::addressof(upload_start), std::addressof(upload_end), std::addressof(color_start), std::addressof(color_end)})
        check(capture->graphics.device->CreateQuery(&query, target->ReleaseAndGetAddressOf()), "encode timestamp query");
}

void encoder_context::configure(UINT bitrate, settings_probe probe) {
    buffer = {};
    settings = 0;
    ComPtr<IMFAttributes> attributes;
    check(transform->GetAttributes(&attributes), "encoder attributes");
    UINT32 async = 0;
    attributes->GetUINT32(MF_TRANSFORM_ASYNC, &async);
    if (async) {
        check(attributes->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE), "unlock async MFT");
        check(transform.As(&events), "encoder events");
        event_pump.Attach(new mft_events(events.Get()));
    }
    if (hardware) {
        UINT32 aware = 0;
        check(attributes->GetUINT32(MF_SA_D3D11_AWARE, &aware), "encoder D3D11 aware");
        if (!aware) check(MF_E_UNSUPPORTED_D3D_TYPE, "encoder lacks D3D11 texture support");
        UINT token = 0;
        check(MFCreateDXGIDeviceManager(&token, &manager), "MFCreateDXGIDeviceManager");
        check(manager->ResetDevice(capture->graphics.device.Get(), token), "ResetDevice");
        check(transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(manager.Get())), "encoder D3D manager");
        manager_bound = true;
        init_video_input();
    }
    if (SUCCEEDED(codec_property(transform.Get(), CODECAPI_AVLowLatencyMode, 1, true))) settings |= 1;
    if (SUCCEEDED(codec_property(transform.Get(), CODECAPI_AVEncMPVDefaultBPictureCount, 0))) settings |= 2;
    // Best-effort LTR buffer and gradual intra-refresh when the MFT supports them.
    if (hardware) {
        (void)codec_property(transform.Get(), CODECAPI_AVEncVideoLTRBufferControl, 2);
    }
    if (diagnostic_slice_rows != 0) {
        diagnostic_slice_mode_status = codec_property(transform.Get(), CODECAPI_AVEncSliceControlMode, 2);
        diagnostic_slice_size_status = SUCCEEDED(diagnostic_slice_mode_status)
            ? codec_property(transform.Get(), CODECAPI_AVEncSliceControlSize, diagnostic_slice_rows) : E_NOTIMPL;
    }
    // Prefer Peak-Constrained VBR for Auto and explicit VBR modes to avoid CBR
    // periodic blur; fall back to CBR when unsupported or unconfirmed.
    peak_vbr = false;
    if (rate_control == 0 || rate_control == 2) {
        rate_mode_status = codec_property(transform.Get(), CODECAPI_AVEncCommonRateControlMode,
            eAVEncCommonRateControlMode_PeakConstrainedVBR);
        if (SUCCEEDED(rate_mode_status) &&
            SUCCEEDED(codec_property(transform.Get(), CODECAPI_AVEncCommonMaxBitRate, bitrate))) {
            peak_vbr = confirms_peak_vbr(bitrate);
        }
    }
    quality_mode = false;
    if (rate_control == 3) {
        rate_mode_status = codec_property(transform.Get(), CODECAPI_AVEncCommonRateControlMode,
            eAVEncCommonRateControlMode_Quality);
        quality_mode = SUCCEEDED(rate_mode_status) && SUCCEEDED(codec_set_qp(transform.Get(), quality_qp)) &&
            confirms_quality();
    }
    const auto set_cbr = [&] {
        rate_mode_status = codec_property(transform.Get(), CODECAPI_AVEncCommonRateControlMode,
            eAVEncCommonRateControlMode_CBR);
        if (rate_control >= 2) check(rate_mode_status, "fallback CBR rate control");
    };
    if (!peak_vbr && !quality_mode) set_cbr();
    if (SUCCEEDED(rate_mode_status)) settings |= 4;
    rate_mean_status = quality_mode ? E_NOTIMPL : codec_property(transform.Get(), CODECAPI_AVEncCommonMeanBitRate, bitrate);
    // Keep the existing best-effort initialization even when the transform
    // cannot confirm CBR until after media type negotiation.
    const UINT requested_ms = buffer_ms;
    buffer_ms = 0;
    if (!quality_mode) set_buffer(bitrate);
    if (detailed) initial_buffer = read_buffer();
    // Use a long GOP (120 seconds) by default so periodic IDR frames do not cause
    // recurring blur; fall back to 3 seconds only if the encoder rejects long GOP.
    const UINT fallback_gop = std::min(fps * 3u, 300u);
    const UINT default_gop = fps * 120u;
    UINT requested_gop = gop_seconds == 0 ? default_gop : fps * gop_seconds;
#ifdef RELAXDESK_VIDEO_LAB
    if (synthetic && detailed && !hevc && !av1 && fps == 60) {
        wchar_t value[16]{};
        const auto size = GetEnvironmentVariableW(L"RD_VIDEO_LAB_GOP", value, 16);
        if (size > 0 && size < 16) {
            if (!wcscmp(value, L"1800")) requested_gop = 1800;
            if (!wcscmp(value, L"3600")) requested_gop = 3600;
            if (!wcscmp(value, L"7200")) requested_gop = 7200;
            if (!wcscmp(value, L"65535")) requested_gop = 65535;
        }
    }
#endif
    HRESULT gop_status = codec_property(transform.Get(), CODECAPI_AVEncMPVGOPSize, requested_gop);
    if (FAILED(gop_status) && requested_gop != fallback_gop)
        gop_status = codec_property(transform.Get(), CODECAPI_AVEncMPVGOPSize, fallback_gop);
    auto output = video_type(av1 ? MFVideoFormat_AV1 : (hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264), width, height, fps);
    auto set_hdr = [](IMFMediaType* type) {
        check(type->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT2020), "BT.2020 primaries");
        check(type->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_2084), "PQ");
        check(type->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT2020_10), "BT.2020 matrix");
        check(type->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235), "limited range");
    };
    if (hdr) set_hdr(output.Get());
    check(output->SetUINT32(MF_MT_AVG_BITRATE, bitrate), "bitrate");
    if (av1) {
        check(transform->SetOutputType(0, output.Get(), 0), "encoder output AV1");
    } else if (hevc) {
        check(output->SetUINT32(MF_MT_MPEG2_PROFILE, hdr ? eAVEncH265VProfile_Main_420_10 : eAVEncH265VProfile_Main_420_8), "HEVC Main profile");
        check(transform->SetOutputType(0, output.Get(), 0), "encoder output HEVC");
    } else {
        // Prefer High Profile for sharp strokes, falling back to Main if rejected.
        check(output->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_High), "H264 High profile");
        if (FAILED(transform->SetOutputType(0, output.Get(), 0))) {
            check(output->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main), "H264 Main profile");
            check(transform->SetOutputType(0, output.Get(), 0), "encoder output H264");
        }
    }
    auto input = video_type(hdr ? MFVideoFormat_P010 : MFVideoFormat_NV12, width, height, fps);
    check(input->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709), "primaries");
    check(input->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709), "matrix");
    check(input->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235), "range");
    if (hdr) set_hdr(input.Get());
    check(transform->SetInputType(0, input.Get(), 0), "encoder input YUV");
    if (probe == settings_probe::changed_gop) {
        check(codec_property(transform.Get(), CODECAPI_AVEncMPVGOPSize, requested_gop + 1), "inject changed GOP");
        if (codec_read_uint(transform.Get(), CODECAPI_AVEncMPVGOPSize) != requested_gop + 1)
            check(MF_E_INVALIDMEDIATYPE, "probe requires changed GOP readback");
    }
    auto active_gop = codec_read_uint(transform.Get(), CODECAPI_AVEncMPVGOPSize);
    if (requested_gop != fallback_gop && active_gop != requested_gop && active_gop != fallback_gop) {
        gop_status = codec_property(transform.Get(), CODECAPI_AVEncMPVGOPSize, fallback_gop);
        active_gop = codec_read_uint(transform.Get(), CODECAPI_AVEncMPVGOPSize);
    }
    if (SUCCEEDED(gop_status) && (active_gop == requested_gop || active_gop == default_gop || active_gop == fallback_gop))
        settings |= 8;
    if (probe == settings_probe::lost_quality && !quality_mode)
        check(MF_E_INVALIDMEDIATYPE, "probe requires initially confirmed quality mode");
    if ((peak_vbr && !confirms_peak_vbr(bitrate)) ||
        (quality_mode && (probe == settings_probe::lost_quality || !confirms_quality()))) {
        peak_vbr = false;
        quality_mode = false;
        set_cbr();
        rate_mean_status = codec_property(transform.Get(), CODECAPI_AVEncCommonMeanBitRate, bitrate);
    }
    if (rate_control != 0 && !peak_vbr && !quality_mode &&
        codec_read_uint(transform.Get(), CODECAPI_AVEncCommonRateControlMode) !=
        eAVEncCommonRateControlMode_CBR) check(MF_E_INVALIDMEDIATYPE, "requested CBR mode not confirmed");
    if (requested_ms && !hevc && !av1 && !gop_seconds && rate_control <= 1 &&
        rate_mode_status == S_OK && rate_mean_status == S_OK &&
        codec_read_uint(transform.Get(), CODECAPI_AVEncCommonRateControlMode) == eAVEncCommonRateControlMode_CBR) {
        buffer_ms = requested_ms;
        set_buffer(bitrate);
    }
    if (detailed) finalized_buffer = read_buffer();
    if (event_pump) event_pump->start();
    check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0), "begin encoder streaming");
    streaming = true;
    check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "start encoder stream");
}

MediaEventType encoder_context::event_until(ULONGLONG deadline) { return event_pump->next(deadline); }

unsigned encoder_context::hevc_nal_flags(const std::vector<uint8_t>& data) {
    unsigned flags = 0;
    for (size_t i = 0; i + 4 < data.size(); ++i) {
        if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
        const auto type = (data[i + 3] >> 1) & 63;
        if (type >= 32 && type <= 34) flags |= 1u << (type - 32);
        if (type >= 16 && type <= 21) flags |= 8;
    }
    return flags;
}

void encoder_context::prepare_hevc_access_unit(int* key) {
    const auto flags = hevc_nal_flags(encoded);
    *key = (flags & 8) != 0;
    if (!hevc_started && !*key)
        check(MF_E_INVALID_STREAM_DATA, "HEVC did not start with a random access picture");
    if (*key && (flags & 7) != 7) {
        if (cached_hevc_header.empty()) {
            ComPtr<IMFMediaType> type;
            check(transform->GetOutputCurrentType(0, &type), "HEVC output media type");
            UINT bytes = 0;
            check(type->GetBlobSize(MF_MT_MPEG_SEQUENCE_HEADER, &bytes), "HEVC parameter sets unavailable");
            if (bytes > 65536) check(MF_E_INVALID_STREAM_DATA, "HEVC sequence header too large");
            std::vector<uint8_t> header(bytes);
            check(type->GetBlob(MF_MT_MPEG_SEQUENCE_HEADER, header.data(), bytes, nullptr), "HEVC sequence header");
            cached_hevc_header_flags = hevc_nal_flags(header);
            cached_hevc_header = std::move(header);
        }
        if (((flags | cached_hevc_header_flags) & 7) != 7)
            check(MF_E_INVALID_STREAM_DATA, "HEVC random access picture lacks Annex B parameter sets");
        encoded.insert(encoded.begin(), cached_hevc_header.begin(), cached_hevc_header.end());
    }
    hevc_started = true;
}

HRESULT encoder_context::encode(IMFSample* sample, int64_t time, bool force, const uint8_t** data, UINT* bytes, int* key, int64_t* output_time) {
    lifetime.verify();
    *bytes = 0; *data = nullptr; *key = 0;
    has_output_qp = false;
    if (force) codec_property(transform.Get(), CODECAPI_AVEncVideoForceKeyFrame, 1);
    check(sample->SetSampleTime(time), "sample time");
    check(sample->SetSampleDuration(10000000 / fps), "sample duration");
    ULONGLONG deadline = GetTickCount64() + 2000;
    auto wait_start = ticks();
    if (events && !input_ready) {
        while (event_until(deadline) != METransformNeedInput) {}
    }
    input_ready = false;
    timing.input_wait_ms = elapsed_ms(wait_start);
    auto submit_start = ticks();
    check(transform->ProcessInput(0, sample, 0), "encoder ProcessInput");
    timing.submit_ms = elapsed_ms(submit_start);
    auto output_wait_start = ticks();
    if (events) {
        while (true) {
            auto type = event_until(deadline);
            if (type == METransformNeedInput) input_ready = true;
            if (type == METransformHaveOutput) break;
        }
    }
    ComPtr<IMFSample> output;
    for (int attempt = 0; attempt < 2; ++attempt) {
        try {
            // Caller-provided samples may retain optional attributes across ProcessOutput calls.
            if (detailed && reusable_output_sample) reusable_output_sample->DeleteItem(MFSampleExtension_VideoEncodeQP);
            output = transform_output(transform.Get(), &reusable_output_sample);
            break;
        } catch (failure e) {
            if (e.hr == MF_E_TRANSFORM_STREAM_CHANGE) {
                ComPtr<IMFMediaType> type;
                check(transform->GetOutputAvailableType(0, 0, &type), "encoder changed output type");
                check(transform->SetOutputType(0, type.Get(), 0), "encoder accept output change");
                cached_hevc_header.clear();
                cached_hevc_header_flags = 0;
                if (events) {
                    while (true) {
                        auto event = event_until(deadline);
                        if (event == METransformNeedInput) input_ready = true;
                        if (event == METransformHaveOutput) break;
                    }
                }
                continue;
            }
            if (e.hr == MF_E_TRANSFORM_NEED_MORE_INPUT && !hevc) return S_FALSE;
            throw;
        }
    }
    timing.output_wait_ms = elapsed_ms(output_wait_start);
    if (!output) return S_FALSE;
    auto pack_start = ticks();
    ComPtr<IMFMediaBuffer> buffer;
    check(output->ConvertToContiguousBuffer(&buffer), "encoded contiguous buffer");
    BYTE* p = nullptr;
    DWORD n = 0;
    check(buffer->Lock(&p, nullptr, &n), "encoded Lock");
    try { encoded.assign(p, p + n); } catch (...) { buffer->Unlock(); throw; }
    check(buffer->Unlock(), "encoded Unlock");
    UINT32 clean = 0;
    output->GetUINT32(MFSampleExtension_CleanPoint, &clean);
    *key = clean != 0;
    check(output->GetSampleTime(output_time), "encoded timestamp");
    if (hevc) {
        if (*output_time != time) check(MF_E_INVALID_STREAM_DATA, "HEVC encoder reordered the frame");
        prepare_hevc_access_unit(key);
    }
    if (detailed && !encoded.empty()) {
        qp_timestamp = *output_time;
        has_output_qp = SUCCEEDED(output->GetUINT64(MFSampleExtension_VideoEncodeQP, &output_qp));
    }
    *data = encoded.data();
    *bytes = static_cast<UINT>(encoded.size());
    timing.pack_ms = elapsed_ms(pack_start);
    return S_OK;
}

ComPtr<IMFSample> encoder_context::prepare_input(nv12_input& slot) {
    auto* device = capture->graphics.device.Get();
    if (!slot.texture) {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = width; desc.Height = height; desc.MipLevels = desc.ArraySize = 1;
        desc.Format = hdr ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12; desc.SampleDesc.Count = 1; desc.BindFlags = D3D11_BIND_RENDER_TARGET;
        check(device->CreateTexture2D(&desc, nullptr, &slot.texture), "NV12 input texture");
        ++input_surfaces_created;
    }
    if (hlsl_color && !slot.uv) {
        D3D11_RENDER_TARGET_VIEW_DESC view{};
        view.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
        view.Format = hdr ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_R8_UNORM;
        check(device->CreateRenderTargetView(slot.texture.Get(), &view, slot.y.ReleaseAndGetAddressOf()), "NV12 Y RTV");
        view.Format = hdr ? DXGI_FORMAT_R16G16_UNORM : DXGI_FORMAT_R8G8_UNORM;
        check(device->CreateRenderTargetView(slot.texture.Get(), &view, &slot.uv), "NV12 UV RTV");
    } else if (!hlsl_color && !slot.output) {
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC view{};
        view.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        check(video->CreateVideoProcessorOutputView(slot.texture.Get(), enumerator.Get(), &view, &slot.output), "NV12 processor output");
    }

    if (slot.external) return {}; // External encoder owns the surface lifetime.
    ComPtr<IMFMediaBuffer> buffer;
    check(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), slot.texture.Get(), 0, FALSE, &buffer), "MFCreateDXGISurfaceBuffer");
    ComPtr<IMFSample> sample;
    if (!slot.recycle) {
        check(MFCreateSample(&sample), "GPU sample");
        check(sample->AddBuffer(buffer.Get()), "GPU sample buffer");
        return sample;
    }
    ComPtr<IMFTrackedSample> tracked_sample;
    check(MFCreateTrackedSample(&tracked_sample), "tracked GPU sample");
    check(tracked_sample.As(&sample), "tracked sample interface");
    check(sample->AddBuffer(buffer.Get()), "GPU sample buffer");
    check(tracked_sample->SetAllocator(slot.recycle.Get(), nullptr), "track GPU sample");
    return sample;
}

ComPtr<IMFSample> encoder_context::gpu_sample(nv12_input* external) {
    if (!capture) check(E_UNEXPECTED, "capture before GPU encode");
    if (!hdr) capture->ensure_sdr_texture();
    ID3D11Texture2D* src_frame = hdr ? capture->linear_hdr.Get() : capture->texture.Get();
    if (!src_frame) check(hdr ? MF_E_INVALIDMEDIATYPE : E_UNEXPECTED, hdr ? "missing linear HDR frame" : "capture before GPU encode");
    auto setup_start = ticks();
    D3D11_TEXTURE2D_DESC source{};
    src_frame->GetDesc(&source);
    if (source.Width != input_width || source.Height != input_height)
        check(DXGI_ERROR_ACCESS_LOST, "encoder capture dimensions changed");
    // A driver can retain more samples than the cache. Keep the cache
    // bounded and use a transient surface if all four are still busy.
    nv12_input transient;
    nv12_input* slot = external ? external : &transient;
    if (!external) {
        for (auto& candidate : input_surfaces) {
            if (!candidate.recycle) {
                candidate.recycle = Microsoft::WRL::Make<nv12_recycle>();
                check(candidate.recycle ? S_OK : E_OUTOFMEMORY, "NV12 recycle callback");
            }
            if (!candidate.recycle->busy.exchange(true)) { slot = &candidate; break; }
        }
    }
    ComPtr<IMFSample> sample;
    try { sample = prepare_input(*slot); }
    catch (...) {
        if (slot->recycle) slot->recycle->busy.store(false);
        throw;
    }
    if (hlsl_color) {
        auto* dev = capture->graphics.device.Get();
        auto* ctx = capture->graphics.commands.Get();
        ID3D11Texture2D* src_tex = src_frame;
        if (!(source.BindFlags & D3D11_BIND_SHADER_RESOURCE)) {
            if (!readable_bgra) {
                D3D11_TEXTURE2D_DESC rd = source;
                rd.BindFlags = D3D11_BIND_SHADER_RESOURCE; rd.Usage = D3D11_USAGE_DEFAULT; rd.CPUAccessFlags = 0; rd.MiscFlags = 0;
                check(dev->CreateTexture2D(&rd, nullptr, &readable_bgra), "readable BGRA texture");
            }
            ctx->CopyResource(readable_bgra.Get(), src_tex);
            src_tex = readable_bgra.Get();
        }
        if (cached_bgra_tex != src_tex || !cached_bgra_srv) {
            cached_bgra_srv.Reset();
            check(dev->CreateShaderResourceView(src_tex, nullptr, &cached_bgra_srv), "encoder BGRA SRV");
            cached_bgra_tex = src_tex;
        }
        timing.surface_setup_ms = elapsed_ms(setup_start);
        auto color_submit_start = ticks();
        if (profile_open) ctx->End(color_start.Get());
        ctx->OMSetBlendState(nullptr, nullptr, 0xffffffff);
        ctx->IASetInputLayout(nullptr);
        ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(color_vs.Get(), nullptr, 0);
        ctx->RSSetState(color_rs.Get());
        ID3D11Buffer* cb = color_cb.Get();
        ctx->PSSetConstantBuffers(0, 1, &cb);
        ID3D11ShaderResourceView* srv = cached_bgra_srv.Get();
        ID3D11RenderTargetView* rtv = slot->y.Get();
        ctx->OMSetRenderTargets(1, &rtv, nullptr);
        ctx->PSSetShaderResources(0, 1, &srv);
        ctx->PSSetShader(encode_y_ps.Get(), nullptr, 0);
        D3D11_VIEWPORT vpy{0.0f, 0.0f, static_cast<float>(width), static_cast<float>(height), 0.0f, 1.0f};
        ctx->RSSetViewports(1, &vpy);
        ctx->Draw(3, 0);
        rtv = slot->uv.Get();
        ctx->OMSetRenderTargets(1, &rtv, nullptr);
        ctx->PSSetShader(encode_uv_ps.Get(), nullptr, 0);
        D3D11_VIEWPORT vpuv{0.0f, 0.0f, static_cast<float>(width / 2), static_cast<float>(height / 2), 0.0f, 1.0f};
        ctx->RSSetViewports(1, &vpuv);
        ctx->Draw(3, 0);
        ID3D11ShaderResourceView* null_srv = nullptr;
        ctx->PSSetShaderResources(0, 1, &null_srv);
        ctx->OMSetRenderTargets(0, nullptr, nullptr);
        if (profile_open) {
            ctx->End(color_end.Get());
            ctx->End(disjoint.Get());
            profile_open = false;
            profile_pending = true;
        }
        timing.color_submit_ms = elapsed_ms(color_submit_start);
    } else {
        if (processor_source != capture->texture.Get()) {
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC desc{};
            desc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
            ComPtr<ID3D11VideoProcessorInputView> view;
            check(video->CreateVideoProcessorInputView(capture->texture.Get(), enumerator.Get(), &desc, &view),
                  "BGRA processor input");
            processor_input = std::move(view);
            processor_source = capture->texture.Get();
        }
        // Dimensions and color space are immutable for this encoder's private processor.
        if (!processor_configured) {
            RECT source_area{0, 0, static_cast<LONG>(input_width), static_cast<LONG>(input_height)};
            RECT output_area{0, 0, static_cast<LONG>(width), static_cast<LONG>(height)};
            video_commands->VideoProcessorSetStreamSourceRect(processor.Get(), 0, TRUE, &source_area);
            video_commands->VideoProcessorSetStreamDestRect(processor.Get(), 0, TRUE, &output_area);
            video_commands->VideoProcessorSetOutputTargetRect(processor.Get(), TRUE, &output_area);
            D3D11_VIDEO_PROCESSOR_COLOR_SPACE rgb{};
            rgb.RGB_Range = 0; rgb.YCbCr_Matrix = 1; rgb.Nominal_Range = 2;
            D3D11_VIDEO_PROCESSOR_COLOR_SPACE yuv{};
            yuv.YCbCr_Matrix = 1; yuv.Nominal_Range = 1;
            video_commands->VideoProcessorSetStreamColorSpace(processor.Get(), 0, &rgb);
            video_commands->VideoProcessorSetOutputColorSpace(processor.Get(), &yuv);
            processor_configured = true;
        }
        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = processor_input.Get();
        timing.surface_setup_ms = elapsed_ms(setup_start);
        auto color_submit_start = ticks();
        if (profile_open) capture->graphics.commands->End(color_start.Get());
        check(video_commands->VideoProcessorBlt(processor.Get(), slot->output.Get(), 0, 1, &stream), "GPU BGRA -> NV12");
        if (profile_open) {
            capture->graphics.commands->End(color_end.Get());
            capture->graphics.commands->End(disjoint.Get());
            profile_open = false;
            profile_pending = true;
        }
        timing.color_submit_ms = elapsed_ms(color_submit_start);
    }
    return sample;
}

} // namespace rd_codec

using rd_codec::encoder_context;

// The owner constructs and destroys the encoder (including its MTA lifetime).
// The worker only configures a fresh transform against a snapshot of the
// D3D references. It never touches duplication, submits frames or changes
// the live immediate context. Destroying work joins before releasing state.
struct encoder_preparation {
    std::unique_ptr<encoder_context> instance;
    ComPtr<ID3D11Device> device;
    std::future<HRESULT> work;
};

static int32_t create_video_encoder(int codec_kind, void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    int hardware, uint32_t gop_seconds, uint32_t rate_control, uint32_t quality_qp, void** encoder, bool prepare = false,
    bool detailed = false, UINT buffer_ms = 0) {
    if (!encoder || !width || !height || (width & 1) || (height & 1) || width > 7680 || height > 4320 ||
        fps < 1 || fps > 144 || bitrate < 100000 || bitrate > 100000000 || gop_seconds > 120 ||
        rate_control > 3 || quality_qp > 51 || (quality_qp != 0 && rate_control != 3) ||
        codec_kind < 0 || codec_kind > 3 || (codec_kind == 3 && (!capture || !hardware || prepare))) return E_INVALIDARG;
    *encoder = nullptr;
    return guarded([&] {
        auto instance = std::make_unique<encoder_context>(width, height, fps, gop_seconds, rate_control, quality_qp);
        instance->detailed = detailed;
        instance->buffer_ms = buffer_ms;
        instance->hdr = codec_kind == 3;
        if (instance->hdr && !static_cast<capture_context*>(capture)->linear_hdr)
            check(MF_E_INVALIDMEDIATYPE, "HDR requires FP16 capture");
        instance->hevc = codec_kind == 1 || instance->hdr;
        instance->av1 = (codec_kind == 2);
        if (prepare) {
            auto& source = *static_cast<capture_context*>(capture);
            source.lifetime.verify();
            source.ensure_sdr_texture();
            auto pending = std::make_unique<encoder_preparation>();
            pending->device = source.graphics.device;
            pending->instance = std::move(instance);
            pending->work = std::async(std::launch::async,
                [e=pending->instance.get(), graphics=source.graphics, texture=source.texture, bitrate] {
                    return guarded([&] {
                        capture_context snapshot;
                        snapshot.graphics = graphics;
                        snapshot.texture = texture;
                        e->initialize(&snapshot, true, bitrate);
                        e->capture = nullptr;
                    });
                });
            *encoder = pending.release();
            return;
        }
        instance->initialize(static_cast<capture_context*>(capture), hardware != 0, bitrate);
        *encoder = instance.release();
    });
}

RD int32_t rd_encoder_create_observed(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    int hardware, uint32_t gop, uint32_t rate, uint32_t qp, int codec, int prepare, uint32_t buffer_ms, void** encoder) {
    if (prepare && (!capture || !hardware)) return E_INVALIDARG;
    if (buffer_ms != 0 && buffer_ms != 750 && buffer_ms != 500 && buffer_ms != 1500) return E_INVALIDARG;
    return create_video_encoder(codec, capture, width, height, fps, bitrate, hardware, gop, rate, qp, encoder,
        prepare != 0, true, buffer_ms);
}

RD int32_t rd_encoder_buffer(void* encoder, int stage, rd_buffer_status* status) {
    if (!encoder || !status || stage < 0 || stage > 2) return E_INVALIDARG;
    auto& e = *static_cast<encoder_context*>(encoder);
#ifdef RELAXDESK_QSV_LAB
    if (e.qsv) return S_FALSE;
#endif
    if (!e.detailed) return S_FALSE;
    *status = stage == 0 ? e.initial_buffer : stage == 1 ? e.finalized_buffer : e.read_buffer();
    return S_OK;
}

RD int32_t rd_encoder_output_qp(void* encoder, int64_t timestamp, uint64_t* qp) {
    if (!encoder || !qp) return E_INVALIDARG;
    auto& e = *static_cast<encoder_context*>(encoder);
    if (!e.has_output_qp || timestamp != e.qp_timestamp) return S_FALSE;
    *qp = e.output_qp;
    return S_OK;
}

RD int32_t rd_encoder_prepare(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    uint32_t gop, uint32_t rate, uint32_t qp, int codec, void** pending) {
    if (!capture || codec < 0 || codec > 2) return E_INVALIDARG;
    return create_video_encoder(codec, capture, width, height, fps, bitrate, 1, gop, rate, qp, pending, true);
}

RD int32_t rd_encoder_take(void* pending, void* capture, void** encoder) {
    if (!pending || !capture || !encoder) return E_INVALIDARG;
    *encoder = nullptr;
    auto& p = *static_cast<encoder_preparation*>(pending);
    if (!p.work.valid() || !p.instance) return E_INVALIDARG;
    if (p.work.wait_for(std::chrono::seconds(0)) != std::future_status::ready) return S_FALSE;
    return guarded([&] {
        auto& source = *static_cast<capture_context*>(capture);
        source.lifetime.verify();
        p.instance->lifetime.verify();
        check(p.work.get(), "prepare hardware encoder");
        if (p.device.Get() != source.graphics.device.Get()) check(E_FAIL, "capture device changed");
        p.instance->capture = &source;
        *encoder = p.instance.release();
    });
}

RD void rd_encoder_cancel_prepare(void* pending) { delete static_cast<encoder_preparation*>(pending); }

RD int32_t rd_encoder_set_bitrate(void* encoder, uint32_t bitrate) {
    if (!encoder || bitrate < 100000 || bitrate > 100000000) return E_INVALIDARG;
    auto* context = static_cast<encoder_context*>(encoder);
#ifdef RELAXDESK_QSV_LAB
    if (context->qsv) return E_NOTIMPL; // Use the existing keyframe rebuild path.
#endif
    // The Host enforces the output budget for fixed QP.
    if (context->quality_mode) return S_OK;
    // Changing only the mean would leave the previous peak in force.
    if (context->peak_vbr) return E_NOTIMPL;
    const HRESULT hr = context->rate_mean_status =
        rd_codec::codec_property(context->transform.Get(), CODECAPI_AVEncCommonMeanBitRate, bitrate);
    // Host accepts an in-place update only on S_OK. Some drivers return S_FALSE
    // and retain the previous mean. Keep the legacy SUCCEEDED path outside E.
    if (context->buffer_ms ? hr == S_OK : SUCCEEDED(hr)) {
        if (context->buffer_ms && rd_codec::codec_read_uint(context->transform.Get(),
            CODECAPI_AVEncCommonRateControlMode) != eAVEncCommonRateControlMode_CBR) context->buffer_ms = 0;
        context->set_buffer(bitrate);
    }
    return hr;
}

RD int32_t rd_encoder_rate_control(void* encoder, uint32_t* mode, uint32_t* mean_bitrate,
    uint32_t* media_bitrate, int32_t* mode_status, int32_t* bitrate_status) {
    if (!encoder || !mode || !mean_bitrate || !media_bitrate || !mode_status || !bitrate_status) return E_INVALIDARG;
    auto* context = static_cast<encoder_context*>(encoder);
#ifdef RELAXDESK_QSV_LAB
    if (context->qsv) {
        // No MFT readback. Report the input target separately in the Host log.
        *mode = *mean_bitrate = *media_bitrate = UINT32_MAX;
        *mode_status = *bitrate_status = E_NOTIMPL;
        return S_OK;
    }
#endif
    auto* transform = context->transform.Get();
    *mode = rd_codec::codec_read_uint(transform, CODECAPI_AVEncCommonRateControlMode);
    *mean_bitrate = rd_codec::codec_read_uint(transform, CODECAPI_AVEncCommonMeanBitRate);
    *media_bitrate = UINT32_MAX;
    ComPtr<IMFMediaType> output;
    if (SUCCEEDED(transform->GetOutputCurrentType(0, &output))) output->GetUINT32(MF_MT_AVG_BITRATE, media_bitrate);
    *mode_status = context->rate_mode_status;
    *bitrate_status = context->rate_mean_status;
    return S_OK;
}

RD int32_t rd_encoder_create_tuned(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    int hardware, uint32_t gop_seconds, uint32_t rate_control, uint32_t quality_qp, void** encoder) {
    return create_video_encoder(0, capture, width, height, fps, bitrate, hardware, gop_seconds, rate_control, quality_qp, encoder);
}

RD int32_t rd_hevc_hdr_encoder_create(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    uint32_t gop_seconds, uint32_t rate_control, uint32_t quality_qp, void** encoder) {
    return create_video_encoder(3, capture, width, height, fps, bitrate, 1, gop_seconds, rate_control, quality_qp, encoder);
}

RD int32_t rd_hevc_encoder_create(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    uint32_t gop_seconds, uint32_t rate_control, uint32_t quality_qp, void** encoder) {
    return create_video_encoder(1, capture, width, height, fps, bitrate, 1, gop_seconds, rate_control, quality_qp, encoder);
}

RD int32_t rd_av1_encoder_create(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    uint32_t gop_seconds, uint32_t rate_control, uint32_t quality_qp, void** encoder) {
    return create_video_encoder(2, capture, width, height, fps, bitrate, 1, gop_seconds, rate_control, quality_qp, encoder);
}

RD int32_t rd_encoder_create_profile(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    int hardware, uint32_t gop_seconds, uint32_t rate_control, void** encoder) {
    return rd_encoder_create_tuned(capture, width, height, fps, bitrate, hardware, gop_seconds, rate_control, 0, encoder);
}

RD int32_t rd_encoder_create_with_gop(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    int hardware, uint32_t gop_seconds, void** encoder) {
    return rd_encoder_create_profile(capture, width, height, fps, bitrate, hardware, gop_seconds, 0, encoder);
}

RD int32_t rd_encoder_create(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    int hardware, void** encoder) {
    return rd_encoder_create_with_gop(capture, width, height, fps, bitrate, hardware, 0, encoder);
}

RD int32_t rd_encoder_gop_frames(void* encoder, uint32_t* frames) {
    if (!encoder || !frames) return E_INVALIDARG;
    return guarded([&] {
        auto& context = *static_cast<encoder_context*>(encoder);
        context.lifetime.verify();
#ifdef RELAXDESK_QSV_LAB
        if (context.qsv) { *frames = 0; return; }
#endif
        *frames = rd_codec::codec_read_uint(context.transform.Get(), CODECAPI_AVEncMPVGOPSize);
    });
}

RD int32_t rd_encoder_quality_qp(void* encoder, uint32_t* qp) {
    if (!encoder || !qp) return E_INVALIDARG;
    return guarded([&] {
        auto& context = *static_cast<encoder_context*>(encoder);
        context.lifetime.verify();
        *qp = context.quality_mode ? rd_codec::codec_read_qp(context.transform.Get()) : UINT32_MAX;
    });
}

static void upload_bgra(encoder_context& e, const uint8_t* data, uint32_t bytes) {
    if (!e.synthetic) check(E_INVALIDARG, "BGRA upload only allowed for explicit synthetic test encoder");
    if (!e.capture->texture) {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = e.width; desc.Height = e.height; desc.MipLevels = desc.ArraySize = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM; desc.SampleDesc.Count = 1;
        desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        check(e.capture->graphics.device->CreateTexture2D(&desc, nullptr, &e.capture->texture), "synthetic BGRA texture");
    }
    auto upload_start = ticks();
    e.capture->graphics.commands->UpdateSubresource(e.capture->texture.Get(), 0, nullptr, data, e.width * 4, 0);
    e.timing.upload_submit_ms = elapsed_ms(upload_start);
    e.timing.upload_bytes = bytes;
    if (e.profile_open) e.capture->graphics.commands->End(e.upload_end.Get());
}

// Both Intel paths use the same D3D conversion and scaling as MFT.
// Only the system-memory path needs a staging texture.
RD int32_t rd_nv12_create(void* capture, UINT width, UINT height, UINT fps, void** converter) {
    if (!converter || !width || !height || (width & 1) || (height & 1) ||
        width > 7680 || height > 4320 || !fps || fps > 144) return E_INVALIDARG;
    *converter = nullptr;
    return guarded([&] {
        auto e = std::make_unique<encoder_context>(width, height, fps, 0, 0, 0);
        e->hardware = true;
        e->capture = static_cast<capture_context*>(capture);
        if (!capture) {
            e->synthetic = std::make_unique<capture_context>();
            e->synthetic->graphics.create();
            e->capture = e->synthetic.get();
        }
        e->capture->lifetime.verify();
        e->init_video_input();
        *converter = e.release();
    });
}

void encoder_context::render_nv12(rd_codec::nv12_input& target, const uint8_t* bgra, UINT bytes) {
    lifetime.verify();
    if (!target.texture || (bgra && bytes != width * height * 4) || (!bgra && synthetic))
        check(E_INVALIDARG, "GPU NV12 input");
    begin_timing();
    if (bgra) upload_bgra(*this, bgra, bytes);
    else if (profile_open) capture->graphics.commands->End(upload_end.Get());
    target.external = true;
    gpu_sample(&target);
    finish_timing();
}

RD int32_t rd_nv12_read(void* converter, const uint8_t* bgra, UINT bytes, uint8_t* y, int y_stride, uint8_t* uv, int uv_stride) {
    if (!converter || !y || !uv) return E_INVALIDARG;
    return guarded([&] {
        auto& e = *static_cast<encoder_context*>(converter);
        e.lifetime.verify();
        if (y_stride < static_cast<int>(e.width) || uv_stride < static_cast<int>(e.width) ||
            (bgra && bytes != e.width * e.height * 4) || (!bgra && e.synthetic)) check(E_INVALIDARG, "NV12 input");
        if (!e.nv12_readback) {
            D3D11_TEXTURE2D_DESC desc{};
            desc.Width = e.width; desc.Height = e.height;
            desc.ArraySize = desc.MipLevels = desc.SampleDesc.Count = 1;
            desc.Format = DXGI_FORMAT_NV12;
            desc.Usage = D3D11_USAGE_STAGING;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            check(e.capture->graphics.device->CreateTexture2D(&desc, nullptr, &e.nv12_readback), "NV12 staging");
        }
        e.begin_timing();
        if (bgra) upload_bgra(e, bgra, bytes);
        else if (e.profile_open) e.capture->graphics.commands->End(e.upload_end.Get());
        auto sample = e.gpu_sample();
        ComPtr<IMFMediaBuffer> buffer;
        ComPtr<IMFDXGIBuffer> dxgi;
        ComPtr<ID3D11Texture2D> texture;
        check(sample->GetBufferByIndex(0, &buffer), "NV12 buffer");
        check(buffer.As(&dxgi), "NV12 DXGI");
        check(dxgi->GetResource(IID_PPV_ARGS(&texture)), "NV12 texture");
        auto ctx = e.capture->graphics.commands.Get();
        ctx->CopyResource(e.nv12_readback.Get(), texture.Get());
        D3D11_MAPPED_SUBRESOURCE map{};
        check(ctx->Map(e.nv12_readback.Get(), 0, D3D11_MAP_READ, 0, &map), "NV12 readback");
        auto src = static_cast<const uint8_t*>(map.pData);
        for (UINT row = 0; row < e.height; ++row, src += map.RowPitch)
            memcpy(y + row * y_stride, src, e.width);
        for (UINT row = 0; row < e.height / 2; ++row, src += map.RowPitch)
            memcpy(uv + row * uv_stride, src, e.width);
        ctx->Unmap(e.nv12_readback.Get(), 0);
        e.finish_timing();
    });
}

RD int32_t rd_encoder_frame(void* encoder, int64_t time, int force, const uint8_t** data, uint32_t* bytes, int* key, int64_t* output_time) {
    if (!encoder || !data || !bytes || !key || !output_time) return E_INVALIDARG;
    HRESULT result = S_OK;
    HRESULT hr = guarded([&] {
        auto& e = *static_cast<encoder_context*>(encoder);
        e.lifetime.verify();
        if (!e.hardware || !e.capture) check(E_INVALIDARG, "GPU encode requires hardware capture context");
        e.begin_timing();
        if (e.profile_open) e.capture->graphics.commands->End(e.upload_end.Get());
        auto sample = e.gpu_sample();
        result = e.encode(sample.Get(), time, force != 0, data, bytes, key, output_time);
        e.finish_timing();
    });
    return FAILED(hr) ? hr : result;
}

RD int32_t rd_encoder_bgra(void* encoder, const uint8_t* data, uint32_t bytes, int64_t time, int force,
    const uint8_t** output, uint32_t* length, int* key, int64_t* output_time) {
    if (!encoder || !data || !output || !length || !key || !output_time) return E_INVALIDARG;
    HRESULT result = S_OK;
    HRESULT hr = guarded([&] {
        auto& e = *static_cast<encoder_context*>(encoder);
        e.lifetime.verify();
        if (bytes != static_cast<uint64_t>(e.width) * e.height * 4) check(E_INVALIDARG, "BGRA encoder input");
        e.begin_timing();
        if (e.hardware) {
            upload_bgra(e, data, bytes);
            auto sample = e.gpu_sample();
#ifdef RELAXDESK_QSV_LAB
            if (e.qsv) {
                e.encode_qsv_lab(sample.Get(), time, force != 0, output, length, key, output_time);
                e.finish_timing();
                return;
            }
#endif
            result = e.encode(sample.Get(), time, force != 0, output, length, key, output_time);
            e.finish_timing();
            return;
        }
        const auto nv12_bytes = e.width * e.height * 3 / 2;
        auto sample = rd_codec::sample_buffer(nv12_bytes);
        ComPtr<IMFMediaBuffer> buffer;
        check(sample->GetBufferByIndex(0, &buffer), "NV12 buffer");
        BYTE* p;
        check(buffer->Lock(&p, nullptr, nullptr), "NV12 Lock");
        const auto color_start = ticks();
        try { rd_codec::bgra_nv12(data, p, e.width, e.height, e.chroma_scratch); }
        catch (...) { buffer->Unlock(); throw; }
        e.timing.color_submit_ms = elapsed_ms(color_start);
        buffer->Unlock();
        check(buffer->SetCurrentLength(nv12_bytes), "NV12 length");
        result = e.encode(sample.Get(), time, force != 0, output, length, key, output_time);
        e.finish_timing();
    });
    return FAILED(hr) ? hr : result;
}

RD void rd_encoder_destroy(void* encoder) { delete static_cast<encoder_context*>(encoder); }
RD const char* rd_encoder_name(void* encoder) { return encoder ? static_cast<encoder_context*>(encoder)->name.c_str() : "none"; }
RD uint32_t rd_encoder_surface_allocations(void* encoder) { return encoder ? static_cast<encoder_context*>(encoder)->input_surfaces_created : 0; }
RD int32_t rd_encoder_timing(void* encoder, rd_encode_timing* timing) {
    if (!encoder || !timing) return E_INVALIDARG;
    return guarded([&] {
        auto& e = *static_cast<encoder_context*>(encoder);
        e.lifetime.verify();
        *timing = e.timing;
    });
}
