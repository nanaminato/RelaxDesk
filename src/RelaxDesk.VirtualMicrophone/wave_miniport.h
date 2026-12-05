#pragma once

#include "capture_pins.h"
#include "wave_stream.h"
#include "device_capture.h"

namespace relaxdesk::microphone {

class wave_miniport final : public IMiniportWaveRT, public IMiniportAudioSignalProcessing, public IPowerNotify
{
public:
    static wave_miniport* Create() noexcept
    {
        auto storage = ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(wave_miniport), pool_tag);
        return storage ? new (storage) wave_miniport : nullptr;
    }

    STDMETHODIMP QueryInterface(REFIID iid, PVOID* result) override
    {
        if (!result) return STATUS_INVALID_PARAMETER;
        *result = nullptr;
        constexpr GUID unknown_iid{0, 0, 0, {0xc0, 0, 0, 0, 0, 0, 0, 0x46}};
        if (IsEqualGUID(iid, IID_IPowerNotify))
            *result = static_cast<IPowerNotify*>(this);
        else if (IsEqualGUID(iid, IID_IMiniportAudioSignalProcessing))
            *result = static_cast<IMiniportAudioSignalProcessing*>(this);
        else if (IsEqualGUID(iid, unknown_iid) || IsEqualGUID(iid, IID_IMiniport) ||
            IsEqualGUID(iid, IID_IMiniportWaveRT))
            *result = static_cast<IMiniportWaveRT*>(this);
        else
            return STATUS_NOINTERFACE;
        AddRef();
        return STATUS_SUCCESS;
    }

    STDMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&references_); }

    STDMETHODIMP_(void) PowerChangeNotify(POWER_STATE power) override
    {
        capture_.SetPowered(power.DeviceState == PowerDeviceD0);
    }
    STDMETHODIMP_(ULONG) Release() override
    {
        LONG count = InterlockedDecrement(&references_);
        if (count == 0) ExFreePoolWithTag(this, pool_tag);
        return count;
    }

    STDMETHODIMP_(NTSTATUS) GetDescription(PPCFILTER_DESCRIPTOR* description) override
    {
        *description = &wave_filter;
        return STATUS_SUCCESS;
    }

    STDMETHODIMP_(NTSTATUS) GetModes(ULONG pin, GUID* modes, ULONG* count) override
    {
#ifdef RELAXDESK_LAB_TONE
        const ULONG capacity = modes && count ? *count : 0;
        const auto status = ReadModes(pin, modes, count);
        lab_trace::Record(false, KSPROPSETID_AudioSignalProcessing, KSPROPERTY_AUDIOSIGNALPROCESSING_MODES,
            KSPROPERTY_TYPE_GET, pin, MAXULONG, capacity * sizeof(GUID),
            NT_SUCCESS(status) ? *count * sizeof(GUID) : 0, status);
        return status;
    }

    static NTSTATUS ReadModes(ULONG pin, GUID* modes, ULONG* count)
    {
#endif
        if (!count || pin >= RTL_NUMBER_OF(wave_pins)) return STATUS_INVALID_PARAMETER;
        // The WDK GetModes contract names bridge pins as pins that return
        // STATUS_NOT_SUPPORTED.
        if (pin != wave_capture_pin) return STATUS_NOT_SUPPORTED;
        constexpr ULONG required = RTL_NUMBER_OF(capture_modes);
        if (modes && *count < required) return STATUS_BUFFER_TOO_SMALL;
        if (modes) RtlCopyMemory(modes, capture_modes, sizeof(capture_modes));
        *count = required;
        return STATUS_SUCCESS;
    }

    STDMETHODIMP_(NTSTATUS) DataRangeIntersection(ULONG pin, PKSDATARANGE client, PKSDATARANGE matching,
        ULONG length, PVOID output, PULONG required) override
    {
#ifdef RELAXDESK_LAB_TONE
        const auto status = Intersect(pin, client, matching, length, output, required);
        lab_trace::Record(false, KSPROPSETID_Pin, KSPROPERTY_PIN_DATAINTERSECTION, KSPROPERTY_TYPE_GET,
            pin, MAXULONG, length, required ? *required : 0, status);
        if (NT_SUCCESS(status) && client && output && required && *required == sizeof(capture_format))
        {
            const ULONG client_bytes = client->FormatSize >= sizeof(KSDATARANGE_AUDIO)
                ? sizeof(KSDATARANGE_AUDIO) : sizeof(KSDATARANGE);
            TraceLoggingWrite(lab_trace::provider, "CaptureIntersection",
                TraceLoggingUInt32(pin, "Pin"),
                TraceLoggingUInt32(client->FormatSize, "ClientDeclaredSize"),
                TraceLoggingBinary(client, client_bytes, "ClientRange"),
                TraceLoggingBinary(output, *required, "ResultFormat"));
        }
        return status;
    }

    static NTSTATUS Intersect(ULONG pin, PKSDATARANGE client, PKSDATARANGE matching,
        ULONG length, PVOID output, PULONG required)
    {
#endif
        if (!required) return STATUS_INVALID_PARAMETER;
        *required = 0;
        if (pin != wave_capture_pin || !client || client->FormatSize < sizeof(KSDATARANGE) ||
            !matching || matching->FormatSize < sizeof(KSDATARANGE))
            return STATUS_NO_MATCH;
        constexpr GUID wildcard{};
        const auto matches = [&](const GUID& requested, const GUID& offered) noexcept {
            return IsEqualGUID(requested, offered) || IsEqualGUID(requested, wildcard);
        };
        const auto& format = capture_format.DataFormat;
        if (!IsEqualGUID(matching->MajorFormat, format.MajorFormat) ||
            !IsEqualGUID(matching->SubFormat, format.SubFormat) ||
            !IsEqualGUID(matching->Specifier, format.Specifier) ||
            !matches(client->MajorFormat, format.MajorFormat) || !matches(client->SubFormat, format.SubFormat) ||
            !matches(client->Specifier, format.Specifier))
            return STATUS_NO_MATCH;
        if (client->FormatSize >= sizeof(KSDATARANGE_AUDIO))
        {
            const auto range = reinterpret_cast<const KSDATARANGE_AUDIO*>(client);
            if (range->MaximumChannels < capture_channels ||
                range->MinimumBitsPerSample > capture_bits || range->MaximumBitsPerSample < capture_bits ||
                range->MinimumSampleFrequency > capture_rate || range->MaximumSampleFrequency < capture_rate)
                return STATUS_NO_MATCH;
        }
        else if (client->FormatSize != sizeof(KSDATARANGE) ||
            !(IsEqualGUID(client->MajorFormat, wildcard) || IsEqualGUID(client->SubFormat, wildcard) ||
                IsEqualGUID(client->Specifier, wildcard)))
            return STATUS_NO_MATCH;
        // Keep the fixed format. PortCls delegation changed the format returned
        // by the KS probe but did not resolve shared capture in the VM.
        *required = sizeof(capture_format);
        if (length == 0) return STATUS_BUFFER_OVERFLOW;
        if (!output || length < *required) return STATUS_BUFFER_TOO_SMALL;
        RtlCopyMemory(output, &capture_format, *required);
        return STATUS_SUCCESS;
    }

    STDMETHODIMP_(NTSTATUS) Init(PUNKNOWN, PRESOURCELIST, PPORTWAVERT) override { return STATUS_SUCCESS; }

    STDMETHODIMP_(NTSTATUS) NewStream(PMINIPORTWAVERTSTREAM* stream, PPORTWAVERTSTREAM port,
        ULONG pin, BOOLEAN capture, PKSDATAFORMAT format) override
    {
        *stream = nullptr;
#ifdef RELAXDESK_LAB_TONE
        TrackLabStream(lab_stream_event::entered);
#endif
        if (!capture || pin != wave_capture_pin || !port)
        {
#ifdef RELAXDESK_LAB_TONE
            TrackLabStream(lab_stream_event::bad_arguments);
#endif
            return STATUS_INVALID_PARAMETER;
        }
        const auto status = ValidateCaptureFormat(format, format ? format->FormatSize : 0);
        if (!NT_SUCCESS(status))
        {
#ifdef RELAXDESK_LAB_TONE
            TrackLabStream(lab_stream_event::bad_format);
#endif
            return status;
        }
#ifdef RELAXDESK_LAB_TONE
        if (KeGetCurrentIrql() == PASSIVE_LEVEL)
        {
            // Diagnostic only. PortCls may call on behalf of a WASAPI client.
            auto process = PsGetCurrentProcess();
            auto token = PsReferencePrimaryToken(process);
            if (token)
            {
                ULONG session = 0;
                LUID logon{};
                const auto session_status = SeQuerySessionIdToken(token, &session);
                const auto logon_status = SeQueryAuthenticationIdToken(token, &logon);
                PsDereferencePrimaryToken(token);
                if (NT_SUCCESS(session_status) && NT_SUCCESS(logon_status))
                {
                    BOOLEAN copy_on_open, effective_only;
                    SECURITY_IMPERSONATION_LEVEL impersonation_level;
                    LONG observed_level = -1;
                    ULONG impersonated_session = MAXULONG;
                    LUID impersonated_logon{};
                    auto impersonation = PsReferenceImpersonationToken(PsGetCurrentThread(),
                        &copy_on_open, &effective_only, &impersonation_level);
                    if (impersonation)
                    {
                        observed_level = static_cast<LONG>(impersonation_level);
                        if (!NT_SUCCESS(SeQuerySessionIdToken(impersonation, &impersonated_session)))
                            impersonated_session = MAXULONG;
                        if (!NT_SUCCESS(SeQueryAuthenticationIdToken(impersonation, &impersonated_logon)))
                            impersonated_logon = {};
                        PsDereferenceImpersonationToken(impersonation);
                    }
                    LARGE_INTEGER time{};
                    KeQuerySystemTime(&time);
                    DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_INFO_LEVEL,
                        "RelaxDesk lab WaveRT attempt utc_100ns=%lld pid=%p session=%lu logon=%08lX%08lX "
                        "impersonation_level=%ld impersonation_session=%lu impersonation_logon=%08lX%08lX\n",
                        time.QuadPart, PsGetProcessId(process), session,
                        static_cast<ULONG>(logon.HighPart), logon.LowPart, observed_level, impersonated_session,
                        static_cast<ULONG>(impersonated_logon.HighPart), impersonated_logon.LowPart);
                }
            }
        }
#endif
        if (InterlockedCompareExchange(&capture_stream_open_, 1, 0) != 0)
        {
#ifdef RELAXDESK_LAB_TONE
            TrackLabStream(lab_stream_event::busy);
#endif
            return STATUS_DEVICE_BUSY;
        }
        auto instance = wave_stream::Create(port, static_cast<IMiniportWaveRT*>(this), &capture_stream_open_);
        if (!instance)
        {
#ifdef RELAXDESK_LAB_TONE
            TrackLabStream(lab_stream_event::allocation_failed);
#endif
            InterlockedExchange(&capture_stream_open_, 0);
            return STATUS_INSUFFICIENT_RESOURCES;
        }
        *stream = instance;
#ifdef RELAXDESK_LAB_TONE
        TrackLabStream(lab_stream_event::opened);
#endif
        return STATUS_SUCCESS;
    }

    device_capture& Capture() noexcept { return capture_; }

    STDMETHODIMP_(NTSTATUS) GetDeviceDescription(PDEVICE_DESCRIPTION description) override
    {
        RtlZeroMemory(description, sizeof(*description));
        description->Version = DEVICE_DESCRIPTION_VERSION;
        description->Master = TRUE;
        description->ScatterGather = TRUE;
        description->Dma32BitAddresses = TRUE;
        description->InterfaceType = PCIBus;
        description->MaximumLength = MAXULONG;
        return STATUS_SUCCESS;
    }

private:
    static constexpr ULONG pool_tag = 'mDpR';
    volatile LONG references_ = 1;
    volatile LONG capture_stream_open_ = 0;
    device_capture capture_;
};

}
