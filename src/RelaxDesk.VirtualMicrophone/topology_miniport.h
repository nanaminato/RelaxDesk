#pragma once

#include "capture_pins.h"

namespace relaxdesk::microphone {

inline constexpr ULONG topology_output_pin = 1;
inline constexpr GUID microphone_category{STATICGUIDOF(KSNODETYPE_MICROPHONE)};
inline PCPIN_DESCRIPTOR topology_pins[]{
    {0, 0, 0, nullptr, {0, nullptr, 0, nullptr, RTL_NUMBER_OF(bridge_ranges), bridge_ranges,
        KSPIN_DATAFLOW_IN, KSPIN_COMMUNICATION_NONE, &microphone_category, nullptr, 0}},
    {0, 0, 0, nullptr, {0, nullptr, 0, nullptr, RTL_NUMBER_OF(bridge_ranges), bridge_ranges,
        KSPIN_DATAFLOW_OUT, KSPIN_COMMUNICATION_NONE, &audio_category, nullptr, 0}}
};
inline PCCONNECTION_DESCRIPTOR topology_connections[]{{PCFILTER_NODE, 0, PCFILTER_NODE, topology_output_pin}};

inline NTSTATUS JackDescription(PPCPROPERTY_REQUEST request)
{
    if (!request->Instance || request->InstanceSize < pin_instance_bytes) return STATUS_INVALID_PARAMETER;
    ULONG pin;
    RtlCopyMemory(&pin, request->Instance, sizeof(pin));
    if (pin != 0) return STATUS_INVALID_DEVICE_REQUEST;
    if (request->Verb & KSPROPERTY_TYPE_BASICSUPPORT)
        return FormatPropertySupport(request, KSPROPERTY_TYPE_GET);
    if (!(request->Verb & KSPROPERTY_TYPE_GET)) return STATUS_INVALID_DEVICE_REQUEST;
    if (request->PropertyItem->Id == KSPROPERTY_JACK_DESCRIPTION2)
    {
        struct { KSMULTIPLE_ITEM items; KSJACK_DESCRIPTION2 jack; } description{};
        description.items = {sizeof(description), 1};
        // A permanently connected virtual jack has no dynamic presence or latency capabilities.
        return WritePropertyValue(request, description);
    }
    struct response
    {
        KSMULTIPLE_ITEM items;
        KSJACK_DESCRIPTION jack;
    };
    constexpr response result{
        {sizeof(response), 1},
        {KSAUDIO_SPEAKER_MONO, 0, eConnTypeUnknown, eGeoLocNotApplicable,
            eGenLocOther, ePortConnIntegratedDevice, TRUE}
    };
    return WritePropertyValue(request, result);
}

inline constexpr GUID jack_property_set{STATICGUIDOF(KSPROPSETID_Jack)};
inline PCPROPERTY_ITEM topology_properties[]{
    {&jack_property_set, KSPROPERTY_JACK_DESCRIPTION, KSPROPERTY_TYPE_GET | KSPROPERTY_TYPE_BASICSUPPORT, RELAXDESK_KS_HANDLER(true, JackDescription)},
    {&jack_property_set, KSPROPERTY_JACK_DESCRIPTION2, KSPROPERTY_TYPE_GET | KSPROPERTY_TYPE_BASICSUPPORT, RELAXDESK_KS_HANDLER(true, JackDescription)}
};
DEFINE_PCAUTOMATION_TABLE_PROP(topology_automation, topology_properties);

inline PCFILTER_DESCRIPTOR topology_filter{
    0, &topology_automation, sizeof(PCPIN_DESCRIPTOR), RTL_NUMBER_OF(topology_pins), topology_pins,
    sizeof(PCNODE_DESCRIPTOR), 0, nullptr, RTL_NUMBER_OF(topology_connections), topology_connections,
    0, nullptr
};

class topology_miniport final : public IMiniportTopology
{
public:
    static topology_miniport* Create() noexcept
    {
        auto storage = ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(topology_miniport), pool_tag);
        return storage ? new (storage) topology_miniport : nullptr;
    }

    STDMETHODIMP QueryInterface(REFIID iid, PVOID* result) override
    {
        if (!result) return STATUS_INVALID_PARAMETER;
        *result = nullptr;
        constexpr GUID unknown_iid{0, 0, 0, {0xc0, 0, 0, 0, 0, 0, 0, 0x46}};
        if (!IsEqualGUID(iid, unknown_iid) && !IsEqualGUID(iid, IID_IMiniport) &&
            !IsEqualGUID(iid, IID_IMiniportTopology))
            return STATUS_NOINTERFACE;
        *result = static_cast<IMiniportTopology*>(this);
        AddRef();
        return STATUS_SUCCESS;
    }

    STDMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&references_); }
    STDMETHODIMP_(ULONG) Release() override
    {
        LONG count = InterlockedDecrement(&references_);
        if (count == 0) ExFreePoolWithTag(this, pool_tag);
        return count;
    }

    STDMETHODIMP_(NTSTATUS) Init(PUNKNOWN, PRESOURCELIST, PPORTTOPOLOGY) override { return STATUS_SUCCESS; }
    STDMETHODIMP_(NTSTATUS) GetDescription(PPCFILTER_DESCRIPTOR* description) override
    {
        *description = &topology_filter;
        return STATUS_SUCCESS;
    }

    STDMETHODIMP_(NTSTATUS) DataRangeIntersection(ULONG pin, PKSDATARANGE, PKSDATARANGE,
        ULONG length, PVOID, PULONG required) override
    {
        if (!required) return STATUS_INVALID_PARAMETER;
        *required = 0;
#ifdef RELAXDESK_LAB_TONE
        lab_trace::Record(true, KSPROPSETID_Pin, KSPROPERTY_PIN_DATAINTERSECTION,
            KSPROPERTY_TYPE_GET, pin, MAXULONG, length, 0, STATUS_NOT_IMPLEMENTED);
#else
        UNREFERENCED_PARAMETER(pin);
        UNREFERENCED_PARAMETER(length);
#endif
        return STATUS_NOT_IMPLEMENTED;
    }

private:
    static constexpr ULONG pool_tag = 'tDpR';
    volatile LONG references_ = 1;
};

}
