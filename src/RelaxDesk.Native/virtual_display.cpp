#include "internal.h"
#include <cfgmgr32.h>
#include <swdevice.h>

namespace {
struct device_creation {
    HANDLE ready;
    HRESULT result = E_UNEXPECTED;
    wchar_t instance[MAX_DEVICE_ID_LEN]{};
};

// Windows resolves the callback to a loaded module. A managed delegate thunk
// has no such module identity.
void CALLBACK device_created(HSWDEVICE, HRESULT result, void* context, PCWSTR instance) {
    auto& state = *static_cast<device_creation*>(context);
    state.result = result;
    if (SUCCEEDED(result)) {
        state.result = instance && *instance && wcscpy_s(state.instance, instance) == 0
            ? S_OK : E_UNEXPECTED;
    }
    SetEvent(state.ready);
}
}

RD int32_t rd_virtual_display_create(PCWSTR id, wchar_t* instance, uint32_t capacity, HSWDEVICE* device) {
    *device = nullptr;
    device_creation state{CreateEventW(nullptr, TRUE, FALSE, nullptr)};
    if (!state.ready) return HRESULT_FROM_WIN32(GetLastError());

    SW_DEVICE_CREATE_INFO info{};
    info.cbSize = sizeof(info);
    info.pszInstanceId = id;
    info.pszzHardwareIds = L"RelaxDeskVirtualDisplay\0";
    info.pszDeviceDescription = L"RelaxDesk Virtual Display";
    info.CapabilityFlags = SWDeviceCapabilitiesRemovable | SWDeviceCapabilitiesSilentInstall |
        SWDeviceCapabilitiesDriverRequired;
    HSWDEVICE handle{};
    HRESULT result = SwDeviceCreate(L"RelaxDeskVirtualDisplay", L"HTREE\\ROOT\\0", &info, 0, nullptr,
        device_created, &state, &handle);
    if (SUCCEEDED(result)) {
        const DWORD wait = WaitForSingleObject(state.ready, 8000);
        if (wait == WAIT_OBJECT_0) result = state.result;
        else if (wait == WAIT_TIMEOUT) result = HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        else result = HRESULT_FROM_WIN32(GetLastError());
    }
    if (SUCCEEDED(result) && wcscpy_s(instance, capacity, state.instance) != 0)
        result = HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
    if (SUCCEEDED(result)) *device = handle;
    else if (handle) SwDeviceClose(handle);
    CloseHandle(state.ready);
    return result;
}
