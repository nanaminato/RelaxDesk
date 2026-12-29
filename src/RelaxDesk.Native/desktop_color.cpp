#include "internal.h"
#include <algorithm>
#include <cmath>
#include <sstream>

#include "desktop_vs.h"
#include "desktop_ps.h"

void desktop_converter::convert(gpu& graphics,ID3D11Texture2D* source,ID3D11Texture2D* target,const desktop_color& color,float shoulder){
    D3D11_TEXTURE2D_DESC input{},output{};source->GetDesc(&input);target->GetDesc(&output);
    if(input.Width!=output.Width||input.Height!=output.Height)check(E_INVALIDARG,"desktop conversion dimensions");
    if(input.Format==DXGI_FORMAT_R10G10B10A2_UNORM&&color.hdr)
        check(DXGI_ERROR_UNSUPPORTED,"ambiguous RGB10 HDR capture: transfer function unknown; scRGB required");
    if(!vertex){
        check(graphics.device->CreateVertexShader(desktop_vs_bytecode,sizeof(desktop_vs_bytecode),nullptr,&vertex),"desktop conversion VS");
        check(graphics.device->CreatePixelShader(desktop_ps_bytecode,sizeof(desktop_ps_bytecode),nullptr,&pixel),"desktop conversion PS");
        D3D11_BUFFER_DESC d{};d.ByteWidth=16;d.Usage=D3D11_USAGE_DEFAULT;d.BindFlags=D3D11_BIND_CONSTANT_BUFFER;check(graphics.device->CreateBuffer(&d,nullptr,&constants),"desktop color constants");
    }
    ID3D11ShaderResourceView* active_srv = nullptr;
    if (input.BindFlags & D3D11_BIND_SHADER_RESOURCE) {
        for (auto& entry : direct_cache) {
            if (entry.source == source && entry.width == input.Width &&
                entry.height == input.Height && entry.format == input.Format && entry.view) {
                active_srv = entry.view.Get();
                break;
            }
        }
        if (!active_srv) {
            auto& slot = direct_cache[direct_next];
            direct_next = (direct_next + 1) % std::size(direct_cache);
            slot.view.Reset();
            slot.source = nullptr;
            check(graphics.device->CreateShaderResourceView(source, nullptr, &slot.view), "desktop direct shader resource view");
            slot.source = source;
            slot.width = input.Width;
            slot.height = input.Height;
            slot.format = input.Format;
            active_srv = slot.view.Get();
        }
    } else {
        D3D11_TEXTURE2D_DESC cached{};
        if (readable) readable->GetDesc(&cached);
        if (!readable || cached.Width != input.Width || cached.Height != input.Height || cached.Format != input.Format) {
            view.Reset();
            readable.Reset();
            auto d = input;
            d.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            d.Usage = D3D11_USAGE_DEFAULT;
            d.CPUAccessFlags = d.MiscFlags = 0;
            check(graphics.device->CreateTexture2D(&d, nullptr, &readable), "desktop shader-readable texture");
            check(graphics.device->CreateShaderResourceView(readable.Get(), nullptr, &view), "desktop shader resource view");
        }
        active_srv = view.Get();
    }
    if (cached_rtv_target != target || !cached_rtv) {
        cached_rtv.Reset();
        cached_rtv_target = nullptr;
        check(graphics.device->CreateRenderTargetView(target, nullptr, &cached_rtv), "desktop BGRA output view");
        cached_rtv_target = target;
    }
    if (multithread_ctx != graphics.commands.Get()) {
        multithread.Reset();
        graphics.commands.As(&multithread);
        multithread_ctx = graphics.commands.Get();
    }
    struct command_guard {
        ID3D10Multithread* p;
        explicit command_guard(ID3D10Multithread* value) : p(value) { if (p) p->Enter(); }
        ~command_guard() { if (p) p->Leave(); }
    } guard(multithread.Get());
    // Duplication surfaces need not be shader-readable. One GPU copy supplies
    // that binding only when needed; no Map/readback/byte[] occurs on this production path.
    if (!(input.BindFlags & D3D11_BIND_SHADER_RESOURCE))
        graphics.commands->CopyResource(readable.Get(), source);
    UINT kind = input.Format == DXGI_FORMAT_R16G16B16A16_FLOAT ? 1 :
        input.Format == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB || input.Format == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB || input.Format == DXGI_FORMAT_B8G8R8X8_UNORM_SRGB ? 3 : 0;
    const float white = std::clamp(color.white_nits, 1.0f, 10000.0f);
    const float headroom = shoulder == .8f ? .2f : 1.f - shoulder;
    if (!constants_valid || last_kind != kind || last_white != white || last_shoulder != shoulder || last_headroom != headroom) {
        struct settings { UINT kind; float white, shoulder, headroom; } settings{kind, white, shoulder, headroom};
        graphics.commands->UpdateSubresource(constants.Get(), 0, nullptr, &settings, 0, 0);
        last_kind = kind;
        last_white = white;
        last_shoulder = shoulder;
        last_headroom = headroom;
        constants_valid = true;
    }
    auto* rtv = cached_rtv.Get();
    graphics.commands->OMSetRenderTargets(1, &rtv, nullptr);
    graphics.commands->OMSetBlendState(nullptr, nullptr, 0xffffffff);
    graphics.commands->IASetInputLayout(nullptr);
    graphics.commands->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    graphics.commands->VSSetShader(vertex.Get(), nullptr, 0);
    graphics.commands->PSSetShader(pixel.Get(), nullptr, 0);
    graphics.commands->RSSetState(nullptr);
    auto* buffer = constants.Get();
    graphics.commands->PSSetConstantBuffers(0, 1, &buffer);
    graphics.commands->PSSetShaderResources(0, 1, &active_srv);
    D3D11_VIEWPORT viewport{0, 0, static_cast<float>(output.Width), static_cast<float>(output.Height), 0, 1};
    graphics.commands->RSSetViewports(1, &viewport);
    graphics.commands->Draw(3, 0);
    ID3D11ShaderResourceView* empty = nullptr;
    graphics.commands->PSSetShaderResources(0, 1, &empty);
    graphics.commands->OMSetRenderTargets(0, nullptr, nullptr);
}

// A cached DXGI output can keep reporting the old color space after a
// Windows HDR toggle. Enumerate from a fresh factory for both endpoints.
DXGI_COLOR_SPACE_TYPE monitor_color_space(HMONITOR monitor) {
    ComPtr<IDXGIFactory1> factory;
    if (!monitor || FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) return DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709;
    for (UINT a = 0;; ++a) {
        ComPtr<IDXGIAdapter1> adapter;
        if (FAILED(factory->EnumAdapters1(a, &adapter))) break;
        for (UINT i = 0;; ++i) {
            ComPtr<IDXGIOutput> output;
            if (FAILED(adapter->EnumOutputs(i, &output))) break;
            ComPtr<IDXGIOutput6> advanced;
            DXGI_OUTPUT_DESC1 desc{};
            if (SUCCEEDED(output.As(&advanced)) && SUCCEEDED(advanced->GetDesc1(&desc)) && desc.Monitor == monitor)
                return desc.ColorSpace;
        }
    }
    return DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709;
}

void capture_context::refresh_color(DXGI_COLOR_SPACE_TYPE space){
    bool hdr = space == DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020;
    if (color_checked && color.hdr != hdr)
        check(DXGI_ERROR_ACCESS_LOST,"display HDR mode changed; recreate capture and encoder");
    color_checked=GetTickCount64();color={};
    color.output_space = space;
    color.hdr = hdr;
    UINT32 count=0,modes=0;if(GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS,&count,&modes)!=ERROR_SUCCESS)return;
    std::vector<DISPLAYCONFIG_PATH_INFO> paths(count);std::vector<DISPLAYCONFIG_MODE_INFO> mode(modes);
    if(QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS,&count,paths.data(),&modes,mode.data(),nullptr)!=ERROR_SUCCESS)return;
    for(UINT32 i=0;i<count;++i){
        DISPLAYCONFIG_SOURCE_DEVICE_NAME name{};name.header={DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,sizeof(name),paths[i].sourceInfo.adapterId,paths[i].sourceInfo.id};
        if(DisplayConfigGetDeviceInfo(&name.header)!=ERROR_SUCCESS||_wcsicmp(name.viewGdiDeviceName,output.DeviceName)!=0)continue;
        DISPLAYCONFIG_SDR_WHITE_LEVEL white{};white.header={DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL,sizeof(white),paths[i].targetInfo.adapterId,paths[i].targetInfo.id};
        if(DisplayConfigGetDeviceInfo(&white.header)==ERROR_SUCCESS&&white.SDRWhiteLevel>0){color.white_nits=std::clamp(80.0f*white.SDRWhiteLevel/1000.0f,1.0f,10000.0f);color.white_known=true;}break;
    }
}

RD int32_t rd_capture_color_status(void* context,const char** json){if(!context||!json)return E_INVALIDARG;static thread_local std::string text;return guarded([&]{
    auto& c=*static_cast<capture_context*>(context);c.lifetime.verify();std::ostringstream s;
    const char* transform=c.source_format==DXGI_FORMAT_R16G16B16A16_FLOAT?"scRGB-to-SDR":"SDR";
    s<<"{\"source_format\":"<<c.source_format<<",\"output_format\":87,\"hdr_active\":"<<(c.color.hdr?"true":"false")<<",\"sdr_white_nits\":"<<c.color.white_nits<<",\"white_level_known\":"<<(c.color.white_known?"true":"false")<<",\"capture_api\":\""<<(c.hdr_session?"Windows.Graphics.Capture":"DesktopDuplication")<<"\",\"transform\":\""<<transform<<"\"";
    if(auto interval=c.wgc_update_interval())s<<",\"wgc_min_update_interval_100ns\":"<<*interval;
    s<<'}';text=s.str();*json=text.c_str();
});}
