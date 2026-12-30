#include "codec_internal.h"
#include <wmcodecdsp.h>
#include <algorithm>
#include <sstream>

namespace rd_codec {

ComPtr<IMFSample> sample_buffer(DWORD capacity) {
    ComPtr<IMFSample> sample;
    ComPtr<IMFMediaBuffer> buffer;
    check(MFCreateSample(&sample), "MFCreateSample");
    check(MFCreateMemoryBuffer(capacity, &buffer), "MFCreateMemoryBuffer");
    check(sample->AddBuffer(buffer.Get()), "AddBuffer");
    return sample;
}

ComPtr<IMFSample> transform_output(IMFTransform* transform, ComPtr<IMFSample>* reusable_output) {
    MFT_OUTPUT_STREAM_INFO info{};
    check(transform->GetOutputStreamInfo(0, &info), "GetOutputStreamInfo");
    ComPtr<IMFSample> allocated;
    if (!(info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
        const DWORD needed = std::max<DWORD>(info.cbSize, 4u * 1024 * 1024);
        if (reusable_output && *reusable_output) {
            ComPtr<IMFMediaBuffer> buf;
            DWORD max_len = 0;
            if (SUCCEEDED((*reusable_output)->GetBufferByIndex(0, &buf)) && buf &&
                SUCCEEDED(buf->GetMaxLength(&max_len)) && max_len >= needed) {
                buf->SetCurrentLength(0);
                allocated = *reusable_output;
            }
        }
        if (!allocated) {
            allocated = sample_buffer(needed);
            if (reusable_output) *reusable_output = allocated;
        }
    }
    MFT_OUTPUT_DATA_BUFFER output{};
    output.pSample = allocated.Get();
    DWORD status = 0;
    HRESULT hr = transform->ProcessOutput(0, 1, &output, &status);
    if (output.pEvents) output.pEvents->Release();
    ComPtr<IMFSample> sample;
    if (output.pSample == allocated.Get()) sample = allocated;
    else sample.Attach(output.pSample);
    check(hr, "ProcessOutput");
    return sample;
}

HRESULT codec_property(IMFTransform* transform, const GUID& property, ULONG value, bool boolean) {
    ComPtr<ICodecAPI> api;
    HRESULT hr = transform->QueryInterface(IID_PPV_ARGS(&api));
    if (FAILED(hr)) return hr;
    VARIANT v;
    VariantInit(&v);
    v.vt = static_cast<VARTYPE>(boolean ? VT_BOOL : VT_UI4);
    if (boolean) v.boolVal = value ? VARIANT_TRUE : VARIANT_FALSE;
    else v.ulVal = value;
    // Vendor optional properties may be unsupported. Actual hardware status comes from MFT enumeration, not these flags.
    return api->SetValue(&property, &v);
}

UINT32 codec_read_uint(IMFTransform* transform, const GUID& property, HRESULT* read_hr, bool* valid) {
    ComPtr<ICodecAPI> api;
    const auto query = transform->QueryInterface(IID_PPV_ARGS(&api));
    if (read_hr) *read_hr = query;
    if (valid) *valid = false;
    if (FAILED(query)) return UINT32_MAX;
    VARIANT value;
    VariantInit(&value);
    const auto status = api->GetValue(&property, &value);
    if (read_hr) *read_hr = status;
    if (valid) *valid = SUCCEEDED(status) && value.vt == VT_UI4;
    const UINT32 result = SUCCEEDED(status) && value.vt == VT_UI4 ? value.ulVal : UINT32_MAX;
    VariantClear(&value);
    return result;
}

HRESULT codec_set_qp(IMFTransform* transform, UINT32 qp) {
    ComPtr<ICodecAPI> api;
    HRESULT status = transform->QueryInterface(IID_PPV_ARGS(&api));
    if (FAILED(status)) return status;
    VARIANT value;
    VariantInit(&value);
    value.vt = VT_UI8;
    value.ullVal = static_cast<ULONGLONG>(qp) * 0x0001000100010001ULL;
    return api->SetValue(&CODECAPI_AVEncVideoEncodeQP, &value);
}

UINT32 codec_read_qp(IMFTransform* transform) {
    ComPtr<ICodecAPI> api;
    if (FAILED(transform->QueryInterface(IID_PPV_ARGS(&api)))) return UINT32_MAX;
    VARIANT value;
    VariantInit(&value);
    const auto status = api->GetValue(&CODECAPI_AVEncVideoEncodeQP, &value);
    const UINT32 result = SUCCEEDED(status) && value.vt == VT_UI8 ? static_cast<UINT32>(value.ullVal & 0xffff) : UINT32_MAX;
    VariantClear(&value);
    return result;
}

void start_transform(IMFTransform* transform) {
    check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0), "begin streaming");
    check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "start stream");
}

void shutdown_transform(IMFTransform* transform) {
    if (!transform) return;
    transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
    ComPtr<IMFShutdown> sd;
    if (SUCCEEDED(transform->QueryInterface(IID_PPV_ARGS(&sd)))) sd->Shutdown();
}

} // namespace rd_codec

namespace {

struct sps_bit_reader {
    std::vector<uint8_t> rbsp;
    size_t pos = 0;

    sps_bit_reader(const uint8_t* nalu, size_t len) {
        rbsp.reserve(len);
        for (size_t i = 0; i < len; ++i) {
            if (i + 2 < len && nalu[i] == 0 && nalu[i + 1] == 0 && nalu[i + 2] == 3) {
                rbsp.push_back(0);
                rbsp.push_back(0);
                i += 2;
            } else {
                rbsp.push_back(nalu[i]);
            }
        }
    }

    uint32_t bit() {
        if (pos / 8 >= rbsp.size()) return 0;
        uint32_t b = (rbsp[pos / 8] >> (7 - (pos % 8))) & 1u;
        ++pos;
        return b;
    }

    uint32_t bits(int n) {
        uint32_t v = 0;
        for (int i = 0; i < n; ++i) v = (v << 1) | bit();
        return v;
    }

    uint32_t ue() {
        int z = 0;
        while (pos / 8 < rbsp.size() && bit() == 0) ++z;
        return ((1u << z) - 1u) + bits(z);
    }
};

void parse_h264_sps(const uint8_t* data, size_t len, uint32_t& profile_idc, uint32_t& chroma_format_idc) {
    profile_idc = 0;
    chroma_format_idc = 0;
    for (size_t i = 0; i + 4 < len; ++i) {
        size_t sc = 0;
        if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1) sc = 3;
        else if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1) sc = 4;
        if (!sc) continue;
        size_t start_idx = i + sc;
        if (start_idx >= len) break;
        if ((data[start_idx] & 0x1f) == 7) {
            size_t end_idx = len;
            for (size_t j = start_idx + 1; j + 3 < len; ++j) {
                if (data[j] == 0 && data[j + 1] == 0 && (data[j + 2] == 1 || (data[j + 2] == 0 && data[j + 3] == 1))) {
                    end_idx = j;
                    break;
                }
            }
            sps_bit_reader br(data + start_idx + 1, end_idx - (start_idx + 1));
            profile_idc = br.bits(8);
            br.bits(16);
            br.ue();
            chroma_format_idc = 1;
            if (profile_idc == 100 || profile_idc == 110 || profile_idc == 122 || profile_idc == 244 || profile_idc == 44)
                chroma_format_idc = br.ue();
            return;
        }
    }
}

std::string json_escape(const std::string& s) {
    std::ostringstream o;
    o << '"';
    for (unsigned char c : s) {
        if (c == '"' || c == '\\') o << '\\' << c;
        else if (c < 32) o << ' ';
        else o << c;
    }
    o << '"';
    return o.str();
}

unsigned count_h264_slices(const uint8_t* data, size_t bytes) {
    unsigned slices = 0;
    for (size_t i = 0; i + 3 < bytes; ++i) {
        if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
        uint8_t type = data[i + 3] & 31;
        if (type == 1 || type == 5) ++slices;
        i += 3;
    }
    return slices;
}

void write_mft_inventory(std::ostringstream& out, const GUID& subtype) {
    const MFT_REGISTER_TYPE_INFO type{MFMediaType_Video, subtype};
    out << '{';
    bool first = true;
    for (bool encoder : {true, false}) {
        for (bool hardware : {true, false}) {
            if (!first) out << ',';
            first = false;
            out << '"' << (encoder ? "encode" : "decode") << (hardware ? "_hardware" : "_software") << "\":";
            IMFActivate** entries = nullptr;
            UINT32 count = 0, activated = 0;
            UINT32 flags = hardware ? MFT_ENUM_FLAG_HARDWARE : MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_ASYNCMFT;
            HRESULT hr = MFTEnumEx(encoder ? MFT_CATEGORY_VIDEO_ENCODER : MFT_CATEGORY_VIDEO_DECODER,
                flags | MFT_ENUM_FLAG_SORTANDFILTER, encoder ? nullptr : &type, encoder ? &type : nullptr, &entries, &count);
            if (SUCCEEDED(hr)) {
                for (UINT32 i = 0; i < count; ++i) {
                    ComPtr<IMFTransform> transform;
                    if (SUCCEEDED(entries[i]->ActivateObject(IID_PPV_ARGS(&transform)))) {
                        ++activated;
                        transform.Reset();
                        entries[i]->ShutdownObject();
                    }
                    entries[i]->Release();
                }
            }
            CoTaskMemFree(entries);
            out << "{\"status\":" << hr << ",\"registered\":" << count << ",\"activated\":" << activated << '}';
        }
    }
    out << '}';
}

struct h264_hw_probe_result {
    std::string name = "none";
    bool found = false;
    bool high_420 = false;
    bool prof244_accepted = false;
    bool true_444 = false;
    uint32_t actual_profile = 0;
    uint32_t actual_chroma = 0;
};

h264_hw_probe_result probe_h264_hw_capabilities(gpu& graphics) {
    h264_hw_probe_result result;
    MFT_REGISTER_TYPE_INFO out_h264{MFMediaType_Video, MFVideoFormat_H264};
    IMFActivate** acts = nullptr;
    UINT32 count = 0;
    if (FAILED(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
            nullptr, &out_h264, &acts, &count)))
        return result;
    if (count > 0) {
        result.found = true;
        WCHAR* friendly = nullptr;
        UINT32 flen = 0;
        if (SUCCEEDED(acts[0]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &friendly, &flen)) && friendly) {
            if (flen > 0) {
                int nb = WideCharToMultiByte(CP_UTF8, 0, friendly, static_cast<int>(flen), nullptr, 0, nullptr, nullptr);
                if (nb > 0) {
                    result.name.resize(nb);
                    WideCharToMultiByte(CP_UTF8, 0, friendly, static_cast<int>(flen), result.name.data(), nb, nullptr, nullptr);
                }
            }
            CoTaskMemFree(friendly);
        }
        ComPtr<IMFDXGIDeviceManager> mgr;
        ComPtr<ID3D11Texture2D> nv;
        ComPtr<IMFTransform> enc;
        if (SUCCEEDED(acts[0]->ActivateObject(IID_PPV_ARGS(&enc))) && enc) {
            ComPtr<IMFAttributes> attr;
            enc->GetAttributes(&attr);
            UINT32 async = 0;
            if (attr) attr->GetUINT32(MF_TRANSFORM_ASYNC, &async);
            if (async && attr) attr->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE);
            UINT tok = 0;
            if (SUCCEEDED(MFCreateDXGIDeviceManager(&tok, &mgr)) && SUCCEEDED(mgr->ResetDevice(graphics.device.Get(), tok)))
                enc->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(mgr.Get()));
            rd_codec::codec_property(enc.Get(), CODECAPI_AVLowLatencyMode, 1, true);
            rd_codec::codec_property(enc.Get(), CODECAPI_AVEncMPVDefaultBPictureCount, 0);
            auto omt_high = video_type(MFVideoFormat_H264, 640, 360, 30);
            omt_high->SetUINT32(MF_MT_AVG_BITRATE, 4000000);
            omt_high->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_High);
            if (SUCCEEDED(enc->SetOutputType(0, omt_high.Get(), 0))) result.high_420 = true;

            auto omt_244 = video_type(MFVideoFormat_H264, 640, 360, 30);
            omt_244->SetUINT32(MF_MT_AVG_BITRATE, 4000000);
            omt_244->SetUINT32(MF_MT_MPEG2_PROFILE, 244u);
            bool streaming_started = false;
            if (SUCCEEDED(enc->SetOutputType(0, omt_244.Get(), 0))) {
                result.prof244_accepted = true;
                auto imt = video_type(MFVideoFormat_NV12, 640, 360, 30);
                if (SUCCEEDED(enc->SetInputType(0, imt.Get(), 0))) {
                    ComPtr<IMFMediaEventGenerator> gen;
                    ComPtr<mft_events> pump;
                    try {
                        if (async && SUCCEEDED(enc.As(&gen)) && gen) {
                            pump.Attach(new mft_events(gen.Get()));
                            pump->start();
                        }
                        if (SUCCEEDED(enc->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0)) &&
                            SUCCEEDED(enc->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0))) {
                            streaming_started = true;
                            D3D11_TEXTURE2D_DESC td{};
                            td.Width = 640; td.Height = 360; td.MipLevels = td.ArraySize = 1;
                            td.Format = DXGI_FORMAT_NV12; td.SampleDesc.Count = 1; td.BindFlags = D3D11_BIND_RENDER_TARGET;
                            if (SUCCEEDED(graphics.device->CreateTexture2D(&td, nullptr, &nv)) && nv) {
                                ComPtr<IMFMediaBuffer> mb;
                                ComPtr<IMFSample> smp;
                                if (SUCCEEDED(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), nv.Get(), 0, FALSE, &mb)) && mb &&
                                    SUCCEEDED(MFCreateSample(&smp)) && smp && SUCCEEDED(smp->AddBuffer(mb.Get()))) {
                                    smp->SetSampleTime(0);
                                    smp->SetSampleDuration(333333);
                                    ULONGLONG dl = GetTickCount64() + 1500;
                                    if (pump) { while (pump->next(dl) != METransformNeedInput) {} }
                                    if (SUCCEEDED(enc->ProcessInput(0, smp.Get(), 0))) {
                                        if (pump) { while (pump->next(dl) != METransformHaveOutput) {} }
                                        for (int a = 0; a < 2; ++a) {
                                            try {
                                                auto out_s = rd_codec::transform_output(enc.Get());
                                                ComPtr<IMFMediaBuffer> cb_b;
                                                if (out_s && SUCCEEDED(out_s->ConvertToContiguousBuffer(&cb_b)) && cb_b) {
                                                    BYTE* p = nullptr;
                                                    DWORD n = 0;
                                                    if (SUCCEEDED(cb_b->Lock(&p, nullptr, &n)) && p && n > 0) {
                                                        parse_h264_sps(p, n, result.actual_profile, result.actual_chroma);
                                                        cb_b->Unlock();
                                                        result.true_444 = (result.actual_chroma == 3);
                                                    }
                                                }
                                                break;
                                            } catch (failure fe) {
                                                if (fe.hr == MF_E_TRANSFORM_STREAM_CHANGE) {
                                                    ComPtr<IMFMediaType> cmt;
                                                    if (SUCCEEDED(enc->GetOutputAvailableType(0, 0, &cmt)) && cmt)
                                                        enc->SetOutputType(0, cmt.Get(), 0);
                                                    if (pump) { while (pump->next(dl) != METransformHaveOutput) {} }
                                                    continue;
                                                }
                                                break;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    } catch (...) {}
                    if (pump) pump->stop();
                    if (streaming_started) rd_codec::shutdown_transform(enc.Get());
                    else { ComPtr<IMFShutdown> sd; if (SUCCEEDED(enc.As(&sd)) && sd) sd->Shutdown(); }
                    if (pump) pump->wait_released();
                    pump.Reset();
                    gen.Reset();
                    enc.Reset();
                }
            }
            if (enc) {
                ComPtr<IMFShutdown> sd;
                if (SUCCEEDED(enc.As(&sd)) && sd) sd->Shutdown();
                enc.Reset();
            }
            acts[0]->ShutdownObject();
        }
        for (UINT32 i = 0; i < count; ++i) acts[i]->Release();
    }
    if (acts) CoTaskMemFree(acts);
    return result;
}

bool probe_h264_decoder_444_output() {
    bool supported = false;
    ComPtr<IMFTransform> dec;
    if (SUCCEEDED(CoCreateInstance(CLSID_CMSH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&dec)))) {
        auto in_mt = video_type(MFVideoFormat_H264, 320, 192, 30);
        if (SUCCEEDED(dec->SetInputType(0, in_mt.Get(), 0))) {
            for (DWORD i = 0;; ++i) {
                ComPtr<IMFMediaType> omt;
                if (FAILED(dec->GetOutputAvailableType(0, i, &omt))) break;
                GUID sub{};
                omt->GetGUID(MF_MT_SUBTYPE, &sub);
                if (sub == MFVideoFormat_AYUV || sub == MFVideoFormat_ARGB32 || sub == MFVideoFormat_RGB32)
                    supported = true;
            }
        }
        ComPtr<IMFShutdown> sd;
        if (SUCCEEDED(dec.As(&sd)) && sd) sd->Shutdown();
    }
    return supported;
}

struct hevc_hw_probe_result {
    bool hw_encoder = false;
    bool rext_444_input = false;
    bool hw_decoder = false;
};

hevc_hw_probe_result probe_hevc_hw_capabilities(gpu& graphics) {
    hevc_hw_probe_result result;
    MFT_REGISTER_TYPE_INFO out_hevc{MFMediaType_Video, MFVideoFormat_HEVC};
    IMFActivate** acts = nullptr;
    UINT32 count = 0;
    if (SUCCEEDED(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
            nullptr, &out_hevc, &acts, &count))) {
        if (count > 0) {
            result.hw_encoder = true;
            ComPtr<IMFDXGIDeviceManager> mgr;
            ComPtr<IMFTransform> enc;
            if (SUCCEEDED(acts[0]->ActivateObject(IID_PPV_ARGS(&enc))) && enc) {
                ComPtr<IMFAttributes> attr;
                enc->GetAttributes(&attr);
                UINT32 async = 0;
                if (attr) attr->GetUINT32(MF_TRANSFORM_ASYNC, &async);
                if (async && attr) attr->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE);
                UINT tok = 0;
                if (SUCCEEDED(MFCreateDXGIDeviceManager(&tok, &mgr)) && SUCCEEDED(mgr->ResetDevice(graphics.device.Get(), tok)))
                    enc->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(mgr.Get()));
                auto omt = video_type(MFVideoFormat_HEVC, 640, 360, 30);
                omt->SetUINT32(MF_MT_AVG_BITRATE, 4000000);
                omt->SetUINT32(MF_MT_MPEG2_PROFILE, 4);
                if (SUCCEEDED(enc->SetOutputType(0, omt.Get(), 0))) {
                    for (DWORD k = 0; k < 16; ++k) {
                        ComPtr<IMFMediaType> imt;
                        if (FAILED(enc->GetInputAvailableType(0, k, &imt))) break;
                        GUID sub{};
                        imt->GetGUID(MF_MT_SUBTYPE, &sub);
                        if (sub == MFVideoFormat_AYUV || sub == MFVideoFormat_ARGB32) result.rext_444_input = true;
                    }
                }
                ComPtr<IMFShutdown> sd;
                if (SUCCEEDED(enc.As(&sd)) && sd) sd->Shutdown();
                enc.Reset();
                acts[0]->ShutdownObject();
            }
            for (UINT32 i = 0; i < count; ++i) acts[i]->Release();
        }
        if (acts) CoTaskMemFree(acts);
    }

    MFT_REGISTER_TYPE_INFO in_hevc{MFMediaType_Video, MFVideoFormat_HEVC};
    acts = nullptr;
    count = 0;
    if (SUCCEEDED(MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
            &in_hevc, nullptr, &acts, &count))) {
        if (count > 0) {
            result.hw_decoder = true;
            for (UINT32 i = 0; i < count; ++i) acts[i]->Release();
        }
        if (acts) CoTaskMemFree(acts);
    }
    return result;
}

} // namespace

RD int32_t rd_codec_settings_fallback_probe(int gop) {
    if (gop != 0 && gop != 1) return E_INVALIDARG;
    constexpr UINT width = 640, height = 360, bitrate = 2'000'000;
    return guarded([&] {
        rd_codec::encoder_context encoder(width, height, 30, gop ? 2 : 0, gop ? 1 : 3, gop ? 0 : 28);
        encoder.initialize(nullptr, false, bitrate,
            gop ? rd_codec::encoder_context::settings_probe::changed_gop : rd_codec::encoder_context::settings_probe::lost_quality);
        if (gop && (rd_codec::codec_read_uint(encoder.transform.Get(), CODECAPI_AVEncMPVGOPSize) != 90 || !(encoder.settings & 8)))
            check(MF_E_INVALIDMEDIATYPE, "default GOP fallback");
        if (rd_codec::codec_read_uint(encoder.transform.Get(), CODECAPI_AVEncCommonRateControlMode) !=
            eAVEncCommonRateControlMode_CBR)
            check(MF_E_INVALIDMEDIATYPE, "quality fallback mode");
        if (rd_codec::codec_read_uint(encoder.transform.Get(), CODECAPI_AVEncCommonMeanBitRate) != bitrate)
            check(MF_E_INVALIDMEDIATYPE, "quality fallback bitrate");
        std::vector<uint8_t> pixels(width * height * 4, 127);
        const uint8_t* output = nullptr;
        uint32_t bytes = 0;
        int key = 0;
        int64_t time = 0;
        check(rd_encoder_bgra(&encoder, pixels.data(), static_cast<uint32_t>(pixels.size()),
            0, 1, &output, &bytes, &key, &time), "quality fallback encode");
        if (!output || !bytes || !key)
            check(MF_E_INVALID_STREAM_DATA, "quality fallback keyframe");
    });
}

RD int32_t rd_codec_slice_probe(int hardware, uint32_t rows, const char** json) {
    constexpr UINT width = 1280, height = 720, fps = 30, frames = 45, warmup = 15, bitrate = 8'000'000;
    if (!json || (hardware != 0 && hardware != 1) || rows > (height + 15) / 16) return E_INVALIDARG;
    static thread_local std::string report;
    return guarded([&] {
        rd_codec::encoder_context encoder(width, height, fps, 1, 0, 0);
        encoder.diagnostic_slice_rows = rows;
        encoder.initialize(nullptr, hardware != 0, bitrate);
        const auto mode = rd_codec::codec_read_uint(encoder.transform.Get(), CODECAPI_AVEncSliceControlMode);
        const auto size = rd_codec::codec_read_uint(encoder.transform.Get(), CODECAPI_AVEncSliceControlSize);
        std::vector<uint8_t> pixels(width * height * 4);
        std::vector<double> times;
        unsigned min_slices = UINT_MAX, max_slices = 0;
        uint64_t encoded_bytes = 0;
        for (UINT frame = 0; frame < frames; ++frame) {
            for (UINT y = 0; y < height; ++y) {
                for (UINT x = 0; x < width; ++x) {
                    auto pixel = &pixels[(y * width + x) * 4];
                    pixel[0] = static_cast<uint8_t>(40 + ((y + frame * 7) / 8 + x / 24) % 24 * 7);
                    pixel[1] = static_cast<uint8_t>(80 + (x / 16) % 100);
                    pixel[2] = static_cast<uint8_t>(170 - (y / 12) % 100);
                    pixel[3] = 255;
                }
            }
            const uint8_t* output = nullptr;
            uint32_t bytes = 0;
            int key = 0;
            int64_t time = 0;
            const int64_t submitted_time = frame * 10'000'000LL / fps;
            const auto hr = rd_encoder_bgra(&encoder, pixels.data(), static_cast<uint32_t>(pixels.size()),
                submitted_time, frame == 0, &output, &bytes, &key, &time);
            check(hr, "slice probe encode");
            if (hr != S_OK || frame < warmup) continue;
            if (time != submitted_time) check(MF_E_INVALID_STREAM_DATA, "slice probe got reordered H264 output");
            unsigned slices = count_h264_slices(output, bytes);
            if (!slices) check(MF_E_INVALID_STREAM_DATA, "slice probe expected Annex B H264 video NALs");
            min_slices = std::min(min_slices, slices);
            max_slices = std::max(max_slices, slices);
            encoded_bytes += bytes;
            times.push_back(encoder.timing.total_ms);
        }
        if (times.size() != frames - warmup) check(MF_E_INVALID_STREAM_DATA, "slice probe missing measured encoder output");
        std::sort(times.begin(), times.end());
        std::ostringstream out;
        out << "{\"encoder\":" << json_escape(encoder.name) << ",\"requestedRows\":" << rows
            << ",\"modeStatus\":" << encoder.diagnostic_slice_mode_status << ",\"sizeStatus\":" << encoder.diagnostic_slice_size_status
            << ",\"modeReadback\":" << (mode != UINT32_MAX ? std::to_string(mode) : "null")
            << ",\"sizeReadback\":" << (size != UINT32_MAX ? std::to_string(size) : "null")
            << ",\"frames\":" << times.size() << ",\"minSlices\":" << min_slices << ",\"maxSlices\":" << max_slices
            << ",\"bytes\":" << encoded_bytes << ",\"p50Ms\":" << times[14] << ",\"p95Ms\":" << times[28] << '}';
        report = out.str();
        *json = report.c_str();
    });
}

RD int32_t rd_codec_capabilities(const char** json) {
    if (!json) return E_POINTER;
    static thread_local std::string report;
    return guarded([&] {
        runtime rt;
        gpu graphics;
        bool gpu_ok = SUCCEEDED(guarded([&] { graphics.create(); }));
        bool nv12_rtv = false, nv12_srv = false;
        if (gpu_ok) {
            D3D11_TEXTURE2D_DESC td{};
            td.Width = 64; td.Height = 64; td.MipLevels = td.ArraySize = 1;
            td.Format = DXGI_FORMAT_NV12; td.SampleDesc.Count = 1;
            td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            ComPtr<ID3D11Texture2D> t;
            if (SUCCEEDED(graphics.device->CreateTexture2D(&td, nullptr, &t))) {
                D3D11_RENDER_TARGET_VIEW_DESC ry{}, ruv{};
                ry.Format = DXGI_FORMAT_R8_UNORM; ry.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
                ruv.Format = DXGI_FORMAT_R8G8_UNORM; ruv.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
                ComPtr<ID3D11RenderTargetView> r0, r1;
                nv12_rtv = SUCCEEDED(graphics.device->CreateRenderTargetView(t.Get(), &ry, &r0)) &&
                           SUCCEEDED(graphics.device->CreateRenderTargetView(t.Get(), &ruv, &r1));
                D3D11_SHADER_RESOURCE_VIEW_DESC sy{}, suv{};
                sy.Format = DXGI_FORMAT_R8_UNORM; sy.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sy.Texture2D.MipLevels = 1;
                suv.Format = DXGI_FORMAT_R8G8_UNORM; suv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; suv.Texture2D.MipLevels = 1;
                ComPtr<ID3D11ShaderResourceView> s0, s1;
                nv12_srv = SUCCEEDED(graphics.device->CreateShaderResourceView(t.Get(), &sy, &s0)) &&
                           SUCCEEDED(graphics.device->CreateShaderResourceView(t.Get(), &suv, &s1));
            }
        }
        const auto h264_hw = gpu_ok ? probe_h264_hw_capabilities(graphics) : h264_hw_probe_result{};
        const bool h264_decoder_444_output = probe_h264_decoder_444_output();
        const auto hevc_hw = gpu_ok ? probe_hevc_hw_capabilities(graphics) : hevc_hw_probe_result{};

        std::ostringstream s;
        s << "{\"d3d11_available\":" << (gpu_ok ? "true" : "false")
          << ",\"nv12_planar_rtv\":" << (nv12_rtv ? "true" : "false")
          << ",\"nv12_planar_srv\":" << (nv12_srv ? "true" : "false")
          << ",\"h264_hw_encoder\":" << (h264_hw.found ? "true" : "false")
          << ",\"h264_hw_encoder_name\":" << json_escape(h264_hw.name)
          << ",\"h264_high_profile_420\":" << (h264_hw.high_420 ? "true" : "false")
          << ",\"h264_profile244_set_output_accepted\":" << (h264_hw.prof244_accepted ? "true" : "false")
          << ",\"h264_profile244_actual_sps_profile_idc\":" << h264_hw.actual_profile
          << ",\"h264_profile244_actual_sps_chroma_format_idc\":" << h264_hw.actual_chroma
          << ",\"h264_true_444_encode\":" << (h264_hw.true_444 ? "true" : "false")
          << ",\"h264_inbox_decoder_444_output\":" << (h264_decoder_444_output ? "true" : "false")
          << ",\"hevc_hw_encoder\":" << (hevc_hw.hw_encoder ? "true" : "false")
          << ",\"hevc_rext_444_input\":" << (hevc_hw.rext_444_input ? "true" : "false")
          << ",\"hevc_hw_decoder\":" << (hevc_hw.hw_decoder ? "true" : "false")
          << ",\"android_mediacodec_444_compatible\":false,\"mft_inventory\":{\"h264\":";
        write_mft_inventory(s, MFVideoFormat_H264);
        s << ",\"hevc\":";
        write_mft_inventory(s, MFVideoFormat_HEVC);
        s << ",\"av1\":";
        write_mft_inventory(s, MFVideoFormat_AV1);
        s << "}}";
        report = s.str();
        *json = report.c_str();
    });
}
