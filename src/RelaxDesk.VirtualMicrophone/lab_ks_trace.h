#pragma once

#ifdef RELAXDESK_LAB_TONE
#include <TraceLoggingProvider.h>

namespace relaxdesk::microphone::lab_trace {

TRACELOGGING_DEFINE_PROVIDER(provider, "RelaxDesk.VirtualMicrophone.KsLab",
    (0x743d7528, 0x7485, 0x4e63, 0xa2, 0x99, 0x06, 0xf3, 0x7c, 0x12, 0xeb, 0x47));

inline PDRIVER_UNLOAD port_unload{};

inline void Unload(PDRIVER_OBJECT driver)
{
    TraceLoggingUnregister(provider);
    if (port_unload) port_unload(driver);
}

inline NTSTATUS Initialize(PDRIVER_OBJECT driver)
{
    auto status = TraceLoggingRegister(provider);
    if (NT_SUCCESS(status))
    {
        port_unload = driver->DriverUnload;
        driver->DriverUnload = Unload;
    }
    return status;
}

inline void Record(bool topology, const GUID& set, ULONG id, ULONG verb, ULONG pin,
    ULONG node, ULONG inputSize, ULONG outputSize, NTSTATUS status)
{
    TraceLoggingWrite(provider, "KsProperty",
        TraceLoggingString(topology ? "Topology" : "Wave", "Filter"),
        TraceLoggingGuid(set, "PropertySet"), TraceLoggingUInt32(id, "PropertyId"),
        TraceLoggingHexUInt32(verb, "Verb"), TraceLoggingUInt32(pin, "Pin"),
        TraceLoggingUInt32(node, "Node"), TraceLoggingUInt32(inputSize, "ValueSizeBefore"),
        TraceLoggingUInt32(outputSize, "ValueSizeAfter"), TraceLoggingNTStatus(status, "Status"));
}

template<bool topology, PCPFNPROPERTY_HANDLER handler>
NTSTATUS Property(PPCPROPERTY_REQUEST request)
{
    // Entries wrapped below use KSP_PIN. PortCls supplies the node separately.
    ULONG pin = MAXULONG;
    if (request->Instance && request->InstanceSize >= sizeof(KSP_PIN) - sizeof(KSPROPERTY))
        RtlCopyMemory(&pin, request->Instance, sizeof(pin));
    const ULONG before = request->ValueSize;
    const auto status = handler(request);
    Record(topology, *request->PropertyItem->Set, request->PropertyItem->Id, request->Verb,
        pin, request->Node, before, request->ValueSize, status);
    return status;
}
}
#define RELAXDESK_KS_HANDLER(topology, handler) lab_trace::Property<topology, handler>
#else
#define RELAXDESK_KS_HANDLER(topology, handler) handler
#endif
