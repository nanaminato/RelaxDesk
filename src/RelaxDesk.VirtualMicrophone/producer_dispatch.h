#pragma once
#include <wdmsec.h>

namespace relaxdesk::microphone::dispatch {

// Keep the control object unavailable until independent reader isolation is verified.
constexpr bool reader_isolation_verified = false;
constexpr ULONG grant_code = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x841, METHOD_BUFFERED, FILE_WRITE_ACCESS);
constexpr ULONG revoke_code = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x842, METHOD_BUFFERED, FILE_WRITE_ACCESS);
constexpr ULONG context_tag = 'pDpR';
PDEVICE_OBJECT control_device{};
PDEVICE_OBJECT active_adapter{};
wave_miniport* active_miniport{};
KMUTEX mutex{};
uint64_t generation{};
PDRIVER_DISPATCH original[IRP_MJ_MAXIMUM_FUNCTION + 1]{};
PDRIVER_UNLOAD original_unload{};

bool system_request(PIRP irp) noexcept
{
    if (irp->RequestorMode != UserMode || IoGetRequestorProcess(irp) != PsGetCurrentProcess() ||
        irp->Tail.Overlay.Thread != PsGetCurrentThread())
        return false;
    BOOLEAN copy, effective;
    SECURITY_IMPERSONATION_LEVEL level;
    if (auto impersonation = PsReferenceImpersonationToken(PsGetCurrentThread(), &copy, &effective, &level))
    {
        PsDereferenceImpersonationToken(impersonation);
        return false;
    }
    auto token = PsReferencePrimaryToken(PsGetCurrentProcess());
    if (!token) return false;
    PVOID user{};
    const auto status = SeQueryInformationToken(token, TokenUser, &user);
    PsDereferencePrimaryToken(token);
    if (!NT_SUCCESS(status)) return false;
    const bool system = RtlEqualSid(static_cast<PTOKEN_USER>(user)->User.Sid, SeExports->SeLocalSystemSid);
    ExFreePool(user);
    return system;
}

NTSTATUS grant(PIRP irp, PIO_STACK_LOCATION stack, ULONG_PTR& output) noexcept
{
    auto file = stack->FileObject;
    const auto& lengths = stack->Parameters.DeviceIoControl;
    auto bytes = static_cast<uint64_t*>(irp->AssociatedIrp.SystemBuffer);
    if (!active_miniport || file->FsContext || !system_request(irp)) return STATUS_ACCESS_DENIED;
    if (!bytes || lengths.InputBufferLength != sizeof(uint64_t) || lengths.OutputBufferLength != sizeof(uint64_t))
        return STATUS_INVALID_PARAMETER;
    PEPROCESS target{};
    auto status = ObReferenceObjectByHandle(reinterpret_cast<HANDLE>(*bytes), PROCESS_DUP_HANDLE,
        *PsProcessType, UserMode, reinterpret_cast<PVOID*>(&target), nullptr);
    if (!NT_SUCCESS(status)) return status;
    ULONG session = 0;
    LUID logon{};
    auto token = PsReferencePrimaryToken(target);
    if (token)
    {
        status = SeQuerySessionIdToken(token, &session);
        if (NT_SUCCESS(status)) status = SeQueryAuthenticationIdToken(token, &logon);
        PsDereferencePrimaryToken(token);
    }
    else status = STATUS_ACCESS_DENIED;
    const uint64_t auth = (static_cast<uint64_t>(static_cast<ULONG>(logon.HighPart)) << 32) | logon.LowPart;
    auto& capture = active_miniport->Capture();
    const auto epoch = capture.PowerEpoch();
    if (NT_SUCCESS(status) && session && auth && epoch && generation != UINT64_MAX)
    {
        auto storage = ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(producer_file), context_tag);
        if (storage)
        {
            file->FsContext = new (storage) producer_file(static_cast<IMiniportWaveRT&>(*active_miniport),
                capture, file, PsGetCurrentProcess(), target, {session, auth}, ++generation, epoch);
            *bytes = generation;
            output = sizeof(uint64_t);
        }
        else status = STATUS_INSUFFICIENT_RESOURCES;
    }
    else status = STATUS_ACCESS_DENIED;
    ObDereferenceObject(target);
    return status;
}

void clear_adapter(PDEVICE_OBJECT device) noexcept
{
    KeWaitForSingleObject(&mutex, Executive, KernelMode, FALSE, nullptr);
    if (active_miniport && active_adapter == device)
    {
        active_miniport->Capture().SetPowered(false);
        active_miniport->Release();
        active_miniport = nullptr;
        active_adapter = nullptr;
    }
    KeReleaseMutex(&mutex, FALSE);
}

void publish(PDEVICE_OBJECT adapter, wave_miniport* miniport) noexcept
{
    if (!control_device) return;
    KeWaitForSingleObject(&mutex, Executive, KernelMode, FALSE, nullptr);
    if (!active_miniport)
    {
        miniport->AddRef();
        active_miniport = miniport;
        active_adapter = adapter;
    }
    KeReleaseMutex(&mutex, FALSE);
}

NTSTATUS route(PDEVICE_OBJECT device, PIRP irp)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    if (device != control_device)
    {
        if (stack->MajorFunction == IRP_MJ_PNP &&
            (stack->MinorFunction == IRP_MN_STOP_DEVICE || stack->MinorFunction == IRP_MN_SURPRISE_REMOVAL ||
                stack->MinorFunction == IRP_MN_REMOVE_DEVICE))
            clear_adapter(device);
        return original[stack->MajorFunction](device, irp);
    }
    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    ULONG_PTR output = 0;
    auto file = stack->FileObject;
    if (KeGetCurrentIrql() == PASSIVE_LEVEL && file)
    {
        KeWaitForSingleObject(&mutex, Executive, KernelMode, FALSE, nullptr);
        auto producer = static_cast<producer_file*>(file->FsContext);
        switch (stack->MajorFunction)
        {
        case IRP_MJ_CREATE:
            status = file->FileName.Length == 0 && system_request(irp) ? STATUS_SUCCESS : STATUS_ACCESS_DENIED;
            break;
        case IRP_MJ_DEVICE_CONTROL:
            if (file->FsContext2) status = STATUS_FILE_CLOSED;
            else if (stack->Parameters.DeviceIoControl.IoControlCode == grant_code)
                status = grant(irp, stack, output);
            else if (stack->Parameters.DeviceIoControl.IoControlCode == revoke_code)
            {
                if (system_request(irp) && !stack->Parameters.DeviceIoControl.InputBufferLength &&
                    !stack->Parameters.DeviceIoControl.OutputBufferLength)
                {
                    file->FsContext2 = file;
                    if (producer) producer->Cleanup();
                    status = STATUS_SUCCESS;
                }
                else status = STATUS_ACCESS_DENIED;
            }
            else status = producer ? producer->Submit(irp, stack) : STATUS_ACCESS_DENIED;
            break;
        case IRP_MJ_CLEANUP:
            file->FsContext2 = file;
            if (producer) producer->Cleanup();
            status = STATUS_SUCCESS;
            break;
        case IRP_MJ_CLOSE:
            if (producer)
            {
                file->FsContext = nullptr;
                producer->~producer_file();
                ExFreePoolWithTag(producer, context_tag);
            }
            status = STATUS_SUCCESS;
            break;
        }
        KeReleaseMutex(&mutex, FALSE);
    }
    irp->IoStatus.Status = status;
    irp->IoStatus.Information = output;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

void unload(PDRIVER_OBJECT driver)
{
    clear_adapter(active_adapter);
    IoDeleteDevice(control_device);
    if (original_unload) original_unload(driver);
}

NTSTATUS initialize(PDRIVER_OBJECT driver)
{
    if (!reader_isolation_verified) return STATUS_SUCCESS;
    KeInitializeMutex(&mutex, 0);
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Device\\RelaxDeskMicrophoneProducer");
    UNICODE_STRING security = RTL_CONSTANT_STRING(L"D:P(A;;GA;;;SY)");
    constexpr GUID class_id{0x5e7403b2, 0x71ff, 0x42a7, {0x8b, 0x6f, 0x39, 0xe3, 0xc7, 0x35, 0x2b, 0x1e}};
    auto status = IoCreateDeviceSecure(driver, 0, &name, FILE_DEVICE_UNKNOWN, FILE_DEVICE_SECURE_OPEN,
        FALSE, &security, &class_id, &control_device);
    if (!NT_SUCCESS(status)) return status;
    for (ULONG major = 0; major <= IRP_MJ_MAXIMUM_FUNCTION; ++major)
    {
        original[major] = driver->MajorFunction[major];
        driver->MajorFunction[major] = route;
    }
    original_unload = driver->DriverUnload;
    driver->DriverUnload = unload;
    control_device->Flags &= ~DO_DEVICE_INITIALIZING;
    return STATUS_SUCCESS;
}
}
