// Local synthetic benchmark only. Keep the production BGRA -> NV12 shader.
// Stage its output through system memory so both QSV variants use identical inputs.
#include "codec_internal.h"
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/opt.h>
}

namespace rd_codec {
namespace {
void require_av(int status, const char* operation) {
    if (status >= 0) return;
    char message[AV_ERROR_MAX_STRING_SIZE]{};
    av_strerror(status, message, sizeof(message));
    rd_error = std::string(operation) + ": " + message;
    throw failure{E_FAIL};
}
}

struct encoder_context::qsv_encoder {
    AVCodecContext* context = nullptr;
    AVFrame* frame = av_frame_alloc();
    AVPacket* packet = av_packet_alloc();
    ComPtr<ID3D11Texture2D> staging;
    int64_t index = 0;
    ~qsv_encoder() {
        av_packet_free(&packet);
        av_frame_free(&frame);
        avcodec_free_context(&context);
    }
};

bool encoder_context::start_qsv_lab(UINT bitrate) {
    wchar_t mode[16]{};
    auto count = GetEnvironmentVariableW(L"RD_VIDEO_LAB_QSV", mode, 16);
    if (!count) return false;
    if (count >= 16 || (wcscmp(mode, L"long") && wcscmp(mode, L"vertical")))
        check(E_INVALIDARG, "unknown QSV experiment");
    bool refresh = !wcscmp(mode, L"vertical");
    input_width = width;
    input_height = height;
    init_hlsl_color();
    if (!hlsl_color) check(E_NOTIMPL, "QSV comparison requires the NV12 shader");
    auto codec = avcodec_find_encoder_by_name("h264_qsv");
    if (!codec) check(E_NOTIMPL, "h264_qsv unavailable");
    qsv = std::make_shared<qsv_encoder>();
    auto c = qsv->context = avcodec_alloc_context3(codec);
    if (!c || !qsv->frame || !qsv->packet) check(E_OUTOFMEMORY, "QSV allocation");
    c->width = static_cast<int>(width);
    c->height = static_cast<int>(height);
    c->pix_fmt = AV_PIX_FMT_NV12;
    c->framerate = {static_cast<int>(fps), 1};
    c->time_base = {1, 90000};
    c->bit_rate = c->rc_max_rate = bitrate;
    c->rc_buffer_size = static_cast<int>(bitrate);
    c->max_b_frames = 0;
    c->gop_size = 65535;
    c->color_primaries = AVCOL_PRI_BT709;
    c->color_trc = AVCOL_TRC_BT709;
    c->colorspace = AVCOL_SPC_BT709;
    c->color_range = AVCOL_RANGE_MPEG;
    auto set = [c](const char* key, const char* value) {
        require_av(av_opt_set(c->priv_data, key, value, 0), key);
    };
    set("async_depth", "1");
    set("forced_idr", "1");
    set("look_ahead", "0");
    set("adaptive_i", "0");
    set("preset", "veryfast");
    if (refresh) {
        set("int_ref_type", "vertical");
        set("int_ref_cycle_size", "30");
        set("int_ref_cycle_dist", "180");
        set("recovery_point_sei", "1");
    }
    require_av(avcodec_open2(c, codec, nullptr), "open h264_qsv");
    auto f = qsv->frame;
    f->format = c->pix_fmt;
    f->width = c->width;
    f->height = c->height;
    require_av(av_frame_get_buffer(f, 32), "allocate QSV input");
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = width;
    desc.Height = height;
    desc.ArraySize = desc.MipLevels = desc.SampleDesc.Count = 1;
    desc.Format = DXGI_FORMAT_NV12;
    desc.Usage = D3D11_USAGE_STAGING;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    check(capture->graphics.device->CreateTexture2D(&desc, nullptr, &qsv->staging), "QSV NV12 staging");
    name = refresh ? "FFmpeg-h264_qsv-vertical" : "FFmpeg-h264_qsv-long";
    return true;
}

void encoder_context::encode_qsv_lab(IMFSample* sample, int64_t time, bool force,
    const uint8_t** data, UINT* bytes, int* key, int64_t* output_time) {
    ComPtr<IMFMediaBuffer> surface;
    ComPtr<IMFDXGIBuffer> dxgi;
    ComPtr<ID3D11Texture2D> texture;
    check(sample->GetBufferByIndex(0, &surface), "QSV sample");
    check(surface.As(&dxgi), "QSV DXGI buffer");
    check(dxgi->GetResource(IID_PPV_ARGS(&texture)), "QSV shader output");
    auto ctx = capture->graphics.commands.Get();
    auto f = qsv->frame;
    auto packet = qsv->packet;
    av_packet_unref(packet);
    require_av(av_frame_make_writable(f), "QSV writable frame");
    ctx->CopyResource(qsv->staging.Get(), texture.Get());
    D3D11_MAPPED_SUBRESOURCE map{};
    check(ctx->Map(qsv->staging.Get(), 0, D3D11_MAP_READ, 0, &map), "QSV readback");
    auto src = static_cast<const uint8_t*>(map.pData);
    for (int plane = 0; plane < 2; ++plane) {
        for (UINT row = 0; row < (height >> plane); ++row, src += map.RowPitch)
            memcpy(f->data[plane] + row * f->linesize[plane], src, width);
    }
    ctx->Unmap(qsv->staging.Get(), 0);
    f->pts = qsv->index++ * (90000 / fps);
    f->pict_type = force ? AV_PICTURE_TYPE_I : AV_PICTURE_TYPE_NONE;
    require_av(avcodec_send_frame(qsv->context, f), "QSV submit");
    require_av(avcodec_receive_packet(qsv->context, packet), "QSV synchronous output");
    if (packet->pts != f->pts || packet->size <= 0) check(E_FAIL, "QSV output time mismatch");
    // A recovery-point SEI is not an independently decodable bootstrap.
    bool idr = false, sps = false, pps = false;
    for (int i = 0; i + 3 < packet->size; ++i) {
        const auto p = packet->data + i;
        if (p[0] || p[1] || p[2] != 1) continue;
        switch (p[3] & 31) {
            case 5: idr = true; break;
            case 7: sps = true; break;
            case 8: pps = true; break;
        }
    }
    if ((force || idr) && !(idr && sps && pps)) check(E_FAIL, "QSV missing bootstrap");
    *data = packet->data;
    *bytes = static_cast<UINT>(packet->size);
    *key = idr;
    *output_time = time;
}
} // namespace rd_codec
