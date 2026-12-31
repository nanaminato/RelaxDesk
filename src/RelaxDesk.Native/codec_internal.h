#pragma once
#include "internal.h"
#include "mft_events.h"
#include <array>
#include <codecapi.h>
#include <wrl/implements.h>

namespace rd_codec {

ComPtr<IMFSample> sample_buffer(DWORD capacity);
ComPtr<IMFSample> transform_output(IMFTransform* transform, ComPtr<IMFSample>* reusable_output = nullptr);
HRESULT codec_property(IMFTransform* transform, const GUID& property, ULONG value, bool boolean = false);
UINT32 codec_read_uint(IMFTransform* transform, const GUID& property, HRESULT* read_hr = nullptr, bool* valid = nullptr);
HRESULT codec_set_qp(IMFTransform* transform, UINT32 qp);
UINT32 codec_read_qp(IMFTransform* transform);
void start_transform(IMFTransform* transform);
void shutdown_transform(IMFTransform* transform);

void bgra_nv12_legacy(const uint8_t* src, uint8_t* dst, UINT w, UINT h);
void nv12_bgra_legacy(const uint8_t* src, LONG stride, uint8_t* dst, UINT w, UINT h, UINT coded_height);
void bgra_nv12(const uint8_t* src, uint8_t* dst, UINT w, UINT h, std::vector<float>& scratch);
void nv12_bgra(const uint8_t* src, LONG stride, uint8_t* dst, UINT w, UINT h, UINT coded_height, std::vector<uint16_t>& luma_sums);

// The MFT may retain input after ProcessInput and even after it produces
// output. Each slot is released by its tracked sample, not by frame count.
struct nv12_recycle : Microsoft::WRL::RuntimeClass<
    Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>, IMFAsyncCallback> {
    std::atomic<bool> busy{false};
    STDMETHODIMP GetParameters(DWORD*, DWORD*) override { return E_NOTIMPL; }
    STDMETHODIMP Invoke(IMFAsyncResult*) override {
        busy.store(false);
        return S_OK;
    }
};

struct nv12_input {
    bool external = false;
    ComPtr<nv12_recycle> recycle;
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11RenderTargetView> y, uv;
    ComPtr<ID3D11VideoProcessorOutputView> output;
};

struct encoder_context {
    enum class settings_probe { none, lost_quality, changed_gop };

    resource_counter tracked{1};
    runtime lifetime;
    capture_context* capture = nullptr;
    std::unique_ptr<capture_context> synthetic;
#ifdef RELAXDESK_QSV_LAB
    struct qsv_encoder;
    std::shared_ptr<qsv_encoder> qsv;
    bool start_qsv_lab(UINT bitrate);
    void encode_qsv_lab(IMFSample* sample, int64_t time, bool force, const uint8_t** data, UINT* bytes, int* key, int64_t* output_time);
#endif
    UINT width, height, fps, gop_seconds, rate_control, quality_qp;
    bool hdr = false;
    bool hevc = false, av1 = false, hevc_started = false, hardware = false, input_ready = false;
    bool hlsl_color = false, peak_vbr = false, quality_mode = false;
    ComPtr<IMFActivate> activation;
    ComPtr<IMFTransform> transform;
    ComPtr<IMFMediaEventGenerator> events;
    ComPtr<mft_events> event_pump;
    bool manager_bound = false, streaming = false;
    rd_encode_timing timing{};
    UINT settings = 0;
    int64_t total_start = 0;
    HRESULT rate_mode_status = E_UNEXPECTED, rate_mean_status = E_UNEXPECTED;
    bool detailed = false, has_output_qp = false;
    UINT buffer_ms = 0;
    UINT64 output_qp = 0;
    int64_t qp_timestamp = 0;
    rd_buffer_status initial_buffer{}, finalized_buffer{}, buffer{};
    void set_buffer(UINT bitrate);
    rd_buffer_status read_buffer() const;
    UINT diagnostic_slice_rows = 0;
    HRESULT diagnostic_slice_mode_status = E_NOTIMPL, diagnostic_slice_size_status = E_NOTIMPL;
    ComPtr<ID3D11Query> disjoint, upload_start, upload_end, color_start, color_end;
    ComPtr<IMFDXGIDeviceManager> manager;
    ComPtr<ID3D11VideoDevice> video;
    ComPtr<ID3D11VideoContext> video_commands;
    ComPtr<ID3D11VideoProcessorEnumerator> enumerator;
    ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11VertexShader> color_vs;
    ComPtr<ID3D11PixelShader> encode_y_ps, encode_uv_ps;
    ComPtr<ID3D11Buffer> color_cb;
    ComPtr<ID3D11RasterizerState> color_rs;
    ComPtr<ID3D11Texture2D> readable_bgra;
    ComPtr<ID3D11ShaderResourceView> cached_bgra_srv;
    ID3D11Texture2D* cached_bgra_tex = nullptr;
    std::vector<uint8_t> encoded;
    std::vector<uint8_t> cached_hevc_header;
    unsigned cached_hevc_header_flags = 0;
    std::string name = "Microsoft software H264 MFT";
    std::vector<float> chroma_scratch;
    bool profile_open = false, profile_pending = false;
    UINT input_width = 0, input_height = 0;
    // The view retains its texture. Rebuild on capture resource replacement.
    ComPtr<ID3D11VideoProcessorInputView> processor_input;
    ID3D11Texture2D* processor_source = nullptr;
    bool processor_configured = false;
    std::array<nv12_input, 4> input_surfaces;
    uint32_t input_surfaces_created = 0;
    ComPtr<IMFSample> reusable_output_sample;

    encoder_context(UINT w, UINT h, UINT rate, UINT requested_gop_seconds, UINT requested_rate_control, UINT requested_qp);
    ~encoder_context();

    void stop_transform();
    void resolve_gpu();
    void begin_timing();
    void finish_timing();
    ComPtr<ID3D11Texture2D> nv12_readback;
    void init_video_input();
    void init_hlsl_color();
    void initialize(capture_context* c, bool hw, UINT bitrate, settings_probe probe = settings_probe::none);
    bool confirms_peak_vbr(UINT bitrate) const;
    bool confirms_quality() const;
    void configure(UINT bitrate, settings_probe probe);
    MediaEventType event_until(ULONGLONG deadline);
    static unsigned hevc_nal_flags(const std::vector<uint8_t>& data);
    void prepare_hevc_access_unit(int* key);
    HRESULT encode(IMFSample* sample, int64_t time, bool force, const uint8_t** data, UINT* bytes, int* key, int64_t* output_time);
    ComPtr<IMFSample> prepare_input(nv12_input& slot);
    ComPtr<IMFSample> gpu_sample(nv12_input* external = nullptr);
    void render_nv12(nv12_input& target, const uint8_t* bgra, UINT bytes);
    struct vpl_encoder;
    std::shared_ptr<vpl_encoder> vpl;
};

} // namespace rd_codec
