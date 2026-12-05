#pragma once

#include "capture_format.h"
#include "capture_position.h"
#include "lab_ks_trace.h"

namespace relaxdesk::microphone {

class wave_stream final : public IMiniportWaveRTStreamNotification, public IMiniportWaveRTInputStream, public IPowerNotify
{
public:
    static wave_stream* Create(PPORTWAVERTSTREAM port, PUNKNOWN miniport, volatile LONG* lease) noexcept
    {
        auto storage = ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(wave_stream), pool_tag);
        if (!storage) return nullptr;
        auto stream = new (storage) wave_stream(port, miniport, lease);
        stream->timer_ = ExAllocateTimer(Notify, stream, EX_TIMER_HIGH_RESOLUTION);
        if (!stream->timer_)
        {
            ExFreePoolWithTag(stream, pool_tag);
            return nullptr;
        }
        miniport->AddRef();
        return stream;
    }

    STDMETHODIMP QueryInterface(REFIID iid, PVOID* result) override
    {
        if (!result) return STATUS_INVALID_PARAMETER;
        *result = nullptr;
        constexpr GUID unknown_iid{0, 0, 0, {0xc0, 0, 0, 0, 0, 0, 0, 0x46}};
        if (IsEqualGUID(iid, IID_IMiniportWaveRTInputStream))
            *result = static_cast<IMiniportWaveRTInputStream*>(this);
        else if (IsEqualGUID(iid, IID_IPowerNotify))
            *result = static_cast<IPowerNotify*>(this);
        else if (IsEqualGUID(iid, unknown_iid) || IsEqualGUID(iid, IID_IMiniportWaveRTStream) ||
            IsEqualGUID(iid, IID_IMiniportWaveRTStreamNotification))
            *result = static_cast<IMiniportWaveRTStreamNotification*>(this);
        else
            return STATUS_NOINTERFACE;
        AddRef();
        return STATUS_SUCCESS;
    }

    STDMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&references_); }
    STDMETHODIMP_(ULONG) Release() override
    {
        LONG count = InterlockedDecrement(&references_);
        if (count == 0)
        {
            FreeAudioBuffer(buffer_, 0);
            ExDeleteTimer(timer_, TRUE, TRUE, nullptr);
            auto miniport = miniport_;
            InterlockedExchange(lease_, 0);
            ExFreePoolWithTag(this, pool_tag);
            miniport->Release();
        }
        return count;
    }

    STDMETHODIMP_(NTSTATUS) SetFormat(PKSDATAFORMAT data) override
    {
        return ValidateCaptureFormat(data, data ? data->FormatSize : 0);
    }

    STDMETHODIMP_(NTSTATUS) SetState(KSSTATE state) override
    {
        if (state < KSSTATE_STOP || state > KSSTATE_RUN) return STATUS_INVALID_PARAMETER;
        KIRQL irql;
        KeAcquireSpinLock(&lock_, &irql);
        const auto now = UpdatePosition();
        if (state_ != state)
        {
            if (state == KSSTATE_STOP)
            {
                position_.reset(now);
                reported_packets_ = 0;
            }
            else
            {
                if (state == KSSTATE_RUN)
                {
                    // Packets from before a run boundary have no valid QPC
                    // under the resumed clock, including after KSSTATE_ACQUIRE.
                    reported_packets_ = capture_position::packet_at_or_after(position_.frames(), packet_frames_);
                }
                position_.resume(now);
            }
            state_ = state;
            UpdateTimer();
        }
        KeReleaseSpinLock(&lock_, irql);
        return STATUS_SUCCESS;
    }

    STDMETHODIMP_(NTSTATUS) GetPosition(PKSAUDIO_POSITION position) override
    {
        KIRQL irql;
        KeAcquireSpinLock(&lock_, &irql);
        UpdatePosition();
        position->PlayOffset = position->WriteOffset = position_.offset();
        KeReleaseSpinLock(&lock_, irql);
        return STATUS_SUCCESS;
    }

    STDMETHODIMP_(NTSTATUS) AllocateAudioBuffer(ULONG requested, PMDL* mdl, ULONG* actual,
        ULONG* offset, MEMORY_CACHING_TYPE* caching) override
    {
        return AllocateCaptureBuffer(requested, 0, mdl, actual, offset, caching);
    }

private:
    NTSTATUS AllocateCaptureBuffer(ULONG requested, ULONG count, PMDL* mdl, ULONG* actual,
        ULONG* offset, MEMORY_CACHING_TYPE* caching) noexcept
    {
        *mdl = nullptr;
        *actual = *offset = 0;
        *caching = MmCached;
        if (requested < capture_alignment || requested > capture_rate * capture_alignment * 2)
            return STATUS_INVALID_PARAMETER;
        requested -= requested % capture_alignment;
        PHYSICAL_ADDRESS highest{};
        highest.QuadPart = MAXLONGLONG;
        auto pages = port_->AllocatePagesForMdl(highest, requested);
        if (!pages) return STATUS_INSUFFICIENT_RESOURCES;
        if (MmGetMdlByteCount(pages) < requested)
        {
            port_->FreePagesFromMdl(pages);
            return STATUS_INSUFFICIENT_RESOURCES;
        }
        auto address = port_->MapAllocatedPages(pages, MmCached);
        if (!address)
        {
            port_->FreePagesFromMdl(pages);
            return STATUS_INSUFFICIENT_RESOURCES;
        }
        RtlZeroMemory(address, MmGetMdlByteCount(pages));
#ifdef RELAXDESK_LAB_TONE
        // Synthetic stimulus for WASAPI verification on a dedicated test host.
        // 80 samples per period at 48 kHz yields a 600 Hz triangle wave.
        auto samples = static_cast<int16_t*>(address);
        for (ULONG i = 0; i < requested / sizeof(int16_t); ++i)
        {
            const LONG phase = static_cast<LONG>(i % 80);
            const LONG ramp = phase < 40 ? phase : 80 - phase;
            samples[i] = static_cast<int16_t>((ramp - 20) * 520);
        }
#endif
        KIRQL irql;
        KeAcquireSpinLock(&lock_, &irql);
        if (buffer_)
        {
            KeReleaseSpinLock(&lock_, irql);
            port_->UnmapAllocatedPages(address, pages);
            port_->FreePagesFromMdl(pages);
            return STATUS_DEVICE_BUSY;
        }
        buffer_ = pages;
        mapping_ = address;
        buffer_size_ = requested;
        packet_frames_ = count ? requested / count / capture_alignment : 0;
        position_.reset(UpdatePosition());
        reported_packets_ = 0;
        UpdateTimer();
        KeReleaseSpinLock(&lock_, irql);
        *actual = requested;
        *mdl = pages;
#ifdef RELAXDESK_LAB_TONE
        TraceLoggingWrite(lab_trace::provider, "CaptureBuffer",
            TraceLoggingUInt32(requested, "RequestedBytes"), TraceLoggingUInt32(count, "Count"),
            TraceLoggingUInt32(count ? requested / count / capture_alignment : 0, "PacketFrames"),
            TraceLoggingUInt32(*actual, "BufferBytes"));
#endif
        return STATUS_SUCCESS;
    }

public:
    STDMETHODIMP_(VOID) FreeAudioBuffer(PMDL mdl, ULONG) override
    {
        KIRQL irql;
        KeAcquireSpinLock(&lock_, &irql);
        if (!mdl || mdl != buffer_)
        {
            KeReleaseSpinLock(&lock_, irql);
            return;
        }
        auto address = mapping_;
        buffer_ = nullptr;
        mapping_ = nullptr;
        buffer_size_ = 0;
        packet_frames_ = 0;
        reported_packets_ = 0;
        UpdateTimer();
        position_.reset(UpdatePosition());
        KeReleaseSpinLock(&lock_, irql);
        RtlSecureZeroMemory(address, MmGetMdlByteCount(mdl));
        port_->UnmapAllocatedPages(address, mdl);
        port_->FreePagesFromMdl(mdl);
    }

    STDMETHODIMP_(VOID) GetHWLatency(KSRTAUDIO_HWLATENCY* latency) override { RtlZeroMemory(latency, sizeof(*latency)); }
    STDMETHODIMP_(NTSTATUS) GetPositionRegister(KSRTAUDIO_HWREGISTER*) override { return STATUS_NOT_SUPPORTED; }
    STDMETHODIMP_(NTSTATUS) GetClockRegister(KSRTAUDIO_HWREGISTER*) override { return STATUS_NOT_SUPPORTED; }

    STDMETHODIMP_(NTSTATUS) AllocateBufferWithNotification(ULONG count, ULONG requested, PMDL* mdl,
        ULONG* actual, ULONG* offset, MEMORY_CACHING_TYPE* caching) override
    {
        if (count == 0 || count > 64 || requested % (count * capture_alignment) != 0 ||
            requested / count < capture_alignment * capture_rate / 1000)
            return STATUS_INVALID_PARAMETER;
        return AllocateCaptureBuffer(requested, count, mdl, actual, offset, caching);
    }

    STDMETHODIMP_(VOID) FreeBufferWithNotification(PMDL mdl, ULONG bytes) override { FreeAudioBuffer(mdl, bytes); }

    STDMETHODIMP_(NTSTATUS) RegisterNotificationEvent(PKEVENT event) override
    {
        if (!event) return STATUS_INVALID_PARAMETER;
        KIRQL irql;
        KeAcquireSpinLock(&lock_, &irql);
        const auto status = notification_event_ && notification_event_ != event ? STATUS_DEVICE_BUSY : STATUS_SUCCESS;
        if (NT_SUCCESS(status) && !notification_event_)
        {
            notification_event_ = event;
            UpdatePosition();
            UpdateTimer();
        }
        KeReleaseSpinLock(&lock_, irql);
        return status;
    }

    STDMETHODIMP_(NTSTATUS) UnregisterNotificationEvent(PKEVENT event) override
    {
        if (!event) return STATUS_INVALID_PARAMETER;
        KIRQL irql;
        KeAcquireSpinLock(&lock_, &irql);
        const auto status = notification_event_ == event ? STATUS_SUCCESS : STATUS_NOT_FOUND;
        if (NT_SUCCESS(status))
        {
            notification_event_ = nullptr;
            UpdateTimer();
        }
        KeReleaseSpinLock(&lock_, irql);
        return status;
    }

    STDMETHODIMP_(NTSTATUS) GetReadPacket(ULONG* number, DWORD* flags, ULONG64* counter, BOOL* more) override
    {
#ifdef RELAXDESK_LAB_TONE
        ULONGLONG expected_packet = 0, captured_frames = 0, read_qpc = 0, returned_packet = 0;
#endif
        KIRQL irql;
        KeAcquireSpinLock(&lock_, &irql);
        NTSTATUS status = STATUS_NOT_SUPPORTED;
        if (packet_frames_)
        {
            status = STATUS_INVALID_DEVICE_STATE;
            if (powered_ && state_ >= KSSTATE_PAUSE)
            {
                UpdatePosition();
                const auto completed = position_.frames() / packet_frames_;
                status = STATUS_DEVICE_NOT_READY;
                if (completed > reported_packets_)
                {
                    const ULONG buffer_frames = buffer_size_ / capture_alignment;
                    // With one slot the clock can advance before the reader
                    // wakes. The silence-only mapping remains valid in that slot.
                    const auto oldest = buffer_frames == packet_frames_ ? completed - 1 :
                        capture_position::first_readable_packet(position_.frames(), packet_frames_, buffer_frames);
                    const auto packet = reported_packets_ > oldest ? reported_packets_ : oldest;
                    if (packet >= completed)
                    {
                        KeReleaseSpinLock(&lock_, irql);
                        return STATUS_DEVICE_NOT_READY;
                    }
                    const auto age = position_.frames() - packet * packet_frames_;
                    const auto age_counter = age * qpc_frequency_ / capture_rate;
                    *number = static_cast<ULONG>(packet);
                    *counter = position_qpc_ > age_counter ? position_qpc_ - age_counter : 0;
                    *flags = 0;
                    *more = packet + 1 < completed;
#ifdef RELAXDESK_LAB_TONE
                    expected_packet = reported_packets_;
                    captured_frames = position_.frames();
                    read_qpc = position_qpc_;
                    returned_packet = packet;
#endif
                    reported_packets_ = packet + 1;
                    status = STATUS_SUCCESS;
                }
            }
        }
        KeReleaseSpinLock(&lock_, irql);
#ifdef RELAXDESK_LAB_TONE
        if (NT_SUCCESS(status))
            TraceLoggingWrite(lab_trace::provider, "CaptureReadPacket",
                TraceLoggingUInt64(expected_packet, "ExpectedPacket"),
                TraceLoggingUInt64(returned_packet, "ReturnedPacket"),
                TraceLoggingUInt64(captured_frames, "CapturedFrames"),
                TraceLoggingUInt64(read_qpc, "ReadQpc"), TraceLoggingUInt64(*counter, "PacketQpc"),
                TraceLoggingBool(*more, "MoreData"));
#endif
        return status;
    }

    STDMETHODIMP_(void) PowerChangeNotify(POWER_STATE power) override
    {
        const bool powered = power.DeviceState == PowerDeviceD0;
        KIRQL irql;
        KeAcquireSpinLock(&lock_, &irql);
        if (powered_ != powered)
        {
            const auto now = UpdatePosition();
            powered_ = powered;
            position_.resume(now);
            // Skip complete packets and any partial packet from before the
            // power transition. Preserve the running packet number.
            reported_packets_ = capture_position::packet_at_or_after(position_.frames(), packet_frames_);
            UpdateTimer();
        }
        KeReleaseSpinLock(&lock_, irql);
    }

private:
    wave_stream(PPORTWAVERTSTREAM port, PUNKNOWN miniport, volatile LONG* lease) noexcept
        : port_(port), miniport_(miniport), lease_(lease)
    {
        KeInitializeSpinLock(&lock_);
        LARGE_INTEGER frequency;
        KeQueryPerformanceCounter(&frequency);
        qpc_frequency_ = frequency.QuadPart;
    }

    static void Notify(PEX_TIMER, PVOID context) noexcept
    {
        const auto stream = static_cast<wave_stream*>(context);
#ifdef RELAXDESK_LAB_TONE
        ULONGLONG notify_qpc = 0, captured_frames = 0;
#endif
        KIRQL irql;
        KeAcquireSpinLock(&stream->lock_, &irql);
        if (stream->powered_ && stream->state_ == KSSTATE_RUN && stream->packet_frames_ && stream->notification_event_)
        {
            stream->UpdatePosition();
            stream->UpdateTimer();
            if (stream->position_.frames() / stream->packet_frames_ > stream->reported_packets_)
            {
#ifdef RELAXDESK_LAB_TONE
                notify_qpc = stream->position_qpc_;
                captured_frames = stream->position_.frames();
#endif
                KeSetEvent(stream->notification_event_, IO_NO_INCREMENT, FALSE);
            }
        }
        KeReleaseSpinLock(&stream->lock_, irql);
#ifdef RELAXDESK_LAB_TONE
        if (notify_qpc)
            TraceLoggingWrite(lab_trace::provider, "CaptureNotify",
                TraceLoggingUInt64(notify_qpc, "NotifyQpc"),
                TraceLoggingUInt64(captured_frames, "CapturedFrames"));
#endif
    }

    void UpdateTimer() noexcept
    {
        // Recompute the next boundary from the sample clock. Scheduling a
        // full period after each expiration accumulates timer delivery delay.
        if (powered_ && state_ == KSSTATE_RUN && packet_frames_ && notification_event_)
            ExSetTimer(timer_, -static_cast<LONGLONG>(position_.ticks_until_next_packet(packet_frames_, capture_rate)),
                0, nullptr);
        else
            ExCancelTimer(timer_, nullptr);
    }

    ULONGLONG UpdatePosition() noexcept
    {
        ULONGLONG qpc;
        const auto now = KeQueryInterruptTimePrecise(&qpc);
        if (powered_ && state_ == KSSTATE_RUN && buffer_size_)
        {
            position_.advance(now, buffer_size_ / capture_alignment, capture_rate, capture_alignment);
            position_qpc_ = qpc;
        }
        return now;
    }

    static constexpr ULONG pool_tag = 'sDpR';
    volatile LONG references_ = 1;
    PPORTWAVERTSTREAM port_;
    PUNKNOWN miniport_;
    volatile LONG* lease_;
    KSPIN_LOCK lock_{};
    KSSTATE state_ = KSSTATE_STOP;
    bool powered_ = true;
    PMDL buffer_ = nullptr;
    PVOID mapping_ = nullptr;
    ULONG buffer_size_ = 0;
    PEX_TIMER timer_ = nullptr;
    PKEVENT notification_event_ = nullptr;
    ULONG packet_frames_ = 0;
    ULONGLONG reported_packets_ = 0, qpc_frequency_ = 0, position_qpc_ = 0;
    capture_position position_;
};

}
