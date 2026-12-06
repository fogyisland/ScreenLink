/*
 * probeWdm.c —— 纯 WDM 探针（**不是 KMDF**），用 MSVC + WDK 编译。
 *
 * 目的：把「KMDF 绑定失败」和「代码完整性/签名被拒」区分开。
 *
 *   * 这个（纯 WDM，只 import ntoskrnl）能起来 → 问题在 KMDF 那一侧
 *     （WdfVersionBind / 版本不匹配）；
 *   * 这个也起不来 → 问题在代码完整性（HVCI 不认自签名）那一侧。
 *
 * DriverEntry 只做最简单的事：设置 DriverUnload，返回 STATUS_SUCCESS。
 */

#include <ntddk.h>

DRIVER_INITIALIZE DriverEntry;
DRIVER_UNLOAD     ProbeWdmUnload;

VOID
ProbeWdmUnload(
    _In_ PDRIVER_OBJECT DriverObject
    )
{
    UNREFERENCED_PARAMETER(DriverObject);
}

NTSTATUS
DriverEntry(
    _In_ PDRIVER_OBJECT  DriverObject,
    _In_ PUNICODE_STRING RegistryPath
    )
{
    UNREFERENCED_PARAMETER(RegistryPath);

    DriverObject->DriverUnload = ProbeWdmUnload;
    return STATUS_SUCCESS;
}
