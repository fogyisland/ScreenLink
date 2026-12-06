/*
 * probe1.c —— 纯 WDM 探针（无 KMDF），只从 ntoskrnl.exe 导入。
 * 用来确认"导入解析 + 镜像格式"这条链路。
 */

#include <ntddk.h>

DRIVER_INITIALIZE DriverEntry;
DRIVER_UNLOAD     ProbeUnload;
DRIVER_DISPATCH   ProbeDispatch;

/* lld-link (MinGW 模式) 硬性要求这个符号存在 */
int _tls_index = 0;

VOID
ProbeUnload(_In_ PDRIVER_OBJECT DriverObject)
{
    UNREFERENCED_PARAMETER(DriverObject);
}

NTSTATUS
ProbeDispatch(
    _In_    PDEVICE_OBJECT DeviceObject,
    _Inout_ PIRP           Irp
    )
{
    UNREFERENCED_PARAMETER(DeviceObject);
    Irp->IoStatus.Status      = STATUS_SUCCESS;
    Irp->IoStatus.Information = 0;
    IoCompleteRequest(Irp, IO_NO_INCREMENT);
    return STATUS_SUCCESS;
}

NTSTATUS
DriverEntry(
    _In_ PDRIVER_OBJECT  DriverObject,
    _In_ PUNICODE_STRING RegistryPath
    )
{
    ULONG i;

    UNREFERENCED_PARAMETER(RegistryPath);

    DriverObject->DriverUnload = ProbeUnload;
    for (i = 0; i <= IRP_MJ_MAXIMUM_FUNCTION; i += 1) {
        DriverObject->MajorFunction[i] = ProbeDispatch;
    }

    return STATUS_SUCCESS;
}
