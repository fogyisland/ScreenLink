/*
 * ScreenLinkVirtualHid —— 虚拟 HID 键盘驱动（KMDF + VHF）
 *
 * 它解决什么
 * ----------
 * Windows 把**安全桌面**（Winlogon 的登录界面、UAC 弹窗）和普通桌面隔开了：
 * 安全桌面只接受**物理键盘**的输入，程序伪造的按键（SendInput）会被 SAS 过滤器
 * 直接拒掉（err=5 ACCESS_DENIED）。
 *
 * 这个驱动用 **VHF（Virtual HID Framework）** 在系统里注册一个
 * **真正的 HID 键盘设备**（标准启动键盘）。系统认不出它跟物理键盘的区别，
 * 于是安全桌面也收它的输入。
 *
 * 技术要点
 * --------
 * 1. 驱动是一个普通的 KMDF 驱动，设备由 INF 以 `root\ScreenLinkVirtualHid`
 *    枚举出来。INF 里必须把 `vhf` 加进这个设备的 LowerFilters ——
 *    vhf.sys 才是真正创建虚拟 HID 设备的那一层。
 *
 * 2. 报告描述符 = **单个 collection**：
 *       - 输入报告 8 字节：[修饰键][保留][键码1..6]  ← 标准启动键盘（没有 Report ID）
 *       - 输出报告 1 字节：键盘指示灯
 *       - feature 报告 8 字节：厂商自定义 ← **注入通道**
 *    之所以用 feature 报告当通道：自定义 IOCTL 需要设备接口
 *    （WdfDeviceCreateDeviceInterface），而定义它的头文件在 NuGet 版 WDK 里缺失；
 *    HID 的 feature 报告是**标准 HID 栈**的一部分，用户态只要
 *    SetupAPI + HidD_SetFeature，谁都能用。
 *
 * 3. 用户态 → 驱动：HidD_SetFeature(8 字节键盘状态)
 *    驱动 → 系统：VhfReadReportSubmit(8 字节键盘状态)
 *
 * 参考：微软文档 "Write a HID Source Driver by Using Virtual HID Framework (VHF)"
 *       https://learn.microsoft.com/windows-hardware/drivers/hid/virtual-hid-framework--vhf-
 */

#include <ntddk.h>
#include <wdf.h>
#include <vhf.h>

#include "ScreenLinkVirtualHid.h"

//
// ---------------------------------------------------------------------
// 报告描述符
// ---------------------------------------------------------------------
// 单个键盘 collection：
//
//   * 输入报告 8 字节（标准启动键盘，**没有 Report ID**）
//   * 输出报告 1 字节（指示灯）
//   * feature 报告 8 字节（厂商自定义，注入通道，**没有 Report ID**）
//
// ⚠️ 启动键盘**不能**有 Report ID —— 带 Report ID 的键盘
//    Windows 的 kbdhid 不认（那不是 boot keyboard）。
//
// ⚠️ 因为整份描述符里都没有 Report ID，feature 报告的 Report ID 就是 0。
//
static UCHAR g_ReportDescriptor[] = {
    0x05, 0x01,        // Usage Page (Generic Desktop)
    0x09, 0x06,        // Usage (Keyboard)
    0xA1, 0x01,        // Collection (Application)

    // ---- 输入报告：8 个修饰键 ----
    0x05, 0x07,        //   Usage Page (Key Codes)
    0x19, 0xE0, 0x00,  //   Usage Minimum (Keyboard LeftControl)
    0x29, 0xE7, 0x00,  //   Usage Maximum (Keyboard Right GUI)
    0x15, 0x00,        //   Logical Minimum (0)
    0x25, 0x01,        //   Logical Maximum (1)
    0x75, 0x01,        //   Report Size (1)
    0x95, 0x08,        //   Report Count (8)
    0x81, 0x02,        //   Input (Data, Variable, Absolute)

    // ---- 输入报告：1 字节保留 ----
    0x95, 0x01,        //   Report Count (1)
    0x75, 0x08,        //   Report Size (8)
    0x81, 0x01,        //   Input (Constant)

    // ---- 输出报告：5 个指示灯 ----
    0x95, 0x05,        //   Report Count (5)
    0x75, 0x01,        //   Report Size (1)
    0x05, 0x08,        //   Usage Page (LEDs)
    0x19, 0x01,        //   Usage Minimum (Num Lock)
    0x29, 0x05,        //   Usage Maximum (Kana)
    0x91, 0x02,        //   Output (Data, Variable, Absolute)

    0x95, 0x01,        //   Report Count (1)
    0x75, 0x03,        //   Report Size (3)
    0x91, 0x01,        //   Output (Constant)

    // ---- 输入报告：6 个同时按下的键 ----
    0x95, 0x06,        //   Report Count (6)
    0x75, 0x08,        //   Report Size (8)
    0x15, 0x00,        //   Logical Minimum (0)
    0x25, 0x65,        //   Logical Maximum (101)
    0x05, 0x07,        //   Usage Page (Key Codes)
    0x19, 0x00,        //   Usage Minimum (0)
    0x29, 0x65,        //   Usage Maximum (101)
    0x81, 0x00,        //   Input (Data, Array)

    // ---- 注入通道：厂商自定义 feature 报告（8 字节）----
    0x06, 0x00, 0xFF,  //   Usage Page (Vendor Defined 0xFF00)
    0x09, 0x01,        //   Usage (0x01)
    0x15, 0x00,        //   Logical Minimum (0)
    0x26, 0xFF, 0x00,  //   Logical Maximum (255)
    0x75, 0x08,        //   Report Size (8)
    0x95, 0x08,        //   Report Count (8)
    0xB1, 0x02,        //   Feature (Data, Variable, Absolute)

    0xC0               // End Collection
};

//
// ---------------------------------------------------------------------
// 设备上下文
// ---------------------------------------------------------------------
//
typedef struct _DEVICE_CONTEXT
{
    WDFDEVICE        Device;         // 我们的 KMDF 设备
    VHFHANDLE        VhfHandle;      // VHF 句柄
    HID_XFER_PACKET  InputReport;    // 提交给 VHF 的输入报告包

    UCHAR            KeyReport[SL_KEY_REPORT_SIZE];  // 当前键盘状态（保护对象）
    UCHAR            SubmitBuffer[SL_KEY_REPORT_SIZE]; // 只给 VHF 用的提交缓冲
    UCHAR            LedState;       // 最近一次收到的指示灯状态

    //
    // SubmitBuffer 同一时刻只允许一个线程在用。
    // SubmitBusy = 有提交正在进行；Dirty = 提交期间又来了新状态。
    // 提交完成的线程发现 Dirty 就再提交一遍，把中间状态合并掉。
    //
    BOOLEAN          SubmitBusy;
    BOOLEAN          Dirty;

    KSPIN_LOCK       Lock;           // 保护上面所有字段

} DEVICE_CONTEXT, *PDEVICE_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(DEVICE_CONTEXT, GetDeviceContext);

//
// 函数原型
//
DRIVER_INITIALIZE                   DriverEntry;
EVT_WDF_DRIVER_DEVICE_ADD           EvtDeviceAdd;
EVT_WDF_OBJECT_CONTEXT_CLEANUP      EvtDeviceCleanup;
EVT_VHF_ASYNC_OPERATION             EvtVhfSetFeature;
EVT_VHF_ASYNC_OPERATION             EvtVhfGetFeature;
EVT_VHF_ASYNC_OPERATION             EvtVhfWriteReport;
EVT_VHF_CLEANUP                     EvtVhfCleanup;

//
// ---------------------------------------------------------------------
// 提交当前的键盘状态给系统
// ---------------------------------------------------------------------
// 缓冲策略（见 VhfReadReportSubmit 文档）：
//   没有实现 EvtVhfReadyForNextReadReport，所以 VHF 用**默认缓冲策略** ——
//   VhfReadReportSubmit 返回后我们就可以复用这块内存。
//
// 但"可以复用"不等于"可以并发写"：
//   HidD_SetFeature 可能从多个句柄 / 多个线程同时进来，
//   而 SubmitBuffer 只有一块。所以用 SubmitBusy 串行化，
//   Dirty 用来合并提交期间到达的新状态。
//
// ⚠️ VhfReadReportSubmit 允许 IRQL <= DISPATCH_LEVEL，但不要持自旋锁调用它
//    （VHF 内部可能回头拿锁）。所以整个提交在锁外做，锁只保护字段读写。
//
BOOLEAN
SubmitKeyReport(
    _In_ PDEVICE_CONTEXT deviceContext
    )
{
    BOOLEAN  submitted = FALSE;

    for (;;) {
        KIRQL    irql;
        BOOLEAN  busy;

        irql = KeAcquireSpinLockRaiseToDpc(&deviceContext->Lock);

        if (deviceContext->VhfHandle == NULL) {
            // 设备正在删除，别再往 VHF 里塞东西。
            KeReleaseSpinLock(&deviceContext->Lock, irql);
            return FALSE;
        }

        busy = deviceContext->SubmitBusy;
        if (!busy) {
            // 拿走锁，把最新状态拷进提交缓冲。
            deviceContext->SubmitBusy = TRUE;
            deviceContext->Dirty     = FALSE;
            RtlCopyMemory(deviceContext->SubmitBuffer,
                          deviceContext->KeyReport,
                          SL_KEY_REPORT_SIZE);
        }

        KeReleaseSpinLock(&deviceContext->Lock, irql);

        if (busy) {
            // 别人正在提交，他的收尾循环会看到 Dirty 并重提。
            return submitted;
        }

        deviceContext->InputReport.reportBuffer    = deviceContext->SubmitBuffer;
        deviceContext->InputReport.reportBufferLen = SL_KEY_REPORT_SIZE;
        deviceContext->InputReport.reportId        = SL_CONTROL_REPORT_ID;

        VhfReadReportSubmit(deviceContext->VhfHandle, &deviceContext->InputReport);
        submitted = TRUE;

        irql = KeAcquireSpinLockRaiseToDpc(&deviceContext->Lock);
        {
            BOOLEAN again = deviceContext->Dirty;
            deviceContext->SubmitBusy = FALSE;
            KeReleaseSpinLock(&deviceContext->Lock, irql);
            if (!again) break;      // 没有新状态，收工
        }
        // 有新状态 —— 回到循环开头再提一次。
    }

    return submitted;
}

//
// ---------------------------------------------------------------------
// 注入通道：用户态用 HidD_SetFeature 把 8 字节键盘状态送进来
// ---------------------------------------------------------------------
VOID
EvtVhfSetFeature(
    _In_    PVOID               VhfClientContext,
    _In_    VHFOPERATIONHANDLE  VhfOperationHandle,
    _In_opt_ PVOID              VhfOperationContext,
    _In_    PHID_XFER_PACKET    HidTransferPacket
    )
{
    PDEVICE_CONTEXT  deviceContext = (PDEVICE_CONTEXT)VhfClientContext;
    KIRQL            irql;

    UNREFERENCED_PARAMETER(VhfOperationContext);

    if (deviceContext == NULL) {
        VhfAsyncOperationComplete(VhfOperationHandle, STATUS_INVALID_PARAMETER);
        return;
    }

    if (HidTransferPacket != NULL &&
        HidTransferPacket->reportBuffer != NULL &&
        HidTransferPacket->reportBufferLen >= SL_KEY_REPORT_SIZE) {

        irql = KeAcquireSpinLockRaiseToDpc(&deviceContext->Lock);
        RtlCopyMemory(deviceContext->KeyReport,
                      HidTransferPacket->reportBuffer,
                      SL_KEY_REPORT_SIZE);
        // 有新状态了 —— 如果此刻有提交正在进行，让它收尾时重提一次。
        deviceContext->Dirty = TRUE;
        KeReleaseSpinLock(&deviceContext->Lock, irql);

        // 立刻把新状态交给 HID 栈
        SubmitKeyReport(deviceContext);
    }

    VhfAsyncOperationComplete(VhfOperationHandle, STATUS_SUCCESS);
}

//
// ---------------------------------------------------------------------
// 输出报告：系统发下来的键盘指示灯（NumLock / CapsLock ...）
// ---------------------------------------------------------------------
// 描述符里声明了 1 字节的 LED output report，不注册这个回调的话
// Windows 每次设指示灯都会失败。
//
VOID
EvtVhfWriteReport(
    _In_    PVOID               VhfClientContext,
    _In_    VHFOPERATIONHANDLE  VhfOperationHandle,
    _In_opt_ PVOID              VhfOperationContext,
    _In_    PHID_XFER_PACKET    HidTransferPacket
    )
{
    PDEVICE_CONTEXT  deviceContext = (PDEVICE_CONTEXT)VhfClientContext;
    KIRQL            irql;

    UNREFERENCED_PARAMETER(VhfOperationContext);

    if (deviceContext == NULL) {
        VhfAsyncOperationComplete(VhfOperationHandle, STATUS_INVALID_PARAMETER);
        return;
    }

    if (HidTransferPacket != NULL &&
        HidTransferPacket->reportBuffer != NULL &&
        HidTransferPacket->reportBufferLen >= 1) {

        irql = KeAcquireSpinLockRaiseToDpc(&deviceContext->Lock);
        deviceContext->LedState = HidTransferPacket->reportBuffer[0];
        KeReleaseSpinLock(&deviceContext->Lock, irql);
    }

    VhfAsyncOperationComplete(VhfOperationHandle, STATUS_SUCCESS);
}

//
// ---------------------------------------------------------------------
// 诊断用：把当前键盘状态读回去
// ---------------------------------------------------------------------
VOID
EvtVhfGetFeature(
    _In_    PVOID               VhfClientContext,
    _In_    VHFOPERATIONHANDLE  VhfOperationHandle,
    _In_opt_ PVOID              VhfOperationContext,
    _In_    PHID_XFER_PACKET    HidTransferPacket
    )
{
    PDEVICE_CONTEXT  deviceContext = (PDEVICE_CONTEXT)VhfClientContext;
    KIRQL            irql;

    UNREFERENCED_PARAMETER(VhfOperationContext);

    if (deviceContext == NULL) {
        VhfAsyncOperationComplete(VhfOperationHandle, STATUS_INVALID_PARAMETER);
        return;
    }

    if (HidTransferPacket != NULL &&
        HidTransferPacket->reportBuffer != NULL &&
        HidTransferPacket->reportBufferLen >= SL_KEY_REPORT_SIZE) {

        irql = KeAcquireSpinLockRaiseToDpc(&deviceContext->Lock);
        RtlCopyMemory(HidTransferPacket->reportBuffer,
                      deviceContext->KeyReport,
                      SL_KEY_REPORT_SIZE);
        KeReleaseSpinLock(&deviceContext->Lock, irql);
    }

    VhfAsyncOperationComplete(VhfOperationHandle, STATUS_SUCCESS);
}

//
// ---------------------------------------------------------------------
// VHF 清理回调（异步删除时才会用到）
// ---------------------------------------------------------------------
VOID
EvtVhfCleanup(
    _In_ PVOID  VhfClientContext
    )
{
    UNREFERENCED_PARAMETER(VhfClientContext);
    KdPrint(("ScreenLinkVirtualHid: VHF 设备已清理\n"));
}

//
// ---------------------------------------------------------------------
// 设备对象销毁时删掉虚拟 HID 设备
// ---------------------------------------------------------------------
VOID
EvtDeviceCleanup(
    _In_ WDFOBJECT  DeviceObject
    )
{
    PDEVICE_CONTEXT  deviceContext = GetDeviceContext(DeviceObject);
    VHFHANDLE        vhf;
    KIRQL            irql;

    if (deviceContext == NULL) {
        return;
    }

    //
    // 先原子地"摘掉"句柄，让还在跑的 SubmitKeyReport 立刻看到 NULL 并放弃。
    // 如果不先置空，VhfDelete 已经把 VHF 对象拆了，另一个 CPU 上的
    // VhfReadReportSubmit 就会踩野指针 —— 这是典型的卸载期蓝屏。
    //
    irql = KeAcquireSpinLockRaiseToDpc(&deviceContext->Lock);
    vhf = deviceContext->VhfHandle;
    deviceContext->VhfHandle = NULL;
    KeReleaseSpinLock(&deviceContext->Lock, irql);

    if (vhf != NULL) {
        // Wait = TRUE：PASSIVE_LEVEL，等 VHF 把在途操作收干净再返回。
        VhfDelete(vhf, TRUE);
    }
}

//
// ---------------------------------------------------------------------
// 创建设备
// ---------------------------------------------------------------------
NTSTATUS
EvtDeviceAdd(
    _In_    WDFDRIVER       Driver,
    _Inout_ PWDFDEVICE_INIT DeviceInit
    )
{
    WDF_OBJECT_ATTRIBUTES   deviceAttributes;
    WDFDEVICE               device;
    PDEVICE_CONTEXT         deviceContext;
    VHF_CONFIG              vhfConfig;
    NTSTATUS                status;

    UNREFERENCED_PARAMETER(Driver);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&deviceAttributes, DEVICE_CONTEXT);
    deviceAttributes.EvtCleanupCallback = EvtDeviceCleanup;

    status = WdfDeviceCreate(&DeviceInit, &deviceAttributes, &device);
    if (!NT_SUCCESS(status)) {
        KdPrint(("ScreenLinkVirtualHid: WdfDeviceCreate 失败 0x%x\n", status));
        return status;
    }

    deviceContext = GetDeviceContext(device);
    deviceContext->Device = device;
    deviceContext->VhfHandle = NULL;
    RtlZeroMemory(deviceContext->KeyReport, sizeof(deviceContext->KeyReport));
    RtlZeroMemory(deviceContext->SubmitBuffer, sizeof(deviceContext->SubmitBuffer));
    deviceContext->LedState = 0;
    deviceContext->SubmitBusy = FALSE;
    deviceContext->Dirty = FALSE;
    KeInitializeSpinLock(&deviceContext->Lock);

    //
    // 准备输入报告包（Report ID = 0，因为描述符里没有 Report ID）
    //
    // reportBuffer 指向 SubmitBuffer，**不是** KeyReport：
    // KeyReport 是"当前状态"的权威副本，只由锁保护；
    // SubmitBuffer 是给 VHF 的在途缓冲，由 SubmitBusy 串行化。
    // 两者分开，锁外调用 VhfReadReportSubmit 才不会读到半更新的状态。
    //
    deviceContext->InputReport.reportBuffer     = deviceContext->SubmitBuffer;
    deviceContext->InputReport.reportBufferLen  = SL_KEY_REPORT_SIZE;
    deviceContext->InputReport.reportId         = SL_CONTROL_REPORT_ID;

    //
    // 创建虚拟 HID 设备
    //
    VHF_CONFIG_INIT(&vhfConfig,
                    WdfDeviceWdmGetDeviceObject(device),
                    (USHORT)sizeof(g_ReportDescriptor),
                    g_ReportDescriptor);

    vhfConfig.VendorID                      = SL_HID_VENDOR_ID;
    vhfConfig.ProductID                     = SL_HID_PRODUCT_ID;
    vhfConfig.VersionNumber                 = SL_HID_VERSION;
    vhfConfig.VhfClientContext              = deviceContext;
    vhfConfig.EvtVhfAsyncOperationSetFeature = EvtVhfSetFeature;
    vhfConfig.EvtVhfAsyncOperationGetFeature = EvtVhfGetFeature;
    vhfConfig.EvtVhfAsyncOperationWriteReport = EvtVhfWriteReport;
    vhfConfig.EvtVhfCleanup                 = EvtVhfCleanup;

    status = VhfCreate(&vhfConfig, &deviceContext->VhfHandle);
    if (!NT_SUCCESS(status)) {
        KdPrint(("ScreenLinkVirtualHid: VhfCreate 失败 0x%x\n", status));
        deviceContext->VhfHandle = NULL;
        return status;
    }

    status = VhfStart(deviceContext->VhfHandle);
    if (!NT_SUCCESS(status)) {
        KdPrint(("ScreenLinkVirtualHid: VhfStart 失败 0x%x\n", status));
        VhfDelete(deviceContext->VhfHandle, TRUE);
        deviceContext->VhfHandle = NULL;
        return status;
    }

    KdPrint(("ScreenLinkVirtualHid: 虚拟 HID 键盘已就绪（VID %04X PID %04X）\n",
             SL_HID_VENDOR_ID, SL_HID_PRODUCT_ID));
    return STATUS_SUCCESS;
}

//
// ---------------------------------------------------------------------
// 驱动入口
// ---------------------------------------------------------------------
NTSTATUS
DriverEntry(
    _In_ PDRIVER_OBJECT  DriverObject,
    _In_ PUNICODE_STRING RegistryPath
    )
{
    WDF_DRIVER_CONFIG  config;
    NTSTATUS           status;

    ExInitializeDriverRuntime(DrvRtPoolNxOptIn);

    WDF_DRIVER_CONFIG_INIT(&config, EvtDeviceAdd);

    status = WdfDriverCreate(DriverObject,
                              RegistryPath,
                              WDF_NO_OBJECT_ATTRIBUTES,
                              &config,
                              WDF_NO_HANDLE);

    if (!NT_SUCCESS(status)) {
        KdPrint(("ScreenLinkVirtualHid: WdfDriverCreate 失败 0x%x\n", status));
    }

    return status;
}
