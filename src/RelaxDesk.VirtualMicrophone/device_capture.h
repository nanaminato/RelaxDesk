#pragma once

#include "producer_control.h"

namespace relaxdesk::microphone {

// Each miniport owns a separate queue. Dispatch must hold the authenticated
// file context alive while submitting or closing its producer.
class device_capture final
{
public:
    device_capture() noexcept { KeInitializeSpinLock(&lock_); }
    device_capture(const device_capture&) = delete;
    device_capture& operator=(const device_capture&) = delete;

    bool submit(producer_control& producer, PIRP request, PEPROCESS approved_process,
        const uint8_t* input, size_t size, logon_scope target, uint64_t power_epoch) noexcept
    {
        if (!request || !approved_process || request->RequestorMode != UserMode ||
            KeGetCurrentIrql() != PASSIVE_LEVEL || IoGetRequestorProcess(request) != approved_process ||
            PsGetCurrentProcess() != approved_process || request->Tail.Overlay.Thread != PsGetCurrentThread())
            return false;
        BOOLEAN copy_on_open, effective_only;
        SECURITY_IMPERSONATION_LEVEL impersonation_level;
        auto impersonation = PsReferenceImpersonationToken(PsGetCurrentThread(), &copy_on_open,
            &effective_only, &impersonation_level);
        if (impersonation)
        {
            PsDereferenceImpersonationToken(impersonation);
            return false;
        }
        auto token = PsReferencePrimaryToken(approved_process);
        if (!token) return false;
        ULONG session = 0;
        LUID logon{};
        const auto session_status = SeQuerySessionIdToken(token, &session);
        const auto logon_status = SeQueryAuthenticationIdToken(token, &logon);
        PsDereferencePrimaryToken(token);
        const uint64_t authentication = (static_cast<uint64_t>(static_cast<ULONG>(logon.HighPart)) << 32) | logon.LowPart;
        if (!NT_SUCCESS(session_status) || !NT_SUCCESS(logon_status) ||
            session == 0 || authentication == 0 || target != logon_scope{session, authentication})
            return false;

        KIRQL previous;
        KeAcquireSpinLock(&lock_, &previous);
        const bool accepted = buffer_.accepts_power_epoch(power_epoch) &&
            producer.apply(buffer_, input, size, true, target, KeQueryInterruptTime());
        KeReleaseSpinLock(&lock_, previous);
        return accepted;
    }

    void SetPowered(bool powered) noexcept
    {
        KIRQL previous;
        KeAcquireSpinLock(&lock_, &previous);
        buffer_.set_powered(powered);
        KeReleaseSpinLock(&lock_, previous);
    }

    uint64_t PowerEpoch() noexcept
    {
        KIRQL previous;
        KeAcquireSpinLock(&lock_, &previous);
        const auto epoch = buffer_.power_epoch();
        KeReleaseSpinLock(&lock_, previous);
        return epoch;
    }

    void close(producer_control& producer) noexcept
    {
        KIRQL previous;
        KeAcquireSpinLock(&lock_, &previous);
        producer.close(buffer_);
        KeReleaseSpinLock(&lock_, previous);
    }

    size_t read(logon_scope verified_reader, uint64_t generation, uint64_t reader_power_epoch,
        int16_t* output, size_t count) noexcept
    {
        KIRQL previous;
        KeAcquireSpinLock(&lock_, &previous);
        const auto copied = buffer_.read(verified_reader, generation, reader_power_epoch, output, count, KeQueryInterruptTime());
        KeReleaseSpinLock(&lock_, previous);
        return copied;
    }

private:
    KSPIN_LOCK lock_{};
    capture_buffer buffer_;
};

// One context belongs to one authorized file object and retains the miniport
// that owns its capture queue. Dispatch serializes cleanup and destruction at
// PASSIVE_LEVEL and keeps the context alive while Submit can enter.
class producer_file final
{
public:
    producer_file(IUnknown& miniport, device_capture& device, PFILE_OBJECT file, PEPROCESS broker_process,
        PEPROCESS approved_process, logon_scope target,
        uint64_t approved_generation, uint64_t approved_power_epoch) noexcept
        : miniport_(miniport), device_(device), file_(file), broker_(broker_process), process_(approved_process),
        target_(target), generation_(approved_generation),
        power_epoch_(approved_power_epoch)
    {
        miniport_.AddRef();
        ObReferenceObject(broker_);
        ObReferenceObject(process_);
        ExInitializeRundownProtection(&rundown_);
    }

    producer_file(const producer_file&) = delete;
    producer_file& operator=(const producer_file&) = delete;
    static void operator delete(void* storage) noexcept { ExFreePool(storage); }

    NTSTATUS Submit(PIRP request, PIO_STACK_LOCATION stack) noexcept
    {
        if (!request || !stack || stack->MajorFunction != IRP_MJ_DEVICE_CONTROL)
            return STATUS_INVALID_DEVICE_REQUEST;
        if (!file_ || stack->FileObject != file_) return STATUS_ACCESS_DENIED;
        const auto& control = stack->Parameters.DeviceIoControl;
        if (control.IoControlCode != producer_control::submit_control_code || control.OutputBufferLength != 0 ||
            (control.InputBufferLength != producer_control::header &&
                control.InputBufferLength != producer_control::header + producer_control::frame_bytes))
            return STATUS_INVALID_DEVICE_REQUEST;
        if (!ExAcquireRundownProtection(&rundown_)) return STATUS_FILE_CLOSED;
        const bool broker_alive = PsGetProcessExitStatus(broker_) == STATUS_PENDING;
        if (!broker_alive) device_.close(producer_);
        auto bytes = static_cast<uint8_t*>(request->AssociatedIrp.SystemBuffer);
        const bool accepted = broker_alive && producer_control::matches_grant(bytes, control.InputBufferLength, generation_) &&
            device_.submit(producer_, request, process_, bytes, control.InputBufferLength, target_, power_epoch_);
        // METHOD_BUFFERED owns a writable input copy and this IOCTL has no reply.
        if (bytes && request->RequestorMode == UserMode)
            RtlSecureZeroMemory(bytes, control.InputBufferLength);
        ExReleaseRundownProtection(&rundown_);
        return accepted ? STATUS_SUCCESS : STATUS_ACCESS_DENIED;
    }

    void Cleanup() noexcept
    {
        if (cleaned_) return;
        ExWaitForRundownProtectionRelease(&rundown_);
        device_.close(producer_);
        cleaned_ = true;
    }

    ~producer_file()
    {
        Cleanup();
        ObDereferenceObject(process_);
        ObDereferenceObject(broker_);
        miniport_.Release();
    }

private:
    IUnknown& miniport_;
    device_capture& device_;
    PFILE_OBJECT const file_; // The owning file context lives through IRP_MJ_CLOSE.
    PEPROCESS const broker_;
    PEPROCESS process_;
    logon_scope target_;
    const uint64_t generation_;
    const uint64_t power_epoch_;
    EX_RUNDOWN_REF rundown_{};
    producer_control producer_;
    bool cleaned_{};
};

}
