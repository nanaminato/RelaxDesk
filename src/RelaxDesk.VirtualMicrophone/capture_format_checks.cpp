// User-mode contract checks for the capture format constants. These run with
// the Windows SDK/WDK shared headers and do not touch a device.
#define INITGUID
#define WIN32_NO_STATUS
#include <windows.h>
#undef WIN32_NO_STATUS
#include <ntstatus.h>
#include <ks.h>
#include <cstdio>
#include "capture_format.h"

using namespace relaxdesk::microphone;

int main()
{
    const KSDATAFORMAT_WAVEFORMATEXTENSIBLE& format = capture_format;
    if (format.DataFormat.FormatSize != sizeof(format) ||
        !IsEqualGUID(format.DataFormat.MajorFormat, KSDATAFORMAT_TYPE_AUDIO) ||
        !IsEqualGUID(format.DataFormat.SubFormat, KSDATAFORMAT_SUBTYPE_PCM) ||
        !IsEqualGUID(format.DataFormat.Specifier, KSDATAFORMAT_SPECIFIER_WAVEFORMATEX) ||
        format.WaveFormatExt.Format.wFormatTag != WAVE_FORMAT_EXTENSIBLE ||
        format.WaveFormatExt.Format.nChannels != 1 ||
        format.WaveFormatExt.Format.nSamplesPerSec != 48000 ||
        format.WaveFormatExt.Format.nBlockAlign != 2 ||
        format.WaveFormatExt.Format.nAvgBytesPerSec != 96000 ||
        format.WaveFormatExt.Format.wBitsPerSample != 16 ||
        format.WaveFormatExt.Format.cbSize != sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX) ||
        format.WaveFormatExt.Samples.wValidBitsPerSample != 16 ||
        format.WaveFormatExt.dwChannelMask != KSAUDIO_SPEAKER_MONO ||
        !IsEqualGUID(format.WaveFormatExt.SubFormat, KSDATAFORMAT_SUBTYPE_PCM))
    {
        std::puts("capture format contract failed");
        return 1;
    }

    KSDATAFORMAT bare = format.DataFormat;
    bare.FormatSize = sizeof(KSDATAFORMAT);
    // EndpointBuilder leaves these uninitialized in its capability probe.
    bare.Flags = 0x760065;
    bare.SampleSize = 0xCB4C0000;
    bare.Reserved = 0xFFFFFFFF;
    if (!IsBareCaptureFormatProbe(&bare, sizeof(bare)))
    {
        std::puts("bare format probe was rejected");
        return 1;
    }

    bare.FormatSize = sizeof(KSDATAFORMAT) - 1;
    if (IsBareCaptureFormatProbe(&bare, sizeof(bare)))
    {
        std::puts("short format probe was accepted");
        return 1;
    }
    bare.FormatSize = sizeof(KSDATAFORMAT);
    bare.SubFormat = KSDATAFORMAT_SUBTYPE_ANALOG;
    if (IsBareCaptureFormatProbe(&bare, sizeof(bare)))
    {
        std::puts("non-PCM format probe was accepted");
        return 1;
    }
    if (IsBareCaptureFormatProbe(nullptr, sizeof(bare)) ||
        IsBareCaptureFormatProbe(&bare, sizeof(bare) - 1))
    {
        std::puts("invalid format probe was accepted");
        return 1;
    }

    if (capture_range.DataRange.FormatSize != sizeof(KSDATARANGE_AUDIO) ||
        capture_range.MaximumChannels != 1 ||
        capture_range.MinimumBitsPerSample != 16 ||
        capture_range.MaximumBitsPerSample != 16 ||
        capture_range.MinimumSampleFrequency != 48000 ||
        capture_range.MaximumSampleFrequency != 48000)
    {
        std::puts("capture range contract failed");
        return 1;
    }

    std::puts("PASS virtual microphone capture format contract");
    return 0;
}
