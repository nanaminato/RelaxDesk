#pragma once

#include <ksmedia.h>
#include "capture_buffer.h"

namespace relaxdesk::microphone {

inline constexpr ULONG capture_rate = 48000;
inline constexpr USHORT capture_channels = 1;
inline constexpr USHORT capture_bits = 16;
inline constexpr USHORT capture_alignment = capture_channels * capture_bits / 8;
static_assert(capture_rate * 20 / 1000 == capture_buffer::samples_per_frame);
static_assert(capture_alignment == sizeof(int16_t));

inline constexpr KSDATAFORMAT_WAVEFORMATEXTENSIBLE capture_format{
    {
        sizeof(KSDATAFORMAT_WAVEFORMATEXTENSIBLE), 0, capture_alignment, 0,
        STATICGUIDOF(KSDATAFORMAT_TYPE_AUDIO),
        STATICGUIDOF(KSDATAFORMAT_SUBTYPE_PCM),
        STATICGUIDOF(KSDATAFORMAT_SPECIFIER_WAVEFORMATEX)
    },
    {
        {
            WAVE_FORMAT_EXTENSIBLE, capture_channels, capture_rate,
            capture_rate * capture_alignment, capture_alignment, capture_bits,
            sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX)
        },
        capture_bits, KSAUDIO_SPEAKER_MONO, STATICGUIDOF(KSDATAFORMAT_SUBTYPE_PCM)
    }
};

inline KSDATARANGE_AUDIO capture_range{
    {
        sizeof(KSDATARANGE_AUDIO), KSDATARANGE_ATTRIBUTES, 0, 0,
        STATICGUIDOF(KSDATAFORMAT_TYPE_AUDIO),
        STATICGUIDOF(KSDATAFORMAT_SUBTYPE_PCM),
        STATICGUIDOF(KSDATAFORMAT_SPECIFIER_WAVEFORMATEX)
    },
    capture_channels, capture_bits, capture_bits, capture_rate, capture_rate
};

// EndpointBuilder probes a pin's PCM capability with a bare 64-byte
// KSDATAFORMAT before it has selected a concrete stream format. The probe does
// not initialize Flags, SampleSize or Reserved, so only the size and the three
// format GUIDs are part of the contract.
inline bool IsBareCaptureFormatProbe(const KSDATAFORMAT* data, ULONG available) noexcept
{
    return data && available == sizeof(KSDATAFORMAT) && data->FormatSize == sizeof(KSDATAFORMAT) &&
        IsEqualGUID(data->MajorFormat, capture_format.DataFormat.MajorFormat) &&
        IsEqualGUID(data->SubFormat, capture_format.DataFormat.SubFormat) &&
        IsEqualGUID(data->Specifier, capture_format.DataFormat.Specifier);
}

inline NTSTATUS ValidateCaptureFormat(const KSDATAFORMAT* data, ULONG available) noexcept
{
    if (!data || available < sizeof(KSDATAFORMAT) || data->FormatSize > available || data->FormatSize < sizeof(KSDATAFORMAT) + sizeof(WAVEFORMATEX) ||
        !IsEqualGUID(data->MajorFormat, capture_format.DataFormat.MajorFormat) ||
        !IsEqualGUID(data->SubFormat, capture_format.DataFormat.SubFormat) ||
        !IsEqualGUID(data->Specifier, capture_format.DataFormat.Specifier))
        return STATUS_NO_MATCH;
    const auto& pcm = *reinterpret_cast<const WAVEFORMATEX*>(data + 1);
    if (pcm.nChannels != capture_channels || pcm.nSamplesPerSec != capture_rate ||
        pcm.nAvgBytesPerSec != capture_rate * capture_alignment ||
        pcm.nBlockAlign != capture_alignment || pcm.wBitsPerSample != capture_bits)
        return STATUS_NO_MATCH;
    if (pcm.wFormatTag == WAVE_FORMAT_PCM)
        return pcm.cbSize == 0 ? STATUS_SUCCESS : STATUS_NO_MATCH;
    if (pcm.wFormatTag != WAVE_FORMAT_EXTENSIBLE || data->FormatSize < sizeof(capture_format) ||
        pcm.cbSize != sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX))
        return STATUS_NO_MATCH;
    const auto& wave = reinterpret_cast<const KSDATAFORMAT_WAVEFORMATEXTENSIBLE*>(data)->WaveFormatExt;
    if (wave.Samples.wValidBitsPerSample != capture_bits || wave.dwChannelMask != KSAUDIO_SPEAKER_MONO ||
        !IsEqualGUID(wave.SubFormat, capture_format.DataFormat.SubFormat))
        return STATUS_NO_MATCH;
    return STATUS_SUCCESS;
}

}
