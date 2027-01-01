#include "internal.h"
#include <dxgi1_3.h>
#include <dxgi1_4.h>
#include <dxgi1_5.h>
#include <algorithm>
#include <cmath>
#include <mutex>
#include <sstream>
#include <dwmapi.h>
#include <DirectXPackedVector.h>
#include "present_state.h"
#include "viewport.h"

namespace {
#include "cursor_vs.h"
#include "cursor_ps.h"
#include "cursor_blend_ps.h"
#include "video_vs.h"
#include "video_ps.h"
#include "video_ps_arr.h"
#include "video_hdr_ps.h"
#include "video_hdr_ps_arr.h"
#include "video_nv12_rgb_ps.h"
#include "video_nv12_rgb_arr_ps.h"
#include "video_scale_rgb_ps.h"
struct window_dpi_scope {
    DPI_AWARENESS_CONTEXT previous;
    explicit window_dpi_scope(HWND hwnd):previous(SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(hwnd))){}
    ~window_dpi_scope(){if(previous)SetThreadDpiAwarenessContext(previous);}
};


struct video_constants_data {
    int source_size[2];
    int exact_one_to_one;
    int scaling_filter;
    float view_map[4];
    int destination_rect[4];
    int source_rect[4];
};
static_assert(sizeof(video_constants_data)==64);

struct renderer_context {
    UINT swap_chain_flags=DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
    resource_counter tracked{4};
    runtime lifetime;
    bool hdr=false;
    DXGI_FORMAT output_format() const { return hdr ? DXGI_FORMAT_R16G16B16A16_FLOAT : DXGI_FORMAT_B8G8R8A8_UNORM; }
    HWND hwnd=nullptr;
    gpu graphics;
    ComPtr<ID3D11Texture2D> marker_staging;
    ComPtr<IDXGISwapChain1> swap;
    std::unique_ptr<void,decltype(&CloseHandle)> frame_ready{nullptr,&CloseHandle};
    ComPtr<ID3D11VideoDevice> video;
    ComPtr<ID3D11VideoContext> video_commands;
    ComPtr<ID3D11VideoProcessorEnumerator> enumerator;
    ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11Texture2D> backbuffer,shape_texture,cursor_background,nv12_srv_copy,scaled_rgb_tex;
    ComPtr<ID3D11VideoProcessorOutputView> output_view;
    ComPtr<ID3D11RenderTargetView> render_target,scaled_rgb_rtv;
    ComPtr<ID3D11ShaderResourceView> shape_view,background_view,nv12_copy_y,nv12_copy_uv,scaled_rgb_srv;
    struct nv12_srv_pair { ComPtr<ID3D11ShaderResourceView> y, uv; };
    ID3D11Texture2D* cached_video_tex=nullptr;
    std::vector<nv12_srv_pair> cached_video_srvs;
    ComPtr<ID3D11VertexShader> vertex,video_vs;
    ComPtr<ID3D11PixelShader> pixel,cursor_blend_ps,video_ps,video_ps_arr,video_nv12_rgb_ps,video_nv12_rgb_arr_ps,video_scale_rgb_ps;
    ComPtr<ID3D11BlendState> cursor_blend_state;
    ComPtr<ID3D11Buffer> constants,video_constants;
    ComPtr<ID3D11RasterizerState> rasterizer;
    UINT width=0,height=0,source_width=0,source_height=0,copy_width=0,copy_height=0,scaled_rgb_width=0,scaled_rgb_height=0;
    UINT shape_width=0,shape_height=0,shape_type=0,shape_pitch=0,background_width=0,background_height=0;
    std::vector<uint8_t> shape_bytes;
    rd_render_timing timing{};
    bool drawn=false,frame_slot_acquired=false,hlsl_video_checked=false,hlsl_video_ready=false;
    UINT sync_interval=0;
    int scaling_filter=0;
    int zoom=0;double pan_x=.5,pan_y=.5;
    RECT source_region{};
    HRESULT last_present=S_OK;
    UINT last_present_flags=0;
    present_state visibility;
    HRESULT last_test=S_OK;
    uint64_t test_calls=0;
    DWORD window_thread=0,window_process=0;

    renderer_context(gpu_frame& frame,HWND window):hwnd(window) {
        if(!IsWindow(hwnd))check(E_HANDLE,"renderer requires a live child HWND");
        window_thread=GetWindowThreadProcessId(hwnd,&window_process);
        if(window_process!=GetCurrentProcessId())check(E_INVALIDARG,"renderer requires an in-process HWND");
        frame.texture->GetDevice(&graphics.device);graphics.device->GetImmediateContext(&graphics.commands);
        check(graphics.device.As(&video),"renderer video device");check(graphics.commands.As(&video_commands),"renderer video context");
        ComPtr<IDXGIDevice> device;check(graphics.device.As(&device),"renderer DXGI device");ComPtr<IDXGIAdapter> adapter;check(device->GetAdapter(&adapter),"renderer adapter");
        ComPtr<IDXGIFactory2> factory;check(adapter->GetParent(IID_PPV_ARGS(&factory)),"renderer factory");
        ComPtr<IDXGIFactory5> feature_factory;
        BOOL tearing=FALSE;
        if(SUCCEEDED(factory.As(&feature_factory))&&
            SUCCEEDED(feature_factory->CheckFeatureSupport(DXGI_FEATURE_PRESENT_ALLOW_TEARING,&tearing,sizeof(tearing)))&&tearing)
            swap_chain_flags|=DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING;
        D3D11_TEXTURE2D_DESC input{};
        frame.texture->GetDesc(&input);
        hdr = input.Format == DXGI_FORMAT_P010;
        if (hdr && rd_window_hdr(hwnd) != S_OK) check(DXGI_ERROR_UNSUPPORTED, "HDR output unavailable");
        DXGI_SWAP_CHAIN_DESC1 desc{};desc.Width=desc.Height=1;desc.Format=output_format();desc.SampleDesc.Count=1;desc.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT;desc.BufferCount=2;desc.SwapEffect=DXGI_SWAP_EFFECT_FLIP_DISCARD;desc.Scaling=DXGI_SCALING_STRETCH;desc.AlphaMode=DXGI_ALPHA_MODE_IGNORE;
        desc.Flags=swap_chain_flags;
        check(factory->CreateSwapChainForHwnd(graphics.device.Get(),hwnd,&desc,nullptr,nullptr,&swap),"CreateSwapChainForHwnd");
        // Several output windows can present the same decoder texture in one frame.
        // Give each swapchain one queued present on the shared D3D11 device.
        ComPtr<IDXGISwapChain2> latency;
        check(swap.As(&latency),"swapchain latency interface");
        check(latency->SetMaximumFrameLatency(1),"set swapchain frame latency");
        frame_ready.reset(latency->GetFrameLatencyWaitableObject());
        if(!frame_ready)check(E_FAIL,"get swapchain frame latency handle");
        ComPtr<IDXGISwapChain3> color_swap;
        if (hdr) {
            check(swap.As(&color_swap), "HDR swapchain");
            constexpr auto space = DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709;
            UINT support = 0;
            check(color_swap->CheckColorSpaceSupport(space, &support), "scRGB support");
            if (!(support & DXGI_SWAP_CHAIN_COLOR_SPACE_SUPPORT_FLAG_PRESENT))
                check(DXGI_ERROR_UNSUPPORTED, "scRGB present unavailable");
            check(color_swap->SetColorSpace1(space), "scRGB swapchain");
        } else if(SUCCEEDED(swap.As(&color_swap)))
            check(color_swap->SetColorSpace1(DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709),"SDR swapchain color space");
        check(factory->MakeWindowAssociation(hwnd,DXGI_MWA_NO_ALT_ENTER),"swapchain window association");
    }
    ~renderer_context(){
        cached_video_srvs.clear();cached_video_tex=nullptr;
        graphics.commands->ClearState();output_view.Reset();render_target.Reset();backbuffer.Reset();swap.Reset();
        // Flush after releasing swapchain references so deferred destruction cannot
        // keep an old flip-model chain attached when this HWND is reused.
        graphics.commands->Flush();
    }

    bool resize(){
        lifetime.verify();DWORD process=0;
        if(!IsWindow(hwnd)||GetWindowThreadProcessId(hwnd,&process)!=window_thread||process!=window_process)check(E_HANDLE,"render window destroyed or replaced");
        window_dpi_scope dpi(hwnd);
        RECT client{};check(GetClientRect(hwnd,&client)?S_OK:HRESULT_FROM_WIN32(GetLastError()),"render client rectangle");
        if(!IsWindowVisible(hwnd)||IsIconic(GetAncestor(hwnd,GA_ROOT))||client.right<=0||client.bottom<=0){++timing.skipped;++timing.hidden;return false;}
        if(visibility.idle){
            if(!visibility.test_due(GetTickCount64())){++timing.skipped;++timing.occluded;return false;}
            HRESULT status=swap->Present(0,DXGI_PRESENT_TEST);last_test=status;++test_calls;
            check(status,"swapchain occlusion test");
            if(status==DXGI_STATUS_MODE_CHANGED){width=height=0;visibility.idle=false;}
            else if(!visibility.tested(status,GetTickCount64())){++timing.skipped;++timing.occluded;return false;}
        }
        UINT w=static_cast<UINT>(client.right),h=static_cast<UINT>(client.bottom);
        if(w>8192||h>8192)check(E_INVALIDARG,"render dimensions exceed cap");
        if(w!=width||h!=height){
            graphics.commands->ClearState();output_view.Reset();render_target.Reset();backbuffer.Reset();
            check(swap->ResizeBuffers(2,w,h,output_format(),swap_chain_flags),"swapchain ResizeBuffers");width=w;height=h;++timing.resizes;
        }
        if(!backbuffer){check(swap->GetBuffer(0,IID_PPV_ARGS(&backbuffer)),"swapchain backbuffer");check(graphics.device->CreateRenderTargetView(backbuffer.Get(),nullptr,&render_target),"swapchain RTV");}
        return true;
    }
    void setup_processor(gpu_frame& frame){
        D3D11_TEXTURE2D_DESC texture{};frame.texture->GetDesc(&texture);
        if(!processor||source_width!=frame.width||source_height!=frame.height){
            output_view.Reset();processor.Reset();enumerator.Reset();source_width=frame.width;source_height=frame.height;
            D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};desc.InputFrameFormat=D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;desc.InputWidth=texture.Width;desc.InputHeight=texture.Height;desc.OutputWidth=source_width;desc.OutputHeight=source_height;desc.InputFrameRate=desc.OutputFrameRate={30,1};desc.Usage=D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
            check(video->CreateVideoProcessorEnumerator(&desc,&enumerator),"renderer video processor enumerator");check(video->CreateVideoProcessor(enumerator.Get(),0,&processor),"renderer video processor");
        }
        if(!output_view){D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC desc{};desc.ViewDimension=D3D11_VPOV_DIMENSION_TEXTURE2D;check(video->CreateVideoProcessorOutputView(backbuffer.Get(),enumerator.Get(),&desc,&output_view),"swapchain video output view");}
    }
    void shaders(){
        if(vertex)return;
        check(graphics.device->CreateVertexShader(cursor_vs_bytecode,sizeof(cursor_vs_bytecode),nullptr,&vertex),"cursor VS");
        check(graphics.device->CreatePixelShader(cursor_ps_bytecode,sizeof(cursor_ps_bytecode),nullptr,&pixel),"cursor PS");
        check(graphics.device->CreatePixelShader(cursor_blend_ps_bytecode,sizeof(cursor_blend_ps_bytecode),nullptr,&cursor_blend_ps),"cursor blend PS");
        D3D11_BLEND_DESC blend{};
        blend.RenderTarget[0].BlendEnable=TRUE;
        blend.RenderTarget[0].SrcBlend=D3D11_BLEND_SRC_ALPHA;
        blend.RenderTarget[0].DestBlend=D3D11_BLEND_INV_SRC_ALPHA;
        blend.RenderTarget[0].BlendOp=D3D11_BLEND_OP_ADD;
        blend.RenderTarget[0].SrcBlendAlpha=D3D11_BLEND_ONE;
        blend.RenderTarget[0].DestBlendAlpha=D3D11_BLEND_ZERO;
        blend.RenderTarget[0].BlendOpAlpha=D3D11_BLEND_OP_ADD;
        blend.RenderTarget[0].RenderTargetWriteMask=D3D11_COLOR_WRITE_ENABLE_ALL;
        check(graphics.device->CreateBlendState(&blend,&cursor_blend_state),"cursor blend state");
        D3D11_BUFFER_DESC buffer{};buffer.ByteWidth=48;buffer.Usage=D3D11_USAGE_DEFAULT;buffer.BindFlags=D3D11_BIND_CONSTANT_BUFFER;check(graphics.device->CreateBuffer(&buffer,nullptr,&constants),"cursor constants");
        D3D11_RASTERIZER_DESC state{};state.FillMode=D3D11_FILL_SOLID;state.CullMode=D3D11_CULL_NONE;state.DepthClipEnable=TRUE;check(graphics.device->CreateRasterizerState(&state,&rasterizer),"cursor rasterizer");
    }
    bool ensure_video_shaders(const D3D11_TEXTURE2D_DESC& tex_desc){
        if(!hlsl_video_checked){
            hlsl_video_checked=true;
            shaders();
            if(SUCCEEDED(graphics.device->CreateVertexShader(video_vs_bytecode,sizeof(video_vs_bytecode),nullptr,&video_vs))&&
               SUCCEEDED(graphics.device->CreatePixelShader(hdr ? video_hdr_ps_bytecode : video_ps_bytecode,
                   hdr ? sizeof(video_hdr_ps_bytecode) : sizeof(video_ps_bytecode),nullptr,&video_ps))&&
               SUCCEEDED(graphics.device->CreatePixelShader(hdr ? video_hdr_ps_arr_bytecode : video_ps_arr_bytecode,
                   hdr ? sizeof(video_hdr_ps_arr_bytecode) : sizeof(video_ps_arr_bytecode),nullptr,&video_ps_arr))){
                if(!hdr){
                    graphics.device->CreatePixelShader(video_nv12_rgb_ps_bytecode,sizeof(video_nv12_rgb_ps_bytecode),nullptr,&video_nv12_rgb_ps);
                    graphics.device->CreatePixelShader(video_nv12_rgb_arr_ps_bytecode,sizeof(video_nv12_rgb_arr_ps_bytecode),nullptr,&video_nv12_rgb_arr_ps);
                    graphics.device->CreatePixelShader(video_scale_rgb_ps_bytecode,sizeof(video_scale_rgb_ps_bytecode),nullptr,&video_scale_rgb_ps);
                }
                D3D11_BUFFER_DESC bd{};bd.ByteWidth=sizeof(video_constants_data);bd.Usage=D3D11_USAGE_DEFAULT;bd.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
                hlsl_video_ready=SUCCEEDED(graphics.device->CreateBuffer(&bd,nullptr,&video_constants));
            }
        }
        return hlsl_video_ready&&tex_desc.Format==(hdr ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12);
    }
    bool ensure_nv12_srv_copy(const D3D11_TEXTURE2D_DESC& tex_desc){
        if(!nv12_srv_copy||copy_width!=tex_desc.Width||copy_height!=tex_desc.Height){
            nv12_copy_y.Reset();nv12_copy_uv.Reset();nv12_srv_copy.Reset();
            D3D11_TEXTURE2D_DESC nd{};nd.Width=tex_desc.Width;nd.Height=tex_desc.Height;nd.MipLevels=nd.ArraySize=1;nd.Format=tex_desc.Format;nd.SampleDesc.Count=1;nd.BindFlags=D3D11_BIND_SHADER_RESOURCE;
            if(FAILED(graphics.device->CreateTexture2D(&nd,nullptr,&nv12_srv_copy)))return false;
            D3D11_SHADER_RESOURCE_VIEW_DESC sy{},suv{};
            sy.Format=hdr ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_R8_UNORM;sy.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D;sy.Texture2D.MipLevels=1;
            suv.Format=hdr ? DXGI_FORMAT_R16G16_UNORM : DXGI_FORMAT_R8G8_UNORM;suv.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D;suv.Texture2D.MipLevels=1;
            if(FAILED(graphics.device->CreateShaderResourceView(nv12_srv_copy.Get(),&sy,&nv12_copy_y))||
               FAILED(graphics.device->CreateShaderResourceView(nv12_srv_copy.Get(),&suv,&nv12_copy_uv))){
                nv12_copy_y.Reset();nv12_copy_uv.Reset();nv12_srv_copy.Reset();return false;
            }
            copy_width=tex_desc.Width;copy_height=tex_desc.Height;
        }
        return true;
    }
    bool ensure_scaled_rgb(UINT rw,UINT rh){
        if(!scaled_rgb_tex||scaled_rgb_width!=rw||scaled_rgb_height!=rh){
            scaled_rgb_srv.Reset();scaled_rgb_rtv.Reset();scaled_rgb_tex.Reset();
            D3D11_TEXTURE2D_DESC rd{};rd.Width=rw;rd.Height=rh;rd.MipLevels=rd.ArraySize=1;
            rd.Format=DXGI_FORMAT_B8G8R8A8_UNORM;rd.SampleDesc.Count=1;
            rd.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;
            if(FAILED(graphics.device->CreateTexture2D(&rd,nullptr,&scaled_rgb_tex)))return false;
            if(FAILED(graphics.device->CreateRenderTargetView(scaled_rgb_tex.Get(),nullptr,&scaled_rgb_rtv))||
               FAILED(graphics.device->CreateShaderResourceView(scaled_rgb_tex.Get(),nullptr,&scaled_rgb_srv))){
                scaled_rgb_srv.Reset();scaled_rgb_rtv.Reset();scaled_rgb_tex.Reset();return false;
            }
            scaled_rgb_width=rw;scaled_rgb_height=rh;
        }
        return true;
    }
    void pointer(const uint8_t* metadata,UINT bytes,float scale_x,float scale_y,float origin_x,float origin_y,const RECT& clip,bool rtv_bound){
        if(bytes<64||bytes>1024*1024)check(E_INVALIDARG,"renderer metadata size");
        auto field=[&](UINT i){int32_t value;memcpy(&value,metadata+i*4,4);return value;};
        int dirty=field(1),moves=field(2),shape_size=field(3);
        if(field(0)!=1||dirty<0||moves<0||shape_size<0||dirty%16||moves%24||static_cast<uint64_t>(64)+dirty+moves+shape_size!=bytes)check(E_INVALIDARG,"renderer metadata framing");
        if(!field(6)||!shape_size){if(rtv_bound)graphics.commands->OMSetRenderTargets(0,nullptr,nullptr);return;}
        UINT type=static_cast<UINT>(field(7)),w=static_cast<UINT>(field(8)),full_height=static_cast<UINT>(field(9)),pitch=static_cast<UINT>(field(10));
        bool mono=type==1;UINT h=mono?full_height/2:full_height;
        if((type!=1&&type!=2&&type!=4)||!w||w>4096||!h||full_height>8192||!pitch||static_cast<uint64_t>(pitch)*full_height>shape_size||(mono?(full_height%2||pitch<(w+7)/8):pitch<w*4))check(E_INVALIDARG,"renderer pointer bounds");
        const uint8_t* source=metadata+64+dirty+moves;
        const bool shape_same=shape_width==w&&shape_height==h&&shape_type==type&&shape_pitch==pitch&&
            shape_bytes.size()==static_cast<size_t>(shape_size)&&std::memcmp(shape_bytes.data(),source,shape_size)==0;
        if(!shape_same&&type==4)for(UINT y=0;y<h;++y)for(UINT x=0;x<w;++x)if(source[y*pitch+x*4+3]!=0&&source[y*pitch+x*4+3]!=255)check(E_INVALIDARG,"masked pointer alpha");
        float x=origin_x+field(4)*scale_x,y=origin_y+field(5)*scale_y,sw=w*scale_x,sh=h*scale_y;
        // Clamp in floating point before conversion: a hostile peer can send INT_MIN/MAX pointer coordinates.
        int left=static_cast<int>(std::clamp(floor(static_cast<double>(x)),static_cast<double>(clip.left),static_cast<double>(clip.right))),top=static_cast<int>(std::clamp(floor(static_cast<double>(y)),static_cast<double>(clip.top),static_cast<double>(clip.bottom)));
        int right=static_cast<int>(std::clamp(ceil(static_cast<double>(x+sw)),static_cast<double>(clip.left),static_cast<double>(clip.right))),bottom=static_cast<int>(std::clamp(ceil(static_cast<double>(y+sh)),static_cast<double>(clip.top),static_cast<double>(clip.bottom)));
        if(right<=left||bottom<=top){if(rtv_bound)graphics.commands->OMSetRenderTargets(0,nullptr,nullptr);return;}
        shaders();
        if(!shape_same){
            shape_view.Reset();shape_texture.Reset();shape_bytes.assign(source,source+shape_size);shape_width=w;shape_height=h;shape_type=type;shape_pitch=pitch;
            std::vector<uint8_t> expanded;
            if(mono){if(static_cast<uint64_t>(w)*h*4>32*1024*1024)check(E_INVALIDARG,"expanded pointer cap");expanded.resize(static_cast<size_t>(w)*h*4);
                for(UINT row=0;row<h;++row)for(UINT col=0;col<w;++col){auto target=&expanded[(static_cast<size_t>(row)*w+col)*4];UINT bit=0x80>>(col%8);target[2]=(source[row*pitch+col/8]&bit)?255:0;target[1]=(source[(row+h)*pitch+col/8]&bit)?255:0;target[0]=0;target[3]=255;}source=expanded.data();}
            D3D11_TEXTURE2D_DESC desc{};desc.Width=w;desc.Height=h;desc.MipLevels=desc.ArraySize=1;desc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;desc.SampleDesc.Count=1;desc.Usage=D3D11_USAGE_IMMUTABLE;desc.BindFlags=D3D11_BIND_SHADER_RESOURCE;
            D3D11_SUBRESOURCE_DATA initial{source,mono?w*4:pitch,0};check(graphics.device->CreateTexture2D(&desc,&initial,&shape_texture),"pointer texture");check(graphics.device->CreateShaderResourceView(shape_texture.Get(),nullptr,&shape_view),"pointer SRV");timing.cursor_upload_bytes+=static_cast<uint64_t>(w)*h*4;
        }
        UINT bw=static_cast<UINT>(right-left),bh=static_cast<UINT>(bottom-top);
        struct parameters{float rect[4];int clip[4];UINT details[4];} values{{x,y,sw,sh},{left,top,right,bottom},{type,w,h,0}};
        graphics.commands->UpdateSubresource(constants.Get(),0,nullptr,&values,0,0);
        ID3D11Buffer* buffer=constants.Get();
        D3D11_VIEWPORT viewport{static_cast<float>(left),static_cast<float>(top),static_cast<float>(bw),static_cast<float>(bh),0,1};
        if(type==2){
            if(!rtv_bound){ID3D11RenderTargetView* target=render_target.Get();graphics.commands->OMSetRenderTargets(1,&target,nullptr);}
            graphics.commands->OMSetBlendState(cursor_blend_state.Get(),nullptr,0xffffffff);
            graphics.commands->IASetInputLayout(nullptr);graphics.commands->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            graphics.commands->VSSetShader(vertex.Get(),nullptr,0);graphics.commands->PSSetShader(cursor_blend_ps.Get(),nullptr,0);
            graphics.commands->PSSetConstantBuffers(0,1,&buffer);
            ID3D11ShaderResourceView* s_view=shape_view.Get();graphics.commands->PSSetShaderResources(0,1,&s_view);
            graphics.commands->RSSetState(rasterizer.Get());graphics.commands->RSSetViewports(1,&viewport);
            graphics.commands->Draw(3,0);
            ID3D11ShaderResourceView* empty=nullptr;graphics.commands->PSSetShaderResources(0,1,&empty);
            graphics.commands->OMSetBlendState(nullptr,nullptr,0xffffffff);
            graphics.commands->OMSetRenderTargets(0,nullptr,nullptr);
            return;
        }
        if(!cursor_background||bw!=background_width||bh!=background_height){background_view.Reset();cursor_background.Reset();background_width=bw;background_height=bh;
            D3D11_TEXTURE2D_DESC desc{};desc.Width=bw;desc.Height=bh;desc.MipLevels=desc.ArraySize=1;desc.Format=output_format();desc.SampleDesc.Count=1;desc.BindFlags=D3D11_BIND_SHADER_RESOURCE;check(graphics.device->CreateTexture2D(&desc,nullptr,&cursor_background),"pointer background texture");check(graphics.device->CreateShaderResourceView(cursor_background.Get(),nullptr,&background_view),"pointer background SRV");}
        graphics.commands->OMSetRenderTargets(0,nullptr,nullptr);D3D11_BOX box{static_cast<UINT>(left),static_cast<UINT>(top),0,static_cast<UINT>(right),static_cast<UINT>(bottom),1};graphics.commands->CopySubresourceRegion(cursor_background.Get(),0,0,0,0,backbuffer.Get(),0,&box);
        ID3D11RenderTargetView* target=render_target.Get();graphics.commands->OMSetRenderTargets(1,&target,nullptr);graphics.commands->OMSetBlendState(nullptr,nullptr,0xffffffff);
        graphics.commands->IASetInputLayout(nullptr);graphics.commands->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);graphics.commands->VSSetShader(vertex.Get(),nullptr,0);graphics.commands->PSSetShader(pixel.Get(),nullptr,0);graphics.commands->PSSetConstantBuffers(0,1,&buffer);
        ID3D11ShaderResourceView* views[]={shape_view.Get(),background_view.Get()};graphics.commands->PSSetShaderResources(0,2,views);graphics.commands->RSSetState(rasterizer.Get());graphics.commands->RSSetViewports(1,&viewport);graphics.commands->Draw(3,0);
        ID3D11ShaderResourceView* empty[]={nullptr,nullptr};graphics.commands->PSSetShaderResources(0,2,empty);graphics.commands->OMSetRenderTargets(0,nullptr,nullptr);
    }
    // Snapshots and test pixels have a BGRA8 contract even when presenting scRGB.
    ComPtr<ID3D11Texture2D> snapshot_source() {
        if (!hdr) return backbuffer;
        D3D11_TEXTURE2D_DESC d{};
        backbuffer->GetDesc(&d);
        d.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        d.BindFlags = D3D11_BIND_RENDER_TARGET;
        d.MiscFlags = 0;
        ComPtr<ID3D11Texture2D> sdr;
        check(graphics.device->CreateTexture2D(&d, nullptr, &sdr), "SDR snapshot target");
        desktop_converter converter;
        desktop_color color{};
        color.hdr = true;
        converter.convert(graphics,backbuffer.Get(),sdr.Get(),color);
        return sdr;
    }
    bool draw(gpu_frame& frame,const uint8_t* metadata,UINT bytes){
        auto start=ticks();drawn=false;timing.draw_ms=timing.present_ms=0;if(!resize())return false;
        ComPtr<ID3D11Device> source;frame.texture->GetDevice(&source);if(source.Get()!=graphics.device.Get())check(DXGI_ERROR_INVALID_CALL,"decoded frame uses another D3D11 device; recreate renderer");
        RECT region=source_region;
        if(IsRectEmpty(&region))region={0,0,static_cast<LONG>(frame.width),static_cast<LONG>(frame.height)};
        if(region.right>static_cast<LONG>(frame.width)||region.bottom>static_cast<LONG>(frame.height))
            check(E_INVALIDARG,"renderer source region exceeds decoded frame");
        if(!frame_slot_acquired){
            DWORD ready=WaitForSingleObjectEx(frame_ready.get(),0,FALSE);
            if(ready==WAIT_TIMEOUT){++timing.skipped;++timing.busy;return false;}
            if(ready==WAIT_FAILED)check(HRESULT_FROM_WIN32(GetLastError()),"wait for swapchain frame latency");
            if(ready!=WAIT_OBJECT_0)check(E_UNEXPECTED,"unexpected swapchain wait status");
            frame_slot_acquired=true;
        }
        auto view=viewport_layout(width,height,region.right-region.left,region.bottom-region.top,zoom,pan_x,pan_y);
        view.source_x+=region.left;
        view.source_y+=region.top;
        float sx=static_cast<float>(view.destination_width)/view.source_width,sy=static_cast<float>(view.destination_height)/view.source_height;
        float ox=view.destination_x-view.source_x*sx,oy=view.destination_y-view.source_y*sy;
        RECT destination{view.destination_x,view.destination_y,view.destination_x+view.destination_width,view.destination_y+view.destination_height};
        D3D11_TEXTURE2D_DESC tex_desc{};frame.texture->GetDesc(&tex_desc);
        ID3D11ShaderResourceView* y_srv_ptr=nullptr;
        ID3D11ShaderResourceView* uv_srv_ptr=nullptr;
        bool use_array=false;
        if(ensure_video_shaders(tex_desc)){
            if((tex_desc.BindFlags&D3D11_BIND_SHADER_RESOURCE)&&frame.subresource<tex_desc.ArraySize){
                if(cached_video_tex!=frame.texture.Get()||cached_video_srvs.size()!=tex_desc.ArraySize){
                    cached_video_srvs.clear();
                    cached_video_srvs.resize(tex_desc.ArraySize);
                    cached_video_tex=frame.texture.Get();
                }
                auto& cached=cached_video_srvs[frame.subresource];
                if(!cached.y||!cached.uv){
                    D3D11_SHADER_RESOURCE_VIEW_DESC sy_desc{},suv_desc{};
                    sy_desc.Format=hdr ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_R8_UNORM;suv_desc.Format=hdr ? DXGI_FORMAT_R16G16_UNORM : DXGI_FORMAT_R8G8_UNORM;
                    if(tex_desc.ArraySize>1){
                        sy_desc.ViewDimension=suv_desc.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
                        sy_desc.Texture2DArray.MipLevels=suv_desc.Texture2DArray.MipLevels=1;
                        sy_desc.Texture2DArray.FirstArraySlice=suv_desc.Texture2DArray.FirstArraySlice=frame.subresource;
                        sy_desc.Texture2DArray.ArraySize=suv_desc.Texture2DArray.ArraySize=1;
                    }else{
                        sy_desc.ViewDimension=suv_desc.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D;
                        sy_desc.Texture2D.MipLevels=suv_desc.Texture2D.MipLevels=1;
                    }
                    if(FAILED(graphics.device->CreateShaderResourceView(frame.texture.Get(),&sy_desc,&cached.y))||
                       FAILED(graphics.device->CreateShaderResourceView(frame.texture.Get(),&suv_desc,&cached.uv))){
                        cached.y.Reset();cached.uv.Reset();
                    }
                }
                y_srv_ptr=cached.y.Get();
                uv_srv_ptr=cached.uv.Get();
                use_array=tex_desc.ArraySize>1;
            }
            if((!y_srv_ptr||!uv_srv_ptr)&&ensure_nv12_srv_copy(tex_desc)){
                graphics.commands->CopySubresourceRegion(nv12_srv_copy.Get(),0,0,0,0,frame.texture.Get(),frame.subresource,nullptr);
                y_srv_ptr=nv12_copy_y.Get();uv_srv_ptr=nv12_copy_uv.Get();use_array=false;
            }
        }
        bool rtv_bound=false;
        if(y_srv_ptr&&uv_srv_ptr){
            int exact=(view.source_width==view.destination_width&&view.source_height==view.destination_height)?1:0;
            video_constants_data cb_values{
                {static_cast<int>(frame.width),static_cast<int>(frame.height)},
                exact,scaling_filter,
                {static_cast<float>(view.source_x),static_cast<float>(view.source_y),
                 static_cast<float>(view.source_width)/view.destination_width,
                 static_cast<float>(view.source_height)/view.destination_height},
                {destination.left,destination.top,destination.right,destination.bottom},
                {region.left,region.top,region.right,region.bottom}
            };
            graphics.commands->UpdateSubresource(video_constants.Get(),0,nullptr,&cb_values,0,0);
            graphics.commands->OMSetBlendState(nullptr,nullptr,0xffffffff);
            graphics.commands->IASetInputLayout(nullptr);
            graphics.commands->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            graphics.commands->VSSetShader(video_vs.Get(),nullptr,0);
            ID3D11Buffer* cb_buf=video_constants.Get();
            graphics.commands->PSSetConstantBuffers(0,1,&cb_buf);
            graphics.commands->RSSetState(rasterizer.Get());
            UINT region_w=static_cast<UINT>(region.right-region.left);
            UINT region_h=static_cast<UINT>(region.bottom-region.top);
            if(!hdr&&exact==0&&scaling_filter!=2&&video_nv12_rgb_ps&&video_nv12_rgb_arr_ps&&video_scale_rgb_ps&&
               ensure_scaled_rgb(region_w,region_h)){
                // Pass 1: bilateral NV12 -> RGB once per source pixel in sourceRect.
                ID3D11RenderTargetView* rgb_rtv=scaled_rgb_rtv.Get();
                graphics.commands->OMSetRenderTargets(1,&rgb_rtv,nullptr);
                graphics.commands->PSSetShader(use_array?video_nv12_rgb_arr_ps.Get():video_nv12_rgb_ps.Get(),nullptr,0);
                ID3D11ShaderResourceView* srvs[2]={y_srv_ptr,uv_srv_ptr};
                graphics.commands->PSSetShaderResources(0,2,srvs);
                D3D11_VIEWPORT vp1{0.0f,0.0f,static_cast<float>(region_w),static_cast<float>(region_h),0.0f,1.0f};
                graphics.commands->RSSetViewports(1,&vp1);
                graphics.commands->Draw(3,0);
                ID3D11ShaderResourceView* empty[2]={nullptr,nullptr};
                graphics.commands->PSSetShaderResources(0,2,empty);
                // Pass 2: Catmull-Rom or bilinear filter over intermediate RGB to swapchain backbuffer.
                ID3D11RenderTargetView* target_rtv=render_target.Get();
                graphics.commands->OMSetRenderTargets(1,&target_rtv,nullptr);
                graphics.commands->PSSetShader(video_scale_rgb_ps.Get(),nullptr,0);
                ID3D11ShaderResourceView* rgb_srv=scaled_rgb_srv.Get();
                graphics.commands->PSSetShaderResources(2,1,&rgb_srv);
                D3D11_VIEWPORT vp2{0.0f,0.0f,static_cast<float>(width),static_cast<float>(height),0.0f,1.0f};
                graphics.commands->RSSetViewports(1,&vp2);
                graphics.commands->Draw(3,0);
                ID3D11ShaderResourceView* empty_rgb=nullptr;
                graphics.commands->PSSetShaderResources(2,1,&empty_rgb);
                rtv_bound=true;
            }else{
                ID3D11RenderTargetView* target_rtv=render_target.Get();
                graphics.commands->OMSetRenderTargets(1,&target_rtv,nullptr);
                graphics.commands->PSSetShader(use_array?video_ps_arr.Get():video_ps.Get(),nullptr,0);
                ID3D11ShaderResourceView* srvs[2]={y_srv_ptr,uv_srv_ptr};
                graphics.commands->PSSetShaderResources(0,2,srvs);
                D3D11_VIEWPORT vp{0.0f,0.0f,static_cast<float>(width),static_cast<float>(height),0.0f,1.0f};
                graphics.commands->RSSetViewports(1,&vp);
                graphics.commands->Draw(3,0);
                ID3D11ShaderResourceView* empty[2]={nullptr,nullptr};
                graphics.commands->PSSetShaderResources(0,2,empty);
                rtv_bound=true;
            }
        }else{
            if (hdr) check(DXGI_ERROR_UNSUPPORTED, "P010 shader path unavailable");
            setup_processor(frame);
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC in{};in.ViewDimension=D3D11_VPIV_DIMENSION_TEXTURE2D;in.Texture2D.ArraySlice=frame.subresource;
            ComPtr<ID3D11VideoProcessorInputView> input;check(video->CreateVideoProcessorInputView(frame.texture.Get(),enumerator.Get(),&in,&input),"renderer NV12 input view");
            RECT src{view.source_x,view.source_y,view.source_x+view.source_width,view.source_y+view.source_height},target{0,0,static_cast<LONG>(width),static_cast<LONG>(height)};
            video_commands->VideoProcessorSetStreamSourceRect(processor.Get(),0,TRUE,&src);video_commands->VideoProcessorSetStreamDestRect(processor.Get(),0,TRUE,&destination);video_commands->VideoProcessorSetOutputTargetRect(processor.Get(),TRUE,&target);
            D3D11_VIDEO_COLOR black{};black.RGBA.A=1;video_commands->VideoProcessorSetOutputBackgroundColor(processor.Get(),FALSE,&black);
            D3D11_VIDEO_PROCESSOR_COLOR_SPACE yuv{};yuv.YCbCr_Matrix=1;yuv.Nominal_Range=1;D3D11_VIDEO_PROCESSOR_COLOR_SPACE rgb{};rgb.YCbCr_Matrix=1;rgb.Nominal_Range=2;video_commands->VideoProcessorSetStreamColorSpace(processor.Get(),0,&yuv);video_commands->VideoProcessorSetOutputColorSpace(processor.Get(),&rgb);
            D3D11_VIDEO_PROCESSOR_STREAM stream{};stream.Enable=TRUE;stream.pInputSurface=input.Get();check(video_commands->VideoProcessorBlt(processor.Get(),output_view.Get(),0,1,&stream),"NV12 direct to swapchain video processor");
        }
        pointer(metadata,bytes,sx,sy,ox,oy,destination,rtv_bound);timing.draw_ms=elapsed_ms(start);drawn=true;return true;
    }
    HRESULT present(){
        lifetime.verify();if(!drawn)return S_FALSE;
        last_present_flags=DXGI_PRESENT_DO_NOT_WAIT;
        if(sync_interval==0&&(swap_chain_flags&DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING))
            last_present_flags|=DXGI_PRESENT_ALLOW_TEARING;
        auto start=ticks();HRESULT hr=swap->Present(sync_interval,last_present_flags);last_present=hr;timing.present_ms=elapsed_ms(start);drawn=false;
        // D3D11 rotates buffer zero automatically. Each draw binds the cached RTV again.
        graphics.commands->OMSetRenderTargets(0,nullptr,nullptr);
        if(hr==DXGI_STATUS_OCCLUDED){visibility.presented(hr,GetTickCount64());++timing.skipped;++timing.occluded;return S_FALSE;}
        if(hr==DXGI_ERROR_WAS_STILL_DRAWING){++timing.skipped;++timing.busy;return S_FALSE;}
        check(hr,"swapchain Present");
        if(hr==DXGI_STATUS_MODE_CHANGED){width=height=0;++timing.skipped;return S_FALSE;}
        if(hr!=S_OK)check(E_UNEXPECTED,"unexpected successful swapchain Present status");
        // Only an accepted present consumes the acquired slot.
        frame_slot_acquired=false;
        ++timing.presents;return S_OK;
    }
};
LRESULT CALLBACK child_proc(HWND hwnd,UINT message,WPARAM wparam,LPARAM lparam){if(message==WM_ERASEBKGND)return 1;return DefWindowProcW(hwnd,message,wparam,lparam);}
}
RD int32_t rd_window_create(void* parent,void** child){if(!parent||!child)return E_INVALIDARG;*child=nullptr;return guarded([&]{
    static std::once_flag once;std::call_once(once,[]{WNDCLASSW type{};type.lpfnWndProc=child_proc;type.hInstance=GetModuleHandleW(nullptr);type.lpszClassName=L"RelaxDeskD3D11Surface";check(RegisterClassW(&type)?S_OK:HRESULT_FROM_WIN32(GetLastError()),"register render window");});
    HWND hwnd=CreateWindowExW(0,L"RelaxDeskD3D11Surface",L"",WS_CHILD|WS_VISIBLE|WS_CLIPSIBLINGS|WS_CLIPCHILDREN,0,0,1,1,static_cast<HWND>(parent),nullptr,GetModuleHandleW(nullptr),nullptr);check(hwnd?S_OK:HRESULT_FROM_WIN32(GetLastError()),"create render child HWND");++live_resources[5];*child=hwnd;});}
RD int32_t rd_window_destroy(void* child){if(!child)return E_INVALIDARG;return guarded([&]{check(DestroyWindow(static_cast<HWND>(child))?S_OK:HRESULT_FROM_WIN32(GetLastError()),"destroy render child HWND");--live_resources[5];});}
// Query a fresh factory so a monitor move or Windows HDR toggle invalidates the offer.
RD int32_t rd_window_hdr(void* window) {
    auto hwnd = static_cast<HWND>(window);
    if (!IsWindow(hwnd)) return S_FALSE;
    return monitor_color_space(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONULL)) ==
        DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020 ? S_OK : S_FALSE;
}

RD int32_t rd_renderer_create(void* frame,void* hwnd,void** renderer){if(!frame||!hwnd||!renderer)return E_INVALIDARG;*renderer=nullptr;return guarded([&]{*renderer=new renderer_context(*static_cast<gpu_frame*>(frame),static_cast<HWND>(hwnd));});}
RD int32_t rd_viewport_calculate(int32_t width,int32_t height,int32_t video_width,int32_t video_height,int32_t zoom,double pan_x,double pan_y,rd_viewport* layout){if(!layout)return E_POINTER;return guarded([&]{*layout=viewport_layout(width,height,video_width,video_height,zoom,pan_x,pan_y);});}
RD int32_t rd_renderer_set_options(void* renderer,int32_t vertical_sync,int32_t scaling_filter){
    if(!renderer||(vertical_sync!=0&&vertical_sync!=1)||scaling_filter<0||scaling_filter>2)return E_INVALIDARG;
    return guarded([&]{auto& r=*static_cast<renderer_context*>(renderer);r.lifetime.verify();
        r.sync_interval=static_cast<UINT>(vertical_sync);r.scaling_filter=scaling_filter;});
}
RD int32_t rd_renderer_set_view(void* renderer,int32_t zoom,double pan_x,double pan_y){if(!renderer)return E_POINTER;return guarded([&]{auto& r=*static_cast<renderer_context*>(renderer);r.lifetime.verify();viewport_layout(1,1,1,1,zoom,pan_x,pan_y);r.zoom=zoom;r.pan_x=pan_x;r.pan_y=pan_y;});}
RD int32_t rd_renderer_set_source(void* renderer,int32_t x,int32_t y,int32_t width,int32_t height){
    if(!renderer||x<0||y<0||width<0||height<0)return E_INVALIDARG;
    bool full_frame=x==0&&y==0&&width==0&&height==0;
    if(!full_frame&&(width==0||height==0||static_cast<int64_t>(x)+width>65536||
        static_cast<int64_t>(y)+height>65536))return E_INVALIDARG;
    return guarded([&]{auto& r=*static_cast<renderer_context*>(renderer);r.lifetime.verify();
        r.source_region={x,y,x+width,y+height};});
}
RD int32_t rd_renderer_draw(void* renderer,void* frame,const uint8_t* metadata,uint32_t bytes){if(!renderer||!frame||!metadata)return E_INVALIDARG;bool rendered=false;HRESULT hr=guarded([&]{rendered=static_cast<renderer_context*>(renderer)->draw(*static_cast<gpu_frame*>(frame),metadata,bytes);});return FAILED(hr)?hr:rendered?S_OK:S_FALSE;}
RD int32_t rd_renderer_present(void* renderer,rd_render_timing* timing){if(!renderer||!timing)return E_INVALIDARG;HRESULT result=S_OK;HRESULT hr=guarded([&]{auto& r=*static_cast<renderer_context*>(renderer);result=r.present();*timing=r.timing;});return FAILED(hr)?hr:result;}
RD int32_t rd_renderer_diagnostics(void* renderer,const char** json){if(!renderer||!json)return E_INVALIDARG;static thread_local std::string text;return guarded([&]{
    auto& r=*static_cast<renderer_context*>(renderer);r.lifetime.verify();ComPtr<IDXGIDevice> device;check(r.graphics.device.As(&device),"render diagnostic device");ComPtr<IDXGIAdapter> adapter;check(device->GetAdapter(&adapter),"render diagnostic adapter");DXGI_ADAPTER_DESC desc{};check(adapter->GetDesc(&desc),"render diagnostic adapter desc");
    HWND root=GetAncestor(r.hwnd,GA_ROOT);RECT window{},child{},monitor{};GetWindowRect(root,&window);GetWindowRect(r.hwnd,&child);HMONITOR target=MonitorFromWindow(root,MONITOR_DEFAULTTONEAREST);MONITORINFO info{};info.cbSize=sizeof(info);if(GetMonitorInfoW(target,&info))monitor=info.rcMonitor;
    BOOL composition=FALSE;DwmIsCompositionEnabled(&composition);DWORD cloaked=0;DwmGetWindowAttribute(root,DWMWA_CLOAKED,&cloaked,sizeof(cloaked));
    bool found=false,match=false;ComPtr<IDXGIFactory1> factory;check(adapter->GetParent(IID_PPV_ARGS(&factory)),"render diagnostic factory");
    for(UINT i=0;i<64&&!found;++i){ComPtr<IDXGIAdapter1> candidate;if(factory->EnumAdapters1(i,&candidate)==DXGI_ERROR_NOT_FOUND)break;DXGI_ADAPTER_DESC1 d{};candidate->GetDesc1(&d);
        for(UINT o=0;o<64;++o){ComPtr<IDXGIOutput> output;if(candidate->EnumOutputs(o,&output)==DXGI_ERROR_NOT_FOUND)break;DXGI_OUTPUT_DESC od{};output->GetDesc(&od);if(od.Monitor==target){found=true;match=d.AdapterLuid.HighPart==desc.AdapterLuid.HighPart&&d.AdapterLuid.LowPart==desc.AdapterLuid.LowPart;break;}}}
    DXGI_SWAP_CHAIN_DESC1 chain{};check(r.swap->GetDesc1(&chain),"render diagnostic swap desc");
    auto rect=[](RECT v){std::ostringstream s;s<<'['<<v.left<<','<<v.top<<','<<v.right<<','<<v.bottom<<']';return s.str();};std::ostringstream s;
    s<<"{\"hdr_scrgb\":"<<(r.hdr?"true":"false")<<",\"device_luid_high\":"<<desc.AdapterLuid.HighPart<<",\"device_luid_low\":"<<desc.AdapterLuid.LowPart<<",\"window_output_found\":"<<found<<",\"device_window_adapter_match\":"<<match<<",\"window_rect\":"<<rect(window)<<",\"child_rect\":"<<rect(child)<<",\"monitor_rect\":"<<rect(monitor)<<",\"visible\":"<<IsWindowVisible(root)<<",\"iconic\":"<<IsIconic(root)<<",\"cloaked\":"<<cloaked<<",\"dpi\":"<<GetDpiForWindow(root)<<",\"dwm_enabled\":"<<composition<<",\"last_present_hr\":"<<static_cast<uint32_t>(r.last_present)<<",\"last_test_hr\":"<<static_cast<uint32_t>(r.last_test)<<",\"test_calls\":"<<r.test_calls<<",\"occlusion_idle\":"<<r.visibility.idle<<",\"hwnd_thread\":"<<r.window_thread<<",\"render_thread\":"<<GetCurrentThreadId()<<",\"swap_effect\":"<<chain.SwapEffect<<",\"swap_width\":"<<chain.Width<<",\"swap_height\":"<<chain.Height<<",\"buffer_count\":"<<chain.BufferCount<<",\"factory_current\":"<<factory->IsCurrent()<<",\"device_removed_hr\":"<<static_cast<uint32_t>(r.graphics.device->GetDeviceRemovedReason())<<",\"sync_interval\":"<<r.sync_interval<<",\"scaling_filter\":"<<r.scaling_filter<<",\"hlsl_video_active\":"<<(r.hlsl_video_ready?"true":"false")
        <<",\"swap_allow_tearing\":"<<((chain.Flags&DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING)?"true":"false")
        <<",\"last_present_flags\":"<<r.last_present_flags<<'}';text=s.str();*json=text.c_str();});}
// Only the synthetic software-input fixture calls this after successful Present.
// Sample the middle two scan lines of 16 cells, never the full decoded surface.
RD int32_t rd_renderer_input_marker(void* renderer, void* frame, uint32_t* bits) {
    if (!renderer || !bits) return E_INVALIDARG;
    return guarded([&] {
        auto& r = *static_cast<renderer_context*>(renderer);
        r.lifetime.verify();
        auto* context = r.graphics.commands.Get();
        if (frame) {
            auto& f = *static_cast<gpu_frame*>(frame);
            D3D11_TEXTURE2D_DESC desc{};
            f.texture->GetDesc(&desc);
            if (desc.Format != DXGI_FORMAT_NV12 || f.width < 256 || f.height < 16)
                check(E_INVALIDARG, "NV12 marker surface");
            if (!r.marker_staging) {
                desc.Width = 256;
                desc.Height = 2;
                desc.MipLevels = desc.ArraySize = 1;
                desc.Usage = D3D11_USAGE_STAGING;
                desc.BindFlags = desc.MiscFlags = 0;
                desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                check(r.graphics.device->CreateTexture2D(&desc, nullptr, &r.marker_staging), "marker staging");
            }
            const D3D11_BOX region{0, 8, 0, 256, 10, 1};
            context->CopySubresourceRegion(r.marker_staging.Get(), 0, 0, 0, 0, f.texture.Get(), f.subresource, &region);
            context->Flush();
            return;
        }
        if (!r.marker_staging) check(E_INVALIDARG, "missing marker staging");
        D3D11_MAPPED_SUBRESOURCE map{};
        auto hr = context->Map(r.marker_staging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &map);
        if (hr == DXGI_ERROR_WAS_STILL_DRAWING) throw failure{S_FALSE};
        check(hr, "poll marker staging");
        const auto* luma = static_cast<const uint8_t*>(map.pData);
        uint32_t value = 0;
        for (unsigned i = 0; i < 16; ++i)
            if (luma[16 * i + 8] > 128) value |= 1u << i;
        context->Unmap(r.marker_staging.Get(), 0);
        *bits = value;
    });
}

// Explicit synthetic test only: measure linear luminance before Windows composition.
RD int32_t rd_renderer_hdr_ramp(void* renderer, float* nits, uint32_t count) {
    if (!renderer || !nits || count != 5) return E_INVALIDARG;
    return guarded([&] {
        auto& r = *static_cast<renderer_context*>(renderer);
        r.lifetime.verify();
        if (!r.hdr || !r.drawn || r.width < 10 || !r.height) check(E_INVALIDARG,"HDR ramp requires scRGB draw");
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = r.width;
        desc.Height = desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        ComPtr<ID3D11Texture2D> row;
        check(r.graphics.device->CreateTexture2D(&desc,nullptr,&row), "HDR ramp row");
        D3D11_BOX box{0,r.height/2,0,r.width,r.height/2+1,1};
        r.graphics.commands->CopySubresourceRegion(row.Get(),0,0,0,0,r.backbuffer.Get(),0,&box);
        D3D11_MAPPED_SUBRESOURCE map{};
        check(r.graphics.commands->Map(row.Get(),0,D3D11_MAP_READ,0,&map), "HDR ramp map");
        auto* values = static_cast<const uint16_t*>(map.pData);
        for (UINT i = 0; i < count; ++i) {
            UINT x = (2*i+1)*r.width/10;
            nits[i] = 80.f * DirectX::PackedVector::XMConvertHalfToFloat(values[x*4+1]);
        }
        r.graphics.commands->Unmap(row.Get(),0);
    });
}

RD int32_t rd_renderer_probe_pixel(void* renderer,uint32_t x,uint32_t y,uint32_t* bgra){if(!renderer||!bgra)return E_INVALIDARG;return guarded([&]{auto& r=*static_cast<renderer_context*>(renderer);r.lifetime.verify();if(!r.drawn||x>=r.width||y>=r.height)check(E_INVALIDARG,"probe requires a drawn, unpresented frame");
    D3D11_TEXTURE2D_DESC desc{};desc.Width=desc.Height=desc.MipLevels=desc.ArraySize=1;desc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;desc.SampleDesc.Count=1;desc.Usage=D3D11_USAGE_STAGING;desc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
    ComPtr<ID3D11Texture2D> pixel;check(r.graphics.device->CreateTexture2D(&desc,nullptr,&pixel),"explicit test pixel probe");D3D11_BOX box{x,y,0,x+1,y+1,1};r.graphics.commands->CopySubresourceRegion(pixel.Get(),0,0,0,0,r.snapshot_source().Get(),0,&box);D3D11_MAPPED_SUBRESOURCE mapped{};check(r.graphics.commands->Map(pixel.Get(),0,D3D11_MAP_READ,0,&mapped),"test pixel Map");memcpy(bgra,mapped.pData,4);r.graphics.commands->Unmap(pixel.Get(),0);});}
RD int32_t rd_renderer_read_frame(void* renderer,uint8_t* bgra,uint32_t capacity){
    if(!renderer||!bgra)return E_INVALIDARG;
    return guarded([&]{
        auto& r=*static_cast<renderer_context*>(renderer);r.lifetime.verify();
        if(!r.drawn||!r.width||!r.height)check(E_INVALIDARG,"read_frame requires a drawn, unpresented frame");
        if(capacity!=static_cast<uint64_t>(r.width)*r.height*4)check(E_INVALIDARG,"read_frame capacity mismatch");
        D3D11_TEXTURE2D_DESC desc{};desc.Width=r.width;desc.Height=r.height;desc.MipLevels=desc.ArraySize=1;desc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;desc.SampleDesc.Count=1;desc.Usage=D3D11_USAGE_STAGING;desc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        ComPtr<ID3D11Texture2D> stage;check(r.graphics.device->CreateTexture2D(&desc,nullptr,&stage),"explicit test backbuffer staging");
        r.graphics.commands->CopyResource(stage.Get(),r.snapshot_source().Get());
        D3D11_MAPPED_SUBRESOURCE mapped{};check(r.graphics.commands->Map(stage.Get(),0,D3D11_MAP_READ,0,&mapped),"test backbuffer Map");
        for(UINT y=0;y<r.height;++y)memcpy(bgra+static_cast<size_t>(y)*r.width*4,static_cast<const uint8_t*>(mapped.pData)+static_cast<size_t>(y)*mapped.RowPitch,r.width*4);
        r.graphics.commands->Unmap(stage.Get(),0);
    });
}
RD void rd_renderer_destroy(void* renderer){delete static_cast<renderer_context*>(renderer);}
