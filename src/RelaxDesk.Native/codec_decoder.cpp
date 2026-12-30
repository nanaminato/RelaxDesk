#include "codec_internal.h"
#include <algorithm>
#include <wmcodecdsp.h>
#include "codec_vs.h"
#include "codec_decode_bgra.h"
#include "codec_decode_bgra_arr.h"

namespace {

struct decoder_context {
    resource_counter tracked{2};
    rd_decode_timing timing{};
    runtime lifetime;
    UINT width, height, coded_width = 0, coded_height = 0;
    LONG stride = 0;
    bool hevc, av1, hdr, hardware, hlsl_decode = false, hlsl_checked = false;
    ComPtr<IMFTransform> transform;
    gpu graphics;
    ComPtr<IMFDXGIDeviceManager> manager;
    ComPtr<ID3D11VideoDevice> video;
    ComPtr<ID3D11VideoContext> video_commands;
    ComPtr<ID3D11VideoProcessorEnumerator> enumerator;
    ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11Texture2D> converted, staging, nv12_copy;
    ComPtr<ID3D11RenderTargetView> converted_rtv;
    ComPtr<ID3D11VideoProcessorOutputView> converted_vpov;
    ComPtr<ID3D11ShaderResourceView> nv12_copy_y, nv12_copy_uv;
    struct nv12_srv_pair { ComPtr<ID3D11ShaderResourceView> y, uv; };
    ID3D11Texture2D* cached_nv12_tex = nullptr;
    std::vector<nv12_srv_pair> cached_nv12_srvs;
    ID3D11Texture2D* cached_vpiv_tex = nullptr;
    std::vector<ComPtr<ID3D11VideoProcessorInputView>> cached_vpivs;
    ComPtr<ID3D11VertexShader> decode_vs;
    ComPtr<ID3D11PixelShader> decode_ps, decode_ps_arr;
    ComPtr<ID3D11Buffer> decode_cb;
    ComPtr<ID3D11RasterizerState> decode_rs;
    ComPtr<IMFSample> reusable_input_sample, reusable_output_sample;
    ComPtr<IMFMediaBuffer> reusable_input_buffer;
    DWORD reusable_input_capacity = 0;
    std::vector<uint16_t> luma_sums;
    UINT copy_w = 0, copy_h = 0;
    bool discontinuity = false;

    decoder_context(UINT w, UINT h, bool gpu_decode, int codec_kind = 0)
        : width(w), height(h), hevc(codec_kind == 1 || codec_kind == 3), av1(codec_kind == 2), hdr(codec_kind == 3), hardware(gpu_decode) {
        if (hevc || av1) {
            MFT_REGISTER_TYPE_INFO input{MFMediaType_Video, av1 ? MFVideoFormat_AV1 : MFVideoFormat_HEVC};
            IMFActivate** activations = nullptr;
            UINT count = 0;
            check(MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER,
                &input, nullptr, &activations, &count), av1 ? "enumerate AV1 decoder" : "enumerate HEVC decoder");
            struct activation_list {
                IMFActivate** p;
                UINT n;
                ~activation_list() { for (UINT i = 0; i < n; ++i) p[i]->Release(); CoTaskMemFree(p); }
            } list{activations, count};
            for (UINT i = 0; i < count && !transform; ++i)
                activations[i]->ActivateObject(IID_PPV_ARGS(&transform));
            if (!transform) check(MF_E_TOPO_CODEC_NOT_FOUND, av1 ? "AV1 decoder unavailable" : "HEVC decoder unavailable");
        } else {
            check(CoCreateInstance(CLSID_CMSH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&transform)), "H264 decoder");
        }
        if (hardware) {
            graphics.create();
            ComPtr<IMFAttributes> attributes;
            check(transform->GetAttributes(&attributes), "decoder attributes");
            UINT32 aware = 0;
            check(attributes->GetUINT32(MF_SA_D3D11_AWARE, &aware), "decoder D3D11 aware");
            if (!aware) check(MF_E_UNSUPPORTED_D3D_TYPE, "decoder lacks D3D11 support");
            if (hevc || av1) attributes->SetUINT32(MF_LOW_LATENCY, TRUE);
            UINT token = 0;
            check(MFCreateDXGIDeviceManager(&token, &manager), "decoder device manager");
            check(manager->ResetDevice(graphics.device.Get(), token), "decoder ResetDevice");
            check(transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(manager.Get())), "decoder D3D manager");
            ComPtr<IMFAttributes> out_attr;
            if (SUCCEEDED(transform->GetOutputStreamAttributes(0, &out_attr)) && out_attr) {
                UINT32 binds = 0;
                out_attr->GetUINT32(MF_SA_D3D11_BINDFLAGS, &binds);
                out_attr->SetUINT32(MF_SA_D3D11_BINDFLAGS, binds | D3D11_BIND_SHADER_RESOURCE);
            }
        }
        // Inbox H264 decoder uses VT_UI4, unlike the encoder's VT_BOOL (documented exception).
        rd_codec::codec_property(transform.Get(), CODECAPI_AVLowLatencyMode, 1, hevc || av1);
        if (hevc) {
            ComPtr<ID3D11VideoDevice> device;
            check(graphics.device.As(&device), "HEVC video device");
            // D3D11_DECODER_PROFILE_HEVC_VLD_MAIN is declared in d3d11.h.
            constexpr GUID main_profile{0x5b11d51b, 0x2f4c, 0x4452, {0xbc, 0xc3, 0x09, 0xf2, 0xa1, 0x16, 0x0c, 0xc0}};
            // D3D11_DECODER_PROFILE_HEVC_VLD_MAIN10 (not exported by all SDK GUID libraries).
            constexpr GUID main10{0x107af0e0, 0xef1a, 0x4d19, {0xab,0xa8,0x67,0xa1,0x63,0x07,0x3d,0x13}};
            D3D11_VIDEO_DECODER_DESC desc{hdr ? main10 : main_profile,
                w, h, hdr ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12};
            UINT configs = 0;
            check(device->GetVideoDecoderConfigCount(&desc, &configs), "HEVC DXVA configuration");
            if (!configs) check(MF_E_UNSUPPORTED_D3D_TYPE, "HEVC DXVA unavailable at this size");
        } else if (av1 && hardware) {
            ComPtr<ID3D11VideoDevice> device;
            check(graphics.device.As(&device), "AV1 video device");
            // D3D11_DECODER_PROFILE_AV1_VLD_PROFILE0
            constexpr GUID av1_profile0{0xb8be4ccb, 0xcf53, 0x46ba, {0x8d, 0x59, 0xd6, 0xb8, 0xa6, 0xda, 0x5d, 0x2a}};
            D3D11_VIDEO_DECODER_DESC desc{av1_profile0, w, h, DXGI_FORMAT_NV12};
            UINT configs = 0;
            check(device->GetVideoDecoderConfigCount(&desc, &configs), "AV1 DXVA configuration");
            if (!configs) check(MF_E_UNSUPPORTED_D3D_TYPE, "AV1 DXVA unavailable at this size");
        }
        auto input = video_type(av1 ? MFVideoFormat_AV1 : (hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264), w, h, 30);
        if (hevc) check(input->SetUINT32(MF_MT_MPEG2_PROFILE, hdr ? eAVEncH265VProfile_Main_420_10 : eAVEncH265VProfile_Main_420_8), "HEVC decoder profile");
        check(transform->SetInputType(0, input.Get(), 0), "decoder input type");
        select_output();
        rd_codec::start_transform(transform.Get());
    }

    ~decoder_context() {
        cached_nv12_srvs.clear();
        cached_nv12_tex = nullptr;
        cached_vpivs.clear();
        cached_vpiv_tex = nullptr;
        converted_vpov.Reset();
        rd_codec::shutdown_transform(transform.Get());
    }

    void init_hlsl_decode() {
        if (hlsl_checked) return;
        hlsl_checked = true;
        hlsl_decode = false;
        auto* dev = graphics.device.Get();
        if (!converted) {
            D3D11_TEXTURE2D_DESC desc{};
            desc.Width = width; desc.Height = height; desc.MipLevels = desc.ArraySize = 1;
            desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM; desc.SampleDesc.Count = 1;
            desc.BindFlags = D3D11_BIND_RENDER_TARGET;
            check(dev->CreateTexture2D(&desc, nullptr, &converted), "decoder BGRA texture");
            desc.BindFlags = 0; desc.Usage = D3D11_USAGE_STAGING; desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            check(dev->CreateTexture2D(&desc, nullptr, &staging), "WPF readback staging");
        }
        if (!converted_rtv && FAILED(dev->CreateRenderTargetView(converted.Get(), nullptr, &converted_rtv))) return;
        if (!decode_vs) {
            if (FAILED(dev->CreateVertexShader(codec_vs_bytecode, sizeof(codec_vs_bytecode), nullptr, &decode_vs))) return;
            if (FAILED(dev->CreatePixelShader(codec_decode_bgra_bytecode, sizeof(codec_decode_bgra_bytecode), nullptr, &decode_ps))) return;
            if (FAILED(dev->CreatePixelShader(codec_decode_bgra_arr_bytecode, sizeof(codec_decode_bgra_arr_bytecode), nullptr, &decode_ps_arr))) return;
            int cb_data[4] = {static_cast<int>(width), static_cast<int>(height), 0, 0};
            D3D11_BUFFER_DESC bd{};
            bd.ByteWidth = 16; bd.Usage = D3D11_USAGE_IMMUTABLE; bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
            D3D11_SUBRESOURCE_DATA init{cb_data, 0, 0};
            if (FAILED(dev->CreateBuffer(&bd, &init, &decode_cb))) return;
            D3D11_RASTERIZER_DESC rs{};
            rs.FillMode = D3D11_FILL_SOLID; rs.CullMode = D3D11_CULL_NONE; rs.DepthClipEnable = TRUE;
            if (FAILED(dev->CreateRasterizerState(&rs, &decode_rs))) return;
        }
        hlsl_decode = true;
    }

    bool ensure_nv12_copy(const D3D11_TEXTURE2D_DESC& source) {
        if (!nv12_copy || copy_w != source.Width || copy_h != source.Height) {
            auto* dev = graphics.device.Get();
            nv12_copy_y.Reset(); nv12_copy_uv.Reset(); nv12_copy.Reset();
            D3D11_TEXTURE2D_DESC nd{};
            nd.Width = source.Width; nd.Height = source.Height; nd.MipLevels = nd.ArraySize = 1;
            nd.Format = DXGI_FORMAT_NV12; nd.SampleDesc.Count = 1; nd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            if (FAILED(dev->CreateTexture2D(&nd, nullptr, &nv12_copy))) return false;
            D3D11_SHADER_RESOURCE_VIEW_DESC sy{}, suv{};
            sy.Format = DXGI_FORMAT_R8_UNORM; sy.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sy.Texture2D.MipLevels = 1;
            suv.Format = DXGI_FORMAT_R8G8_UNORM; suv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; suv.Texture2D.MipLevels = 1;
            if (FAILED(dev->CreateShaderResourceView(nv12_copy.Get(), &sy, &nv12_copy_y)) ||
                FAILED(dev->CreateShaderResourceView(nv12_copy.Get(), &suv, &nv12_copy_uv))) {
                nv12_copy_y.Reset(); nv12_copy_uv.Reset(); nv12_copy.Reset();
                return false;
            }
            copy_w = source.Width;
            copy_h = source.Height;
        }
        return true;
    }

    void gpu_pixels(IMFMediaBuffer* buffer, uint8_t* bgra) {
        auto conversion_start = ticks();
        ComPtr<IMFDXGIBuffer> surface;
        check(buffer->QueryInterface(IID_PPV_ARGS(&surface)), "GPU decode must return DXGI texture");
        ComPtr<ID3D11Texture2D> texture;
        check(surface->GetResource(IID_PPV_ARGS(&texture)), "decoder texture");
        UINT subresource = 0;
        check(surface->GetSubresourceIndex(&subresource), "decoder subresource");
        D3D11_TEXTURE2D_DESC source{};
        texture->GetDesc(&source);
        init_hlsl_decode();
        ID3D11ShaderResourceView* y_srv_ptr = nullptr;
        ID3D11ShaderResourceView* uv_srv_ptr = nullptr;
        bool use_array = false;
        if (hlsl_decode) {
            auto* dev = graphics.device.Get();
            auto* ctx = graphics.commands.Get();
            if ((source.BindFlags & D3D11_BIND_SHADER_RESOURCE) && subresource < source.ArraySize) {
                if (cached_nv12_tex != texture.Get() || cached_nv12_srvs.size() != source.ArraySize) {
                    cached_nv12_srvs.clear();
                    cached_nv12_srvs.resize(source.ArraySize);
                    cached_nv12_tex = texture.Get();
                }
                auto& cached = cached_nv12_srvs[subresource];
                if (!cached.y || !cached.uv) {
                    D3D11_SHADER_RESOURCE_VIEW_DESC sy{}, suv{};
                    sy.Format = DXGI_FORMAT_R8_UNORM; suv.Format = DXGI_FORMAT_R8G8_UNORM;
                    if (source.ArraySize > 1) {
                        sy.ViewDimension = suv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
                        sy.Texture2DArray.MipLevels = suv.Texture2DArray.MipLevels = 1;
                        sy.Texture2DArray.FirstArraySlice = suv.Texture2DArray.FirstArraySlice = subresource;
                        sy.Texture2DArray.ArraySize = suv.Texture2DArray.ArraySize = 1;
                    } else {
                        sy.ViewDimension = suv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
                        sy.Texture2D.MipLevels = suv.Texture2D.MipLevels = 1;
                    }
                    if (FAILED(dev->CreateShaderResourceView(texture.Get(), &sy, &cached.y)) ||
                        FAILED(dev->CreateShaderResourceView(texture.Get(), &suv, &cached.uv))) {
                        cached.y.Reset();
                        cached.uv.Reset();
                    }
                }
                y_srv_ptr = cached.y.Get();
                uv_srv_ptr = cached.uv.Get();
                use_array = source.ArraySize > 1;
            }
            if ((!y_srv_ptr || !uv_srv_ptr) && ensure_nv12_copy(source)) {
                ctx->CopySubresourceRegion(nv12_copy.Get(), 0, 0, 0, 0, texture.Get(), subresource, nullptr);
                y_srv_ptr = nv12_copy_y.Get();
                uv_srv_ptr = nv12_copy_uv.Get();
                use_array = false;
            }
        }
        if (y_srv_ptr && uv_srv_ptr) {
            auto* ctx = graphics.commands.Get();
            ctx->OMSetBlendState(nullptr, nullptr, 0xffffffff);
            ctx->IASetInputLayout(nullptr);
            ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->VSSetShader(decode_vs.Get(), nullptr, 0);
            ctx->PSSetShader(use_array ? decode_ps_arr.Get() : decode_ps.Get(), nullptr, 0);
            ctx->RSSetState(decode_rs.Get());
            ID3D11Buffer* cb = decode_cb.Get();
            ctx->PSSetConstantBuffers(0, 1, &cb);
            ID3D11RenderTargetView* rtv = converted_rtv.Get();
            ctx->OMSetRenderTargets(1, &rtv, nullptr);
            ID3D11ShaderResourceView* srvs[2] = {y_srv_ptr, uv_srv_ptr};
            ctx->PSSetShaderResources(0, 2, srvs);
            D3D11_VIEWPORT vp{0.0f, 0.0f, static_cast<float>(width), static_cast<float>(height), 0.0f, 1.0f};
            ctx->RSSetViewports(1, &vp);
            ctx->Draw(3, 0);
            ID3D11ShaderResourceView* empty[2] = {nullptr, nullptr};
            ctx->PSSetShaderResources(0, 2, empty);
            ctx->OMSetRenderTargets(0, nullptr, nullptr);
        } else {
            if (!processor) {
                check(graphics.device.As(&video), "decoder video device");
                check(graphics.commands.As(&video_commands), "decoder video commands");
                D3D11_VIDEO_PROCESSOR_CONTENT_DESC content{};
                content.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
                content.InputWidth = source.Width; content.InputHeight = source.Height;
                content.OutputWidth = width; content.OutputHeight = height;
                content.InputFrameRate = content.OutputFrameRate = {30, 1};
                content.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
                check(video->CreateVideoProcessorEnumerator(&content, &enumerator), "decoder processor enumerator");
                check(video->CreateVideoProcessor(enumerator.Get(), 0, &processor), "decoder NV12 -> BGRA processor");
                D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC out{};
                out.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
                check(video->CreateVideoProcessorOutputView(converted.Get(), enumerator.Get(), &out, &converted_vpov), "decoder processor output");
                RECT area{0, 0, static_cast<LONG>(width), static_cast<LONG>(height)};
                video_commands->VideoProcessorSetStreamSourceRect(processor.Get(), 0, TRUE, &area);
                video_commands->VideoProcessorSetStreamDestRect(processor.Get(), 0, TRUE, &area);
                video_commands->VideoProcessorSetOutputTargetRect(processor.Get(), TRUE, &area);
                D3D11_VIDEO_PROCESSOR_COLOR_SPACE yuv{}, rgb{};
                yuv.YCbCr_Matrix = 1; yuv.Nominal_Range = 1;
                rgb.YCbCr_Matrix = 1; rgb.Nominal_Range = 2;
                video_commands->VideoProcessorSetStreamColorSpace(processor.Get(), 0, &yuv);
                video_commands->VideoProcessorSetOutputColorSpace(processor.Get(), &rgb);
            }
            ComPtr<ID3D11VideoProcessorInputView> transient_input;
            ID3D11VideoProcessorInputView* input_ptr = nullptr;
            if (subresource < source.ArraySize) {
                if (cached_vpiv_tex != texture.Get() || cached_vpivs.size() != source.ArraySize) {
                    cached_vpivs.clear();
                    cached_vpivs.resize(source.ArraySize);
                    cached_vpiv_tex = texture.Get();
                }
                if (!cached_vpivs[subresource]) {
                    D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC in{};
                    in.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
                    in.Texture2D.ArraySlice = subresource;
                    check(video->CreateVideoProcessorInputView(texture.Get(), enumerator.Get(), &in, &cached_vpivs[subresource]), "decoder processor input");
                }
                input_ptr = cached_vpivs[subresource].Get();
            } else {
                D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC in{};
                in.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
                in.Texture2D.ArraySlice = subresource;
                check(video->CreateVideoProcessorInputView(texture.Get(), enumerator.Get(), &in, &transient_input), "decoder processor input");
                input_ptr = transient_input.Get();
            }
            D3D11_VIDEO_PROCESSOR_STREAM stream{};
            stream.Enable = TRUE;
            stream.pInputSurface = input_ptr;
            check(video_commands->VideoProcessorBlt(processor.Get(), converted_vpov.Get(), 0, 1, &stream), "GPU NV12 -> BGRA");
        }
        timing.conversion_ms = elapsed_ms(conversion_start);
        auto readback_start = ticks();
        graphics.commands->CopyResource(staging.Get(), converted.Get());
        D3D11_MAPPED_SUBRESOURCE mapped{};
        check(graphics.commands->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped), "WPF readback Map");
        for (UINT y = 0; y < height; ++y)
            memcpy(bgra + static_cast<size_t>(y) * width * 4, static_cast<uint8_t*>(mapped.pData) + y * mapped.RowPitch, width * 4);
        graphics.commands->Unmap(staging.Get(), 0);
        timing.readback_ms = elapsed_ms(readback_start);
        timing.readback_bytes = static_cast<uint64_t>(width) * height * 4;
    }

    void select_output() {
        for (DWORD i = 0;; ++i) {
            ComPtr<IMFMediaType> type;
            check(transform->GetOutputAvailableType(0, i, &type), "decoder output enumeration");
            GUID subtype;
            check(type->GetGUID(MF_MT_SUBTYPE, &subtype), "decoder subtype");
            if (subtype != (hdr ? MFVideoFormat_P010 : MFVideoFormat_NV12)) continue;
            UINT w = 0, h = 0;
            check(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &w, &h), "decoder dimensions");
            // H264 macroblock padding (e.g. 1080 displayed in a 1088-line NV12 surface) is not a resolution change.
            if (w < width || h < height || w - width > 31 || h - height > 31)
                check(MF_E_INVALIDMEDIATYPE, "decoder resolution mismatch");
            MFVideoArea aperture{};
            UINT size = 0;
            HRESULT area = type->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, reinterpret_cast<UINT8*>(&aperture), sizeof(aperture), &size);
            if (SUCCEEDED(area) && (aperture.OffsetX.value || aperture.OffsetY.value ||
                aperture.Area.cx != static_cast<LONG>(width) || aperture.Area.cy != static_cast<LONG>(height)))
                check(MF_E_INVALIDMEDIATYPE, "unsupported decoder display aperture");
            coded_width = w;
            coded_height = h;
            UINT32 pitch = w;
            type->GetUINT32(MF_MT_DEFAULT_STRIDE, &pitch);
            stride = static_cast<LONG>(pitch);
            check(transform->SetOutputType(0, type.Get(), 0), "decoder output NV12");
            return;
        }
    }

    void flush() {
        lifetime.verify();
        check(transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0), "flush H264 decoder");
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "restart H264 decoder stream");
        discontinuity = true;
    }

    ComPtr<IMFSample> decode_sample(const uint8_t* data, UINT bytes, int64_t time, bool reuse_output = false) {
        lifetime.verify();
        timing = {};
        auto submit_start = ticks();
        ComPtr<IMFSample> input;
        ComPtr<IMFMediaBuffer> buffer;
        if (reusable_input_sample && reusable_input_buffer && reusable_input_capacity >= bytes) {
            reusable_input_sample.Get()->AddRef();
            if (reusable_input_sample.Get()->Release() == 1) {
                input = reusable_input_sample;
                buffer = reusable_input_buffer;
            }
        }
        if (!input) {
            const DWORD alloc_size = std::max<DWORD>(bytes, reusable_input_capacity);
            input = rd_codec::sample_buffer(alloc_size);
            check(input->GetBufferByIndex(0, &buffer), "input buffer");
            reusable_input_sample = input;
            reusable_input_buffer = buffer;
            reusable_input_capacity = alloc_size;
        }
        BYTE* p;
        check(buffer->Lock(&p, nullptr, nullptr), "input Lock");
        memcpy(p, data, bytes);
        buffer->Unlock();
        check(buffer->SetCurrentLength(bytes), "input length");
        check(input->SetSampleTime(time), "decode time");
        check(input->SetSampleDuration(333333), "decode duration");
        if (discontinuity) check(input->SetUINT32(MFSampleExtension_Discontinuity, TRUE), "decoder sample discontinuity");
        else input->DeleteItem(MFSampleExtension_Discontinuity);
        check(transform->ProcessInput(0, input.Get(), 0), "decoder ProcessInput");
        discontinuity = false;
        timing.submit_ms = elapsed_ms(submit_start);
        auto output_start = ticks();
        ComPtr<IMFSample> output;
        for (int attempt = 0; attempt < 2; ++attempt) {
            try {
                // WRL overloads operator& for COM out parameters. Pass the cache object itself.
                auto* cache = reuse_output ? std::addressof(reusable_output_sample) : nullptr;
                output = rd_codec::transform_output(transform.Get(), cache);
                break;
            } catch (failure e) {
                if (e.hr == MF_E_TRANSFORM_STREAM_CHANGE) { select_output(); continue; }
                if (e.hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return nullptr;
                throw;
            }
        }
        if (hevc && output) {
            LONGLONG decoded_time = 0;
            check(output->GetSampleTime(&decoded_time), "HEVC decoded timestamp");
            if (decoded_time != time) check(MF_E_INVALID_STREAM_DATA, "HEVC decoder reordered the frame");
        }
        timing.output_ms = elapsed_ms(output_start);
        return output;
    }

    HRESULT decode(const uint8_t* data, UINT bytes, int64_t time, uint8_t* bgra, UINT capacity) {
        if (hdr) check(MF_E_INVALIDMEDIATYPE, "HDR requires GPU presentation");
        if (capacity != static_cast<uint64_t>(width) * height * 4) check(E_INVALIDARG, "decoder capacity");
        auto total_start = ticks();
        auto output = decode_sample(data, bytes, time, true);
        if (!output) return S_FALSE;
        BYTE* p = nullptr;
        ComPtr<IMFMediaBuffer> pixels;
        if (hardware) {
            check(output->GetBufferByIndex(0, &pixels), "GPU decoder buffer");
            gpu_pixels(pixels.Get(), bgra);
            timing.total_ms = elapsed_ms(total_start);
            return S_OK;
        }
        check(output->ConvertToContiguousBuffer(&pixels), "decoder contiguous buffer");
        const auto convert = [&](LONG pitch) {
            const auto conversion_start = ticks();
            rd_codec::nv12_bgra(p, pitch, bgra, width, height, coded_height, luma_sums);
            timing.conversion_ms = elapsed_ms(conversion_start);
        };
        ComPtr<IMF2DBuffer> plane;
        if (SUCCEEDED(pixels.As(&plane))) {
            LONG pitch;
            check(plane->Lock2D(&p, &pitch), "Lock2D");
            try { convert(pitch); } catch (...) { plane->Unlock2D(); throw; }
            plane->Unlock2D();
        } else {
            DWORD length = 0;
            check(pixels->Lock(&p, nullptr, &length), "decoder Lock");
            try {
                if (stride < 0 || length < static_cast<uint64_t>(stride) * coded_height * 3 / 2)
                    check(E_FAIL, "short NV12 output");
                convert(stride);
            } catch (...) { pixels->Unlock(); throw; }
            pixels->Unlock();
        }
        timing.total_ms = elapsed_ms(total_start);
        return S_OK;
    }

    HRESULT decode_gpu(const uint8_t* data, UINT bytes, int64_t time, void** frame) {
        if (!hardware) check(MF_E_UNSUPPORTED_D3D_TYPE, "GPU surface decode requires D3D11 decoder");
        auto total_start = ticks();
        auto sample = decode_sample(data, bytes, time);
        if (!sample) return S_FALSE;
        auto result = std::make_unique<gpu_frame>();
        result->sample = sample;
        result->width = width;
        result->height = height;
        ComPtr<IMFMediaBuffer> buffer;
        check(sample->GetBufferByIndex(0, &buffer), "GPU sample buffer");
        ComPtr<IMFDXGIBuffer> surface;
        check(buffer.As(&surface), "GPU output must be DXGI surface");
        check(surface->GetResource(IID_PPV_ARGS(&result->texture)), "GPU frame texture");
        D3D11_TEXTURE2D_DESC desc{};
        result->texture->GetDesc(&desc);
        if (desc.Format != (hdr ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12))
            check(MF_E_INVALIDMEDIATYPE, "unexpected decoded surface format");
        check(surface->GetSubresourceIndex(&result->subresource), "GPU frame subresource");
        timing.total_ms = elapsed_ms(total_start);
        *frame = result.release();
        return S_OK;
    }
};

} // namespace

RD int32_t rd_decoder_create(uint32_t w, uint32_t h, int hardware, void** decoder) {
    if (!decoder || !w || !h || (w & 1) || (h & 1) || static_cast<uint64_t>(w) * h > 33177600) return E_INVALIDARG;
    *decoder = nullptr;
    return guarded([&] { *decoder = new decoder_context(w, h, hardware != 0); });
}

RD int32_t rd_hevc_hdr_decoder_create(uint32_t w, uint32_t h, void** decoder) {
    if (!decoder || w < 48 || h < 48 || (w & 1) || (h & 1) || w > 4096 || h > 2304) return E_INVALIDARG;
    *decoder = nullptr;
    return guarded([&] { *decoder = new decoder_context(w, h, true, 3); });
}

RD int32_t rd_hevc_decoder_create(uint32_t w, uint32_t h, void** decoder) {
    if (!decoder || w < 48 || h < 48 || (w & 1) || (h & 1) || w > 4096 || h > 2304) return E_INVALIDARG;
    *decoder = nullptr;
    return guarded([&] { *decoder = new decoder_context(w, h, true, 1); });
}

RD int32_t rd_av1_decoder_create(uint32_t w, uint32_t h, int hardware, void** decoder) {
    if (!decoder || w < 48 || h < 48 || (w & 1) || (h & 1) || w > 4096 || h > 2304) return E_INVALIDARG;
    *decoder = nullptr;
    return guarded([&] { *decoder = new decoder_context(w, h, hardware != 0, 2); });
}

RD int32_t rd_decoder_flush(void* decoder) {
    if (!decoder) return E_INVALIDARG;
    return guarded([&] { static_cast<decoder_context*>(decoder)->flush(); });
}

RD int32_t rd_decoder_frame(void* decoder, const uint8_t* data, uint32_t bytes, int64_t time, uint8_t* bgra, uint32_t capacity) {
    if (!decoder || !data || !bgra || !bytes || bytes > 32 * 1024 * 1024) return E_INVALIDARG;
    HRESULT result = S_OK;
    HRESULT hr = guarded([&] { result = static_cast<decoder_context*>(decoder)->decode(data, bytes, time, bgra, capacity); });
    return FAILED(hr) ? hr : result;
}

RD void rd_decoder_destroy(void* decoder) { delete static_cast<decoder_context*>(decoder); }

RD int32_t rd_decoder_gpu_frame(void* decoder, const uint8_t* data, uint32_t bytes, int64_t time, void** frame) {
    if (!decoder || !data || !frame || !bytes || bytes > 32 * 1024 * 1024) return E_INVALIDARG;
    *frame = nullptr;
    HRESULT result = S_OK;
    HRESULT hr = guarded([&] { result = static_cast<decoder_context*>(decoder)->decode_gpu(data, bytes, time, frame); });
    return FAILED(hr) ? hr : result;
}

RD int32_t rd_decoder_timing(void* decoder, rd_decode_timing* timing) {
    if (!decoder || !timing) return E_INVALIDARG;
    return guarded([&] {
        auto& d = *static_cast<decoder_context*>(decoder);
        d.lifetime.verify();
        *timing = d.timing;
    });
}

RD void rd_gpu_frame_destroy(void* frame) { delete static_cast<gpu_frame*>(frame); }
