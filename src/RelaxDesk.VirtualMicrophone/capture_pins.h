#pragma once

#include "capture_format.h"
#include "lab_ks_trace.h"

namespace relaxdesk::microphone {

inline constexpr ULONG wave_bridge_pin = 0;
inline constexpr ULONG wave_capture_pin = 1;
inline constexpr GUID audio_category{STATICGUIDOF(KSCATEGORY_AUDIO)};
inline constexpr GUID adc_node{STATICGUIDOF(KSNODETYPE_ADC)};
inline KSDATARANGE bridge_range{
    sizeof(KSDATARANGE), 0, 0, 0,
    STATICGUIDOF(KSDATAFORMAT_TYPE_AUDIO),
    STATICGUIDOF(KSDATAFORMAT_SUBTYPE_ANALOG),
    STATICGUIDOF(KSDATAFORMAT_SPECIFIER_NONE)
};
inline PKSDATARANGE bridge_ranges[]{&bridge_range};
inline KSATTRIBUTE capture_mode_attribute{sizeof(KSATTRIBUTE), 0, STATICGUIDOF(KSATTRIBUTEID_AUDIOSIGNALPROCESSING_MODE)};
inline PKSATTRIBUTE capture_attributes[]{&capture_mode_attribute};
inline KSATTRIBUTE_LIST capture_attribute_list{RTL_NUMBER_OF(capture_attributes), capture_attributes};
inline PKSDATARANGE capture_ranges[]{&capture_range.DataRange, reinterpret_cast<PKSDATARANGE>(&capture_attribute_list)};
inline constexpr GUID capture_modes[]{
    {STATICGUIDOF(AUDIO_SIGNALPROCESSINGMODE_DEFAULT)}, {STATICGUIDOF(AUDIO_SIGNALPROCESSINGMODE_RAW)}
};

inline PCPIN_DESCRIPTOR wave_pins[]{
    {0, 0, 0, nullptr, {0, nullptr, 0, nullptr, RTL_NUMBER_OF(bridge_ranges), bridge_ranges,
        KSPIN_DATAFLOW_IN, KSPIN_COMMUNICATION_NONE, &audio_category, nullptr, 0}},
    {1, 1, 0, nullptr, {0, nullptr, 0, nullptr, RTL_NUMBER_OF(capture_ranges), capture_ranges,
        KSPIN_DATAFLOW_OUT, KSPIN_COMMUNICATION_SINK, &audio_category, nullptr, 0}}
};
inline PCNODE_DESCRIPTOR wave_nodes[]{{0, nullptr, &adc_node, nullptr}};
inline PCCONNECTION_DESCRIPTOR wave_connections[]{
    {PCFILTER_NODE, wave_bridge_pin, 0, 1},
    {0, 0, PCFILTER_NODE, wave_capture_pin}
};
static_assert(RTL_NUMBER_OF(wave_pins) == wave_capture_pin + 1);

template<typename T>
inline NTSTATUS WritePropertyValue(PPCPROPERTY_REQUEST request, const T& value)
{
    if (request->ValueSize == 0)
    {
        request->ValueSize = sizeof(T);
        return STATUS_BUFFER_OVERFLOW;
    }
    if (!request->Value || request->ValueSize < sizeof(T)) return STATUS_BUFFER_TOO_SMALL;
    RtlCopyMemory(request->Value, &value, sizeof(T));
    request->ValueSize = sizeof(T);
    return STATUS_SUCCESS;
}

inline NTSTATUS FormatPropertySupport(PPCPROPERTY_REQUEST request, ULONG verb)
{
    const ULONG access = verb | KSPROPERTY_TYPE_BASICSUPPORT;
    if (!request->Value) return STATUS_BUFFER_TOO_SMALL;
    if (request->ValueSize >= sizeof(KSPROPERTY_DESCRIPTION))
    {
        KSPROPERTY_DESCRIPTION description{};
        description.AccessFlags = access;
        description.DescriptionSize = sizeof(description);
        RtlCopyMemory(request->Value, &description, sizeof(description));
        request->ValueSize = sizeof(description);
    }
    else if (request->ValueSize >= sizeof(access))
    {
        RtlCopyMemory(request->Value, &access, sizeof(access));
        request->ValueSize = sizeof(access);
    }
    else return STATUS_BUFFER_TOO_SMALL;
    return STATUS_SUCCESS;
}

inline constexpr ULONG pin_instance_bytes = sizeof(KSP_PIN) - sizeof(KSPROPERTY);

inline NTSTATUS ProposeCaptureFormat(PPCPROPERTY_REQUEST request)
{
    if (request->InstanceSize < pin_instance_bytes || !request->Instance) return STATUS_INVALID_PARAMETER;
    ULONG pin;
    RtlCopyMemory(&pin, request->Instance, sizeof(pin));
    if (pin != wave_capture_pin) return STATUS_NOT_SUPPORTED;
    if (request->Verb & KSPROPERTY_TYPE_BASICSUPPORT) return FormatPropertySupport(request, KSPROPERTY_TYPE_SET | KSPROPERTY_TYPE_GET);
    if (request->Verb & KSPROPERTY_TYPE_GET) return WritePropertyValue(request, capture_format);
    if ((request->Verb & KSPROPERTY_TYPE_SET) == 0) return STATUS_INVALID_DEVICE_REQUEST;
    const auto data = static_cast<const KSDATAFORMAT*>(request->Value);
    // EndpointBuilder probes subtypes with a bare KS header before it has
    // selected a concrete stream format. It does not initialize Flags,
    // SampleSize or Reserved in that 64-byte capability probe (observed as
    // non-zero garbage in the ETL), so only the size and GUIDs are meaningful
    // here. Rejecting the probe makes the audio service fall back to a format
    // computation that ends in AUDCLNT_E_UNSUPPORTED_FORMAT.
    const auto status = IsBareCaptureFormatProbe(data, request->ValueSize) ? STATUS_SUCCESS :
        ValidateCaptureFormat(data, request->ValueSize);
#ifdef RELAXDESK_LAB_TONE
    if (data && request->ValueSize >= sizeof(KSDATAFORMAT))
    {
        TraceLoggingWrite(lab_trace::provider, "ProposedFormatHeader",
            TraceLoggingUInt32(pin, "Pin"), TraceLoggingUInt32(request->ValueSize, "Available"),
            TraceLoggingUInt32(data->FormatSize, "FormatSize"), TraceLoggingHexUInt32(data->Flags, "Flags"),
            TraceLoggingUInt32(data->SampleSize, "SampleSize"), TraceLoggingGuid(data->MajorFormat, "Major"),
            TraceLoggingGuid(data->SubFormat, "Subtype"), TraceLoggingGuid(data->Specifier, "Specifier"),
            TraceLoggingNTStatus(status, "Status"));
        if (data->FormatSize >= sizeof(KSDATAFORMAT) + sizeof(WAVEFORMATEX) &&
            data->FormatSize <= request->ValueSize && IsEqualGUID(data->Specifier, capture_format.DataFormat.Specifier))
        {
            const auto& pcm = *reinterpret_cast<const WAVEFORMATEX*>(data + 1);
            TraceLoggingWrite(lab_trace::provider, "ProposedWaveFormat",
                TraceLoggingUInt16(pcm.wFormatTag, "Tag"), TraceLoggingUInt16(pcm.nChannels, "Channels"),
                TraceLoggingUInt32(pcm.nSamplesPerSec, "Rate"), TraceLoggingUInt16(pcm.wBitsPerSample, "Bits"),
                TraceLoggingUInt16(pcm.nBlockAlign, "Align"), TraceLoggingUInt32(pcm.nAvgBytesPerSec, "AverageBytes"),
                TraceLoggingUInt16(pcm.cbSize, "Extra"), TraceLoggingNTStatus(status, "Status"));
            if (pcm.wFormatTag == WAVE_FORMAT_EXTENSIBLE && data->FormatSize >= sizeof(capture_format))
            {
                const auto& wave = reinterpret_cast<const KSDATAFORMAT_WAVEFORMATEXTENSIBLE*>(data)->WaveFormatExt;
                TraceLoggingWrite(lab_trace::provider, "ProposedWaveExtensible",
                    TraceLoggingUInt16(wave.Samples.wValidBitsPerSample, "ValidBits"),
                    TraceLoggingHexUInt32(wave.dwChannelMask, "ChannelMask"), TraceLoggingGuid(wave.SubFormat, "Subtype"),
                    TraceLoggingNTStatus(status, "Status"));
            }
        }
    }
#endif
    return status;
}

inline NTSTATUS CaptureModeFormats(PPCPROPERTY_REQUEST request)
{
    if (!request->Instance || request->InstanceSize < pin_instance_bytes) return STATUS_INVALID_PARAMETER;
    const auto instance = static_cast<const UCHAR*>(request->Instance);
    ULONG pin;
    RtlCopyMemory(&pin, instance, sizeof(pin));
    if (pin >= RTL_NUMBER_OF(wave_pins)) return STATUS_INVALID_PARAMETER;
    if (request->Verb & KSPROPERTY_TYPE_BASICSUPPORT) return FormatPropertySupport(request, KSPROPERTY_TYPE_GET);
    if (!(request->Verb & KSPROPERTY_TYPE_GET)) return STATUS_INVALID_DEVICE_REQUEST;
    // Only the capture pin streams a mode-specific format. The bridge pin is
    // still a valid pin factory target, so answer it with an empty list rather
    // than STATUS_NOT_SUPPORTED. The audio service treats a failed mode query
    // as a broken endpoint and cannot then compute the default device format.
    if (pin != wave_capture_pin)
    {
        constexpr KSMULTIPLE_ITEM empty{sizeof(KSMULTIPLE_ITEM), 0};
        return WritePropertyValue(request, empty);
    }
    if (request->InstanceSize < pin_instance_bytes + sizeof(GUID)) return STATUS_INVALID_PARAMETER;
    GUID mode;
    RtlCopyMemory(&mode, instance + pin_instance_bytes, sizeof(mode));
    if (!IsEqualGUID(mode, capture_modes[0]) && !IsEqualGUID(mode, capture_modes[1])) return STATUS_NOT_SUPPORTED;

    struct format_list
    {
        KSMULTIPLE_ITEM header;
        ULONGLONG offset;
        KSDATAFORMAT_WAVEFORMATEXTENSIBLE format;
    };
    static_assert(offsetof(format_list, format) % sizeof(ULONGLONG) == 0);
    constexpr format_list result{{sizeof(format_list), 1}, offsetof(format_list, format), capture_format};
    return WritePropertyValue(request, result);
}

inline NTSTATUS PreferredCaptureFormat(PPCPROPERTY_REQUEST request)
{
    if (!request->Instance || request->InstanceSize < pin_instance_bytes) return STATUS_INVALID_PARAMETER;
    ULONG pin;
    const auto instance = static_cast<const uint8_t*>(request->Instance);
    RtlCopyMemory(&pin, instance, sizeof(pin));
    if (pin != wave_capture_pin) return STATUS_NOT_SUPPORTED;
    if (request->Verb & KSPROPERTY_TYPE_BASICSUPPORT) return FormatPropertySupport(request, KSPROPERTY_TYPE_GET);
    if (!(request->Verb & KSPROPERTY_TYPE_GET)) return STATUS_INVALID_DEVICE_REQUEST;

    struct mode_list { KSMULTIPLE_ITEM header; KSATTRIBUTE_AUDIOSIGNALPROCESSING_MODE mode; } attributes;
    if (request->InstanceSize != pin_instance_bytes + sizeof(attributes)) return STATUS_INVALID_PARAMETER;
    RtlCopyMemory(&attributes, instance + pin_instance_bytes, sizeof(attributes));
    const auto& header = attributes.mode.AttributeHeader;
    if (attributes.header.Count != 1 || attributes.header.Size != sizeof(attributes) ||
        header.Size != sizeof(attributes.mode) || header.Flags != 0 ||
        !IsEqualGUID(header.Attribute, KSATTRIBUTEID_AUDIOSIGNALPROCESSING_MODE))
        return STATUS_INVALID_PARAMETER;
    const auto& mode = attributes.mode.SignalProcessingMode;
    if (!IsEqualGUID(mode, capture_modes[0]) && !IsEqualGUID(mode, capture_modes[1]))
        return STATUS_NOT_SUPPORTED;

    constexpr ULONG aligned_format = (sizeof(capture_format) + 7) & ~7u;
    constexpr ULONG required = aligned_format + sizeof(attributes);
    if (!request->ValueSize)
    {
        request->ValueSize = required;
        return STATUS_BUFFER_OVERFLOW;
    }
    if (!request->Value || request->ValueSize < required) return STATUS_BUFFER_TOO_SMALL;
    auto format = capture_format;
    format.DataFormat.Flags = KSDATAFORMAT_ATTRIBUTES;
    auto output = static_cast<uint8_t*>(request->Value);
    RtlCopyMemory(output, &format, sizeof(format));
    RtlZeroMemory(output + sizeof(format), aligned_format - sizeof(format));
    RtlCopyMemory(output + aligned_format, &attributes, sizeof(attributes));
    request->ValueSize = required;
    return STATUS_SUCCESS;
}

inline constexpr GUID pin_property_set{STATICGUIDOF(KSPROPSETID_Pin)};
#ifdef RELAXDESK_LAB_TONE
inline constexpr GUID lab_stream_property{0x22e48d9a, 0xc72f, 0x45a0, {0xb5, 0xaf, 0xb2, 0xde, 0x4f, 0x86, 0xe2, 0x8d}};
enum class lab_stream_event { entered, bad_arguments, bad_format, busy, allocation_failed, opened, count };
inline volatile LONG lab_stream_counts[static_cast<unsigned>(lab_stream_event::count)]{};

inline void TrackLabStream(lab_stream_event event) noexcept
{
    InterlockedIncrement(&lab_stream_counts[static_cast<unsigned>(event)]);
}

inline NTSTATUS ReadLabStreamCounts(PPCPROPERTY_REQUEST request)
{
    if (request->Verb & KSPROPERTY_TYPE_BASICSUPPORT)
        return FormatPropertySupport(request, KSPROPERTY_TYPE_GET);
    if (!(request->Verb & KSPROPERTY_TYPE_GET)) return STATUS_INVALID_DEVICE_REQUEST;
    constexpr ULONG required = sizeof(lab_stream_counts);
    if (request->ValueSize == 0)
    {
        request->ValueSize = required;
        return STATUS_BUFFER_OVERFLOW;
    }
    if (!request->Value || request->ValueSize < required) return STATUS_BUFFER_TOO_SMALL;
    LONG values[RTL_NUMBER_OF(lab_stream_counts)];
    for (ULONG i = 0; i < RTL_NUMBER_OF(values); ++i)
        values[i] = InterlockedCompareExchange(&lab_stream_counts[i], 0, 0);
    RtlCopyMemory(request->Value, values, required);
    request->ValueSize = required;
    return STATUS_SUCCESS;
}
#endif
inline PCPROPERTY_ITEM wave_properties[]{
#ifdef RELAXDESK_LAB_TONE
    {&lab_stream_property, 0, KSPROPERTY_TYPE_GET | KSPROPERTY_TYPE_BASICSUPPORT, ReadLabStreamCounts},
#endif
    {&pin_property_set, KSPROPERTY_PIN_MODEDATAFORMATS, KSPROPERTY_TYPE_GET | KSPROPERTY_TYPE_BASICSUPPORT, RELAXDESK_KS_HANDLER(false, CaptureModeFormats)},
    {&pin_property_set, KSPROPERTY_PIN_PROPOSEDATAFORMAT, KSPROPERTY_TYPE_GET | KSPROPERTY_TYPE_SET | KSPROPERTY_TYPE_BASICSUPPORT, RELAXDESK_KS_HANDLER(false, ProposeCaptureFormat)},
    {&pin_property_set, KSPROPERTY_PIN_PROPOSEDATAFORMAT2, KSPROPERTY_TYPE_GET | KSPROPERTY_TYPE_BASICSUPPORT, RELAXDESK_KS_HANDLER(false, PreferredCaptureFormat)}
};
DEFINE_PCAUTOMATION_TABLE_PROP(wave_automation, wave_properties);

inline PCFILTER_DESCRIPTOR wave_filter{
    0, &wave_automation,
    sizeof(PCPIN_DESCRIPTOR), RTL_NUMBER_OF(wave_pins), wave_pins,
    sizeof(PCNODE_DESCRIPTOR), RTL_NUMBER_OF(wave_nodes), wave_nodes,
    RTL_NUMBER_OF(wave_connections), wave_connections, 0, nullptr
};

}
