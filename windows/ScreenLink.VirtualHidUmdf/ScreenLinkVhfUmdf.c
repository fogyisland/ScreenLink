/*
 * ScreenLinkVhfUmdf —— 虚拟 HID 键盘（UMDF 2.0 + VHF）
 *
 * 为什么改成 UMDF + VHF（2026-12-04）
 * -----------------------------------
 * 之前的 ScreenLink.VirtualHid 是**内核态 KMDF** 驱动。代码本身已经是对的
 * （三个蓝屏根因都修了：/entry:FxDriverEntry、别手改 PE 头、别改完 PE 头再灌内核），
 * 但在开了 HVCI（内存完整性）的机器上**根本装不上**：
 *
 *     MmLoadSystemImage → MiVerifyImageHeader → 487 / 0xC000026C
 *
 * HVCI 只认正式签名 / attestation 签名的**内核**镜像，test-signed 的镜像在
 * 镜像校验阶段就被拒 —— 压根走不到 DriverEntry。
 *
 * UMDF 2.0 驱动跑在**用户态**（WUDFHost.exe）：
 *   * HVCI 的内核代码完整性管不到用户态代码；
 *   * 驱动崩了只重启宿主进程，**不可能蓝屏**；
 *   * 用户态驱动用 attestation 签名（微软合作伙伴中心）即可分发，
 *     不需要 WHQL 内核签名 —— 这对"做成通用软件"是关键。
 *
 * VHF（Virtual HID Framework）负责"把一份 HID 报告描述符变成系统里的真 HID 设备"：
 *   * 内核框架：System32\drivers\Vhf.sys
 *   * 接口头文件：Windows Kits\10\Include\<ver>\shared\vhf.h
 *   * 用户态库：Windows Kits\10\Lib\<ver>\um\x64\VhfUm.lib
 *
 * 数据流
 * ------
 *   App 打开 \\.\ScreenLinkVhf
 *     → EvtDeviceFileCreate：建 I/O target → VhfCreate + VhfStart
 *     → 系统里出现一个"虚拟键盘"
 *   App 发 IOCTL（8 字节键盘报告）
 *     → EvtIoDeviceControl：VhfReadReportSubmit → HID 类驱动 → 系统收到按键
 *
 * 报告布局与老内核驱动**逐字节一致**（8 字节：修饰键 + 1 字节保留 + 6 个按键），
 * 所以将来把 VirtualHidInjector 从 HidD_SetFeature 换成这条通道时，
 * 上层代码一个字都不用改。
 */

/*
 * ⚠️ UMDF2 的包含顺序有讲究（参考社区里成熟的 UMDF2+VHF 实现）：
 *    **必须先 <windows.h>**（它把 winnt.h/minwindef.h 拉进来，
 *    否则 wdf.h 里的 winioctl.h 会因为 DWORD 未定义而炸），
 *    然后才是 <wdf.h>（UMDF 2.x 自洽的用户态版）。
 *
 *    同样**不能**包含 <ntddk.h>：内核头里的 wdm.h 会和用户态 winioctl.h
 *    打架（DEVICE_TYPE / CTL_CODE 宏重复定义）。
 */
#include <windows.h>
#include <wdf.h>
#include <initguid.h>
#include <vhf.h>

/*
 * App 用来打开本设备的路径（Global = 所有会话都能开）
 *
 * ⚠️ UMDF 的 WdfDeviceCreateSymbolicLink 要的是 **DOS 路径**
 *    （\DosDevices\Global\...），不是 \Device\...
 *    传错的话 App 侧 CreateFile("\\.\ScreenLinkVhf") 会得到
 *    win32=2（文件不存在）。
 */
#define SCREENLINK_VHF_NT_PATH   L"\\DosDevices\\Global\\ScreenLinkVhf"
#define SCREENLINK_VHF_DOS_PATH  L"\\DosDevices\\Global\\ScreenLinkVhf"

/* 发送一条输入报告（METHOD_BUFFERED，缓冲区 = 报告字节） */
#define IOCTL_SCREENLINK_SEND_INPUT \
    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x800, METHOD_BUFFERED, FILE_WRITE_DATA)

#define SCREENLINK_MAX_REPORT 32

typedef struct _DEVICE_CONTEXT {
    VHFHANDLE    VhfHandle;
    WDFIOTARGET  VhfIoTarget;
    WDFWAITLOCK  Lock;
    VHF_CONFIG   VhfConfig;

    BOOLEAN      HavePending;
    UCHAR        Pending[SCREENLINK_MAX_REPORT];
    ULONG        PendingLen;
} DEVICE_CONTEXT, *PDEVICE_CONTEXT;

/* 本驱动只有一个设备实例，直接用全局结构体（省掉 WDF 的类型化上下文 API） */
static DEVICE_CONTEXT g_Ctx;
static WDFDEVICE      g_Device;

/*
 * 报告描述符：与老内核驱动 ScreenLinkVirtualHid.c 里的**逐字节相同**
 *   输入报告 8 字节：8 个修饰键 + 1 字节保留 + 6 个同时按下的键
 *   输出报告 1 字节：5 个 LED
 *   feature 报告 8 字节：厂商自定义（老驱动用它当注入通道）
 */
static const UCHAR g_ReportDescriptor[] = {
    0x05, 0x01,        /* Usage Page (Generic Desktop)                */
    0x09, 0x06,        /* Usage (Keyboard)                            */
    0xA1, 0x01,        /* Collection (Application)                     */
    0x05, 0x07,        /*   Usage Page (Key Codes)                    */
    0x19, 0xE0, 0x00,  /*   Usage Minimum (LeftControl)               */
    0x29, 0xE7, 0x00,  /*   Usage Maximum (Right GUI)                  */
    0x15, 0x00,        /*   Logical Minimum (0)                       */
    0x25, 0x01,        /*   Logical Maximum (1)                       */
    0x75, 0x01,        /*   Report Size (1)                           */
    0x95, 0x08,        /*   Report Count (8)                          */
    0x81, 0x02,        /*   Input (Data, Variable, Absolute)          */
    0x95, 0x01,        /*   Report Count (1)                          */
    0x75, 0x08,        /*   Report Size (8)                           */
    0x81, 0x01,        /*   Input (Constant)  <- 保留字节              */
    0x95, 0x05,        /*   Report Count (5)                          */
    0x75, 0x01,        /*   Report Size (1)                           */
    0x05, 0x08,        /*   Usage Page (LEDs)                         */
    0x19, 0x01,        /*   Usage Minimum (NumLock)                   */
    0x29, 0x05,        /*   Usage Maximum (Kana)                      */
    0x91, 0x02,        /*   Output (Data, Variable, Absolute)         */
    0x95, 0x01,        /*   Report Count (1)                          */
    0x75, 0x03,        /*   Report Size (3)                           */
    0x91, 0x01,        /*   Output (Constant)                         */
    0x95, 0x06,        /*   Report Count (6)                          */
    0x75, 0x08,        /*   Report Size (8)                           */
    0x15, 0x00,        /*   Logical Minimum (0)                       */
    0x25, 0x65,        /*   Logical Maximum (101)                     */
    0x05, 0x07,        /*   Usage Page (Key Codes)                    */
    0x19, 0x00,        /*   Usage Minimum (0)                         */
    0x29, 0x65,        /*   Usage Maximum (101)                       */
    0x81, 0x00,        /*   Input (Data, Array)  <- 6 个按键           */
    0x06, 0x00, 0xFF,  /*   Usage Page (Vendor Defined 0xFF00)       */
    0x09, 0x01,        /*   Usage (0x01)                              */
    0x15, 0x00,        /*   Logical Minimum (0)                       */
    0x26, 0xFF, 0x00,  /*   Logical Maximum (255)                     */
    0x75, 0x08,        /*   Report Size (8)                           */
    0x95, 0x08,        /*   Report Count (8)                          */
    0xB1, 0x02,        /*   Feature (Data, Variable, Absolute)        */
    0xC0               /* End Collection                              */
};

/*
 * 自己实现 memset / memcpy。
 *
 * 为什么不用 CRT 的：
 *   WDK 的 WDF/VHF 内联宏（WDF_OBJECT_ATTRIBUTES_INIT、VHF_CONFIG_INIT、
 *   WDF_IO_TARGET_OPEN_PARAMS_INIT_OPEN_BY_FILE …）内部都用 RtlZeroMemory → memset。
 *   这台机器的 WDK 里**没有** api-ms-win-crt-runtime-l1-1-0.lib（memset 的转发导入库），
 *   链接就会报 "无法解析的外部符号 memset"。而把整个 CRT 拖进一个驱动 DLL 并不合适。
 *   所以自己写一份 —— 反正只是几十字节的拷贝。
 *
 * ⚠️ #pragma function 是为了防止编译器把我们这个循环"优化"成对 memset 的调用
 *    （那样会无限递归）。别去掉 /Od。
 */
#pragma function(memset, memcpy)

void *memset(void *dst, int value, size_t count)
{
    UCHAR *d = (UCHAR *)dst;
    while (count--) { *d++ = (UCHAR)value; }
    return dst;
}

void *memcpy(void *dst, const void *src, size_t count)
{
    UCHAR *d = (UCHAR *)dst;
    const UCHAR *s = (const UCHAR *)src;
    while (count--) { *d++ = *s++; }
    return dst;
}

/*
 * 驱动日志（写到文件）。
 *
 * 驱动跑在用户态（WUDFHost.exe），所以可以直接用 Win32 文件 API 写日志 ——
 * 不用 DbgPrint（那样什么都看不到），也不用 CRT。
 */
#define VHF_LOG_PATH L"C:\\ProgramData\\ScreenLink\\logs\\vhf-driver.log"

static void VhfLog(const char *msg)
{
    HANDLE h = CreateFileW(VHF_LOG_PATH, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                            NULL, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return;

    // 用户态的 SetFilePointer 签名是 (HANDLE, LONG, PLONG, DWORD)
    SetFilePointer(h, 0, NULL, FILE_END);

    char buf[1024];
    int n = 0;
    // 简单的手写数字/字符串输出（不引 CRT 的 sprintf）
    const char *p = msg;
    while (*p && n < (int)sizeof(buf) - 3) { buf[n++] = *p++; }
    buf[n++] = '\r'; buf[n++] = '\n';

    DWORD written = 0;
    WriteFile(h, buf, (DWORD)n, &written, NULL);
    CloseHandle(h);
}

/*
 * 自己实现清零/拷贝，**不用** RtlZeroMemory / RtlCopyMemory：
 * 它们在用户态是 memset/memcpy 的宏（见上面的说明）。
 * 报告只有 32 字节，手写足够。
 */
static void SL_Zero(void *dst, ULONG len)
{
    UCHAR *d = (UCHAR *)dst;
    for (ULONG i = 0; i < len; i++) { d[i] = 0; }
}

static void SL_Copy(void *dst, const void *src, ULONG len)
{
    UCHAR *d = (UCHAR *)dst;
    const UCHAR *s = (const UCHAR *)src;
    for (ULONG i = 0; i < len; i++) { d[i] = s[i]; }
}

/* ------------------------------------------------------------------ */
/* VHF 回调                                                            */
/* ------------------------------------------------------------------ */

/* 系统准备好接收下一条输入报告 —— 把排队的报告交上去 */
VOID
EvtVhfReadyForNextReadReport(_In_ PVOID VhfClientContext)
{
    DEVICE_CONTEXT *ctx = (DEVICE_CONTEXT *)VhfClientContext;
    HID_XFER_PACKET pkt;
    NTSTATUS status;

    if (!ctx || !ctx->VhfHandle) {
        return;
    }

    WdfWaitLockAcquire(ctx->Lock, FALSE);
    if (!ctx->HavePending) {
        WdfWaitLockRelease(ctx->Lock);
        return;
    }
    SL_Zero(&pkt, sizeof(pkt));
    pkt.reportBuffer = ctx->Pending;
    pkt.reportBufferLen = ctx->PendingLen;
    pkt.reportId = 0;
    ctx->HavePending = FALSE;
    WdfWaitLockRelease(ctx->Lock);

    status = VhfReadReportSubmit(ctx->VhfHandle, &pkt);
    if (!NT_SUCCESS(status)) {
        /* 键盘报告是一次性的，交不上去就丢掉（重放没意义） */
        DbgPrint("[ScreenLinkVhf] VhfReadReportSubmit failed 0x%08X\n", status);
        VhfLog("VhfReadReportSubmit failed");
    }
}

/* 系统往设备写报告（LED 之类）—— 收下就行 */
VOID
EvtVhfAsyncOperationWriteReport(
    _In_ PVOID VhfClientContext,
    _In_ VHFOPERATIONHANDLE VhfOperationHandle,
    _In_opt_ PVOID VhfOperationContext,
    _In_ PHID_XFER_PACKET HidTransferPacket)
{
    UNREFERENCED_PARAMETER(VhfClientContext);
    UNREFERENCED_PARAMETER(VhfOperationContext);
    UNREFERENCED_PARAMETER(HidTransferPacket);

    VhfAsyncOperationComplete(VhfOperationHandle, STATUS_SUCCESS);
}

/* ------------------------------------------------------------------ */
/* 设备事件                                                            */
/* ------------------------------------------------------------------ */

VOID
EvtDeviceFileCreate(WDFDEVICE Device, WDFREQUEST Request, WDFFILEOBJECT FileObject)
{
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_IO_TARGET_OPEN_PARAMS openParams;
    DEVICE_CONTEXT *ctx = &g_Ctx;
    NTSTATUS status;

    UNREFERENCED_PARAMETER(Device);

    if (ctx->VhfHandle) {
        WdfRequestComplete(Request, STATUS_SUCCESS);
        return;   /* 已经建好了 */
    }

    /* VHF 需要底层设备的文件句柄：从"用户刚打开的这个文件对象"建一个 I/O target */
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = FileObject;
    status = WdfIoTargetCreate(Device, &attributes, &ctx->VhfIoTarget);
    if (!NT_SUCCESS(status)) {
        DbgPrint("[ScreenLinkVhf] WdfIoTargetCreate failed 0x%08X\n", status);
        VhfLog("WdfIoTargetCreate FAILED");
        WdfRequestComplete(Request, status);
        return;
    }

    WDF_IO_TARGET_OPEN_PARAMS_INIT_OPEN_BY_FILE(&openParams, NULL);
    status = WdfIoTargetOpen(ctx->VhfIoTarget, &openParams);
    if (!NT_SUCCESS(status)) {
        DbgPrint("[ScreenLinkVhf] WdfIoTargetOpen failed 0x%08X\n", status);
        VhfLog("WdfIoTargetOpen FAILED");
        WdfObjectDelete(ctx->VhfIoTarget);
        ctx->VhfIoTarget = NULL;
        WdfRequestComplete(Request, status);
        return;
    }

    VHF_CONFIG_INIT(&ctx->VhfConfig,
                    WdfIoTargetWdmGetTargetFileHandle(ctx->VhfIoTarget),
                    (USHORT)sizeof(g_ReportDescriptor),
                    (PUCHAR)g_ReportDescriptor);

    ctx->VhfConfig.VhfClientContext = ctx;
    ctx->VhfConfig.EvtVhfReadyForNextReadReport = EvtVhfReadyForNextReadReport;
    ctx->VhfConfig.EvtVhfAsyncOperationWriteReport = EvtVhfAsyncOperationWriteReport;
    ctx->VhfConfig.VendorID = 0x534B;      /* "SK" */
    ctx->VhfConfig.ProductID = 0x4C4B;     /* "LK" */
    ctx->VhfConfig.VersionNumber = 0x0100;

    status = VhfCreate(&ctx->VhfConfig, &ctx->VhfHandle);
    if (!NT_SUCCESS(status)) {
        DbgPrint("[ScreenLinkVhf] VhfCreate failed 0x%08X\n", status);
        VhfLog("VhfCreate FAILED");
        ctx->VhfHandle = NULL;
        WdfRequestComplete(Request, status);
        return;
    }

    status = VhfStart(ctx->VhfHandle);
    if (!NT_SUCCESS(status)) {
        DbgPrint("[ScreenLinkVhf] VhfStart failed 0x%08X\n", status);
        VhfLog("VhfStart FAILED");
        VhfDelete(ctx->VhfHandle, TRUE);
        ctx->VhfHandle = NULL;
        WdfRequestComplete(Request, status);
        return;
    }

    DbgPrint("[ScreenLinkVhf] VHF keyboard ready\n");
    WdfRequestComplete(Request, STATUS_SUCCESS);
}

VOID
EvtIoDeviceControl(
    WDFQUEUE Queue,
    WDFREQUEST Request,
    size_t OutputBufferLength,
    size_t InputBufferLength,
    ULONG IoControlCode)
{
    DEVICE_CONTEXT *ctx = &g_Ctx;
    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    UCHAR *buffer = NULL;
    size_t len = 0;

    UNREFERENCED_PARAMETER(Queue);
    UNREFERENCED_PARAMETER(OutputBufferLength);
    UNREFERENCED_PARAMETER(InputBufferLength);

    if (IoControlCode != IOCTL_SCREENLINK_SEND_INPUT) {
        WdfRequestComplete(Request, status);
        return;
    }

    if (!ctx->VhfHandle) {
        WdfRequestComplete(Request, STATUS_INVALID_DEVICE_STATE);
        return;
    }

    status = WdfRequestRetrieveInputBuffer(Request, 1, (PVOID *)&buffer, &len);
    if (!NT_SUCCESS(status)) {
        WdfRequestComplete(Request, status);
        return;
    }
    if (len > SCREENLINK_MAX_REPORT) {
        WdfRequestComplete(Request, STATUS_INVALID_PARAMETER);
        return;
    }

    /* 先直接交上去（多数情况框架正等着要报告） */
    {
        HID_XFER_PACKET pkt;
        SL_Zero(&pkt, sizeof(pkt));
        pkt.reportBuffer = buffer;
        pkt.reportBufferLen = (ULONG)len;
        pkt.reportId = 0;
        status = VhfReadReportSubmit(ctx->VhfHandle, &pkt);
        if (!NT_SUCCESS(status)) {
            /* 交不上去就先排队，等 EvtVhfReadyForNextReadReport 再交 */
            WdfWaitLockAcquire(ctx->Lock, FALSE);
            SL_Copy(ctx->Pending, buffer, len);
            ctx->PendingLen = (ULONG)len;
            ctx->HavePending = TRUE;
            WdfWaitLockRelease(ctx->Lock);
            status = STATUS_SUCCESS;
        }
    }

    WdfRequestComplete(Request, status);
}

/* ------------------------------------------------------------------ */
/* 设备创建                                                            */
/* ------------------------------------------------------------------ */

NTSTATUS
EvtDeviceAdd(WDFDRIVER Driver, PWDFDEVICE_INIT DeviceInit)
{
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_FILEOBJECT_CONFIG fileObjectConfig;
    WDF_IO_QUEUE_CONFIG queueConfig;
    WDFDEVICE device = NULL;
    WDFQUEUE defaultQueue = NULL;
    DECLARE_CONST_UNICODE_STRING(ntDevicePath, SCREENLINK_VHF_NT_PATH);
    NTSTATUS status;

    UNREFERENCED_PARAMETER(Driver);

    VhfLog("EvtDeviceAdd enter");
    /* 本驱动是 VHF 服务的上层过滤器（INF 里 Needs = vhfservice.NT） */
    WdfFdoInitSetFilter(DeviceInit);

    /* 文件对象回调：App 打开设备时在这里把 VHF 设备建起来 */
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    WDF_FILEOBJECT_CONFIG_INIT(&fileObjectConfig, EvtDeviceFileCreate, NULL, WDF_NO_EVENT_CALLBACK);
    fileObjectConfig.AutoForwardCleanupClose = WdfFalse;
    WdfDeviceInitSetFileObjectConfig(DeviceInit, &fileObjectConfig, &attributes);

    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    status = WdfDeviceCreate(&DeviceInit, &attributes, &device);
    if (!NT_SUCCESS(status)) {
        DbgPrint("[ScreenLinkVhf] WdfDeviceCreate failed 0x%08X\n", status);
        return status;
    }
    g_Device = device;

    /* 默认队列：处理我们的 IOCTL */
    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&queueConfig, WdfIoQueueDispatchParallel);
    queueConfig.PowerManaged = WdfFalse;
    queueConfig.EvtIoDeviceControl = EvtIoDeviceControl;
    status = WdfIoQueueCreate(device, &queueConfig, WDF_NO_OBJECT_ATTRIBUTES, &defaultQueue);
    if (!NT_SUCCESS(status)) {
        DbgPrint("[ScreenLinkVhf] WdfIoQueueCreate failed 0x%08X\n", status);
        return status;
    }

    /* 符号链接：App 用 \\.\ScreenLinkVhf 打开 */
    status = WdfDeviceCreateSymbolicLink(device, &ntDevicePath);
    VhfLog("WdfDeviceCreateSymbolicLink status=...");
    if (!NT_SUCCESS(status)) {
        DbgPrint("[ScreenLinkVhf] WdfDeviceCreateSymbolicLink failed 0x%08X\n", status);
        VhfLog("WdfDeviceCreateSymbolicLink FAILED");
    } else {
        VhfLog("WdfDeviceCreateSymbolicLink OK");
    }

    VhfLog("EvtDeviceAdd done");
    return STATUS_SUCCESS;
}

/* ------------------------------------------------------------------ */
/* 入口                                                                */
/* ------------------------------------------------------------------ */

NTSTATUS
DriverEntry(PDRIVER_OBJECT DriverObject, PUNICODE_STRING RegistryPath)
{
    WDF_DRIVER_CONFIG config;
    WDF_OBJECT_ATTRIBUTES attributes;

    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);

    SL_Zero(&g_Ctx, sizeof(g_Ctx));
    if (!NT_SUCCESS(WdfWaitLockCreate(&attributes, &g_Ctx.Lock))) {
        return STATUS_UNSUCCESSFUL;
    }

    VhfLog("DriverEntry");
    WDF_DRIVER_CONFIG_INIT(&config, EvtDeviceAdd);

    return WdfDriverCreate(DriverObject, RegistryPath, &attributes, &config, WDF_NO_HANDLE);
}
