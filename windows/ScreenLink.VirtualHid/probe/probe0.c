/*
 * probe0.c —— 纯镜像格式探针：DriverEntry 不引用任何 ntoskrnl 符号，
 * 链接时不带任何库，导入表应该为空。
 *
 * 如果这个都起不来 → 问题在 PE 镜像本身（工具链/节特性）。
 * 如果这个能起来   → 问题在导入解析 / KMDF / WDFLDR。
 */

#include <ntddk.h>

DRIVER_INITIALIZE DriverEntry;

/* lld-link (MinGW 模式) 硬性要求这个符号存在 */
int _tls_index = 0;

NTSTATUS
DriverEntry(
    _In_ PDRIVER_OBJECT  DriverObject,
    _In_ PUNICODE_STRING RegistryPath
    )
{
    UNREFERENCED_PARAMETER(DriverObject);
    UNREFERENCED_PARAMETER(RegistryPath);
    return STATUS_SUCCESS;
}
