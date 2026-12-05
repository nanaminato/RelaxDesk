#include <windows.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <functiondiscoverykeys_devpkey.h>
#include <wrl/client.h>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <stdexcept>
#include <string>
using Microsoft::WRL::ComPtr;
using Clock = std::chrono::steady_clock;
constexpr int rate = 48000;
constexpr double omega = 6.283185307179586 * 600 / rate;

void check(HRESULT hr, const char* where) {
    if (FAILED(hr)) {
        std::fprintf(stderr, "%s HRESULT=0x%08lX\n", where, static_cast<unsigned long>(hr));
        throw std::runtime_error(where);
    }
}

ComPtr<IMMDevice> endpoint(IMMDeviceEnumerator* enumerator, EDataFlow flow) {
    ComPtr<IMMDeviceCollection> list;
    check(enumerator->EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, &list), "EnumAudioEndpoints");
    UINT count = 0;
    check(list->GetCount(&count), "GetCount");
    ComPtr<IMMDevice> selected;
    for (UINT i = 0; i < count; ++i) {
        ComPtr<IMMDevice> item;
        ComPtr<IPropertyStore> properties;
        check(list->Item(i, &item), "Item");
        check(item->OpenPropertyStore(STGM_READ, &properties), "OpenPropertyStore");
        PROPVARIANT v{};
        check(properties->GetValue(PKEY_Device_FriendlyName, &v), "FriendlyName");
        const std::wstring friendly = v.vt == VT_LPWSTR && v.pwszVal ? v.pwszVal : L"";
        bool match = friendly.find(L"Virtual Audio Driver by MTT") != std::wstring::npos ||
            (flow == eCapture && friendly.find(L"Virtual Mic Driver by MTT") != std::wstring::npos);
        PropVariantClear(&v);
        if (!match) continue;
        if (selected) throw std::runtime_error("Ambiguous endpoint");
        selected = item;
    }
    if (!selected) throw std::runtime_error("Matching active endpoint missing");
    LPWSTR id = nullptr;
    check(selected->GetId(&id), "GetId");
    std::printf("%s endpoint=%ls\n", flow == eRender ? "render" : "capture", id);
    CoTaskMemFree(id);
    return selected;
}

ComPtr<IAudioClient> client(IMMDevice* device) {
    ComPtr<IAudioClient> audio;
    check(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, &audio), "Activate");
    WAVEFORMATEX format{WAVE_FORMAT_PCM,1,rate,rate*2,2,16,0};
    check(audio->Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
        AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, 1000000, 0, &format, nullptr), "Initialize shared PCM");
    return audio;
}

struct Measurement {
    unsigned long long count = 0;
    double energy = 0, cosine = 0, sine = 0;
    void add(double value) {
        double angle = omega * (count % 80);
        energy += value * value;
        cosine += value * std::cos(angle);
        sine += value * std::sin(angle);
        ++count;
    }
    bool evaluate(bool tone, int phase) const {
        double rms = count ? std::sqrt(energy/count) : 0;
        double fraction = energy ? 2*(cosine*cosine+sine*sine)/(count*energy) : 0;
        bool ok = count >= 2*rate && (tone ? rms > .01 && fraction > .80 : rms < .001);
        std::printf("phase=%d expected=%s frames=%llu rms=%.6f tone_fraction=%.4f result=%s\n",
            phase, tone ? "600Hz" : "silence", count, rms, fraction, ok ? "PASS" : "FAIL");
        return ok;
    }
};

int run() {
    ComPtr<IMMDeviceEnumerator> enumerator;
    check(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator)), "Enumerator");
    auto render = client(endpoint(enumerator.Get(), eRender).Get());
    auto capture = client(endpoint(enumerator.Get(), eCapture).Get());
    ComPtr<IAudioRenderClient> writer;
    ComPtr<IAudioCaptureClient> reader;
    check(render->GetService(IID_PPV_ARGS(&writer)), "Render service");
    check(capture->GetService(IID_PPV_ARGS(&reader)), "Capture service");
    UINT capacity;
    check(render->GetBufferSize(&capacity), "Buffer size");
    check(capture->Start(), "Start capture");
    check(render->Start(), "Start render");
    unsigned long long written = 0;
    Measurement measurements[3]{};
    auto start = Clock::now();
    for (;;) {
        double elapsed = std::chrono::duration<double>(Clock::now()-start).count();
        if (elapsed >= 15) break;
        int phase = static_cast<int>(elapsed / 5);
        UINT padding;
        check(render->GetCurrentPadding(&padding), "Render padding");
        if (padding > capacity) throw std::runtime_error("Invalid padding");
        UINT free = capacity-padding;
        if (free) {
            BYTE* bytes;
            check(writer->GetBuffer(free, &bytes), "Render GetBuffer");
            auto pcm = reinterpret_cast<short*>(bytes);
            for (UINT i = 0; i < free; ++i, ++written)
                pcm[i] = phase == 1 ? 0 : static_cast<short>(8192*std::sin(omega*(written%80)));
            check(writer->ReleaseBuffer(free, 0), "Render ReleaseBuffer");
        }
        for (;;) {
            UINT packet;
            check(reader->GetNextPacketSize(&packet), "Capture packet size");
            if (!packet) break;
            BYTE* bytes;
            DWORD flags;
            check(reader->GetBuffer(&bytes, &packet, &flags, nullptr, nullptr), "Capture GetBuffer");
            // Ignore phase edges so shared-engine and cable buffering can drain.
            double within = elapsed - 5*phase;
            if (within >= 1 && within < 4) {
                for (UINT i = 0; i < packet; ++i)
                    measurements[phase].add(flags & AUDCLNT_BUFFERFLAGS_SILENT ? 0 :
                        reinterpret_cast<const short*>(bytes)[i]/32768.0);
            }
            check(reader->ReleaseBuffer(packet), "Capture ReleaseBuffer");
        }
        Sleep(3);
    }
    check(render->Stop(), "Stop render");
    check(capture->Stop(), "Stop capture");
    bool passed = true;
    for (int i = 0; i < 3; ++i) passed = measurements[i].evaluate(i != 1, i) && passed;
    return passed ? 0 : 1;
}

int main(int argc, char**) {
    if (argc > 1) {
        Measurement tone{}, quiet{};
        for (int i=0; i<3*rate; ++i) { tone.add(.25*std::sin(omega*(i%80))); quiet.add(0); }
        return tone.evaluate(true,0) && quiet.evaluate(false,1) && !quiet.evaluate(true,2) ? 0 : 2;
    }
    try {
        check(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED), "COM");
        int result = run();
        CoUninitialize();
        return result;
    } catch (const std::exception& error) { std::fprintf(stderr,"%s\n",error.what()); return 2; }
}
