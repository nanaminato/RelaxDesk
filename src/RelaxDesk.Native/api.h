#pragma once
#include <stdint.h>
#ifdef RD_EXPORTS
#define RD extern "C" __declspec(dllexport)
#else
#define RD extern "C" __declspec(dllimport)
#endif
// ABI v5: operations return HRESULT (queries/destruction are explicitly typed).
// S_FALSE means timeout/no output/not presented. Rebuild managed/native outputs together.
// Contexts are thread-affine; destroy on their creating thread. No C++ exceptions cross the ABI.
struct rd_frame {
    uint32_t width, height;
    int64_t timestamp; // QPC, not wall time
    uint32_t accumulated, dirty_count, move_count, pointer_bytes;
    int32_t pointer_x, pointer_y;
    uint32_t pointer_visible, pointer_type, pointer_width, pointer_height, pointer_pitch;
    int32_t hotspot_x, hotspot_y;
};
struct rd_rect { int32_t left, top, right, bottom; };
struct rd_move { int32_t x, y; rd_rect destination; };
struct rd_decode_timing { double submit_ms, output_ms, conversion_ms, readback_ms, total_ms; uint64_t readback_bytes; };
struct rd_render_timing { double draw_ms, present_ms; uint64_t presents, skipped, resizes, cursor_upload_bytes, full_frame_readback_bytes, hidden, occluded, busy; };
struct rd_live_resources { int64_t captures, encoders, decoders, frames, renderers, windows, callbacks; };
struct rd_encode_timing {
    double upload_submit_ms, surface_setup_ms, color_submit_ms, input_wait_ms, submit_ms, output_wait_ms, pack_ms, total_ms, gpu_upload_ms, gpu_color_ms;
    uint64_t upload_bytes;
    uint32_t accepted_settings, gpu_timing_valid;
};
RD uint32_t rd_abi_version();
RD int32_t rd_codec_slice_probe(int hardware,uint32_t macroblock_rows,const char** json);
RD int32_t rd_codec_settings_fallback_probe(int gop);
RD int32_t rd_capture_diagnostics(const char** json);
RD int32_t rd_capture_self_test(const char** report);
RD int32_t rd_hdr_main10_probe(int encode, const uint8_t** bytes, uint32_t* size);
RD int32_t rd_hdr_shoulder_probe(const char** report);
RD int32_t rd_capture_color_status(void* context,const char** json);
RD int32_t rd_capture_retain_hdr(void* context, int enable);
RD int32_t rd_capture_create(void** context);
struct rd_display { wchar_t name[32]; int32_t x,y,width,height,rotation,dpi_x,dpi_y,primary,hdr; };
RD int32_t rd_display_list(rd_display* displays,uint32_t capacity,uint32_t* count,int32_t include_hdr);
RD int32_t rd_capture_create_display(const wchar_t* name,void** context);
// A zero hint restores the capture session's original update interval.
RD int32_t rd_capture_set_frame_rate(void* context,uint32_t frames_per_second);
RD int32_t rd_capture_next(void* context, uint32_t timeout_ms, rd_frame* frame);
RD int32_t rd_capture_blob(void* context, uint32_t kind, const void** data, uint32_t* bytes);
RD int32_t rd_capture_copy_pixels(void* context, uint64_t* pixels);
RD int32_t rd_capture_pixels(void* context, uint8_t* data, uint32_t bytes);
RD void rd_capture_destroy(void* context);
// Additive diagnostics. Stages: 0 initial property, 1 finalized media types, 2 live.
struct rd_buffer_status {
    uint32_t requested, readback;
    int32_t set_hr, read_hr;
    uint32_t read_valid;
};
RD int32_t rd_encoder_create_observed(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    int hardware, uint32_t gop, uint32_t rate, uint32_t qp, int codec, int prepare, uint32_t buffer_ms, void** encoder);
RD int32_t rd_encoder_buffer(void* encoder, int stage, rd_buffer_status* status);
RD int32_t rd_encoder_output_qp(void* encoder, int64_t timestamp, uint64_t* qp);
RD int32_t rd_encoder_set_bitrate(void* encoder, uint32_t bitrate);
RD int32_t rd_encoder_rate_control(void* encoder, uint32_t* mode, uint32_t* mean_bitrate,
    uint32_t* media_bitrate, int32_t* mode_status, int32_t* bitrate_status);
RD int32_t rd_encoder_prepare(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    uint32_t gop, uint32_t rate, uint32_t qp, int codec, void** pending);
RD int32_t rd_encoder_take(void* pending, void* capture, void** encoder);
RD void rd_encoder_cancel_prepare(void* pending);
RD int32_t rd_hevc_hdr_encoder_create(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    uint32_t gop_seconds, uint32_t rate_control, uint32_t quality_qp, void** encoder);
RD int32_t rd_hevc_encoder_create(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    uint32_t gop_seconds, uint32_t rate_control, uint32_t quality_qp, void** encoder);
RD int32_t rd_av1_encoder_create(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    uint32_t gop_seconds, uint32_t rate_control, uint32_t quality_qp, void** encoder);
RD int32_t rd_encoder_create(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate, int hardware, void** encoder);
RD int32_t rd_encoder_create_with_gop(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    int hardware, uint32_t gop_seconds, void** encoder);
RD int32_t rd_encoder_create_profile(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    int hardware, uint32_t gop_seconds, uint32_t rate_control, void** encoder);
RD int32_t rd_encoder_create_tuned(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    int hardware, uint32_t gop_seconds, uint32_t rate_control, uint32_t quality_qp, void** encoder);
RD int32_t rd_encoder_gop_frames(void* encoder, uint32_t* frames);
RD int32_t rd_encoder_quality_qp(void* encoder, uint32_t* qp);
RD int32_t rd_encoder_frame(void* encoder, int64_t time_100ns, int force_keyframe, const uint8_t** data, uint32_t* bytes, int* keyframe, int64_t* output_time);
RD int32_t rd_encoder_bgra(void* encoder, const uint8_t* data, uint32_t bytes, int64_t time_100ns, int force_keyframe, const uint8_t** output, uint32_t* length, int* keyframe, int64_t* output_time);
RD void rd_encoder_destroy(void* encoder);
RD const char* rd_encoder_name(void* encoder);
RD int32_t rd_encoder_timing(void* encoder, rd_encode_timing* timing);
RD int32_t rd_window_hdr(void* hwnd);
RD int32_t rd_hevc_hdr_decoder_create(uint32_t width, uint32_t height, void** decoder);
RD int32_t rd_hevc_decoder_create(uint32_t width, uint32_t height, void** decoder);
RD int32_t rd_av1_decoder_create(uint32_t width, uint32_t height, int hardware, void** decoder);
RD int32_t rd_decoder_create(uint32_t width, uint32_t height, int hardware, void** decoder);
RD int32_t rd_decoder_flush(void* decoder);
RD int32_t rd_decoder_frame(void* decoder, const uint8_t* data, uint32_t bytes, int64_t time_100ns, uint8_t* bgra, uint32_t capacity);
RD void rd_decoder_destroy(void* decoder);
RD int32_t rd_decoder_gpu_frame(void* decoder, const uint8_t* data, uint32_t bytes, int64_t time_100ns, void** frame);
RD int32_t rd_decoder_timing(void* decoder, rd_decode_timing* timing);
RD void rd_gpu_frame_destroy(void* frame);
RD int32_t rd_window_create(void* parent, void** child);
RD int32_t rd_window_destroy(void* child);
RD int32_t rd_renderer_create(void* frame, void* hwnd, void** renderer);
RD int32_t rd_renderer_draw(void* renderer, void* frame, const uint8_t* metadata, uint32_t bytes);
struct rd_viewport { int32_t source_x,source_y,source_width,source_height,destination_x,destination_y,destination_width,destination_height; };
RD int32_t rd_viewport_calculate(int32_t width,int32_t height,int32_t video_width,int32_t video_height,int32_t zoom,double pan_x,double pan_y,rd_viewport* layout);
RD int32_t rd_renderer_set_options(void* renderer,int32_t vertical_sync,int32_t scaling_filter);
RD int32_t rd_renderer_set_view(void* renderer,int32_t zoom,double pan_x,double pan_y);
// Zero for all four coordinates resets the crop to the entire decoded frame.
RD int32_t rd_renderer_set_source(void* renderer,int32_t x,int32_t y,int32_t width,int32_t height);
RD int32_t rd_renderer_present(void* renderer, rd_render_timing* timing);
RD int32_t rd_renderer_diagnostics(void* renderer, const char** json);
// Synthetic input test only. Non-null frame queues a small NV12 copy, null polls it.
RD int32_t rd_renderer_input_marker(void* renderer, void* frame, uint32_t* bits);
RD int32_t rd_renderer_hdr_ramp(void* renderer, float* nits, uint32_t count);
RD int32_t rd_renderer_probe_pixel(void* renderer, uint32_t x, uint32_t y, uint32_t* bgra);
RD void rd_renderer_destroy(void* renderer);
RD void rd_get_live_resources(rd_live_resources* resources);
RD const char* rd_last_error();
RD int32_t rd_clipboard_image_decode(const uint8_t* data,uint32_t bytes,uint32_t format,uint32_t width,uint32_t height,uint8_t* bgra,uint32_t capacity);
RD int32_t rd_clipboard_image_encode(const uint8_t* bgra,uint32_t bytes,uint32_t width,uint32_t height,uint8_t* png,uint32_t capacity,uint32_t* written);
RD int32_t rd_codec_capabilities(const char** json);
RD int32_t rd_renderer_read_frame(void* renderer, uint8_t* bgra, uint32_t capacity);
RD int32_t rd_color_convert_nv12_roundtrip(const uint8_t* src_bgra, uint32_t width, uint32_t height, int hardware, int optimized, uint8_t* nv12_out, uint32_t nv12_capacity, uint8_t* recon_bgra_out, uint32_t bgra_capacity);
