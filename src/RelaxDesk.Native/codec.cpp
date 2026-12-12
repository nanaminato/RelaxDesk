#include "internal.h"
#include <codecapi.h>
#include <wmcodecdsp.h>
#include "codec_vs.h"
#include "codec_encode_y.h"
#include "codec_encode_uv.h"
#include "codec_decode_bgra.h"
#include <algorithm>
#include <array>
#include <emmintrin.h>
#include <wrl/implements.h>
#include <cmath>
#include <sstream>
#include <iomanip>
#include "mft_events.h"

namespace {
ComPtr<IMFSample> sample_buffer(DWORD capacity) {
    ComPtr<IMFSample> sample;ComPtr<IMFMediaBuffer> buffer;
    check(MFCreateSample(&sample),"MFCreateSample");check(MFCreateMemoryBuffer(capacity,&buffer),"MFCreateMemoryBuffer");check(sample->AddBuffer(buffer.Get()),"AddBuffer");return sample;
}
ComPtr<IMFSample> transform_output(IMFTransform* transform) {
    MFT_OUTPUT_STREAM_INFO info{};check(transform->GetOutputStreamInfo(0,&info),"GetOutputStreamInfo");
    ComPtr<IMFSample> allocated;
    if(!(info.dwFlags&MFT_OUTPUT_STREAM_PROVIDES_SAMPLES))allocated=sample_buffer(std::max<DWORD>(info.cbSize,4u*1024*1024));
    MFT_OUTPUT_DATA_BUFFER output{};output.pSample=allocated.Get();DWORD status=0;
    HRESULT hr=transform->ProcessOutput(0,1,&output,&status);
    if(output.pEvents)output.pEvents->Release();
    ComPtr<IMFSample> sample;
    if(output.pSample==allocated.Get())sample=allocated;else sample.Attach(output.pSample);
    check(hr,"ProcessOutput");return sample;
}
HRESULT codec_property(IMFTransform* transform,const GUID& property,ULONG value,bool boolean=false) {
    ComPtr<ICodecAPI> api;HRESULT hr=transform->QueryInterface(IID_PPV_ARGS(&api));if(FAILED(hr))return hr;
    VARIANT v;VariantInit(&v);v.vt=static_cast<VARTYPE>(boolean?VT_BOOL:VT_UI4);if(boolean)v.boolVal=value?VARIANT_TRUE:VARIANT_FALSE;else v.ulVal=value;
    // Vendor optional properties may be unsupported. Actual hardware status comes from MFT enumeration, not these flags.
    return api->SetValue(&property,&v);
}
UINT32 codec_read_uint(IMFTransform* transform, const GUID& property) {
    ComPtr<ICodecAPI> api;
    if (FAILED(transform->QueryInterface(IID_PPV_ARGS(&api)))) return UINT32_MAX;
    VARIANT value; VariantInit(&value);
    const auto status = api->GetValue(&property, &value);
    const UINT32 result = SUCCEEDED(status) && value.vt == VT_UI4 ? value.ulVal : UINT32_MAX;
    VariantClear(&value);
    return result;
}
HRESULT codec_set_qp(IMFTransform* transform, UINT32 qp) {
    ComPtr<ICodecAPI> api;
    HRESULT status = transform->QueryInterface(IID_PPV_ARGS(&api));
    if (FAILED(status)) return status;
    VARIANT value; VariantInit(&value);
    value.vt = VT_UI8;
    value.ullVal = static_cast<ULONGLONG>(qp) * 0x0001000100010001ULL;
    return api->SetValue(&CODECAPI_AVEncVideoEncodeQP, &value);
}
UINT32 codec_read_qp(IMFTransform* transform) {
    ComPtr<ICodecAPI> api;
    if (FAILED(transform->QueryInterface(IID_PPV_ARGS(&api)))) return UINT32_MAX;
    VARIANT value; VariantInit(&value);
    const auto status = api->GetValue(&CODECAPI_AVEncVideoEncodeQP, &value);
    const UINT32 result = SUCCEEDED(status) && value.vt == VT_UI8 ? static_cast<UINT32>(value.ullVal & 0xffff) : UINT32_MAX;
    VariantClear(&value);
    return result;
}
void start(IMFTransform* transform){check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING,0),"begin streaming");check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM,0),"start stream");}
void shutdown(IMFTransform* transform){if(!transform)return;transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH,0);ComPtr<IMFShutdown> shutdown;if(SUCCEEDED(transform->QueryInterface(IID_PPV_ARGS(&shutdown))))shutdown->Shutdown();}
uint8_t clamp(int v){return static_cast<uint8_t>(std::clamp(v,0,255));}
uint8_t clamp_round(float v){return static_cast<uint8_t>(std::clamp(static_cast<int>(std::lround(v)),0,255));}

__m128i round_color(__m128 channels) {
    const auto clipped=_mm_min_ps(_mm_max_ps(channels,_mm_setzero_ps()),_mm_set1_ps(255.0f));
    const auto whole=_mm_cvttps_epi32(clipped);
    const auto fraction=_mm_sub_ps(clipped,_mm_cvtepi32_ps(whole));
    // A separate fraction comparison preserves rounding at values just below a half.
    const auto half_or_more=_mm_castps_si128(_mm_cmpge_ps(fraction,_mm_set1_ps(0.5f)));
    return _mm_sub_epi32(whole,half_or_more);
}

void store_four_channels(uint8_t* dest,__m128 channels) {
    const auto rounded=round_color(channels);
    const auto words=_mm_packs_epi32(rounded,rounded);
    const uint32_t bytes=static_cast<uint32_t>(_mm_cvtsi128_si32(_mm_packus_epi16(words,words)));
    memcpy(dest,&bytes,sizeof(bytes));
}

// Baseline CPU conversions preserved for deterministic A/B testing in rd_color_convert_nv12_roundtrip.
void bgra_nv12_legacy(const uint8_t* src,uint8_t* dst,UINT w,UINT h) {
    for(UINT y=0;y<h;++y)for(UINT x=0;x<w;++x){auto p=src+(static_cast<size_t>(y)*w+x)*4;dst[y*w+x]=clamp(((47*p[2]+157*p[1]+16*p[0]+128)>>8)+16);}
    auto uv=dst+static_cast<size_t>(w)*h;
    for(UINT y=0;y<h;y+=2)for(UINT x=0;x<w;x+=2){int r=0,g=0,b=0;for(UINT dy=0;dy<2;++dy)for(UINT dx=0;dx<2;++dx){auto p=src+((static_cast<size_t>(y+dy))*w+x+dx)*4;r+=p[2];g+=p[1];b+=p[0];}r/=4;g/=4;b/=4;uv[(y/2)*w+x]=clamp(((-26*r-87*g+112*b+128)>>8)+128);uv[(y/2)*w+x+1]=clamp(((112*r-102*g-10*b+128)>>8)+128);}
}
void nv12_bgra_legacy(const uint8_t* src,LONG stride,uint8_t* dst,UINT w,UINT h,UINT coded_height) {
    if(stride<static_cast<LONG>(w))check(MF_E_INVALIDMEDIATYPE,"unsupported NV12 stride");auto uv=src+static_cast<size_t>(stride)*coded_height;
    for(UINT y=0;y<h;++y)for(UINT x=0;x<w;++x){int c=src[y*stride+x]-16,d=uv[(y/2)*stride+(x&~1u)]-128,e=uv[(y/2)*stride+(x&~1u)+1]-128;auto p=dst+(static_cast<size_t>(y)*w+x)*4;p[2]=clamp((298*c+459*e+128)>>8);p[1]=clamp((298*c-55*d-136*e+128)>>8);p[0]=clamp((298*c+541*d+128)>>8);p[3]=255;}
}

struct encode_chroma_row {
    float* cb;
    float* cr;
    float* magnitude;
};

void prepare_encode_chroma_row(const uint8_t* src,uint8_t* y,const encode_chroma_row& row,int width) {
    const auto mask=_mm_set1_epi32(255);
    int x=0;
    for(;x+3<width;x+=4){
        const auto bgra=_mm_loadu_si128(reinterpret_cast<const __m128i*>(src+x*4));
        const auto b=_mm_cvtepi32_ps(_mm_and_si128(bgra,mask));
        const auto g=_mm_cvtepi32_ps(_mm_and_si128(_mm_srli_epi32(bgra,8),mask));
        const auto r=_mm_cvtepi32_ps(_mm_and_si128(_mm_srli_epi32(bgra,16),mask));
        const auto luma=_mm_add_ps(_mm_add_ps(_mm_mul_ps(_mm_set1_ps(0.2126f),r),_mm_mul_ps(_mm_set1_ps(0.7152f),g)),
            _mm_mul_ps(_mm_set1_ps(0.0722f),b));
        store_four_channels(y+x,_mm_add_ps(_mm_set1_ps(16.0f),_mm_mul_ps(_mm_set1_ps(219.0f/255.0f),luma)));
        const auto cb=_mm_mul_ps(_mm_sub_ps(b,luma),_mm_set1_ps(1.0f/(1.8556f*255.0f)));
        const auto cr=_mm_mul_ps(_mm_sub_ps(r,luma),_mm_set1_ps(1.0f/(1.5748f*255.0f)));
        _mm_storeu_ps(row.cb+x,cb);
        _mm_storeu_ps(row.cr+x,cr);
        _mm_storeu_ps(row.magnitude+x,_mm_sqrt_ps(_mm_add_ps(_mm_mul_ps(cb,cb),_mm_mul_ps(cr,cr))));
    }
    for(;x<width;++x){
        const auto* p=src+x*4;
        float y0=0.2126f*p[2]+0.7152f*p[1]+0.0722f*p[0];
        y[x]=clamp_round(16.0f+(219.0f/255.0f)*y0);
        const float cb=(p[0]-y0)*(1.0f/(1.8556f*255.0f));
        const float cr=(p[2]-y0)*(1.0f/(1.5748f*255.0f));
        row.cb[x]=cb;
        row.cr[x]=cr;
        row.magnitude[x]=std::sqrt(cb*cb+cr*cr);
    }
    // Reuse the edge pixels in place of checking bounds for each of the five taps.
    for(float* values:{row.cb,row.cr,row.magnitude}){
        values[-2]=values[-1]=values[0];
        values[width]=values[width+1]=values[width-1];
    }
}

__m128 horizontal_chroma_sum(const float* values,__m128 center) {
    auto sum=_mm_add_ps(_mm_loadu_ps(values-2),_mm_loadu_ps(values-1));
    sum=_mm_add_ps(sum,center);
    sum=_mm_add_ps(sum,_mm_loadu_ps(values+1));
    return _mm_add_ps(sum,_mm_loadu_ps(values+2));
}

struct encode_chroma_weights {
    __m128 u,v,weight;
};

encode_chroma_weights weight_four_chroma_pixels(const encode_chroma_row& row,int x) {
    const auto cb=_mm_loadu_ps(row.cb+x);
    const auto cr=_mm_loadu_ps(row.cr+x);
    const auto magnitude=_mm_loadu_ps(row.magnitude+x);
    const auto total_magnitude=horizontal_chroma_sum(row.magnitude+x,magnitude);
    const auto has_color=_mm_cmpgt_ps(total_magnitude,_mm_set1_ps(3.0f/255.0f));
    const auto one=_mm_set1_ps(1.0f);
    auto keep=one;
    if(_mm_movemask_ps(has_color)!=0){
        const auto net_cb=horizontal_chroma_sum(row.cb+x,cb);
        const auto net_cr=horizontal_chroma_sum(row.cr+x,cr);
        // Neutral lanes keep their chroma and use a nonzero divisor.
        const auto divisor=_mm_or_ps(_mm_and_ps(has_color,total_magnitude),_mm_andnot_ps(has_color,one));
        const auto net=_mm_sqrt_ps(_mm_add_ps(_mm_mul_ps(net_cb,net_cb),_mm_mul_ps(net_cr,net_cr)));
        const auto coherence=_mm_div_ps(net,divisor);
        const auto scaled=_mm_mul_ps(_mm_sub_ps(coherence,_mm_set1_ps(0.28f)),_mm_set1_ps(1.0f/(0.62f-0.28f)));
        const auto filtered=_mm_min_ps(one,_mm_max_ps(_mm_setzero_ps(),scaled));
        keep=_mm_or_ps(_mm_and_ps(has_color,filtered),_mm_andnot_ps(has_color,one));
    }
    const auto mag=_mm_mul_ps(magnitude,keep);
    const auto weight=_mm_add_ps(one,_mm_mul_ps(keep,_mm_mul_ps(mag,_mm_set1_ps(20.0f))));
    const auto scale=_mm_set1_ps(224.0f),center=_mm_set1_ps(128.0f);
    const auto u=_mm_add_ps(center,_mm_mul_ps(scale,_mm_mul_ps(cb,keep)));
    const auto v=_mm_add_ps(center,_mm_mul_ps(scale,_mm_mul_ps(cr,keep)));
    return {_mm_mul_ps(u,weight),_mm_mul_ps(v,weight),weight};
}

__m128 sum_chroma_pairs(__m128 top,__m128 bottom) {
    // Lanes 0 and 2 accumulate in the original top-left to bottom-right order.
    const auto first_two=_mm_add_ps(top,_mm_shuffle_ps(top,top,_MM_SHUFFLE(3,3,1,1)));
    const auto first_three=_mm_add_ps(first_two,bottom);
    return _mm_add_ps(first_three,_mm_shuffle_ps(bottom,bottom,_MM_SHUFFLE(3,3,1,1)));
}

// Explicit CPU fallback: limited-range BT.709 4:2:0 with 5-tap horizontal ClearType dipole cancellation
// and foreground saturation weighting so neutral strokes stay neutral and 1px colored text stays vivid.
void bgra_nv12(const uint8_t* src,uint8_t* dst,UINT w,UINT h,std::vector<float>& scratch) {
    auto uv=dst+static_cast<size_t>(w)*h;
    const int iw=static_cast<int>(w),ih=static_cast<int>(h);
    const size_t row_stride=static_cast<size_t>(w)+4;
    scratch.resize(6*row_stride);
    const auto row_view=[&](size_t row){
        auto* cb=scratch.data()+3*row*row_stride+2;
        return encode_chroma_row{cb,cb+row_stride,cb+2*row_stride};
    };
    const encode_chroma_row rows[]={row_view(0),row_view(1)};
    for(int y=0;y<ih;y+=2){
        auto* y_pair=dst+static_cast<size_t>(y)*w;
        const auto* src_pair=src+static_cast<size_t>(y)*w*4;
        prepare_encode_chroma_row(src_pair,y_pair,rows[0],iw);
        prepare_encode_chroma_row(src_pair+static_cast<size_t>(w)*4,y_pair+w,rows[1],iw);
        auto* uv_row=uv+static_cast<size_t>(y/2)*w;
        int x=0;
        for(;x+3<iw;x+=4){
            const auto top=weight_four_chroma_pixels(rows[0],x);
            const auto bottom=weight_four_chroma_pixels(rows[1],x);
            const auto weight=sum_chroma_pairs(top.weight,bottom.weight);
            const auto u=_mm_div_ps(sum_chroma_pairs(top.u,bottom.u),weight);
            const auto v=_mm_div_ps(sum_chroma_pairs(top.v,bottom.v),weight);
            const auto u_pairs=_mm_shuffle_ps(u,u,_MM_SHUFFLE(2,0,2,0));
            const auto v_pairs=_mm_shuffle_ps(v,v,_MM_SHUFFLE(2,0,2,0));
            store_four_channels(uv_row+x,_mm_unpacklo_ps(u_pairs,v_pairs));
        }
        for(;x<iw;x+=2){
            float u_sum=0.0f,v_sum=0.0f,w_sum=0.0f;
            for(const auto& row:rows){
                const auto* cb_row=row.cb+x-2;
                const auto* cr_row=row.cr+x-2;
                const auto* mag_row=row.magnitude+x-2;
                for(int dx=0;dx<2;++dx){
                    float net_cb=cb_row[dx]+cb_row[dx+1]+cb_row[dx+2]+cb_row[dx+3]+cb_row[dx+4];
                    float net_cr=cr_row[dx]+cr_row[dx+1]+cr_row[dx+2]+cr_row[dx+3]+cr_row[dx+4];
                    float abs5=mag_row[dx]+mag_row[dx+1]+mag_row[dx+2]+mag_row[dx+3]+mag_row[dx+4];
                    float coh=abs5>(3.0f/255.0f)?std::sqrt(net_cb*net_cb+net_cr*net_cr)/abs5:1.0f;
                    float keep=std::clamp((coh-0.28f)*(1.0f/(0.62f-0.28f)),0.0f,1.0f);
                    float cb=cb_row[2+dx]*keep,cr=cr_row[2+dx]*keep;
                    float mag=mag_row[2+dx]*keep;
                    float weight=1.0f+keep*(mag*20.0f);
                    u_sum+=(128.0f+224.0f*cb)*weight;
                    v_sum+=(128.0f+224.0f*cr)*weight;
                    w_sum+=weight;
                }
            }
            uv_row[x]=clamp_round(u_sum/w_sum);
            uv_row[x+1]=clamp_round(v_sum/w_sum);
        }
    }
}

// Each decoded luma is a byte and a chroma block covers four luma bytes.
// Their difference is therefore an exact multiple of a quarter of a luma step.
constexpr auto chroma_range_weights=[] {
    std::array<float,1021> weights{};
    for(size_t i=0;i<weights.size();++i){
        const float dy=static_cast<float>(i)*0.25f;
        weights[i]=1.0f/(1.0f+(dy*dy)*(1.0f/(14.0f*14.0f)));
    }
    return weights;
}();

void store_bgra_pixel(uint8_t* dest,float blue,float green,float red) {
    const auto rounded=round_color(_mm_set_ps(255.0f,red,green,blue));
    const auto words=_mm_packs_epi32(rounded,rounded);
    const uint32_t pixel=static_cast<uint32_t>(_mm_cvtsi128_si32(_mm_packus_epi16(words,words)));
    memcpy(dest,&pixel,sizeof(pixel));
}

__m128i load_four_words(const void* source) {
    uint64_t packed;
    memcpy(&packed,source,sizeof(packed));
    const auto words=_mm_cvtsi64_si128(static_cast<int64_t>(packed));
    return _mm_unpacklo_epi16(words,_mm_setzero_si128());
}

struct chroma_accumulator {
    __m128 u=_mm_setzero_ps(),v=_mm_setzero_ps(),weight=_mm_setzero_ps();

    void add(__m128i pixel_luma,__m128i block_luma,__m128i uv,__m128 spatial) {
        const auto difference=_mm_sub_epi32(pixel_luma,block_luma);
        const auto distance=_mm_mul_ps(_mm_cvtepi32_ps(difference),_mm_set1_ps(0.25f));
        const auto variance=_mm_mul_ps(_mm_mul_ps(distance,distance),_mm_set1_ps(1.0f/(14.0f*14.0f)));
        const auto one=_mm_set1_ps(1.0f);
        const auto range=_mm_div_ps(one,_mm_add_ps(one,variance));
        const auto tap_weight=_mm_add_ps(_mm_mul_ps(spatial,range),_mm_set1_ps(1e-5f));
        const auto tap_u=_mm_cvtepi32_ps(_mm_and_si128(uv,_mm_set1_epi32(255)));
        const auto tap_v=_mm_cvtepi32_ps(_mm_srli_epi32(uv,8));
        u=_mm_add_ps(u,_mm_mul_ps(tap_u,tap_weight));
        v=_mm_add_ps(v,_mm_mul_ps(tap_v,tap_weight));
        weight=_mm_add_ps(weight,tap_weight);
    }
};

void reconstruct_four_bgra(uint8_t* dest,const uint8_t* y_row,const uint16_t* const luma_rows[2],
    const uint8_t* const uv_rows[2],int x,const __m128 spatial[4]) {
    uint32_t y_bytes;
    memcpy(&y_bytes,y_row+x,sizeof(y_bytes));
    const auto zero=_mm_setzero_si128();
    const auto y_words=_mm_unpacklo_epi8(_mm_cvtsi32_si128(static_cast<int>(y_bytes)),zero);
    const auto y_values=_mm_unpacklo_epi16(y_words,zero);
    const auto pixel_luma=_mm_slli_epi32(y_values,2);
    // Four interior pixels share four adjacent chroma blocks. Each lane selects
    // its left and right neighbors from the same load.
    const int column=x/2-1;
    chroma_accumulator chroma;
    for(int row=0;row<2;++row){
        const auto luma=load_four_words(luma_rows[row]+column);
        const auto uv=load_four_words(uv_rows[row]+column*2);
        chroma.add(pixel_luma,_mm_shuffle_epi32(luma,_MM_SHUFFLE(2,1,1,0)),
            _mm_shuffle_epi32(uv,_MM_SHUFFLE(2,1,1,0)),spatial[row*2]);
        chroma.add(pixel_luma,_mm_shuffle_epi32(luma,_MM_SHUFFLE(3,2,2,1)),
            _mm_shuffle_epi32(uv,_MM_SHUFFLE(3,2,2,1)),spatial[row*2+1]);
    }

    const auto center=_mm_set1_ps(128.0f);
    const auto chroma_scale=_mm_set1_ps(255.0f/224.0f);
    const auto cb=_mm_mul_ps(_mm_sub_ps(_mm_div_ps(chroma.u,chroma.weight),center),chroma_scale);
    const auto cr=_mm_mul_ps(_mm_sub_ps(_mm_div_ps(chroma.v,chroma.weight),center),chroma_scale);
    const auto y=_mm_mul_ps(_mm_sub_ps(_mm_cvtepi32_ps(y_values),_mm_set1_ps(16.0f)),_mm_set1_ps(255.0f/219.0f));
    const auto blue=round_color(_mm_add_ps(y,_mm_mul_ps(_mm_set1_ps(1.8556f),cb)));
    const auto green=round_color(_mm_sub_ps(_mm_sub_ps(y,_mm_mul_ps(_mm_set1_ps(0.187324f),cb)),_mm_mul_ps(_mm_set1_ps(0.468124f),cr)));
    const auto red=round_color(_mm_add_ps(y,_mm_mul_ps(_mm_set1_ps(1.5748f),cr)));
    const auto blue_green=_mm_packus_epi16(_mm_packs_epi32(blue,green),zero);
    const auto red_alpha=_mm_packus_epi16(_mm_packs_epi32(red,_mm_set1_epi32(255)),zero);
    const auto bg=_mm_unpacklo_epi8(blue_green,_mm_srli_si128(blue_green,4));
    const auto ra=_mm_unpacklo_epi8(red_alpha,_mm_srli_si128(red_alpha,4));
    _mm_storeu_si128(reinterpret_cast<__m128i*>(dest),_mm_unpacklo_epi16(bg,ra));
}

// CPU NV12 -> BGRA with luma-guided bilateral chroma reconstruction.
void nv12_bgra(const uint8_t* src,LONG stride,uint8_t* dst,UINT w,UINT h,UINT coded_height,std::vector<uint16_t>& luma_sums) {
    if(stride<static_cast<LONG>(w))check(MF_E_INVALIDMEDIATYPE,"unsupported NV12 stride");
    auto uv=src+static_cast<size_t>(stride)*coded_height;
    const int uv_w=static_cast<int>(w/2),uv_h=static_cast<int>(h/2);
    luma_sums.resize(static_cast<size_t>(uv_w)*uv_h);
    for(int cy=0;cy<uv_h;++cy){
        const uint8_t* r0=src+static_cast<size_t>(cy*2)*stride;
        const uint8_t* r1=src+static_cast<size_t>(cy*2+1)*stride;
        for(int cx=0;cx<uv_w;++cx){
            luma_sums[static_cast<size_t>(cy)*uv_w+cx]=static_cast<uint16_t>(r0[cx*2]+r0[cx*2+1]+r1[cx*2]+r1[cx*2+1]);
        }
    }
    for(int y=0;y<static_cast<int>(h);++y){
        // Center-sited 4:2:0 falls on the 1/4 or 3/4 position according to pixel parity.
        const int cy0=y/2-(y%2==0);
        const float fy=y%2==0?0.75f:0.25f;
        const int py0=std::max(cy0,0),py1=std::min(cy0+1,uv_h-1);
        const uint16_t* luma_rows[2]={luma_sums.data()+static_cast<size_t>(py0)*uv_w,luma_sums.data()+static_cast<size_t>(py1)*uv_w};
        const uint8_t* uv_rows[2]={uv+static_cast<size_t>(py0)*stride,uv+static_cast<size_t>(py1)*stride};
        const auto* y_row=src+static_cast<size_t>(y)*stride;
        auto* dest_row=dst+static_cast<size_t>(y)*w*4;
        const __m128 spatial[4]={
            _mm_setr_ps(0.25f*(1.0f-fy),0.75f*(1.0f-fy),0.25f*(1.0f-fy),0.75f*(1.0f-fy)),
            _mm_setr_ps(0.75f*(1.0f-fy),0.25f*(1.0f-fy),0.75f*(1.0f-fy),0.25f*(1.0f-fy)),
            _mm_setr_ps(0.25f*fy,0.75f*fy,0.25f*fy,0.75f*fy),
            _mm_setr_ps(0.75f*fy,0.25f*fy,0.75f*fy,0.25f*fy)
        };
        const auto reconstruct_edge_pixel=[&](int x){
            const int cur_y=y_row[x];
            const int cx0=x/2-(x%2==0);
            const float fx=x%2==0?0.75f:0.25f;
            const int pts_x[2]={std::max(cx0,0),std::min(cx0+1,uv_w-1)};
            const float sw[4]={(1.0f-fx)*(1.0f-fy),fx*(1.0f-fy),(1.0f-fx)*fy,fx*fy};
            float u_sum=0.0f,v_sum=0.0f,w_sum=0.0f;
            for(int k=0;k<4;++k){
                const int column=pts_x[k%2],row=k/2;
                const int delta=std::abs(cur_y*4-luma_rows[row][column]);
                const float wk=sw[k]*chroma_range_weights[delta]+1e-5f;
                const uint8_t* uvp=uv_rows[row]+column*2;
                u_sum+=uvp[0]*wk;
                v_sum+=uvp[1]*wk;
                w_sum+=wk;
            }
            float y_lin=(static_cast<float>(cur_y)-16.0f)*(255.0f/219.0f);
            float cb=(u_sum/w_sum-128.0f)*(255.0f/224.0f);
            float cr=(v_sum/w_sum-128.0f)*(255.0f/224.0f);
            store_bgra_pixel(dest_row+x*4,y_lin+1.8556f*cb,y_lin-0.187324f*cb-0.468124f*cr,y_lin+1.5748f*cr);
        };
        reconstruct_edge_pixel(0);
        reconstruct_edge_pixel(1);
        int x=2;
        // Leave room for the rightmost chroma block of the last SIMD lane.
        for(;x+5<static_cast<int>(w);x+=4)reconstruct_four_bgra(dest_row+x*4,y_row,luma_rows,uv_rows,x,spatial);
        for(;x<static_cast<int>(w);++x)reconstruct_edge_pixel(x);
    }
}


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
    ComPtr<nv12_recycle> recycle;
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11RenderTargetView> y, uv;
    ComPtr<ID3D11VideoProcessorOutputView> output;
};

struct encoder_context {
    resource_counter tracked{1};
    runtime lifetime;capture_context* capture=nullptr;std::unique_ptr<capture_context> synthetic;UINT width,height,fps,gop_seconds,rate_control,quality_qp;
    bool hevc=false,hevc_started=false,hardware=false,input_ready=false,hlsl_color=false,peak_vbr=false,quality_mode=false;
    ComPtr<IMFActivate> activation;
    ComPtr<IMFTransform> transform;ComPtr<IMFMediaEventGenerator> events;ComPtr<mft_events> event_pump;
    bool manager_bound=false,streaming=false;
    rd_encode_timing timing{};UINT settings=0;int64_t total_start=0;
    HRESULT rate_mode_status=E_UNEXPECTED, rate_mean_status=E_UNEXPECTED;
    UINT diagnostic_slice_rows=0;
    HRESULT diagnostic_slice_mode_status=E_NOTIMPL, diagnostic_slice_size_status=E_NOTIMPL;
    ComPtr<ID3D11Query> disjoint,upload_start,upload_end,color_start,color_end;
    ComPtr<IMFDXGIDeviceManager> manager;ComPtr<ID3D11VideoDevice> video;ComPtr<ID3D11VideoContext> video_commands;
    ComPtr<ID3D11VideoProcessorEnumerator> enumerator;ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11VertexShader> color_vs;ComPtr<ID3D11PixelShader> encode_y_ps,encode_uv_ps;
    ComPtr<ID3D11Buffer> color_cb;ComPtr<ID3D11RasterizerState> color_rs;
    ComPtr<ID3D11Texture2D> readable_bgra;ComPtr<ID3D11ShaderResourceView> cached_bgra_srv;ID3D11Texture2D* cached_bgra_tex=nullptr;
    std::vector<uint8_t> encoded;std::string name="Microsoft software H264 MFT";
    std::vector<float> chroma_scratch;
    encoder_context(UINT w, UINT h, UINT rate, UINT requested_gop_seconds, UINT requested_rate_control, UINT requested_qp)
        :width(w),height(h),fps(rate),gop_seconds(requested_gop_seconds),rate_control(requested_rate_control),
        quality_qp(requested_qp == 0 ? 24u : requested_qp){}
    void stop_transform(){
        if(event_pump)event_pump->stop();
        if(transform){
            if(streaming){
                transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM,0);
                transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH,0);
                transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING,0);
            }
            if(manager_bound)transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER,0);
            if(!activation||FAILED(activation->ShutdownObject())){
                ComPtr<IMFShutdown> shutdown;
                if(SUCCEEDED(transform.As(&shutdown)))shutdown->Shutdown();
            }
        }
        if(event_pump)event_pump->wait_released();
        event_pump.Reset();
        events.Reset();
        transform.Reset();
        activation.Reset();
        manager.Reset();
        manager_bound=streaming=false;
    }
    ~encoder_context(){stop_transform();}
    bool profile_open=false,profile_pending=false;
    void resolve_gpu(){
        if(!profile_pending)return;
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT frequency{};UINT64 u0=0,u1=0,c0=0,c1=0;auto context=capture->graphics.commands.Get();
        // A single non-blocking query may flush submissions, but never waits/spins for GPU completion.
        HRESULT hr=context->GetData(disjoint.Get(),&frequency,sizeof(frequency),0);if(hr!=S_OK)return;
        if(frequency.Disjoint||!frequency.Frequency){profile_pending=false;return;}
        if(context->GetData(upload_start.Get(),&u0,sizeof(u0),0)!=S_OK||context->GetData(upload_end.Get(),&u1,sizeof(u1),0)!=S_OK||
            context->GetData(color_start.Get(),&c0,sizeof(c0),0)!=S_OK||context->GetData(color_end.Get(),&c1,sizeof(c1),0)!=S_OK)return;
        profile_pending=false;timing.gpu_timing_valid=1;timing.gpu_upload_ms=(u1-u0)*1000.0/frequency.Frequency;timing.gpu_color_ms=(c1-c0)*1000.0/frequency.Frequency;
    }
    void begin_timing(){
        timing={};timing.gpu_upload_ms=timing.gpu_color_ms=-1;timing.accepted_settings=settings;total_start=ticks();
        resolve_gpu();profile_open=disjoint&&!profile_pending;
        if(profile_open){capture->graphics.commands->Begin(disjoint.Get());capture->graphics.commands->End(upload_start.Get());}
    }
    void finish_timing(){if(!timing.gpu_timing_valid)resolve_gpu();timing.total_ms=elapsed_ms(total_start);}
    void init_hlsl_color(){
        hlsl_color=false;
        auto* dev=capture->graphics.device.Get();
        D3D11_TEXTURE2D_DESC probe{};probe.Width=width;probe.Height=height;probe.MipLevels=probe.ArraySize=1;probe.Format=DXGI_FORMAT_NV12;probe.SampleDesc.Count=1;probe.BindFlags=D3D11_BIND_RENDER_TARGET;
        ComPtr<ID3D11Texture2D> test_nv12;
        if(FAILED(dev->CreateTexture2D(&probe,nullptr,&test_nv12)))return;
        D3D11_RENDER_TARGET_VIEW_DESC ry{},ruv{};
        ry.Format=DXGI_FORMAT_R8_UNORM;ry.ViewDimension=D3D11_RTV_DIMENSION_TEXTURE2D;
        ruv.Format=DXGI_FORMAT_R8G8_UNORM;ruv.ViewDimension=D3D11_RTV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11RenderTargetView> ty,tuv;
        if(FAILED(dev->CreateRenderTargetView(test_nv12.Get(),&ry,&ty))||FAILED(dev->CreateRenderTargetView(test_nv12.Get(),&ruv,&tuv)))return;
        if(FAILED(dev->CreateVertexShader(codec_vs_bytecode,sizeof(codec_vs_bytecode),nullptr,&color_vs)))return;
        if(FAILED(dev->CreatePixelShader(codec_encode_y_bytecode,sizeof(codec_encode_y_bytecode),nullptr,&encode_y_ps)))return;
        if(FAILED(dev->CreatePixelShader(codec_encode_uv_bytecode,sizeof(codec_encode_uv_bytecode),nullptr,&encode_uv_ps)))return;
        int cb_data[4]={static_cast<int>(width),static_cast<int>(height),0,0};
        D3D11_BUFFER_DESC bd{};bd.ByteWidth=16;bd.Usage=D3D11_USAGE_IMMUTABLE;bd.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
        D3D11_SUBRESOURCE_DATA init{cb_data,0,0};
        if(FAILED(dev->CreateBuffer(&bd,&init,&color_cb)))return;
        D3D11_RASTERIZER_DESC rs{};rs.FillMode=D3D11_FILL_SOLID;rs.CullMode=D3D11_CULL_NONE;rs.DepthClipEnable=TRUE;
        if(FAILED(dev->CreateRasterizerState(&rs,&color_rs)))return;
        hlsl_color=true;
    }
    enum class settings_probe { none, lost_quality, changed_gop };
    void initialize(capture_context* c,bool hw,UINT bitrate,settings_probe probe = settings_probe::none) {
        hardware=hw;capture=c;
        if(hw){
            if(!capture){synthetic=std::make_unique<capture_context>();synthetic->graphics.create();capture=synthetic.get();}
            MFT_REGISTER_TYPE_INFO input{MFMediaType_Video,MFVideoFormat_NV12},output{MFMediaType_Video,hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264};
            IMFActivate** activations=nullptr;UINT count=0;
            check(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER,MFT_ENUM_FLAG_HARDWARE|MFT_ENUM_FLAG_SORTANDFILTER,&input,&output,&activations,&count),"enumerate hardware H264 MFT");
            struct activation_list{IMFActivate** p;UINT n;~activation_list(){for(UINT i=0;i<n;++i)p[i]->Release();CoTaskMemFree(p);}} list{activations,count};
            HRESULT last=MF_E_TOPO_CODEC_NOT_FOUND;
            // Try every enumerated GPU encoder. Initialization includes the exact capture D3D11 device manager.
            for(UINT i=0;i<count;++i){
                try {
                    check(activations[i]->ActivateObject(IID_PPV_ARGS(&transform)),"activate hardware H264");
                    activation=activations[i];
                    configure(bitrate, probe);
                    WCHAR* friendly=nullptr;UINT length=0;if(SUCCEEDED(activations[i]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute,&friendly,&length))){int bytes=WideCharToMultiByte(CP_UTF8,0,friendly,static_cast<int>(length),nullptr,0,nullptr,nullptr);name.resize(bytes);WideCharToMultiByte(CP_UTF8,0,friendly,static_cast<int>(length),name.data(),bytes,nullptr,nullptr);CoTaskMemFree(friendly);}else name="Hardware H264 MFT";return;}
                catch(failure e){last=e.hr;stop_transform();}
            }
            check(last,"no compatible D3D11 hardware H264 encoder");
        }else{check(CoCreateInstance(CLSID_CMSH264EncoderMFT,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&transform)),"software H264 encoder");configure(bitrate, probe);}
    }
    bool confirms_peak_vbr(UINT bitrate) const {
        return codec_read_uint(transform.Get(), CODECAPI_AVEncCommonRateControlMode) ==
            eAVEncCommonRateControlMode_PeakConstrainedVBR &&
            codec_read_uint(transform.Get(), CODECAPI_AVEncCommonMaxBitRate) == bitrate;
    }
    bool confirms_quality() const {
        return codec_read_uint(transform.Get(), CODECAPI_AVEncCommonRateControlMode) ==
            eAVEncCommonRateControlMode_Quality && codec_read_qp(transform.Get()) == quality_qp;
    }
    void configure(UINT bitrate, settings_probe probe){
        settings=0;
        ComPtr<IMFAttributes> attributes;check(transform->GetAttributes(&attributes),"encoder attributes");
        UINT32 async=0;attributes->GetUINT32(MF_TRANSFORM_ASYNC,&async);
        if(async){check(attributes->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK,TRUE),"unlock async MFT");check(transform.As(&events),"encoder events");event_pump.Attach(new mft_events(events.Get()));}
        if(hardware){UINT32 aware=0;check(attributes->GetUINT32(MF_SA_D3D11_AWARE,&aware),"encoder D3D11 aware");if(!aware)check(MF_E_UNSUPPORTED_D3D_TYPE,"encoder lacks D3D11 texture support");
            UINT token=0;check(MFCreateDXGIDeviceManager(&token,&manager),"MFCreateDXGIDeviceManager");check(manager->ResetDevice(capture->graphics.device.Get(),token),"ResetDevice");check(transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER,reinterpret_cast<ULONG_PTR>(manager.Get())),"encoder D3D manager");
            manager_bound=true;
            check(capture->graphics.device.As(&video),"ID3D11VideoDevice");check(capture->graphics.commands.As(&video_commands),"ID3D11VideoContext");
            D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
            desc.InputFrameFormat=D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
            desc.InputWidth=desc.OutputWidth=width;
            desc.InputHeight=desc.OutputHeight=height;
            if(capture->texture){
                D3D11_TEXTURE2D_DESC texture{};
                capture->texture->GetDesc(&texture);
                desc.InputWidth=texture.Width;
                desc.InputHeight=texture.Height;
            }
            if(desc.InputWidth<width||desc.InputHeight<height)check(E_INVALIDARG,"GPU encoder cannot upscale capture");
            input_width=desc.InputWidth;
            input_height=desc.InputHeight;
            desc.InputFrameRate=desc.OutputFrameRate={fps,1};
            desc.Usage=D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
            check(video->CreateVideoProcessorEnumerator(&desc,&enumerator),"video processor enumerator");check(video->CreateVideoProcessor(enumerator.Get(),0,&processor),"video processor BGRA to NV12");
            if(input_width==width&&input_height==height)init_hlsl_color();
            D3D11_QUERY_DESC query{D3D11_QUERY_TIMESTAMP_DISJOINT,0};check(capture->graphics.device->CreateQuery(&query,&disjoint),"encode disjoint query");query.Query=D3D11_QUERY_TIMESTAMP;
            for(auto target : {std::addressof(upload_start),std::addressof(upload_end),std::addressof(color_start),std::addressof(color_end)})check(capture->graphics.device->CreateQuery(&query,target->ReleaseAndGetAddressOf()),"encode timestamp query");
        }
        if(SUCCEEDED(codec_property(transform.Get(),CODECAPI_AVLowLatencyMode,1,true)))settings|=1; if(SUCCEEDED(codec_property(transform.Get(),CODECAPI_AVEncMPVDefaultBPictureCount,0)))settings|=2;
        if (diagnostic_slice_rows != 0) {
            diagnostic_slice_mode_status = codec_property(transform.Get(), CODECAPI_AVEncSliceControlMode, 2);
            diagnostic_slice_size_status = SUCCEEDED(diagnostic_slice_mode_status)
                ? codec_property(transform.Get(), CODECAPI_AVEncSliceControlSize, diagnostic_slice_rows) : E_NOTIMPL;
        }
        // A VBR stream needs a verified peak. Leave CBR as the fallback when
        // either property is unsupported or when the driver changes the value.
        peak_vbr = false;
        if (rate_control == 2) {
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
        if(SUCCEEDED(rate_mode_status))settings|=4;
        rate_mean_status=quality_mode ? E_NOTIMPL : codec_property(transform.Get(),CODECAPI_AVEncCommonMeanBitRate,bitrate);
        // Use a 3-second GOP (capped at [fps, 300]) so 1Hz IDR frames do not periodically starve CBR text P-frames.
        const UINT default_gop = std::min(fps * 3u, 300u);
        const UINT requested_gop = gop_seconds == 0 ? default_gop : fps * gop_seconds;
        HRESULT gop_status = codec_property(transform.Get(), CODECAPI_AVEncMPVGOPSize, requested_gop);
        if (FAILED(gop_status) && requested_gop != default_gop)
            gop_status = codec_property(transform.Get(), CODECAPI_AVEncMPVGOPSize, default_gop);
        auto output=video_type(hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264,width,height,fps);check(output->SetUINT32(MF_MT_AVG_BITRATE,bitrate),"bitrate");
        if (hevc) {
            check(output->SetUINT32(MF_MT_MPEG2_PROFILE,eAVEncH265VProfile_Main_420_8),"HEVC Main profile");
            check(transform->SetOutputType(0,output.Get(),0),"encoder output HEVC");
        } else {
            // Prefer High Profile for sharp strokes, falling back to Main if rejected.
            check(output->SetUINT32(MF_MT_MPEG2_PROFILE,eAVEncH264VProfile_High),"H264 High profile");
            if (FAILED(transform->SetOutputType(0,output.Get(),0))) {
                check(output->SetUINT32(MF_MT_MPEG2_PROFILE,eAVEncH264VProfile_Main),"H264 Main profile");
                check(transform->SetOutputType(0,output.Get(),0),"encoder output H264");
            }
        }
        auto input=video_type(MFVideoFormat_NV12,width,height,fps);check(input->SetUINT32(MF_MT_VIDEO_PRIMARIES,MFVideoPrimaries_BT709),"primaries");check(input->SetUINT32(MF_MT_YUV_MATRIX,MFVideoTransferMatrix_BT709),"matrix");check(input->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE,MFNominalRange_16_235),"range");check(transform->SetInputType(0,input.Get(),0),"encoder input NV12");
        if (probe == settings_probe::changed_gop) {
            check(codec_property(transform.Get(), CODECAPI_AVEncMPVGOPSize, requested_gop + 1), "inject changed GOP");
            if (codec_read_uint(transform.Get(), CODECAPI_AVEncMPVGOPSize) != requested_gop + 1)
                check(MF_E_INVALIDMEDIATYPE, "probe requires changed GOP readback");
        }
        auto active_gop = codec_read_uint(transform.Get(), CODECAPI_AVEncMPVGOPSize);
        if (requested_gop != default_gop && active_gop != requested_gop && active_gop != default_gop) {
            gop_status = codec_property(transform.Get(), CODECAPI_AVEncMPVGOPSize, default_gop);
            active_gop = codec_read_uint(transform.Get(), CODECAPI_AVEncMPVGOPSize);
        }
        if (SUCCEEDED(gop_status) && (active_gop == requested_gop || active_gop == default_gop))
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
        if(event_pump)event_pump->start();
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING,0),"begin encoder streaming");
        streaming=true;
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM,0),"start encoder stream");
    }
    MediaEventType event_until(ULONGLONG deadline){return event_pump->next(deadline);}
    static unsigned hevc_nal_flags(const std::vector<uint8_t>& data) {
        unsigned flags=0;
        for (size_t i=0;i+4<data.size();++i) {
            if (data[i]!=0 || data[i+1]!=0 || data[i+2]!=1) continue;
            const auto type=(data[i+3]>>1)&63;
            if (type>=32 && type<=34) flags|=1u<<(type-32);
            if (type>=16 && type<=21) flags|=8;
        }
        return flags;
    }
    void prepare_hevc_access_unit(int* key) {
        const auto flags=hevc_nal_flags(encoded);
        *key=(flags&8)!=0;
        if (!hevc_started && !*key)
            check(MF_E_INVALID_STREAM_DATA,"HEVC did not start with a random access picture");
        if (*key && (flags&7)!=7) {
            ComPtr<IMFMediaType> type;
            check(transform->GetOutputCurrentType(0,&type),"HEVC output media type");
            UINT bytes=0;
            check(type->GetBlobSize(MF_MT_MPEG_SEQUENCE_HEADER,&bytes),"HEVC parameter sets unavailable");
            if (bytes>65536) check(MF_E_INVALID_STREAM_DATA,"HEVC sequence header too large");
            std::vector<uint8_t> header(bytes);
            check(type->GetBlob(MF_MT_MPEG_SEQUENCE_HEADER,header.data(),bytes,nullptr),"HEVC sequence header");
            if (((flags|hevc_nal_flags(header))&7)!=7)
                check(MF_E_INVALID_STREAM_DATA,"HEVC random access picture lacks Annex B parameter sets");
            encoded.insert(encoded.begin(),header.begin(),header.end());
        }
        hevc_started=true;
    }
    HRESULT encode(IMFSample* sample,int64_t time,bool force,const uint8_t** data,UINT* bytes,int* key,int64_t* output_time){
        lifetime.verify();*bytes=0;*data=nullptr;*key=0;
        if(force)codec_property(transform.Get(),CODECAPI_AVEncVideoForceKeyFrame,1);
        check(sample->SetSampleTime(time),"sample time");check(sample->SetSampleDuration(10000000/fps),"sample duration");
        ULONGLONG deadline=GetTickCount64()+2000;
        auto wait_start=ticks();
        if(events&&!input_ready){while(event_until(deadline)!=METransformNeedInput){} }input_ready=false;timing.input_wait_ms=elapsed_ms(wait_start);auto submit_start=ticks();
        check(transform->ProcessInput(0,sample,0),"encoder ProcessInput");timing.submit_ms=elapsed_ms(submit_start);auto output_wait_start=ticks();
        if(events){while(true){auto type=event_until(deadline);if(type==METransformNeedInput)input_ready=true;if(type==METransformHaveOutput)break;} }
        ComPtr<IMFSample> output;
        for(int attempt=0;attempt<2;++attempt){try{output=transform_output(transform.Get());break;}catch(failure e){
            if(e.hr==MF_E_TRANSFORM_STREAM_CHANGE){ComPtr<IMFMediaType> type;check(transform->GetOutputAvailableType(0,0,&type),"encoder changed output type");check(transform->SetOutputType(0,type.Get(),0),"encoder accept output change");
                if(events){while(true){auto event=event_until(deadline);if(event==METransformNeedInput)input_ready=true;if(event==METransformHaveOutput)break;}}continue;}
            if(e.hr==MF_E_TRANSFORM_NEED_MORE_INPUT && !hevc)return S_FALSE;throw;}}
        timing.output_wait_ms=elapsed_ms(output_wait_start);if(!output)return S_FALSE;auto pack_start=ticks();
        ComPtr<IMFMediaBuffer> buffer;check(output->ConvertToContiguousBuffer(&buffer),"encoded contiguous buffer");BYTE* p=nullptr;DWORD n=0;check(buffer->Lock(&p,nullptr,&n),"encoded Lock");
        try{encoded.assign(p,p+n);}catch(...){buffer->Unlock();throw;}check(buffer->Unlock(),"encoded Unlock");UINT32 clean=0;output->GetUINT32(MFSampleExtension_CleanPoint,&clean);*key=clean!=0;check(output->GetSampleTime(output_time),"encoded timestamp");
        if (hevc) {
            if (*output_time!=time) check(MF_E_INVALID_STREAM_DATA,"HEVC encoder reordered the frame");
            prepare_hevc_access_unit(key);
        }
        *data=encoded.data();*bytes=static_cast<UINT>(encoded.size());timing.pack_ms=elapsed_ms(pack_start);return S_OK;
    }
    UINT input_width=0,input_height=0;
    // The view retains its texture. Rebuild on capture resource replacement.
    ComPtr<ID3D11VideoProcessorInputView> processor_input;
    ID3D11Texture2D* processor_source = nullptr;
    bool processor_configured = false;
    std::array<nv12_input, 4> input_surfaces;
    uint32_t input_surfaces_created = 0;

    ComPtr<IMFSample> prepare_input(nv12_input& slot) {
        auto* device = capture->graphics.device.Get();
        if (!slot.texture) {
            D3D11_TEXTURE2D_DESC desc{};
            desc.Width = width; desc.Height = height; desc.MipLevels = desc.ArraySize = 1;
            desc.Format = DXGI_FORMAT_NV12; desc.SampleDesc.Count = 1; desc.BindFlags = D3D11_BIND_RENDER_TARGET;
            check(device->CreateTexture2D(&desc, nullptr, &slot.texture), "NV12 input texture");
            ++input_surfaces_created;
        }
        if (hlsl_color && !slot.uv) {
            D3D11_RENDER_TARGET_VIEW_DESC view{};
            view.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
            view.Format = DXGI_FORMAT_R8_UNORM;
            check(device->CreateRenderTargetView(slot.texture.Get(), &view, slot.y.ReleaseAndGetAddressOf()), "NV12 Y RTV");
            view.Format = DXGI_FORMAT_R8G8_UNORM;
            check(device->CreateRenderTargetView(slot.texture.Get(), &view, &slot.uv), "NV12 UV RTV");
        } else if (!hlsl_color && !slot.output) {
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC view{};
            view.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            check(video->CreateVideoProcessorOutputView(slot.texture.Get(), enumerator.Get(), &view, &slot.output), "NV12 processor output");
        }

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

    ComPtr<IMFSample> gpu_sample(){
        if(!capture||!capture->texture)check(E_UNEXPECTED,"capture before GPU encode");
        auto setup_start=ticks();D3D11_TEXTURE2D_DESC source{};capture->texture->GetDesc(&source);if(source.Width!=input_width||source.Height!=input_height)check(DXGI_ERROR_ACCESS_LOST,"encoder capture dimensions changed");
        // A driver can retain more samples than the cache. Keep the cache
        // bounded and use a transient surface if all four are still busy.
        nv12_input transient;
        nv12_input* slot = &transient;
        for (auto& candidate : input_surfaces) {
            if (!candidate.recycle) {
                candidate.recycle = Microsoft::WRL::Make<nv12_recycle>();
                check(candidate.recycle ? S_OK : E_OUTOFMEMORY, "NV12 recycle callback");
            }
            if (!candidate.recycle->busy.exchange(true)) { slot = &candidate; break; }
        }
        ComPtr<IMFSample> sample;
        try { sample = prepare_input(*slot); }
        catch (...) {
            if (slot->recycle) slot->recycle->busy.store(false);
            throw;
        }
        if(hlsl_color){
            auto* dev=capture->graphics.device.Get();
            auto* ctx=capture->graphics.commands.Get();
            ID3D11Texture2D* src_tex=capture->texture.Get();
            if(!(source.BindFlags&D3D11_BIND_SHADER_RESOURCE)){
                if(!readable_bgra){
                    D3D11_TEXTURE2D_DESC rd=source;rd.BindFlags=D3D11_BIND_SHADER_RESOURCE;rd.Usage=D3D11_USAGE_DEFAULT;rd.CPUAccessFlags=0;rd.MiscFlags=0;
                    check(dev->CreateTexture2D(&rd,nullptr,&readable_bgra),"readable BGRA texture");
                }
                ctx->CopyResource(readable_bgra.Get(),src_tex);
                src_tex=readable_bgra.Get();
            }
            if(cached_bgra_tex!=src_tex||!cached_bgra_srv){
                cached_bgra_srv.Reset();
                check(dev->CreateShaderResourceView(src_tex,nullptr,&cached_bgra_srv),"encoder BGRA SRV");
                cached_bgra_tex=src_tex;
            }
            timing.surface_setup_ms=elapsed_ms(setup_start);
            auto color_submit_start=ticks();
            if(profile_open)ctx->End(color_start.Get());
            ctx->OMSetBlendState(nullptr,nullptr,0xffffffff);
            ctx->IASetInputLayout(nullptr);
            ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->VSSetShader(color_vs.Get(),nullptr,0);
            ctx->RSSetState(color_rs.Get());
            ID3D11Buffer* cb=color_cb.Get();
            ctx->PSSetConstantBuffers(0,1,&cb);
            ID3D11ShaderResourceView* srv=cached_bgra_srv.Get();
            ID3D11RenderTargetView* rtv=slot->y.Get();
            ctx->OMSetRenderTargets(1,&rtv,nullptr);
            ctx->PSSetShaderResources(0,1,&srv);
            ctx->PSSetShader(encode_y_ps.Get(),nullptr,0);
            D3D11_VIEWPORT vpy{0.0f,0.0f,static_cast<float>(width),static_cast<float>(height),0.0f,1.0f};
            ctx->RSSetViewports(1,&vpy);
            ctx->Draw(3,0);
            rtv=slot->uv.Get();
            ctx->OMSetRenderTargets(1,&rtv,nullptr);
            ctx->PSSetShader(encode_uv_ps.Get(),nullptr,0);
            D3D11_VIEWPORT vpuv{0.0f,0.0f,static_cast<float>(width/2),static_cast<float>(height/2),0.0f,1.0f};
            ctx->RSSetViewports(1,&vpuv);
            ctx->Draw(3,0);
            ID3D11ShaderResourceView* null_srv=nullptr;
            ctx->PSSetShaderResources(0,1,&null_srv);
            ctx->OMSetRenderTargets(0,nullptr,nullptr);
            if(profile_open){ctx->End(color_end.Get());ctx->End(disjoint.Get());profile_open=false;profile_pending=true;}
            timing.color_submit_ms=elapsed_ms(color_submit_start);
        }else{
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
                RECT source_area{0,0,static_cast<LONG>(input_width),static_cast<LONG>(input_height)};
                RECT output_area{0,0,static_cast<LONG>(width),static_cast<LONG>(height)};
                video_commands->VideoProcessorSetStreamSourceRect(processor.Get(),0,TRUE,&source_area);
                video_commands->VideoProcessorSetStreamDestRect(processor.Get(),0,TRUE,&output_area);
                video_commands->VideoProcessorSetOutputTargetRect(processor.Get(),TRUE,&output_area);
                D3D11_VIDEO_PROCESSOR_COLOR_SPACE rgb{};rgb.RGB_Range=0;rgb.YCbCr_Matrix=1;rgb.Nominal_Range=2;
                D3D11_VIDEO_PROCESSOR_COLOR_SPACE yuv{};yuv.YCbCr_Matrix=1;yuv.Nominal_Range=1;
                video_commands->VideoProcessorSetStreamColorSpace(processor.Get(),0,&rgb);video_commands->VideoProcessorSetOutputColorSpace(processor.Get(),&yuv);
                processor_configured = true;
            }
            D3D11_VIDEO_PROCESSOR_STREAM stream{};stream.Enable=TRUE;stream.pInputSurface=processor_input.Get();timing.surface_setup_ms=elapsed_ms(setup_start);auto color_submit_start=ticks();if(profile_open)capture->graphics.commands->End(color_start.Get());check(video_commands->VideoProcessorBlt(processor.Get(),slot->output.Get(),0,1,&stream),"GPU BGRA -> NV12");if(profile_open){capture->graphics.commands->End(color_end.Get());capture->graphics.commands->End(disjoint.Get());profile_open=false;profile_pending=true;}timing.color_submit_ms=elapsed_ms(color_submit_start);
        }
        return sample;
    }
};
struct decoder_context {
    resource_counter tracked{2};
    rd_decode_timing timing{};
    runtime lifetime;UINT width,height,coded_width=0,coded_height=0;LONG stride=0;bool hevc,hardware,hlsl_decode=false,hlsl_checked=false;ComPtr<IMFTransform> transform;gpu graphics;
    ComPtr<IMFDXGIDeviceManager> manager;ComPtr<ID3D11VideoDevice> video;ComPtr<ID3D11VideoContext> video_commands;
    ComPtr<ID3D11VideoProcessorEnumerator> enumerator;ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11Texture2D> converted,staging,nv12_copy;
    ComPtr<ID3D11RenderTargetView> converted_rtv;
    ComPtr<ID3D11ShaderResourceView> nv12_copy_y,nv12_copy_uv;
    ComPtr<ID3D11VertexShader> decode_vs;ComPtr<ID3D11PixelShader> decode_ps;
    ComPtr<ID3D11Buffer> decode_cb;ComPtr<ID3D11RasterizerState> decode_rs;
    std::vector<uint16_t> luma_sums;
    UINT copy_w=0,copy_h=0;
    decoder_context(UINT w,UINT h,bool gpu_decode,bool use_hevc=false):width(w),height(h),hevc(use_hevc),hardware(gpu_decode){
        if (hevc) {
            MFT_REGISTER_TYPE_INFO input{MFMediaType_Video,MFVideoFormat_HEVC};
            IMFActivate** activations=nullptr;
            UINT count=0;
            check(MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER,MFT_ENUM_FLAG_SYNCMFT|MFT_ENUM_FLAG_SORTANDFILTER,
                &input,nullptr,&activations,&count),"enumerate HEVC decoder");
            struct activation_list{IMFActivate** p;UINT n;~activation_list(){for(UINT i=0;i<n;++i)p[i]->Release();CoTaskMemFree(p);}} list{activations,count};
            for (UINT i=0;i<count && !transform;++i)
                activations[i]->ActivateObject(IID_PPV_ARGS(&transform));
            if (!transform) check(MF_E_TOPO_CODEC_NOT_FOUND,"HEVC decoder unavailable");
        } else check(CoCreateInstance(CLSID_CMSH264DecoderMFT,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&transform)),"H264 decoder");
        if(hardware){graphics.create();ComPtr<IMFAttributes> attributes;check(transform->GetAttributes(&attributes),"decoder attributes");UINT32 aware=0;check(attributes->GetUINT32(MF_SA_D3D11_AWARE,&aware),"decoder D3D11 aware");if(!aware)check(MF_E_UNSUPPORTED_D3D_TYPE,"decoder lacks D3D11 support");
            if (hevc) check(attributes->SetUINT32(MF_LOW_LATENCY,TRUE),"HEVC low latency attribute");
            UINT token=0;check(MFCreateDXGIDeviceManager(&token,&manager),"decoder device manager");check(manager->ResetDevice(graphics.device.Get(),token),"decoder ResetDevice");check(transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER,reinterpret_cast<ULONG_PTR>(manager.Get())),"decoder D3D manager");
            ComPtr<IMFAttributes> out_attr;if(SUCCEEDED(transform->GetOutputStreamAttributes(0,&out_attr))&&out_attr){UINT32 binds=0;out_attr->GetUINT32(MF_SA_D3D11_BINDFLAGS,&binds);out_attr->SetUINT32(MF_SA_D3D11_BINDFLAGS,binds|D3D11_BIND_SHADER_RESOURCE);}
        }
        // Inbox H264 decoder uses VT_UI4, unlike the encoder's VT_BOOL (documented exception).
        codec_property(transform.Get(),CODECAPI_AVLowLatencyMode,1,hevc);
        if (hevc) {
            ComPtr<ID3D11VideoDevice> device;
            check(graphics.device.As(&device),"HEVC video device");
            // D3D11_DECODER_PROFILE_HEVC_VLD_MAIN is declared in d3d11.h.
            constexpr GUID main_profile{0x5b11d51b,0x2f4c,0x4452,{0xbc,0xc3,0x09,0xf2,0xa1,0x16,0x0c,0xc0}};
            D3D11_VIDEO_DECODER_DESC desc{main_profile,w,h,DXGI_FORMAT_NV12};
            UINT configs=0;
            check(device->GetVideoDecoderConfigCount(&desc,&configs),"HEVC DXVA configuration");
            if (!configs) check(MF_E_UNSUPPORTED_D3D_TYPE,"HEVC DXVA unavailable at this size");
        }
        auto input=video_type(hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264,w,h,30);
        if (hevc) check(input->SetUINT32(MF_MT_MPEG2_PROFILE,eAVEncH265VProfile_Main_420_8),"HEVC decoder profile");
        check(transform->SetInputType(0,input.Get(),0),"decoder input type");
        select_output();start(transform.Get());
    }
    ~decoder_context(){shutdown(transform.Get());}
    void init_hlsl_decode(const D3D11_TEXTURE2D_DESC& source){
        if(hlsl_checked&&copy_w==source.Width&&copy_h==source.Height)return;
        hlsl_checked=true;hlsl_decode=false;
        auto* dev=graphics.device.Get();
        if(!converted){
            D3D11_TEXTURE2D_DESC desc{};desc.Width=width;desc.Height=height;desc.MipLevels=desc.ArraySize=1;desc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;desc.SampleDesc.Count=1;desc.BindFlags=D3D11_BIND_RENDER_TARGET;
            check(dev->CreateTexture2D(&desc,nullptr,&converted),"decoder BGRA texture");
            desc.BindFlags=0;desc.Usage=D3D11_USAGE_STAGING;desc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
            check(dev->CreateTexture2D(&desc,nullptr,&staging),"WPF readback staging");
        }
        if(!converted_rtv&&FAILED(dev->CreateRenderTargetView(converted.Get(),nullptr,&converted_rtv)))return;
        if(!decode_vs){
            if(FAILED(dev->CreateVertexShader(codec_vs_bytecode,sizeof(codec_vs_bytecode),nullptr,&decode_vs)))return;
            if(FAILED(dev->CreatePixelShader(codec_decode_bgra_bytecode,sizeof(codec_decode_bgra_bytecode),nullptr,&decode_ps)))return;
            int cb_data[4]={static_cast<int>(width),static_cast<int>(height),0,0};
            D3D11_BUFFER_DESC bd{};bd.ByteWidth=16;bd.Usage=D3D11_USAGE_IMMUTABLE;bd.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
            D3D11_SUBRESOURCE_DATA init{cb_data,0,0};
            if(FAILED(dev->CreateBuffer(&bd,&init,&decode_cb)))return;
            D3D11_RASTERIZER_DESC rs{};rs.FillMode=D3D11_FILL_SOLID;rs.CullMode=D3D11_CULL_NONE;rs.DepthClipEnable=TRUE;
            if(FAILED(dev->CreateRasterizerState(&rs,&decode_rs)))return;
        }
        nv12_copy_y.Reset();nv12_copy_uv.Reset();nv12_copy.Reset();
        D3D11_TEXTURE2D_DESC nd{};nd.Width=source.Width;nd.Height=source.Height;nd.MipLevels=nd.ArraySize=1;nd.Format=DXGI_FORMAT_NV12;nd.SampleDesc.Count=1;nd.BindFlags=D3D11_BIND_SHADER_RESOURCE;
        if(FAILED(dev->CreateTexture2D(&nd,nullptr,&nv12_copy)))return;
        D3D11_SHADER_RESOURCE_VIEW_DESC sy{},suv{};
        sy.Format=DXGI_FORMAT_R8_UNORM;sy.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D;sy.Texture2D.MipLevels=1;
        suv.Format=DXGI_FORMAT_R8G8_UNORM;suv.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D;suv.Texture2D.MipLevels=1;
        if(FAILED(dev->CreateShaderResourceView(nv12_copy.Get(),&sy,&nv12_copy_y))||FAILED(dev->CreateShaderResourceView(nv12_copy.Get(),&suv,&nv12_copy_uv)))return;
        copy_w=source.Width;copy_h=source.Height;hlsl_decode=true;
    }
    void gpu_pixels(IMFMediaBuffer* buffer,uint8_t* bgra){
        auto conversion_start=ticks();
        ComPtr<IMFDXGIBuffer> surface;check(buffer->QueryInterface(IID_PPV_ARGS(&surface)),"GPU decode must return DXGI texture");
        ComPtr<ID3D11Texture2D> texture;check(surface->GetResource(IID_PPV_ARGS(&texture)),"decoder texture");UINT subresource=0;check(surface->GetSubresourceIndex(&subresource),"decoder subresource");
        D3D11_TEXTURE2D_DESC source{};texture->GetDesc(&source);
        init_hlsl_decode(source);
        if(hlsl_decode){
            auto* dev=graphics.device.Get();
            auto* ctx=graphics.commands.Get();
            ComPtr<ID3D11ShaderResourceView> y_srv,uv_srv;
            if(source.BindFlags&D3D11_BIND_SHADER_RESOURCE){
                D3D11_SHADER_RESOURCE_VIEW_DESC sy{},suv{};
                sy.Format=DXGI_FORMAT_R8_UNORM;suv.Format=DXGI_FORMAT_R8G8_UNORM;
                if(source.ArraySize>1){
                    sy.ViewDimension=suv.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
                    sy.Texture2DArray.MipLevels=suv.Texture2DArray.MipLevels=1;
                    sy.Texture2DArray.FirstArraySlice=suv.Texture2DArray.FirstArraySlice=subresource;
                    sy.Texture2DArray.ArraySize=suv.Texture2DArray.ArraySize=1;
                }else{
                    sy.ViewDimension=suv.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D;
                    sy.Texture2D.MipLevels=suv.Texture2D.MipLevels=1;
                }
                if(FAILED(dev->CreateShaderResourceView(texture.Get(),&sy,&y_srv))||FAILED(dev->CreateShaderResourceView(texture.Get(),&suv,&uv_srv))){y_srv.Reset();uv_srv.Reset();}
            }
            if(!y_srv||!uv_srv){
                ctx->CopySubresourceRegion(nv12_copy.Get(),0,0,0,0,texture.Get(),subresource,nullptr);
                y_srv=nv12_copy_y;uv_srv=nv12_copy_uv;
            }
            ctx->OMSetBlendState(nullptr,nullptr,0xffffffff);
            ctx->IASetInputLayout(nullptr);
            ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->VSSetShader(decode_vs.Get(),nullptr,0);
            ctx->PSSetShader(decode_ps.Get(),nullptr,0);
            ctx->RSSetState(decode_rs.Get());
            ID3D11Buffer* cb=decode_cb.Get();
            ctx->PSSetConstantBuffers(0,1,&cb);
            ID3D11RenderTargetView* rtv=converted_rtv.Get();
            ctx->OMSetRenderTargets(1,&rtv,nullptr);
            ID3D11ShaderResourceView* srvs[2]={y_srv.Get(),uv_srv.Get()};
            ctx->PSSetShaderResources(0,2,srvs);
            D3D11_VIEWPORT vp{0.0f,0.0f,static_cast<float>(width),static_cast<float>(height),0.0f,1.0f};
            ctx->RSSetViewports(1,&vp);
            ctx->Draw(3,0);
            ID3D11ShaderResourceView* empty[2]={nullptr,nullptr};
            ctx->PSSetShaderResources(0,2,empty);
            ctx->OMSetRenderTargets(0,nullptr,nullptr);
        }else{
            if(!processor){check(graphics.device.As(&video),"decoder video device");check(graphics.commands.As(&video_commands),"decoder video commands");
                D3D11_VIDEO_PROCESSOR_CONTENT_DESC content{};content.InputFrameFormat=D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;content.InputWidth=source.Width;content.InputHeight=source.Height;content.OutputWidth=width;content.OutputHeight=height;content.InputFrameRate=content.OutputFrameRate={30,1};content.Usage=D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
                check(video->CreateVideoProcessorEnumerator(&content,&enumerator),"decoder processor enumerator");check(video->CreateVideoProcessor(enumerator.Get(),0,&processor),"decoder NV12 -> BGRA processor");
            }
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC in{};in.ViewDimension=D3D11_VPIV_DIMENSION_TEXTURE2D;in.Texture2D.ArraySlice=subresource;
            ComPtr<ID3D11VideoProcessorInputView> input;check(video->CreateVideoProcessorInputView(texture.Get(),enumerator.Get(),&in,&input),"decoder processor input");
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC out{};out.ViewDimension=D3D11_VPOV_DIMENSION_TEXTURE2D;ComPtr<ID3D11VideoProcessorOutputView> output;check(video->CreateVideoProcessorOutputView(converted.Get(),enumerator.Get(),&out,&output),"decoder processor output");
            RECT area{0,0,static_cast<LONG>(width),static_cast<LONG>(height)};video_commands->VideoProcessorSetStreamSourceRect(processor.Get(),0,TRUE,&area);video_commands->VideoProcessorSetStreamDestRect(processor.Get(),0,TRUE,&area);video_commands->VideoProcessorSetOutputTargetRect(processor.Get(),TRUE,&area);
            D3D11_VIDEO_PROCESSOR_COLOR_SPACE yuv{};yuv.YCbCr_Matrix=1;yuv.Nominal_Range=1;D3D11_VIDEO_PROCESSOR_COLOR_SPACE rgb{};rgb.YCbCr_Matrix=1;rgb.Nominal_Range=2;video_commands->VideoProcessorSetStreamColorSpace(processor.Get(),0,&yuv);video_commands->VideoProcessorSetOutputColorSpace(processor.Get(),&rgb);
            D3D11_VIDEO_PROCESSOR_STREAM stream{};stream.Enable=TRUE;stream.pInputSurface=input.Get();check(video_commands->VideoProcessorBlt(processor.Get(),output.Get(),0,1,&stream),"GPU NV12 -> BGRA");
        }
        timing.conversion_ms=elapsed_ms(conversion_start);auto readback_start=ticks();graphics.commands->CopyResource(staging.Get(),converted.Get());D3D11_MAPPED_SUBRESOURCE mapped{};check(graphics.commands->Map(staging.Get(),0,D3D11_MAP_READ,0,&mapped),"WPF readback Map");
        for(UINT y=0;y<height;++y)memcpy(bgra+static_cast<size_t>(y)*width*4,static_cast<uint8_t*>(mapped.pData)+y*mapped.RowPitch,width*4);graphics.commands->Unmap(staging.Get(),0);timing.readback_ms=elapsed_ms(readback_start);timing.readback_bytes=static_cast<uint64_t>(width)*height*4;
    }
    void select_output(){for(DWORD i=0;;++i){ComPtr<IMFMediaType> type;check(transform->GetOutputAvailableType(0,i,&type),"decoder output enumeration");GUID subtype;check(type->GetGUID(MF_MT_SUBTYPE,&subtype),"decoder subtype");if(subtype!=MFVideoFormat_NV12)continue;UINT w=0,h=0;check(MFGetAttributeSize(type.Get(),MF_MT_FRAME_SIZE,&w,&h),"decoder dimensions");
        // H264 macroblock padding (e.g. 1080 displayed in a 1088-line NV12 surface) is not a resolution change.
        if(w<width||h<height||w-width>31||h-height>31)check(MF_E_INVALIDMEDIATYPE,"decoder resolution mismatch");
        MFVideoArea aperture{};UINT size=0;HRESULT area=type->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE,reinterpret_cast<UINT8*>(&aperture),sizeof(aperture),&size);
        if(SUCCEEDED(area)&&(aperture.OffsetX.value||aperture.OffsetY.value||aperture.Area.cx!=static_cast<LONG>(width)||aperture.Area.cy!=static_cast<LONG>(height)))check(MF_E_INVALIDMEDIATYPE,"unsupported decoder display aperture");
        coded_width=w;coded_height=h;UINT32 pitch=w;type->GetUINT32(MF_MT_DEFAULT_STRIDE,&pitch);stride=static_cast<LONG>(pitch);check(transform->SetOutputType(0,type.Get(),0),"decoder output NV12");return;}}
    bool discontinuity=false;
    void flush() {
        lifetime.verify();
        check(transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH,0),"flush H264 decoder");
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM,0),"restart H264 decoder stream");
        discontinuity=true;
    }
    ComPtr<IMFSample> decode_sample(const uint8_t* data,UINT bytes,int64_t time){
        lifetime.verify();timing={};auto submit_start=ticks();auto input=sample_buffer(bytes);ComPtr<IMFMediaBuffer> buffer;check(input->GetBufferByIndex(0,&buffer),"input buffer");BYTE* p;check(buffer->Lock(&p,nullptr,nullptr),"input Lock");memcpy(p,data,bytes);buffer->Unlock();check(buffer->SetCurrentLength(bytes),"input length");check(input->SetSampleTime(time),"decode time");check(input->SetSampleDuration(333333),"decode duration");
        if(discontinuity)check(input->SetUINT32(MFSampleExtension_Discontinuity,TRUE),"decoder sample discontinuity");
        check(transform->ProcessInput(0,input.Get(),0),"decoder ProcessInput");discontinuity=false;timing.submit_ms=elapsed_ms(submit_start);auto output_start=ticks();
        ComPtr<IMFSample> output;for(int attempt=0;attempt<2;++attempt){try{output=transform_output(transform.Get());break;}catch(failure e){if(e.hr==MF_E_TRANSFORM_STREAM_CHANGE){select_output();continue;}if(e.hr==MF_E_TRANSFORM_NEED_MORE_INPUT)return nullptr;throw;}}
        if (hevc && output) {
            LONGLONG decoded_time=0;
            check(output->GetSampleTime(&decoded_time),"HEVC decoded timestamp");
            if (decoded_time!=time) check(MF_E_INVALID_STREAM_DATA,"HEVC decoder reordered the frame");
        }
        timing.output_ms=elapsed_ms(output_start);return output;
    }
    HRESULT decode(const uint8_t* data,UINT bytes,int64_t time,uint8_t* bgra,UINT capacity){
        if(capacity!=static_cast<uint64_t>(width)*height*4)check(E_INVALIDARG,"decoder capacity");auto total_start=ticks();
        auto output=decode_sample(data,bytes,time);
        if(!output)return S_FALSE;BYTE* p=nullptr;ComPtr<IMFMediaBuffer> pixels;
        if(hardware){check(output->GetBufferByIndex(0,&pixels),"GPU decoder buffer");gpu_pixels(pixels.Get(),bgra);timing.total_ms=elapsed_ms(total_start);return S_OK;}
        check(output->ConvertToContiguousBuffer(&pixels),"decoder contiguous buffer");
        const auto convert=[&](LONG pitch){
            const auto conversion_start=ticks();
            nv12_bgra(p,pitch,bgra,width,height,coded_height,luma_sums);
            timing.conversion_ms=elapsed_ms(conversion_start);
        };
        ComPtr<IMF2DBuffer> plane;
        if(SUCCEEDED(pixels.As(&plane))){
            LONG pitch;
            check(plane->Lock2D(&p,&pitch),"Lock2D");
            try{convert(pitch);}catch(...){plane->Unlock2D();throw;}
            plane->Unlock2D();
        }else{
            DWORD length=0;
            check(pixels->Lock(&p,nullptr,&length),"decoder Lock");
            try{
                if(stride<0||length<static_cast<uint64_t>(stride)*coded_height*3/2)check(E_FAIL,"short NV12 output");
                convert(stride);
            }catch(...){pixels->Unlock();throw;}
            pixels->Unlock();
        }
        timing.total_ms=elapsed_ms(total_start);return S_OK;
    }
    HRESULT decode_gpu(const uint8_t* data,UINT bytes,int64_t time,void** frame){
        if(!hardware)check(MF_E_UNSUPPORTED_D3D_TYPE,"GPU surface decode requires D3D11 decoder");auto total_start=ticks();auto sample=decode_sample(data,bytes,time);if(!sample)return S_FALSE;
        auto result=std::make_unique<gpu_frame>();result->sample=sample;result->width=width;result->height=height;
        ComPtr<IMFMediaBuffer> buffer;check(sample->GetBufferByIndex(0,&buffer),"GPU sample buffer");ComPtr<IMFDXGIBuffer> surface;check(buffer.As(&surface),"GPU output must be DXGI surface");
        check(surface->GetResource(IID_PPV_ARGS(&result->texture)),"GPU frame texture");check(surface->GetSubresourceIndex(&result->subresource),"GPU frame subresource");timing.total_ms=elapsed_ms(total_start);*frame=result.release();return S_OK;
    }
};

struct sps_bit_reader {
    std::vector<uint8_t> rbsp;
    size_t pos=0;
    sps_bit_reader(const uint8_t* nalu,size_t len){
        for(size_t i=0;i<len;++i){
            if(i+2<len&&nalu[i]==0&&nalu[i+1]==0&&nalu[i+2]==3){rbsp.push_back(0);rbsp.push_back(0);i+=2;}
            else rbsp.push_back(nalu[i]);
        }
    }
    uint32_t bit(){if(pos/8>=rbsp.size())return 0;uint32_t b=(rbsp[pos/8]>>(7-(pos%8)))&1u;++pos;return b;}
    uint32_t bits(int n){uint32_t v=0;for(int i=0;i<n;++i)v=(v<<1)|bit();return v;}
    uint32_t ue(){int z=0;while(pos/8<rbsp.size()&&bit()==0)++z;return ((1u<<z)-1u)+bits(z);}
};

void parse_h264_sps(const uint8_t* data,size_t len,uint32_t& profile_idc,uint32_t& chroma_format_idc){
    profile_idc=0;chroma_format_idc=0;
    for(size_t i=0;i+4<len;++i){
        size_t sc=0;
        if(data[i]==0&&data[i+1]==0&&data[i+2]==1)sc=3;
        else if(data[i]==0&&data[i+1]==0&&data[i+2]==0&&data[i+3]==1)sc=4;
        if(!sc)continue;
        size_t start_idx=i+sc;if(start_idx>=len)break;
        if((data[start_idx]&0x1f)==7){
            size_t end_idx=len;
            for(size_t j=start_idx+1;j+3<len;++j)if(data[j]==0&&data[j+1]==0&&(data[j+2]==1||(data[j+2]==0&&data[j+3]==1))){end_idx=j;break;}
            sps_bit_reader br(data+start_idx+1,end_idx-(start_idx+1));
            profile_idc=br.bits(8);br.bits(16);br.ue();
            chroma_format_idc=1;
            if(profile_idc==100||profile_idc==110||profile_idc==122||profile_idc==244||profile_idc==44)chroma_format_idc=br.ue();
            return;
        }
    }
}

std::string json_escape(const std::string& s){
    std::ostringstream o;o<<'"';
    for(unsigned char c:s){if(c=='"'||c=='\\')o<<'\\'<<c;else if(c<32)o<<' ';else o<<c;}
    o<<'"';return o.str();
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
    for (bool encoder : {true, false}) for (bool hardware : {true, false}) {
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
    out << '}';
}
}

RD int32_t rd_encoder_set_bitrate(void* encoder, uint32_t bitrate) {
    if (!encoder || bitrate < 100000 || bitrate > 100000000) return E_INVALIDARG;
    auto* context = static_cast<encoder_context*>(encoder);
    // The Host enforces the output budget for fixed QP.
    if (context->quality_mode) return S_OK;
    // Changing only the mean would leave the previous peak in force.
    if (context->peak_vbr) return E_NOTIMPL;
    return context->rate_mean_status = codec_property(context->transform.Get(), CODECAPI_AVEncCommonMeanBitRate, bitrate);
}
RD int32_t rd_encoder_rate_control(void* encoder, uint32_t* mode, uint32_t* mean_bitrate,
    uint32_t* media_bitrate, int32_t* mode_status, int32_t* bitrate_status) {
    if (!encoder || !mode || !mean_bitrate || !media_bitrate || !mode_status || !bitrate_status) return E_INVALIDARG;
    auto* context = static_cast<encoder_context*>(encoder);
    auto* transform = context->transform.Get();
    *mode = codec_read_uint(transform, CODECAPI_AVEncCommonRateControlMode);
    *mean_bitrate = codec_read_uint(transform, CODECAPI_AVEncCommonMeanBitRate);
    *media_bitrate = UINT32_MAX;
    ComPtr<IMFMediaType> output;
    if (SUCCEEDED(transform->GetOutputCurrentType(0, &output))) output->GetUINT32(MF_MT_AVG_BITRATE, media_bitrate);
    *mode_status = context->rate_mode_status;
    *bitrate_status = context->rate_mean_status;
    return S_OK;
}
static int32_t create_video_encoder(bool hevc, void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    int hardware, uint32_t gop_seconds, uint32_t rate_control, uint32_t quality_qp, void** encoder) {
    if (!encoder || !width || !height || (width & 1) || (height & 1) || width > 7680 || height > 4320 ||
        fps < 1 || fps > 144 || bitrate < 100000 || bitrate > 100000000 || gop_seconds > 10 ||
        rate_control > 3 || quality_qp > 51 || (quality_qp != 0 && rate_control != 3)) return E_INVALIDARG;
    *encoder = nullptr;
    return guarded([&] {
        auto instance = std::make_unique<encoder_context>(width, height, fps, gop_seconds, rate_control, quality_qp);
        instance->hevc = hevc;
        instance->initialize(static_cast<capture_context*>(capture), hardware != 0, bitrate);
        *encoder = instance.release();
    });
}
RD int32_t rd_encoder_create_tuned(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    int hardware, uint32_t gop_seconds, uint32_t rate_control, uint32_t quality_qp, void** encoder) {
    return create_video_encoder(false,capture,width,height,fps,bitrate,hardware,gop_seconds,rate_control,quality_qp,encoder);
}
RD int32_t rd_hevc_encoder_create(void* capture, uint32_t width, uint32_t height, uint32_t fps, uint32_t bitrate,
    uint32_t gop_seconds, uint32_t rate_control, uint32_t quality_qp, void** encoder) {
    return create_video_encoder(true,capture,width,height,fps,bitrate,1,gop_seconds,rate_control,quality_qp,encoder);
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
        *frames = codec_read_uint(context.transform.Get(), CODECAPI_AVEncMPVGOPSize);
    });
}
RD int32_t rd_encoder_quality_qp(void* encoder, uint32_t* qp) {
    if (!encoder || !qp) return E_INVALIDARG;
    return guarded([&] {
        auto& context = *static_cast<encoder_context*>(encoder);
        context.lifetime.verify();
        *qp = context.quality_mode ? codec_read_qp(context.transform.Get()) : UINT32_MAX;
    });
}
RD int32_t rd_encoder_frame(void* encoder,int64_t time,int force,const uint8_t** data,uint32_t* bytes,int* key,int64_t* output_time){if(!encoder||!data||!bytes||!key||!output_time)return E_INVALIDARG;HRESULT result=S_OK;HRESULT hr=guarded([&]{auto& e=*static_cast<encoder_context*>(encoder);e.lifetime.verify();if(!e.hardware||!e.capture)check(E_INVALIDARG,"GPU encode requires hardware capture context");e.begin_timing();if(e.profile_open)e.capture->graphics.commands->End(e.upload_end.Get());auto sample=e.gpu_sample();result=e.encode(sample.Get(),time,force!=0,data,bytes,key,output_time);e.finish_timing();});return FAILED(hr)?hr:result;}
RD int32_t rd_encoder_bgra(void* encoder,const uint8_t* data,uint32_t bytes,int64_t time,int force,const uint8_t** output,uint32_t* length,int* key,int64_t* output_time){if(!encoder||!data||!output||!length||!key||!output_time)return E_INVALIDARG;HRESULT result=S_OK;HRESULT hr=guarded([&]{auto& e=*static_cast<encoder_context*>(encoder);e.lifetime.verify();if(bytes!=static_cast<uint64_t>(e.width)*e.height*4)check(E_INVALIDARG,"BGRA encoder input");e.begin_timing();
    if(e.hardware){if(!e.synthetic)check(E_INVALIDARG,"BGRA upload only allowed for explicit synthetic test encoder");if(!e.capture->texture){D3D11_TEXTURE2D_DESC desc{};desc.Width=e.width;desc.Height=e.height;desc.MipLevels=desc.ArraySize=1;desc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;desc.SampleDesc.Count=1;desc.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;check(e.capture->graphics.device->CreateTexture2D(&desc,nullptr,&e.capture->texture),"synthetic BGRA texture");}auto upload_start=ticks();e.capture->graphics.commands->UpdateSubresource(e.capture->texture.Get(),0,nullptr,data,e.width*4,0);e.timing.upload_submit_ms=elapsed_ms(upload_start);e.timing.upload_bytes=bytes;if(e.profile_open)e.capture->graphics.commands->End(e.upload_end.Get());auto sample=e.gpu_sample();result=e.encode(sample.Get(),time,force!=0,output,length,key,output_time);e.finish_timing();return;}
    const auto nv12_bytes=e.width*e.height*3/2;
    auto sample=sample_buffer(nv12_bytes);
    ComPtr<IMFMediaBuffer> buffer;
    check(sample->GetBufferByIndex(0,&buffer),"NV12 buffer");
    BYTE* p;
    check(buffer->Lock(&p,nullptr,nullptr),"NV12 Lock");
    const auto color_start=ticks();
    try{bgra_nv12(data,p,e.width,e.height,e.chroma_scratch);}catch(...){buffer->Unlock();throw;}
    e.timing.color_submit_ms=elapsed_ms(color_start);
    buffer->Unlock();
    check(buffer->SetCurrentLength(nv12_bytes),"NV12 length");
    result=e.encode(sample.Get(),time,force!=0,output,length,key,output_time);
    e.finish_timing();});return FAILED(hr)?hr:result;}
RD void rd_encoder_destroy(void* encoder){delete static_cast<encoder_context*>(encoder);}
RD const char* rd_encoder_name(void* encoder){return encoder?static_cast<encoder_context*>(encoder)->name.c_str():"none";}
RD int32_t rd_decoder_create(uint32_t w,uint32_t h,int hardware,void** decoder){if(!decoder||!w||!h||(w&1)||(h&1)||static_cast<uint64_t>(w)*h>33177600)return E_INVALIDARG;*decoder=nullptr;return guarded([&]{*decoder=new decoder_context(w,h,hardware!=0);});}
RD int32_t rd_hevc_decoder_create(uint32_t w,uint32_t h,void** decoder){
    if(!decoder||w<48||h<48||(w&1)||(h&1)||w>4096||h>2304)return E_INVALIDARG;
    *decoder=nullptr;
    return guarded([&]{*decoder=new decoder_context(w,h,true,true);});
}
RD int32_t rd_decoder_flush(void* decoder) {
    if(!decoder)return E_INVALIDARG;
    return guarded([&]{static_cast<decoder_context*>(decoder)->flush();});
}
RD int32_t rd_decoder_frame(void* decoder,const uint8_t* data,uint32_t bytes,int64_t time,uint8_t* bgra,uint32_t capacity){if(!decoder||!data||!bgra||!bytes||bytes>32*1024*1024)return E_INVALIDARG;HRESULT result=S_OK;HRESULT hr=guarded([&]{result=static_cast<decoder_context*>(decoder)->decode(data,bytes,time,bgra,capacity);});return FAILED(hr)?hr:result;}
RD void rd_decoder_destroy(void* decoder){delete static_cast<decoder_context*>(decoder);}

RD int32_t rd_decoder_gpu_frame(void* decoder,const uint8_t* data,uint32_t bytes,int64_t time,void** frame){if(!decoder||!data||!frame||!bytes||bytes>32*1024*1024)return E_INVALIDARG;*frame=nullptr;HRESULT result=S_OK;HRESULT hr=guarded([&]{result=static_cast<decoder_context*>(decoder)->decode_gpu(data,bytes,time,frame);});return FAILED(hr)?hr:result;}
RD int32_t rd_decoder_timing(void* decoder,rd_decode_timing* timing){if(!decoder||!timing)return E_INVALIDARG;return guarded([&]{auto& d=*static_cast<decoder_context*>(decoder);d.lifetime.verify();*timing=d.timing;});}
RD void rd_gpu_frame_destroy(void* frame){delete static_cast<gpu_frame*>(frame);}

RD uint32_t rd_encoder_surface_allocations(void* encoder) {
    return encoder ? static_cast<encoder_context*>(encoder)->input_surfaces_created : 0;
}
RD int32_t rd_encoder_timing(void* encoder,rd_encode_timing* timing){if(!encoder||!timing)return E_INVALIDARG;return guarded([&]{auto& e=*static_cast<encoder_context*>(encoder);e.lifetime.verify();*timing=e.timing;});}

RD int32_t rd_color_convert_nv12_roundtrip(const uint8_t* src_bgra,uint32_t width,uint32_t height,int hardware,int optimized,uint8_t* nv12_out,uint32_t nv12_capacity,uint8_t* recon_bgra_out,uint32_t bgra_capacity){
    if(!src_bgra||!nv12_out||!recon_bgra_out||!width||!height||(width&1)||(height&1)||static_cast<uint64_t>(width)*height>33177600)return E_INVALIDARG;
    const uint64_t expected_nv12=static_cast<uint64_t>(width)*height*3/2;
    const uint64_t expected_bgra=static_cast<uint64_t>(width)*height*4;
    if(nv12_capacity!=expected_nv12||bgra_capacity!=expected_bgra)return E_INVALIDARG;
    return guarded([&]{
        runtime rt;
        if(!hardware){
            if(optimized){
                std::vector<float> chroma_scratch;
                std::vector<uint16_t> luma_sums;
                bgra_nv12(src_bgra,nv12_out,width,height,chroma_scratch);
                nv12_bgra(nv12_out,static_cast<LONG>(width),recon_bgra_out,width,height,height,luma_sums);
            }
            else{bgra_nv12_legacy(src_bgra,nv12_out,width,height);nv12_bgra_legacy(nv12_out,static_cast<LONG>(width),recon_bgra_out,width,height,height);}
            return;
        }
        gpu graphics;graphics.create();
        auto* dev=graphics.device.Get();auto* ctx=graphics.commands.Get();
        D3D11_TEXTURE2D_DESC bd{};bd.Width=width;bd.Height=height;bd.MipLevels=bd.ArraySize=1;bd.Format=DXGI_FORMAT_B8G8R8A8_UNORM;bd.SampleDesc.Count=1;bd.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA init{src_bgra,width*4,0};
        ComPtr<ID3D11Texture2D> src_tex,dst_tex;
        check(dev->CreateTexture2D(&bd,&init,&src_tex),"roundtrip src BGRA");
        check(dev->CreateTexture2D(&bd,nullptr,&dst_tex),"roundtrip dst BGRA");
        D3D11_TEXTURE2D_DESC nd{};nd.Width=width;nd.Height=height;nd.MipLevels=nd.ArraySize=1;nd.Format=DXGI_FORMAT_NV12;nd.SampleDesc.Count=1;nd.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;
        ComPtr<ID3D11Texture2D> nv_tex;check(dev->CreateTexture2D(&nd,nullptr,&nv_tex),"roundtrip NV12");
        if(optimized){
            ComPtr<ID3D11VertexShader> vs;ComPtr<ID3D11PixelShader> psy,psuv,psd;
            check(dev->CreateVertexShader(codec_vs_bytecode,sizeof(codec_vs_bytecode),nullptr,&vs),"roundtrip VS");
            check(dev->CreatePixelShader(codec_encode_y_bytecode,sizeof(codec_encode_y_bytecode),nullptr,&psy),"roundtrip PSY");
            check(dev->CreatePixelShader(codec_encode_uv_bytecode,sizeof(codec_encode_uv_bytecode),nullptr,&psuv),"roundtrip PSUV");
            check(dev->CreatePixelShader(codec_decode_bgra_bytecode,sizeof(codec_decode_bgra_bytecode),nullptr,&psd),"roundtrip PSD");
            int cb_data[4]={static_cast<int>(width),static_cast<int>(height),0,0};
            D3D11_BUFFER_DESC cbd{};cbd.ByteWidth=16;cbd.Usage=D3D11_USAGE_IMMUTABLE;cbd.BindFlags=D3D11_BIND_CONSTANT_BUFFER;D3D11_SUBRESOURCE_DATA cbi{cb_data,0,0};
            ComPtr<ID3D11Buffer> cb;check(dev->CreateBuffer(&cbd,&cbi,&cb),"roundtrip CB");
            ComPtr<ID3D11ShaderResourceView> src_srv,y_srv,uv_srv;
            check(dev->CreateShaderResourceView(src_tex.Get(),nullptr,&src_srv),"roundtrip src SRV");
            D3D11_RENDER_TARGET_VIEW_DESC ry{},ruv{};ry.Format=DXGI_FORMAT_R8_UNORM;ry.ViewDimension=D3D11_RTV_DIMENSION_TEXTURE2D;ruv.Format=DXGI_FORMAT_R8G8_UNORM;ruv.ViewDimension=D3D11_RTV_DIMENSION_TEXTURE2D;
            ComPtr<ID3D11RenderTargetView> y_rtv,uv_rtv,dst_rtv;
            check(dev->CreateRenderTargetView(nv_tex.Get(),&ry,&y_rtv),"roundtrip Y RTV");
            check(dev->CreateRenderTargetView(nv_tex.Get(),&ruv,&uv_rtv),"roundtrip UV RTV");
            check(dev->CreateRenderTargetView(dst_tex.Get(),nullptr,&dst_rtv),"roundtrip dst RTV");
            D3D11_SHADER_RESOURCE_VIEW_DESC sy{},suv{};sy.Format=DXGI_FORMAT_R8_UNORM;sy.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D;sy.Texture2D.MipLevels=1;suv.Format=DXGI_FORMAT_R8G8_UNORM;suv.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D;suv.Texture2D.MipLevels=1;
            check(dev->CreateShaderResourceView(nv_tex.Get(),&sy,&y_srv),"roundtrip Y SRV");
            check(dev->CreateShaderResourceView(nv_tex.Get(),&suv,&uv_srv),"roundtrip UV SRV");
            ctx->IASetInputLayout(nullptr);ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);ctx->VSSetShader(vs.Get(),nullptr,0);
            ID3D11Buffer* cbp=cb.Get();ctx->PSSetConstantBuffers(0,1,&cbp);
            ID3D11ShaderResourceView* s0=src_srv.Get();ID3D11RenderTargetView* rtv=y_rtv.Get();
            ctx->OMSetRenderTargets(1,&rtv,nullptr);ctx->PSSetShaderResources(0,1,&s0);ctx->PSSetShader(psy.Get(),nullptr,0);
            D3D11_VIEWPORT vpy{0.0f,0.0f,static_cast<float>(width),static_cast<float>(height),0.0f,1.0f};ctx->RSSetViewports(1,&vpy);ctx->Draw(3,0);
            rtv=uv_rtv.Get();ctx->OMSetRenderTargets(1,&rtv,nullptr);ctx->PSSetShader(psuv.Get(),nullptr,0);
            D3D11_VIEWPORT vpuv{0.0f,0.0f,static_cast<float>(width/2),static_cast<float>(height/2),0.0f,1.0f};ctx->RSSetViewports(1,&vpuv);ctx->Draw(3,0);
            ctx->OMSetRenderTargets(0,nullptr,nullptr);
            rtv=dst_rtv.Get();ctx->OMSetRenderTargets(1,&rtv,nullptr);
            ID3D11ShaderResourceView* nvs[2]={y_srv.Get(),uv_srv.Get()};ctx->PSSetShaderResources(0,2,nvs);ctx->PSSetShader(psd.Get(),nullptr,0);ctx->RSSetViewports(1,&vpy);ctx->Draw(3,0);
            ID3D11ShaderResourceView* empty[2]={nullptr,nullptr};ctx->PSSetShaderResources(0,2,empty);ctx->OMSetRenderTargets(0,nullptr,nullptr);
        }else{
            ComPtr<ID3D11VideoDevice> vdev;check(graphics.device.As(&vdev),"roundtrip video device");
            ComPtr<ID3D11VideoContext> vctx;check(graphics.commands.As(&vctx),"roundtrip video ctx");
            D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd{};cd.InputFrameFormat=D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;cd.InputWidth=cd.OutputWidth=width;cd.InputHeight=cd.OutputHeight=height;cd.InputFrameRate=cd.OutputFrameRate={30,1};cd.Usage=D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
            ComPtr<ID3D11VideoProcessorEnumerator> vpe;ComPtr<ID3D11VideoProcessor> vp;
            check(vdev->CreateVideoProcessorEnumerator(&cd,&vpe),"roundtrip VP enum");check(vdev->CreateVideoProcessor(vpe.Get(),0,&vp),"roundtrip VP");
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};ivd.ViewDimension=D3D11_VPIV_DIMENSION_TEXTURE2D;
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};ovd.ViewDimension=D3D11_VPOV_DIMENSION_TEXTURE2D;
            ComPtr<ID3D11VideoProcessorInputView> in_b,in_n;ComPtr<ID3D11VideoProcessorOutputView> out_n,out_b;
            check(vdev->CreateVideoProcessorInputView(src_tex.Get(),vpe.Get(),&ivd,&in_b),"VP in BGRA");
            check(vdev->CreateVideoProcessorOutputView(nv_tex.Get(),vpe.Get(),&ovd,&out_n),"VP out NV12");
            check(vdev->CreateVideoProcessorInputView(nv_tex.Get(),vpe.Get(),&ivd,&in_n),"VP in NV12");
            check(vdev->CreateVideoProcessorOutputView(dst_tex.Get(),vpe.Get(),&ovd,&out_b),"VP out BGRA");
            RECT rc{0,0,static_cast<LONG>(width),static_cast<LONG>(height)};
            vctx->VideoProcessorSetStreamSourceRect(vp.Get(),0,TRUE,&rc);vctx->VideoProcessorSetStreamDestRect(vp.Get(),0,TRUE,&rc);vctx->VideoProcessorSetOutputTargetRect(vp.Get(),TRUE,&rc);
            D3D11_VIDEO_PROCESSOR_COLOR_SPACE cs_rgb{},cs_yuv{};cs_rgb.YCbCr_Matrix=1;cs_rgb.Nominal_Range=2;cs_yuv.YCbCr_Matrix=1;cs_yuv.Nominal_Range=1;
            vctx->VideoProcessorSetStreamColorSpace(vp.Get(),0,&cs_rgb);vctx->VideoProcessorSetOutputColorSpace(vp.Get(),&cs_yuv);
            D3D11_VIDEO_PROCESSOR_STREAM st{};st.Enable=TRUE;st.pInputSurface=in_b.Get();
            check(vctx->VideoProcessorBlt(vp.Get(),out_n.Get(),0,1,&st),"VP BGRA->NV12");
            vctx->VideoProcessorSetStreamColorSpace(vp.Get(),0,&cs_yuv);vctx->VideoProcessorSetOutputColorSpace(vp.Get(),&cs_rgb);
            st.pInputSurface=in_n.Get();
            check(vctx->VideoProcessorBlt(vp.Get(),out_b.Get(),0,1,&st),"VP NV12->BGRA");
        }
        D3D11_TEXTURE2D_DESC sn=nd;sn.BindFlags=0;sn.Usage=D3D11_USAGE_STAGING;sn.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        ComPtr<ID3D11Texture2D> stage_nv;check(dev->CreateTexture2D(&sn,nullptr,&stage_nv),"stage NV12");
        ctx->CopyResource(stage_nv.Get(),nv_tex.Get());
        D3D11_MAPPED_SUBRESOURCE map{};check(ctx->Map(stage_nv.Get(),0,D3D11_MAP_READ,0,&map),"map NV12");
        const auto* base_p=static_cast<const uint8_t*>(map.pData);
        for(UINT y=0;y<height;++y)memcpy(nv12_out+static_cast<size_t>(y)*width,base_p+static_cast<size_t>(y)*map.RowPitch,width);
        const auto* uv_src=base_p+static_cast<size_t>(height)*map.RowPitch;
        auto* uv_dst=nv12_out+static_cast<size_t>(width)*height;
        for(UINT y=0;y<height/2;++y)memcpy(uv_dst+static_cast<size_t>(y)*width,uv_src+static_cast<size_t>(y)*map.RowPitch,width);
        ctx->Unmap(stage_nv.Get(),0);
        D3D11_TEXTURE2D_DESC sb=bd;sb.BindFlags=0;sb.Usage=D3D11_USAGE_STAGING;sb.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        ComPtr<ID3D11Texture2D> stage_b;check(dev->CreateTexture2D(&sb,nullptr,&stage_b),"stage BGRA");
        ctx->CopyResource(stage_b.Get(),dst_tex.Get());
        check(ctx->Map(stage_b.Get(),0,D3D11_MAP_READ,0,&map),"map BGRA");
        base_p=static_cast<const uint8_t*>(map.pData);
        for(UINT y=0;y<height;++y)memcpy(recon_bgra_out+static_cast<size_t>(y)*width*4,base_p+static_cast<size_t>(y)*map.RowPitch,width*4);
        ctx->Unmap(stage_b.Get(),0);
    });
}

RD int32_t rd_codec_settings_fallback_probe(int gop) {
    if (gop != 0 && gop != 1) return E_INVALIDARG;
    constexpr UINT width = 640, height = 360, bitrate = 2'000'000;
    return guarded([&] {
        encoder_context encoder(width, height, 30, gop ? 2 : 0, gop ? 1 : 3, gop ? 0 : 28);
        encoder.initialize(nullptr, false, bitrate,
            gop ? encoder_context::settings_probe::changed_gop : encoder_context::settings_probe::lost_quality);
        if (gop && (codec_read_uint(encoder.transform.Get(), CODECAPI_AVEncMPVGOPSize) != 90 || !(encoder.settings & 8)))
            check(MF_E_INVALIDMEDIATYPE, "default GOP fallback");
        if (codec_read_uint(encoder.transform.Get(), CODECAPI_AVEncCommonRateControlMode) !=
            eAVEncCommonRateControlMode_CBR)
            check(MF_E_INVALIDMEDIATYPE, "quality fallback mode");
        if (codec_read_uint(encoder.transform.Get(), CODECAPI_AVEncCommonMeanBitRate) != bitrate)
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
        encoder_context encoder(width, height, fps, 1, 0, 0);
        encoder.diagnostic_slice_rows = rows;
        encoder.initialize(nullptr, hardware != 0, bitrate);
        const auto mode = codec_read_uint(encoder.transform.Get(), CODECAPI_AVEncSliceControlMode);
        const auto size = codec_read_uint(encoder.transform.Get(), CODECAPI_AVEncSliceControlSize);
        std::vector<uint8_t> pixels(width * height * 4);
        std::vector<double> times;
        unsigned min_slices = UINT_MAX, max_slices = 0;
        uint64_t encoded_bytes = 0;
        for (UINT frame = 0; frame < frames; ++frame) {
            for (UINT y = 0; y < height; ++y) for (UINT x = 0; x < width; ++x) {
                auto pixel = &pixels[(y * width + x) * 4];
                pixel[0] = static_cast<uint8_t>(40 + ((y + frame * 7) / 8 + x / 24) % 24 * 7);
                pixel[1] = static_cast<uint8_t>(80 + (x / 16) % 100);
                pixel[2] = static_cast<uint8_t>(170 - (y / 12) % 100);
                pixel[3] = 255;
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

RD int32_t rd_codec_capabilities(const char** json){
    if(!json)return E_POINTER;
    static thread_local std::string report;
    return guarded([&]{
        runtime rt;gpu graphics;bool gpu_ok=SUCCEEDED(guarded([&]{graphics.create();}));
        bool nv12_rtv=false,nv12_srv=false;
        if(gpu_ok){
            D3D11_TEXTURE2D_DESC td{};td.Width=64;td.Height=64;td.MipLevels=td.ArraySize=1;td.Format=DXGI_FORMAT_NV12;td.SampleDesc.Count=1;td.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;
            ComPtr<ID3D11Texture2D> t;
            if(SUCCEEDED(graphics.device->CreateTexture2D(&td,nullptr,&t))){
                D3D11_RENDER_TARGET_VIEW_DESC ry{},ruv{};ry.Format=DXGI_FORMAT_R8_UNORM;ry.ViewDimension=D3D11_RTV_DIMENSION_TEXTURE2D;ruv.Format=DXGI_FORMAT_R8G8_UNORM;ruv.ViewDimension=D3D11_RTV_DIMENSION_TEXTURE2D;
                ComPtr<ID3D11RenderTargetView> r0,r1;nv12_rtv=SUCCEEDED(graphics.device->CreateRenderTargetView(t.Get(),&ry,&r0))&&SUCCEEDED(graphics.device->CreateRenderTargetView(t.Get(),&ruv,&r1));
                D3D11_SHADER_RESOURCE_VIEW_DESC sy{},suv{};sy.Format=DXGI_FORMAT_R8_UNORM;sy.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D;sy.Texture2D.MipLevels=1;suv.Format=DXGI_FORMAT_R8G8_UNORM;suv.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D;suv.Texture2D.MipLevels=1;
                ComPtr<ID3D11ShaderResourceView> s0,s1;nv12_srv=SUCCEEDED(graphics.device->CreateShaderResourceView(t.Get(),&sy,&s0))&&SUCCEEDED(graphics.device->CreateShaderResourceView(t.Get(),&suv,&s1));
            }
        }
        // Probe H.264 High 4:4:4 Predictive (profile=244) actual bitstream SPS vs advertised SetOutputType.
        std::string h264_hw_name="none";
        bool h264_hw_found=false,h264_high_420=false,h264_prof244_accepted=false,h264_true_444=false;
        uint32_t prof244_actual_profile=0,prof244_actual_chroma=0;
        if(gpu_ok){
            MFT_REGISTER_TYPE_INFO out_h264{MFMediaType_Video,MFVideoFormat_H264};
            IMFActivate** acts=nullptr;UINT32 count=0;
            if(SUCCEEDED(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER,MFT_ENUM_FLAG_HARDWARE|MFT_ENUM_FLAG_SORTANDFILTER,nullptr,&out_h264,&acts,&count))){
                if(count>0){
                    h264_hw_found=true;
                    WCHAR* friendly=nullptr;UINT32 flen=0;
                    if(SUCCEEDED(acts[0]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute,&friendly,&flen))&&friendly){
                        if(flen>0){int nb=WideCharToMultiByte(CP_UTF8,0,friendly,static_cast<int>(flen),nullptr,0,nullptr,nullptr);if(nb>0){h264_hw_name.resize(nb);WideCharToMultiByte(CP_UTF8,0,friendly,static_cast<int>(flen),h264_hw_name.data(),nb,nullptr,nullptr);}}
                        CoTaskMemFree(friendly);
                    }
                    ComPtr<IMFDXGIDeviceManager> mgr;ComPtr<ID3D11Texture2D> nv;ComPtr<IMFTransform> enc;
                    if(SUCCEEDED(acts[0]->ActivateObject(IID_PPV_ARGS(&enc)))&&enc){
                        ComPtr<IMFAttributes> attr;enc->GetAttributes(&attr);UINT32 async=0;if(attr)attr->GetUINT32(MF_TRANSFORM_ASYNC,&async);
                        if(async&&attr)attr->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK,TRUE);
                        UINT tok=0;
                        if(SUCCEEDED(MFCreateDXGIDeviceManager(&tok,&mgr))&&SUCCEEDED(mgr->ResetDevice(graphics.device.Get(),tok)))
                            enc->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER,reinterpret_cast<ULONG_PTR>(mgr.Get()));
                        codec_property(enc.Get(),CODECAPI_AVLowLatencyMode,1,true);
                        codec_property(enc.Get(),CODECAPI_AVEncMPVDefaultBPictureCount,0);
                        auto omt_high=video_type(MFVideoFormat_H264,640,360,30);omt_high->SetUINT32(MF_MT_AVG_BITRATE,4000000);omt_high->SetUINT32(MF_MT_MPEG2_PROFILE,eAVEncH264VProfile_High);
                        if(SUCCEEDED(enc->SetOutputType(0,omt_high.Get(),0)))h264_high_420=true;
                        auto omt_244=video_type(MFVideoFormat_H264,640,360,30);omt_244->SetUINT32(MF_MT_AVG_BITRATE,4000000);omt_244->SetUINT32(MF_MT_MPEG2_PROFILE,244u);
                        bool streaming_started=false;
                        if(SUCCEEDED(enc->SetOutputType(0,omt_244.Get(),0))){
                            h264_prof244_accepted=true;
                            auto imt=video_type(MFVideoFormat_NV12,640,360,30);
                            if(SUCCEEDED(enc->SetInputType(0,imt.Get(),0))){
                                ComPtr<IMFMediaEventGenerator> gen;ComPtr<mft_events> pump;
                                try{
                                    if(async&&SUCCEEDED(enc.As(&gen))&&gen){pump.Attach(new mft_events(gen.Get()));pump->start();}
                                    if(SUCCEEDED(enc->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING,0))&&SUCCEEDED(enc->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM,0))){
                                        streaming_started=true;
                                        D3D11_TEXTURE2D_DESC td{};td.Width=640;td.Height=360;td.MipLevels=td.ArraySize=1;td.Format=DXGI_FORMAT_NV12;td.SampleDesc.Count=1;td.BindFlags=D3D11_BIND_RENDER_TARGET;
                                        if(SUCCEEDED(graphics.device->CreateTexture2D(&td,nullptr,&nv))&&nv){
                                            ComPtr<IMFMediaBuffer> mb;ComPtr<IMFSample> smp;
                                            if(SUCCEEDED(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D),nv.Get(),0,FALSE,&mb))&&mb&&SUCCEEDED(MFCreateSample(&smp))&&smp&&SUCCEEDED(smp->AddBuffer(mb.Get()))){
                                                smp->SetSampleTime(0);smp->SetSampleDuration(333333);
                                                ULONGLONG dl=GetTickCount64()+1500;
                                                if(pump){while(pump->next(dl)!=METransformNeedInput){}}
                                                if(SUCCEEDED(enc->ProcessInput(0,smp.Get(),0))){
                                                    if(pump){while(pump->next(dl)!=METransformHaveOutput){}}
                                                    for(int a=0;a<2;++a){
                                                        try{
                                                            auto out_s=transform_output(enc.Get());
                                                            ComPtr<IMFMediaBuffer> cb_b;
                                                            if(out_s&&SUCCEEDED(out_s->ConvertToContiguousBuffer(&cb_b))&&cb_b){
                                                                BYTE* p=nullptr;DWORD n=0;
                                                                if(SUCCEEDED(cb_b->Lock(&p,nullptr,&n))&&p&&n>0){
                                                                    parse_h264_sps(p,n,prof244_actual_profile,prof244_actual_chroma);
                                                                    cb_b->Unlock();
                                                                    h264_true_444=(prof244_actual_chroma==3);
                                                                }
                                                            }
                                                            break;
                                                        }catch(failure fe){
                                                            if(fe.hr==MF_E_TRANSFORM_STREAM_CHANGE){
                                                                ComPtr<IMFMediaType> cmt;if(SUCCEEDED(enc->GetOutputAvailableType(0,0,&cmt))&&cmt)enc->SetOutputType(0,cmt.Get(),0);
                                                                if(pump){while(pump->next(dl)!=METransformHaveOutput){}}
                                                                continue;
                                                            }
                                                            break;
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }catch(...){}
                                if(pump)pump->stop();
                                if(streaming_started)shutdown(enc.Get());
                                else{ComPtr<IMFShutdown> sd;if(SUCCEEDED(enc.As(&sd))&&sd)sd->Shutdown();}
                                if(pump)pump->wait_released();
                                pump.Reset();gen.Reset();enc.Reset();
                            }
                        }
                        if(enc){ComPtr<IMFShutdown> sd;if(SUCCEEDED(enc.As(&sd))&&sd)sd->Shutdown();enc.Reset();}
                        acts[0]->ShutdownObject();
                    }
                    for(UINT32 i=0;i<count;++i)acts[i]->Release();
                }
                if(acts)CoTaskMemFree(acts);
            }
        }
        // Check inbox H.264 decoder 4:4:4 output capability.
        bool h264_decoder_444_output=false;
        {
            ComPtr<IMFTransform> dec;
            if(SUCCEEDED(CoCreateInstance(CLSID_CMSH264DecoderMFT,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&dec)))){
                auto in_mt=video_type(MFVideoFormat_H264,320,192,30);
                if(SUCCEEDED(dec->SetInputType(0,in_mt.Get(),0))){
                    for(DWORD i=0;;++i){
                        ComPtr<IMFMediaType> omt;if(FAILED(dec->GetOutputAvailableType(0,i,&omt)))break;
                        GUID sub{};omt->GetGUID(MF_MT_SUBTYPE,&sub);
                        if(sub==MFVideoFormat_AYUV||sub==MFVideoFormat_ARGB32||sub==MFVideoFormat_RGB32)h264_decoder_444_output=true;
                    }
                }
                ComPtr<IMFShutdown> sd;if(SUCCEEDED(dec.As(&sd))&&sd)sd->Shutdown();
            }
        }
        // Check HEVC hardware encoder 4:4:4 input & hardware decoder presence.
        bool hevc_hw_encoder=false,hevc_rext_444_input=false,hevc_hw_decoder=false;
        if(gpu_ok){
            MFT_REGISTER_TYPE_INFO out_hevc{MFMediaType_Video,MFVideoFormat_HEVC};
            IMFActivate** acts=nullptr;UINT32 count=0;
            if(SUCCEEDED(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER,MFT_ENUM_FLAG_HARDWARE|MFT_ENUM_FLAG_SORTANDFILTER,nullptr,&out_hevc,&acts,&count))){
                if(count>0){
                    hevc_hw_encoder=true;
                    ComPtr<IMFDXGIDeviceManager> mgr;ComPtr<IMFTransform> enc;
                    if(SUCCEEDED(acts[0]->ActivateObject(IID_PPV_ARGS(&enc)))&&enc){
                        ComPtr<IMFAttributes> attr;enc->GetAttributes(&attr);UINT32 async=0;if(attr)attr->GetUINT32(MF_TRANSFORM_ASYNC,&async);
                        if(async&&attr)attr->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK,TRUE);
                        UINT tok=0;
                        if(SUCCEEDED(MFCreateDXGIDeviceManager(&tok,&mgr))&&SUCCEEDED(mgr->ResetDevice(graphics.device.Get(),tok)))
                            enc->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER,reinterpret_cast<ULONG_PTR>(mgr.Get()));
                        auto omt=video_type(MFVideoFormat_HEVC,640,360,30);omt->SetUINT32(MF_MT_AVG_BITRATE,4000000);omt->SetUINT32(MF_MT_MPEG2_PROFILE,4);
                        if(SUCCEEDED(enc->SetOutputType(0,omt.Get(),0))){
                            for(DWORD k=0;k<16;++k){
                                ComPtr<IMFMediaType> imt;if(FAILED(enc->GetInputAvailableType(0,k,&imt)))break;
                                GUID sub{};imt->GetGUID(MF_MT_SUBTYPE,&sub);
                                if(sub==MFVideoFormat_AYUV||sub==MFVideoFormat_ARGB32)hevc_rext_444_input=true;
                            }
                        }
                        ComPtr<IMFShutdown> sd;if(SUCCEEDED(enc.As(&sd))&&sd)sd->Shutdown();enc.Reset();
                        acts[0]->ShutdownObject();
                    }
                    for(UINT32 i=0;i<count;++i)acts[i]->Release();
                }
                if(acts)CoTaskMemFree(acts);
            }
            MFT_REGISTER_TYPE_INFO in_hevc{MFMediaType_Video,MFVideoFormat_HEVC};
            acts=nullptr;count=0;
            if(SUCCEEDED(MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER,MFT_ENUM_FLAG_HARDWARE|MFT_ENUM_FLAG_SORTANDFILTER,&in_hevc,nullptr,&acts,&count))){
                if(count>0){
                    hevc_hw_decoder=true;
                    for(UINT32 i=0;i<count;++i)acts[i]->Release();
                }
                if(acts)CoTaskMemFree(acts);
            }
        }
        std::ostringstream s;
        s<<"{\"d3d11_available\":"<<(gpu_ok?"true":"false")
         <<",\"nv12_planar_rtv\":"<<(nv12_rtv?"true":"false")
         <<",\"nv12_planar_srv\":"<<(nv12_srv?"true":"false")
         <<",\"h264_hw_encoder\":"<<(h264_hw_found?"true":"false")
         <<",\"h264_hw_encoder_name\":"<<json_escape(h264_hw_name)
         <<",\"h264_high_profile_420\":"<<(h264_high_420?"true":"false")
         <<",\"h264_profile244_set_output_accepted\":"<<(h264_prof244_accepted?"true":"false")
         <<",\"h264_profile244_actual_sps_profile_idc\":"<<prof244_actual_profile
         <<",\"h264_profile244_actual_sps_chroma_format_idc\":"<<prof244_actual_chroma
         <<",\"h264_true_444_encode\":"<<(h264_true_444?"true":"false")
         <<",\"h264_inbox_decoder_444_output\":"<<(h264_decoder_444_output?"true":"false")
         <<",\"hevc_hw_encoder\":"<<(hevc_hw_encoder?"true":"false")
         <<",\"hevc_rext_444_input\":"<<(hevc_rext_444_input?"true":"false")
         <<",\"hevc_hw_decoder\":"<<(hevc_hw_decoder?"true":"false")
         <<",\"android_mediacodec_444_compatible\":false,\"mft_inventory\":{\"h264\":";
        write_mft_inventory(s, MFVideoFormat_H264);
        s << ",\"hevc\":";
        write_mft_inventory(s, MFVideoFormat_HEVC);
        s << ",\"av1\":";
        write_mft_inventory(s, MFVideoFormat_AV1);
        s << "}}";
        report=s.str();*json=report.c_str();
    });
}
