#include <ntifs.h>
#include <initguid.h>
#include <portcls.h>
#include <new>
#include "wave_miniport.h"
#include "topology_miniport.h"
#include "producer_dispatch.h"

namespace {
WCHAR waveName[] = L"Wave";
WCHAR topologyName[] = L"Topology";

template<class Miniport>
NTSTATUS Register(PDEVICE_OBJECT device, PIRP irp, PRESOURCELIST resources, REFCLSID portClass,
    PWSTR name, PPORT* registered, Miniport** retained = nullptr)
{
    PPORT port = nullptr;
    NTSTATUS status = PcNewPort(&port, portClass);
    if (!NT_SUCCESS(status)) return status;

    auto miniport = Miniport::Create();
    if (miniport)
    {
        status = port->Init(device, irp, static_cast<IMiniport*>(miniport), nullptr, resources);
        if (NT_SUCCESS(status)) status = PcRegisterSubdevice(device, name, port);
        if (NT_SUCCESS(status) && retained) *retained = miniport;
        else miniport->Release();
    }
    else status = STATUS_INSUFFICIENT_RESOURCES;
    if (NT_SUCCESS(status)) *registered = port;
    else port->Release();
    return status;
}

NTSTATUS StartDevice(PDEVICE_OBJECT device, PIRP irp, PRESOURCELIST resources)
{
    using namespace relaxdesk::microphone;
    PPORT topology = nullptr, wave = nullptr;
    wave_miniport* endpoint = nullptr;
    auto status = Register<topology_miniport>(device, irp, resources, CLSID_PortTopology, topologyName, &topology);
    if (NT_SUCCESS(status))
        status = Register<wave_miniport>(device, irp, resources, CLSID_PortWaveRT, waveName, &wave, &endpoint);
    if (NT_SUCCESS(status))
        status = PcRegisterPhysicalConnection(device, topology, topology_output_pin, wave, wave_bridge_pin);
    if (!NT_SUCCESS(status))
    {
        // Roll back filters registered before startup failed. Preserve the
        // original status so PnP reports the operation that failed.
        const PPORT registered[] = { wave, topology };
        for (auto port : registered)
        {
            if (!port) continue;
            PUNREGISTERSUBDEVICE unregister = nullptr;
            if (NT_SUCCESS(port->QueryInterface(IID_IUnregisterSubdevice, reinterpret_cast<PVOID*>(&unregister))))
            {
                unregister->UnregisterSubdevice(device, port);
                unregister->Release();
            }
        }
    }
    else dispatch::publish(device, endpoint);
    if (endpoint) endpoint->Release();
    if (wave) wave->Release();
    if (topology) topology->Release();
    return status;
}

NTSTATUS AddDevice(PDRIVER_OBJECT driver, PDEVICE_OBJECT physicalDevice)
{
    return PcAddAdapterDevice(driver, physicalDevice, StartDevice, 2, 0);
}
}

extern "C" DRIVER_INITIALIZE DriverEntry;

NTSTATUS DriverEntry(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    const auto status = PcInitializeAdapterDriver(driver, registryPath, AddDevice);
    if (!NT_SUCCESS(status)) return status;
    const auto dispatch_status = relaxdesk::microphone::dispatch::initialize(driver);
#ifdef RELAXDESK_LAB_TONE
    if (NT_SUCCESS(dispatch_status)) return relaxdesk::microphone::lab_trace::Initialize(driver);
#endif
    return dispatch_status;
}
