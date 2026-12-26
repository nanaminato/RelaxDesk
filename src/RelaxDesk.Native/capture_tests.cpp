#include "codec_internal.h"
#include "capture_frame.h"
#include "desktop_formats.h"
#include <sstream>
#include <algorithm>
#include <cmath>
#include <DirectXPackedVector.h>

RD int32_t rd_capture_self_test(const char** report){if(!report)return E_POINTER;static thread_local std::string text;return guarded([&]{
    int tests=0;
    auto require=[&](bool ok,const char* name){check(ok?S_OK:E_FAIL,name);++tests;};
    for (bool hdr : {false, true}) {
        capture_context c;
        auto pq = DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020;
        auto sdr = DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709;
        c.refresh_color(hdr ? pq : sdr);
        c.refresh_color(hdr ? pq : sdr);
        bool lost = false;
        try { c.refresh_color(hdr ? sdr : pq); }
        catch (const failure& e) { lost = e.hr == DXGI_ERROR_ACCESS_LOST; }
        require(lost && c.color.hdr == hdr, "HDR change invalidates capture before publishing the new mode");
    }
    bool offers_fp16=false,offers_bgra8=false,offers_rgb10=false;
    for(auto format:desktop_formats){offers_fp16|=format==DXGI_FORMAT_R16G16B16A16_FLOAT;offers_bgra8|=format==DXGI_FORMAT_B8G8R8A8_UNORM;offers_rgb10|=format==DXGI_FORMAT_R10G10B10A2_UNORM;}
    require(offers_fp16&&offers_bgra8&&!offers_rgb10,"duplication requests scRGB and compatibility BGRA, never ambiguous RGB10");
    DXGI_OUTDUPL_FRAME_INFO pointer{};pointer.LastMouseUpdateTime.QuadPart=2;
    require(classify_capture(pointer,false)==capture_action::wait,"pointer-only before initial image must wait");
    require(classify_capture(pointer,true)==capture_action::cached,"pointer-only must reuse cached image");
    auto desktop=pointer;desktop.LastPresentTime.QuadPart=1;desktop.AccumulatedFrames=1;
    require(classify_capture(desktop,true)==capture_action::desktop,"real image update must copy image");
    auto accumulated=pointer;accumulated.AccumulatedFrames=1;require(classify_capture(accumulated,true)==capture_action::desktop,"accumulated image is not pointer-only");
    auto metadata=pointer;metadata.TotalMetadataBufferSize=16;require(classify_capture(metadata,true)==capture_action::desktop,"image metadata must not be ignored");
    require(capture_dimensions(3840,2160),"4K pixel boundary");require(capture_dimensions(1080,7680),"portrait/stacked dimensions within same pixel cap");
    require(!capture_dimensions(0,1080)&&!capture_dimensions(1920,0),"zero dimensions rejected");
    require(!capture_dimensions(8193,1)&&!capture_dimensions(8192,8192),"dimension and pixel caps remain bounded");
    struct fake_owner{int releases=0;HRESULT result=S_OK;HRESULT ReleaseFrame(){++releases;return result;}};
    fake_owner normal;{capture_lease frame{&normal};require(frame.finish()==S_OK,"explicit frame release");}require(normal.releases==1,"success releases exactly once");
    fake_owner exceptional;try{capture_lease frame{&exceptional};throw 1;}catch(int){}require(exceptional.releases==1,"exception releases exactly once");
    fake_owner failed;failed.result=E_FAIL;{capture_lease frame{&failed};require(frame.finish()==E_FAIL,"ReleaseFrame failure is observable");}require(failed.releases==1,"failed release is not repeated");
    {
        capture_context c;
        check(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_WARP,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,nullptr,0,D3D11_SDK_VERSION,&c.graphics.device,nullptr,&c.graphics.commands),"capture self-test WARP device");
        auto make=[&](UINT width,UINT height,DXGI_FORMAT format,const void* pixels=nullptr){
            D3D11_TEXTURE2D_DESC d{};d.Width=width;d.Height=height;d.MipLevels=d.ArraySize=d.SampleDesc.Count=1;d.Format=format;d.BindFlags=D3D11_BIND_SHADER_RESOURCE;
            D3D11_SUBRESOURCE_DATA initial{pixels,width*(format==DXGI_FORMAT_R16G16B16A16_FLOAT?8u:4u),0};ComPtr<ID3D11Texture2D> texture;check(c.graphics.device->CreateTexture2D(&d,pixels?&initial:nullptr,&texture),"self-test texture");ComPtr<IDXGIResource> resource;check(texture.As(&resource),"self-test resource");return resource;
        };
        uint32_t pixels[16];for(auto& pixel:pixels)pixel=0xff332211;
        auto bgra=make(4,4,DXGI_FORMAT_B8G8R8A8_UNORM,pixels);
        auto other=make(1,1,DXGI_FORMAT_R8G8B8A8_UNORM);
        c.duplication_desc.ModeDesc.Width=c.duplication_desc.ModeDesc.Height=4;c.duplication_desc.ModeDesc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;
        require(!c.accept_surface(pointer,other.Get()),"initial pointer-only does not initialize pixels from unrelated resource");
        require(c.accept_surface(desktop,bgra.Get()),"real desktop texture accepted");
        uint32_t readback[16]{};check(rd_capture_pixels(&c,reinterpret_cast<uint8_t*>(readback),sizeof(readback)),"self-test desktop readback");require(memcmp(pixels,readback,sizeof(pixels))==0,"owned image contains desktop pixels");
        auto* cached=c.texture.Get();
        require(c.accept_surface(pointer,other.Get())&&c.texture.Get()==cached,"pointer-only wrong-format resource never replaces image");
        require(c.accept_surface(pointer,nullptr),"pointer-only requires no resource dereference");
        check(rd_capture_pixels(&c,reinterpret_cast<uint8_t*>(readback),sizeof(readback)),"self-test pointer reuse readback");require(memcmp(pixels,readback,sizeof(pixels))==0,"pointer-only keeps exact previous image");
        pixels[1]=0xff705030;pixels[10]=0xff103050;
        auto regional=make(4,4,DXGI_FORMAT_B8G8R8A8_UNORM,pixels);
        c.dirty={{2,2,3,3}};c.moves={{POINT{0,0},RECT{1,0,2,1}}};
        require(c.accept_surface(desktop,regional.Get())&&c.last_copy_pixels==2,"small dirty and move regions use two pixel copies");
        check(rd_capture_pixels(&c,reinterpret_cast<uint8_t*>(readback),sizeof(readback)),"regional desktop readback");
        require(memcmp(pixels,readback,sizeof(pixels))==0,"partial GPU copies match the full reference surface");
        uint64_t measured_pixels=0;check(rd_capture_copy_pixels(&c,&measured_pixels),"regional copy metric");
        require(measured_pixels==2,"reported copy area matches the regional GPU operations");
        pixels[5]=0xff223344;
        auto overlapping=make(4,4,DXGI_FORMAT_B8G8R8A8_UNORM,pixels);
        c.dirty={{1,1,2,2}};c.moves={{POINT{0,0},RECT{1,1,2,2}},{POINT{2,2},RECT{1,1,2,2}}};
        require(c.accept_surface(desktop,overlapping.Get())&&c.last_copy_pixels==3,"overlapping move and dirty destinations use final source pixels");
        check(rd_capture_pixels(&c,reinterpret_cast<uint8_t*>(readback),sizeof(readback)),"overlapping regional readback");
        require(memcmp(pixels,readback,sizeof(pixels))==0,"overlapping copies preserve the intended final surface");
        c.moves.clear();
        auto coalesced=desktop;coalesced.RectsCoalesced=TRUE;
        require(c.accept_surface(coalesced,overlapping.Get())&&c.last_copy_pixels==16,"coalesced updates use a full copy");
        auto backlog=desktop;backlog.AccumulatedFrames=2;
        require(c.accept_surface(backlog,overlapping.Get())&&c.last_copy_pixels==16,"accumulated updates use a full copy");
        auto masked=desktop;masked.ProtectedContentMaskedOut=TRUE;
        pixels[15]=0xff000000;auto protected_surface=make(4,4,DXGI_FORMAT_B8G8R8A8_UNORM,pixels);
        require(c.accept_surface(masked,protected_surface.Get())&&c.last_copy_pixels==16,"protected mask transition refreshes the complete texture");
        check(rd_capture_pixels(&c,reinterpret_cast<uint8_t*>(readback),sizeof(readback)),"masked full readback");
        require(readback[15]==0xff000000,"masked pixel outside dirty rectangles is not retained");
        require(c.accept_surface(desktop,overlapping.Get())&&c.last_copy_pixels==16,"removing the protected mask refreshes the complete texture");
        check(rd_capture_pixels(&c,reinterpret_cast<uint8_t*>(readback),sizeof(readback)),"unmasked full readback");
        require(readback[15]==0xff332211,"unmask restores source pixel outside the dirty rectangles");
        c.dirty={{0,0,5,1}};c.moves.clear();
        require(c.accept_surface(desktop,regional.Get())&&c.last_copy_pixels==16,"invalid rectangle falls back to a full copy");
        c.dirty.clear();
        auto unsupported=make(4,4,DXGI_FORMAT_R32_FLOAT);HRESULT hr=guarded([&]{c.accept_surface(desktop,unsupported.Get());});
        require(hr==DXGI_ERROR_UNSUPPORTED&&rd_error.find("format=41")!=std::string::npos&&rd_error.find("output_format=87")!=std::string::npos,"unknown format reports actual texture description");
        auto read=[&](){check(rd_capture_pixels(&c,reinterpret_cast<uint8_t*>(readback),sizeof(readback)),"color test readback");};
        auto rgba=make(4,4,DXGI_FORMAT_R8G8B8A8_UNORM,pixels);require(c.accept_surface(desktop,rgba.Get()),"RGBA SDR conversion accepted");read();require(readback[0]==0xff112233,"RGBA converts channels without second gamma");
        uint32_t gray[16];for(auto& value:gray)value=0xff808080;
        auto srgb=make(4,4,DXGI_FORMAT_R8G8B8A8_UNORM_SRGB,gray);require(c.accept_surface(desktop,srgb.Get()),"sRGB view accepted");read();require(abs(static_cast<int>(readback[0]&255)-128)<=1,"sRGB view transfer is not double-applied");
        uint16_t fp16[64];uint16_t values[]={0,0x31c3,0x3c00,0x4a40}; // 0, .18, 1, 12.5 scRGB
        for(int i=0;i<16;++i){fp16[i*4]=fp16[i*4+1]=fp16[i*4+2]=values[i%4];fp16[i*4+3]=0x3c00;}
        auto hdr=make(4,4,DXGI_FORMAT_R16G16B16A16_FLOAT,fp16);c.color.white_nits=80;c.color.hdr=true;
        require(c.accept_surface(desktop,hdr.Get()),"FP16 HDR is tone-mapped instead of disconnected");read();
        require((readback[0]&0xffffff)==0,"HDR black stays black");
        require(abs(static_cast<int>(readback[1]&255)-118)<=2,"scRGB mid-gray gets linear-to-sRGB transfer");
        require(abs(static_cast<int>(readback[2]&255)-243)<=2,"HDR paper-white shoulder matches SDR target");
        require((readback[3]&255)>(readback[2]&255)&&(readback[3]&255)<=255,"HDR highlight has headroom above reference white");
        for(int i=0;i<16;++i){fp16[i*4]=0x4000;fp16[i*4+1]=0x3800;fp16[i*4+2]=0x3000;fp16[i*4+3]=0x3c00;}
        auto colored=make(4,4,DXGI_FORMAT_R16G16B16A16_FLOAT,fp16);require(c.accept_surface(desktop,colored.Get()),"colored scRGB highlight accepted");read();require(abs(static_cast<int>((readback[0]>>16)&255)-252)<=2&&abs(static_cast<int>((readback[0]>>8)&255)-135)<=2&&abs(static_cast<int>(readback[0]&255)-70)<=2,"scRGB shoulder preserves channel ratios before gamma");
        for(int i=0;i<16;++i){fp16[i*4]=fp16[i*4+1]=fp16[i*4+2]=0x35c3;fp16[i*4+3]=0x3c00;} // .36 scRGB / 160nit SDR white = .18
        auto scaled=make(4,4,DXGI_FORMAT_R16G16B16A16_FLOAT,fp16);c.color.white_nits=160;require(c.accept_surface(desktop,scaled.Get()),"SDR white-level calibrated HDR accepted");read();require(abs(static_cast<int>(readback[0]&255)-118)<=2,"Windows SDR white scaling does not wash out mid-gray");
        uint32_t rgb10_pixels[16];for(auto& value:rgb10_pixels)value=512u|(512u<<10)|(512u<<20)|(3u<<30);
        auto rgb10=make(4,4,DXGI_FORMAT_R10G10B10A2_UNORM,rgb10_pixels);
        hr=guarded([&]{c.accept_surface(desktop,rgb10.Get());});
        require(hr==DXGI_ERROR_UNSUPPORTED&&rd_error.find("transfer function unknown")!=std::string::npos,"HDR output alone cannot label RGB10 pixels as PQ");
        // Reject before writing the owned frame; an unsupported format cannot
        // replace good pixels with a washed-out image.
        read();require(abs(static_cast<int>(readback[0]&255)-118)<=2,"ambiguous RGB10 leaves previous owned pixels intact");
        c.color.hdr=false;require(c.accept_surface(desktop,rgb10.Get()),"SDR RGB10 accepted");read();require(abs(static_cast<int>(readback[0]&255)-128)<=1,"SDR RGB10 is not mistaken for PQ");
        c.color.hdr=true;
        auto hdr_bgra=make(4,4,DXGI_FORMAT_B8G8R8A8_UNORM,gray);require(c.accept_surface(desktop,hdr_bgra.Get()),"HDR BGRA compatibility accepted");read();require(readback[0]==0xff808080,"HDR BGRA compatibility has no extra gamma or PQ decode");
        c.duplication_desc.ModeDesc.Width=8;hr=guarded([&]{c.accept_surface(pointer,nullptr);});require(hr==DXGI_ERROR_ACCESS_LOST,"pointer update cannot hide mode changes");c.duplication_desc.ModeDesc.Width=4;
        auto resized=make(8,4,DXGI_FORMAT_B8G8R8A8_UNORM);hr=guarded([&]{c.accept_surface(desktop,resized.Get());});require(hr==DXGI_ERROR_ACCESS_LOST,"new image dimensions require capture/encoder recreation");
    }
    text="PASS "+std::to_string(tests)+" capture/color/release WARP contracts; scRGB/SDR white/transfer and ambiguous RGB10 rejection validated on GPU textures; no physical HDR desktop validation";*report=text.c_str();
});}

// No physical capture: exercise the same FP16 -> P010 shader on a linear luminance staircase.
// The optional second step also runs the real hardware MFT and returns its Annex B bootstrap.
RD int32_t rd_hdr_main10_probe(int encode, const uint8_t** bytes, uint32_t* size) {
    if (!bytes || !size) return E_POINTER;
    *bytes = nullptr; *size = 0;
    static thread_local std::vector<uint8_t> packet;
    return guarded([&] {
        constexpr UINT w = 1280, h = 720;
        capture_context c;
        c.graphics.create();
        using namespace DirectX::PackedVector;
        std::vector<XMHALF4> ramp(w * h);
        constexpr float nits[] = {0, 80, 203, 1000, 4000};
        for (UINT y = 0; y < h; ++y) for (UINT x = 0; x < w; ++x) {
            float value = nits[x / 256] / 80.f;
            ramp[y*w+x] = XMHALF4(value, value, value, 1.f);
        }
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = w; desc.Height = h; desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA init{ramp.data(), w * sizeof(XMHALF4), 0};
        check(c.graphics.device->CreateTexture2D(&desc, &init, &c.linear_hdr), "HDR ramp");
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        check(c.graphics.device->CreateTexture2D(&desc, nullptr, &c.texture), "SDR companion");
        rd_codec::encoder_context e(w,h,30,0,0,0);
        e.hevc = e.hdr = true;
        if (encode) {
            e.initialize(&c, true, 8000000);
            const uint8_t* data = nullptr;
            int key = 0;
            int64_t pts = 0;
            check(rd_encoder_frame(&e, 0, 1, &data, size, &key, &pts), "Main10 encode");
            if (!key || !*size || !data) check(E_FAIL, "missing Main10 keyframe");
            packet.assign(data, data + *size);
            *bytes = packet.data();
            return;
        }
        e.capture = &c;
        e.input_width = w; e.input_height = h;
        e.init_hlsl_color();
        if (!e.hlsl_color) check(DXGI_ERROR_UNSUPPORTED, "P010 shader unavailable");
        auto sample = e.gpu_sample();
        auto& surface = e.input_surfaces[0].texture;
        surface->GetDesc(&desc);
        if (desc.Format != DXGI_FORMAT_P010) check(E_FAIL, "expected P010");
        desc.BindFlags = 0; desc.Usage = D3D11_USAGE_STAGING; desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        ComPtr<ID3D11Texture2D> readback;
        check(c.graphics.device->CreateTexture2D(&desc, nullptr, &readback), "P010 staging");
        auto* ctx = c.graphics.commands.Get();
        ctx->CopyResource(readback.Get(), surface.Get());
        D3D11_MAPPED_SUBRESOURCE map{};
        check(ctx->Map(readback.Get(),0,D3D11_MAP_READ,0,&map), "P010 readback");
        auto* y = static_cast<const uint16_t*>(map.pData);
        auto* uv = y + h * map.RowPitch / 2;
        constexpr int expected[] = {64, 490, 573, 723, 855};
        bool ok = true;
        for (int i=0; i<5; ++i) {
            int x = 256*i+128;
            ok &= (y[x] & 63) == 0 && std::abs((y[x] >> 6) - expected[i]) <= 2 &&
                uv[x] == (512 << 6) && uv[x+1] == (512 << 6);
        }
        ctx->Unmap(readback.Get(),0);
        if (!ok) check(E_FAIL,"incorrect PQ levels or neutral chroma");
    });
}

RD int32_t rd_hdr_shoulder_probe(const char** report){
    if(!report)return E_POINTER;
    static thread_local std::string text;
    return guarded([&] {
        gpu graphics;
        check(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_WARP,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            nullptr,0,D3D11_SDK_VERSION,&graphics.device,nullptr,&graphics.commands),"HDR probe WARP device");
        desktop_converter converter;
        std::ostringstream output;
        for(float white : {80.f,160.f,240.f}){
            std::vector<float> levels{0,.18f,.5f,.75f,1};
            for(int nits=static_cast<int>(white)+20;nits<=1000;nits+=20)levels.push_back(nits/white);
            std::vector<uint16_t> pixels;
            for(float value : levels){
                uint16_t half=DirectX::PackedVector::XMConvertFloatToHalf(value*white/80);
                pixels.insert(pixels.end(), {half,half,half,0x3c00});
            }
            D3D11_TEXTURE2D_DESC description{};
            description.Width=static_cast<UINT>(levels.size());
            description.Height=description.MipLevels=description.ArraySize=description.SampleDesc.Count=1;
            description.Format=DXGI_FORMAT_R16G16B16A16_FLOAT;
            D3D11_SUBRESOURCE_DATA initial{pixels.data(),description.Width*8,0};
            ComPtr<ID3D11Texture2D> source,target,staging;
            check(graphics.device->CreateTexture2D(&description,&initial,&source),"HDR probe source");
            description.Format=DXGI_FORMAT_B8G8R8A8_UNORM;
            description.BindFlags=D3D11_BIND_RENDER_TARGET;
            check(graphics.device->CreateTexture2D(&description,nullptr,&target),"HDR probe SDR target");
            description.BindFlags=0;
            description.Usage=D3D11_USAGE_STAGING;
            description.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
            check(graphics.device->CreateTexture2D(&description,nullptr,&staging),"HDR probe readback");
            desktop_color color{};
            color.hdr=true;
            color.white_nits=white;
            for(float shoulder : {.65f,.8f,.95f}){
                converter.convert(graphics,source.Get(),target.Get(),color,shoulder);
                graphics.commands->CopyResource(staging.Get(),target.Get());
                std::vector<unsigned> codes(levels.size());
                D3D11_MAPPED_SUBRESOURCE mapped{};
                check(graphics.commands->Map(staging.Get(),0,D3D11_MAP_READ,0,&mapped),"HDR probe map");
                for(size_t i=0;i<codes.size();i++)codes[i]=static_cast<const uint8_t*>(mapped.pData)[i*4];
                graphics.commands->Unmap(staging.Get(),0);
                if(codes.front()!=0||!std::is_sorted(codes.begin(),codes.end()))
                    check(E_FAIL,"HDR probe ramp must preserve black and stay monotonic");
                unsigned highlights=0;
                for(size_t i=5;i<codes.size();i++)if(codes[i]>codes[i-1])++highlights;
                output << "{\"sdrWhiteNits\":" << white << ",\"shoulderStart\":" << shoulder
                    << ",\"gray18\":" << codes[1] << ",\"textEdge50\":" << codes[2]
                    << ",\"textEdge75\":" << codes[3] << ",\"textWhite\":" << codes[4]
                    << ",\"highlightCodesAboveWhite\":" << highlights << ",\"codeAt1000Nits\":" << codes.back() << "}\n";
            }
        }
        text=output.str();
        *report=text.c_str();
    });
}
