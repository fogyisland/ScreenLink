/*
 * ScreenLinkHidUmdf —— 虚拟 HID 键盘（UMDF 2.0 HID miniport）
 *
 * 为什么最后选了这条路（三次试错后的结论）
 * ----------------------------------------
 * 目标：让平板能把按键送进 **安全桌面**（Winlogon 登录界面、UAC 弹窗）。
 * Windows 只让"物理键盘"进安全桌面，程序伪造的按键（SendInput）会被 SAS
 * 过滤器拒掉。所以必须让系统里出现一个**真正的 HID 键盘设备**。
 *
 * 试过两条路，都不通：
 *
 *   ① KMDF + VHF（windows/ScreenLink.VirtualHid）
 *      代码本身没问题，但本机开了 HVCI（内存完整性）：test-signed 的**内核**
 *      镜像在 MmLoadSystemImage → MiVerifyImageHeader 就被拒（0xC000026C），
 *      压根走不到 DriverEntry。要装就得关内存完整性，不能当产品方案。
 *
 *   ② UMDF 2.0 + VHF（本目录之前的实现）
 *      用户态驱动不受 HVCI 管，能装能跑，但 VHF 的 UMDF 用法有个死结：
 *      VHF_CONFIG.FileHandle 要的是 **vhf.sys 设备对象上的文件句柄**，
 *      而 UMDF 驱动只能用 WdfIoTargetWdmGetTargetFileHandle 拿"自己下层"的
 *      句柄 —— 在"WUDFRd 当上层过滤器、vhf.sys 当函数驱动"这个栈里，
 *      那个句柄会**绕回我们自己的队列**。VhfUm.dll 拿它发 IOCTL，
 *      请求落在我们的 EvtIoDeviceControl 里，转手给下层时 vhf.sys 认出
 *      这不是它的句柄 → STATUS_FILE_CLOSED。
 *
 *      实测证据（C:\ProgramData\ScreenLink\logs\vhf-driver.log）：
 *        VhfCreate 开始调用
 *        VhfCreate FAILED 0xC000001D     ← 0xB0324 还没到我们的队列
 *        IOCTL 0x000B0324
 *        passthru IOCTL 0x000B0324
 *        passthru DONE 0xC0000128        ← vhf.sys 说 STATUS_FILE_CLOSED
 *
 *   ③ **UMDF 2.0 HID miniport（本文件）** ← 微软为"用户态虚拟 HID"设计的路
 *
 * 为什么 ③ 是对的
 * ---------------
 * Windows 自带一个 UMDF HID 转接驱动 `MsHidUmdf.sys`（本机
 * C:\Windows\System32\drivers\mshidumdf.sys，10.0.26100）。它把 hidclass.sys
 * 下发的 "HID minidriver IOCTL" 转换成**用户态能处理的形态**再往下交给我们的
 * UMDF 驱动：
 *
 *   * 带内嵌指针的（HID_XFER_PACKET）→ IOCTL_UMDF_HID_xxx
 *     （reportBuffer 变成一个缓冲区，reportId 变成另一个缓冲区）
 *   * 不带的（GET_DEVICE_DESCRIPTOR / GET_REPORT_DESCRIPTOR /
 *     GET_DEVICE_ATTRIBUTES / READ_REPORT）→ **原样透传**
 *
 * 于是我们的 DLL 就是 hidclass 的 miniport：不碰 VHF、不需要句柄转接、
 * 不需要内核签名的 vhf.sys。设备栈是
 *
 *     Root\ScreenLinkHid
 *       └─ MsHidUmdf.sys   （函数驱动：转接 HID minidriver IOCTL）
 *            └─ WUDFRd    （**下层**过滤器：宿主 WUDFHost.exe，跑我们的 DLL）
 *
 * 这条路是微软官方示例 `hid\vhidmini2\driver\umdf2` 的做法（同一份
 * vhidmini.c 用 _KERNEL_MODE 宏切内核态/用户态两套 IOCTL）。
 *
 * 数据流
 * ------
 *   系统（hidclass）→ IOCTL_HID_READ_REPORT
 *     → 我们的 EvtIoDeviceControl：没有待发报告时把请求**挂进手动队列**
 *   平板按键 → 代理调 HidD_SetFeature(8 字节)
 *     → MsHidUmdf 转成 IOCTL_UMDF_HID_SET_FEATURE
 *     → 我们的 EvtIoDeviceControl：拿出手动队列里的读请求，填 8 字节报告并完成它
 *     → hidclass 把它当"键盘输入"交给系统 → 安全桌面也收
 *
 * 报告描述符与老内核驱动 ScreenLinkVirtualHid.c **逐字节一致**：
 *   输入报告 8 字节：8 个修饰键 + 1 字节保留 + 6 个同时按下的键（启动键盘）
 *   输出报告 1 字节：5 个 LED
 *   feature 报告 8 字节：厂商自定义（0xFF00 / usage 0x01）← **注入通道**
 * 所以用户态 VirtualHidInjector.cs 完全不用改。
 */

/*
 * ⚠️ UMDF2 的包含顺序有讲究：
 *    先 <windows.h>（把 winnt.h / minwindef.h 拉进来，否则 wdf.h 里的
 *    winioctl.h 会因为 DWORD 未定义而炸），再 <wdf.h>（UMDF 2.x 用户态版）。
 *
 *    不能包含 <ntddk.h>：内核头里的 wdm.h 会和用户态 winioctl.h 打架
 *    （DEVICE_TYPE / CTL_CODE 宏重复定义）。
 *
 *    <hidport.h> 只存在于 WDK 的 km 目录，但它是纯声明（结构体 + IOCTL 码），
 *    用户态能编译（实测通过）。它依赖 <hidclass.h>（在 shared 目录）。
 */
#include <windows.h>
#include <wdf.h>
#include <initguid.h>
#include <hidport.h>

/* hidclass.h 在 !NT_INCLUDED 时不会定义这个，自己补（和 vhidmini2 一样） */
typedef UCHAR HID_REPORT_DESCRIPTOR, *PHID_REPORT_DESCRIPTOR;

/* ------------------------------------------------------------------ */
/* 身份与常量                                                          */
/* ------------------------------------------------------------------ */

/*
 * HID 身份：必须和用户态 VirtualHidInjector.cs 里的
 *   VendorId = 0x534C / ProductId = 0x0001 一致
 * （枚举条件是 HID\VID_534C&PID_0001）。
 */
#define SCREENLINK_HID_VENDOR_ID   0x534C   /* 'SL' */
#define SCREENLINK_HID_PRODUCT_ID  0x0001
#define SCREENLINK_HID_VERSION     0x0100

/* 8 字节启动键盘报告：修饰键 + 保留 + 6 个键码 */
#define SCREENLINK_KEY_REPORT_SIZE 8

/* 注入通道的 feature 报告也是 8 字节（vhidmini 的 FEATURE_REPORT_SIZE 同义） */
#define SCREENLINK_FEATURE_REPORT_SIZE SCREENLINK_KEY_REPORT_SIZE

/* ------------------------------------------------------------------ */
/* 报告描述符与 HID 描述符                                             */
/* ------------------------------------------------------------------ */

/*
 * 单个键盘 collection：
 *   * 输入报告 8 字节（标准启动键盘，**没有 Report ID**）
 *   * 输出报告 1 字节（指示灯）
 *   * feature 报告 8 字节（厂商自定义 ← **注入通道**）
 *
 * ⚠️ 启动键盘**不能**有 Report ID —— 带 Report ID 的键盘
 *    Windows 的 kbdhid 不认（那不是 boot keyboard）。
 *
 * ⚠️ 整份描述符里都没有 Report ID，所以 feature 报告的 Report ID 就是 0。
 *
 * feature 报告这一段必须和 windows/ScreenLink.VirtualHid/ScreenLinkVirtualHid.c
 * 的**逐字节一致** —— 用户态 VirtualHidInjector.cs 用 HidD_SetFeature 送 8 字节，
 * 靠 HID 栈把它当"第 0 号 feature 报告"派发过来。
 */
static HID_REPORT_DESCRIPTOR g_ReportDescriptor[] = {
    0x05, 0x01,        /* Usage Page (Generic Desktop)               */
    0x09, 0x06,        /* Usage (Keyboard)                           */
    0xA1, 0x01,        /* Collection (Application)                   */

    /* ---- 输入报告：8 个修饰键 ---- */
    0x05, 0x07,        /*   Usage Page (Key Codes)                   */
    0x19, 0xE0,        /*   Usage Minimum (Keyboard LeftControl=224) */
    0x29, 0xE7,        /*   Usage Maximum (Keyboard Right GUI=231)   */
    0x15, 0x00,        /*   Logical Minimum (0)                      */
    0x25, 0x01,        /*   Logical Maximum (1)                      */
    0x75, 0x01,        /*   Report Size (1)                          */
    0x95, 0x08,        /*   Report Count (8)                         */
    0x81, 0x02,        /*   Input (Data, Variable, Absolute)         */

    /* ---- 输入报告：1 字节保留 ---- */
    0x95, 0x01,        /*   Report Count (1)                         */
    0x75, 0x08,        /*   Report Size (8)                          */
    0x81, 0x01,        /*   Input (Constant)                         */

    /* ---- 输出报告：5 个指示灯 ---- */
    0x95, 0x05,        /*   Report Count (5)                         */
    0x75, 0x01,        /*   Report Size (1)                          */
    0x05, 0x08,        /*   Usage Page (LEDs)                        */
    0x19, 0x01,        /*   Usage Minimum (Num Lock)                 */
    0x29, 0x05,        /*   Usage Maximum (Kana)                     */
    0x91, 0x02,        /*   Output (Data, Variable, Absolute)        */
    0x95, 0x01,        /*   Report Count (1)                         */
    0x75, 0x03,        /*   Report Size (3)                          */
    0x91, 0x01,        /*   Output (Constant)                        */

    /* ---- 输入报告：6 个同时按下的键 ---- */
    0x95, 0x06,        /*   Report Count (6)                         */
    0x75, 0x08,        /*   Report Size (8)                          */
    0x15, 0x00,        /*   Logical Minimum (0)                      */
    0x25, 0x65,        /*   Logical Maximum (101)                    */
    0x05, 0x07,        /*   Usage Page (Key Codes)                   */
    0x19, 0x00,        /*   Usage Minimum (0)                        */
    0x29, 0x65,        /*   Usage Maximum (101)                      */
    0x81, 0x00,        /*   Input (Data, Array)                      */

    /* ---- 注入通道：厂商自定义 feature 报告（8 字节）---- */
    0x06, 0x00, 0xFF,  /*   Usage Page (Vendor Defined 0xFF00)       */
    0x09, 0x01,        /*   Usage (0x01)                             */
    0x15, 0x00,        /*   Logical Minimum (0)                      */
    0x26, 0xFF, 0x00,  /*   Logical Maximum (255)                    */
    0x75, 0x08,        /*   Report Size (8)                          */
    0x95, 0x08,        /*   Report Count (8)                         */
    0xB1, 0x02,        /*   Feature (Data, Variable, Absolute)       */

    0xC0               /* End Collection                             */
};

/*
 * HID 描述符：hidclass 用 IOCTL_HID_GET_DEVICE_DESCRIPTOR 来要它。
 * ⚠️ DescriptorList[0].wReportLength 必须是报告描述符的**真实字节数**，
 *    写小了系统读不全 → 键盘会被识别成"未知 HID 设备"。
 */
static HID_DESCRIPTOR g_HidDescriptor = {
    0x09,                                   /* bLength                    */
    0x21,                                   /* bDescriptorType = HID      */
    0x0100,                                 /* bcdHID                     */
    0x00,                                   /* bCountryCode               */
    0x01,                                   /* bNumDescriptors            */
    {
        0x22,                               /* bDescriptorType = Report   */
        sizeof(g_ReportDescriptor)          /* wReportLength              */
    }
};

/* ------------------------------------------------------------------ */
/* 设备上下文                                                          */
/* ------------------------------------------------------------------ */

typedef struct _DEVICE_CONTEXT {
    WDFDEVICE              Device;
    WDFQUEUE               DefaultQueue;   /* hidclass 的 IOCTL 都到这儿 */
    WDFQUEUE               ReadQueue;      /* 挂起中的 IOCTL_HID_READ_REPORT */

    HID_DEVICE_ATTRIBUTES  HidAttributes;
    UCHAR                  LedState;       /* 最近一次收到的指示灯状态 */

    /*
     * 待发报告。只有"有报告 + 有挂起的读请求"时才配对成功；
     * 单独一半到达就先记着 / 先挂着，另一半来了立刻齐活。
     *
     * ⚠️ 报告是**状态**（最新值有效），不是事件队列 ——
     *    后来的覆盖前面的正是想要的行为。
     */
    WDFWAITLOCK            Lock;
    BOOLEAN                HaveReport;
    UCHAR                  Report[SCREENLINK_KEY_REPORT_SIZE];
} DEVICE_CONTEXT, *PDEVICE_CONTEXT;

/* 本驱动只有一个设备实例 */
static PDEVICE_CONTEXT g_Ctx    = NULL;
static WDFDEVICE       g_Device = NULL;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(DEVICE_CONTEXT, GetDeviceContext);

/* ------------------------------------------------------------------ */
/* 基础工具（不引 CRT）                                                */
/* ------------------------------------------------------------------ */

/*
 * 自己实现 memset / memcpy。
 *
 * 为什么不用 CRT 的：
 *   WDF 的内联宏（WDF_OBJECT_ATTRIBUTES_INIT、WDF_IO_QUEUE_CONFIG_INIT …）
 *   内部都用 RtlZeroMemory → memset。这台机器的 WDK 里**没有**
 *   api-ms-win-crt-runtime-l1-1-0.lib（memset 的转发导入库），链接会报
 *   "无法解析的外部符号 memset"。而把整个 CRT 拖进一个驱动 DLL 并不合适。
 *
 * ⚠️ #pragma function 是为了防止编译器把这个循环"优化"成对 memset 的调用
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
/* 日志                                                                */
/* ------------------------------------------------------------------ */

/*
 * 驱动跑在用户态（WUDFHost.exe），所以可以直接用 Win32 文件 API 写日志 ——
 * 不用 DbgPrint（那样什么都看不到），也不用 CRT。
 *
 * ⚠️ 必须用 FILE_APPEND_DATA 打开，**不能** GENERIC_WRITE + SetFilePointer(FILE_END)。
 *
 *    DefaultQueue 是 WdfIoQueueDispatchParallel，多个 hidclass 请求可能同时
 *    进 EvtIoDeviceControl（READ_REPORT 和 SET_FEATURE 天天撞）。
 *    "定位到末尾 + 写" 这两步之间有窗口 → 两条日志会写进同一个偏移，
 *    互相覆盖成半行（实测见过只剩一个 "hidclass" 的残行），
 *    排查时会被当成"日志丢了"。
 *    FILE_APPEND_DATA 由内核保证"写入即追加"，天然原子。
 */
#define SL_LOG_PATH L"C:\\ProgramData\\ScreenLink\\logs\\hid-driver.log"

static void SLLogMsg(const char *msg, ULONG value, BOOLEAN hasValue)
{
    HANDLE h = CreateFileW(SL_LOG_PATH, FILE_APPEND_DATA,
                            FILE_SHARE_READ | FILE_SHARE_WRITE,
                            NULL, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return;

    char buf[1024];
    int n = 0;
    const char *p = msg;
    while (*p && n < (int)sizeof(buf) - 16) { buf[n++] = *p++; }

    if (hasValue) {
        static const char hex[] = "0123456789ABCDEF";
        buf[n++] = ' ';
        buf[n++] = '0';
        buf[n++] = 'x';
        int shiftTop = 28;
        for (int i = 0; i < 8; i++) {
            buf[n++] = hex[(value >> shiftTop) & 0xF];
            shiftTop -= 4;
        }
    }

    buf[n++] = '\r'; buf[n++] = '\n';

    DWORD written = 0;
    WriteFile(h, buf, (DWORD)n, &written, NULL);
    CloseHandle(h);
}

static void SLLog(const char *msg)
{
    SLLogMsg(msg, 0, FALSE);
}

static void SLLogStatus(const char *msg, NTSTATUS status)
{
    SLLogMsg(msg, (ULONG)status, TRUE);
}

/* ------------------------------------------------------------------ */
/* 报告投递                                                            */
/* ------------------------------------------------------------------ */

/*
 * 试着把「待发报告 + 挂起的读请求」配对。
 *
 * 两个方向都会调到这里：
 *   * 报告到达（IOCTL_UMDF_HID_SET_FEATURE）
 *   * 读请求到达（IOCTL_HID_READ_REPORT）
 * 谁后到谁触发配对。
 *
 * ⚠️ 读请求只能从 ReadQueue 取（WdfIoQueueRetrieveNextRequest）——
 *    它是手动队列，框架不会自动完成里面的请求。
 */
static void TryDeliverReport(VOID)
{
    PDEVICE_CONTEXT ctx = g_Ctx;
    WDFREQUEST      request = NULL;
    NTSTATUS        status;
    UCHAR           report[SCREENLINK_KEY_REPORT_SIZE];
    BOOLEAN         have;

    if (ctx == NULL) {
        return;
    }

    for (;;) {
        WdfWaitLockAcquire(ctx->Lock, NULL);
        have = ctx->HaveReport;
        if (have) {
            SL_Copy(report, ctx->Report, SCREENLINK_KEY_REPORT_SIZE);
            ctx->HaveReport = FALSE;
        }
        WdfWaitLockRelease(ctx->Lock);

        if (!have) {
            return;   /* 没有待发报告 */
        }

        status = WdfIoQueueRetrieveNextRequest(ctx->ReadQueue, &request);
        if (!NT_SUCCESS(status)) {
            /*
             * 没有挂起的读请求：把报告放回去，等读请求来了再配。
             * （键状态只关心最新值，覆盖是对的。）
             */
            WdfWaitLockAcquire(ctx->Lock, NULL);
            SL_Copy(ctx->Report, report, SCREENLINK_KEY_REPORT_SIZE);
            ctx->HaveReport = TRUE;
            WdfWaitLockRelease(ctx->Lock);
            return;
        }

        /* 有读请求了 —— 把报告写进它的输出缓冲区 */
        {
            WDFMEMORY  outputMemory = NULL;
            PVOID      buffer = NULL;
            size_t     length = 0;

            /*
             * ⚠️ 用 *Memory / WdfMemoryGetBuffer 而不是 RetrieveOutputBuffer：
             *    READ_REPORT 是 METHOD_NEITHER，MsHidUmdf 靠 INF 里的
             *    UmdfMethodNeitherAction=Copy 把缓冲区拷进框架内存，
             *    再通过 OutputMemory 暴露给我们（官方示例同样这么取）。
             */
            status = WdfRequestRetrieveOutputMemory(request, &outputMemory);
            if (NT_SUCCESS(status)) {
                buffer = WdfMemoryGetBuffer(outputMemory, &length);
            }
            if (NT_SUCCESS(status) && length >= SCREENLINK_KEY_REPORT_SIZE) {                /*
                 * ⚠️⚠️ 缓冲区布局：hidclass 给的是 **InputReportByteLength** 字节，
                 *      对这个描述符是 9（8 字节键盘报告 + 1 字节 report ID）。
                 *
                 *      以前这里直接写 8 字节 → **整条报告错位一个字节**：
                 *      系统把 report[0]（修饰键）当成 report ID 丢掉，
                 *      接下来的字节全往前挪 → 键盘完全没反应，而且错误码是
                 *      成功的（0 字节错误都看不到），排查起来毫无线索。
                 *
                 *      实测（hid-diag）：InputReportByteLength = 9 /
                 *      FeatureReportByteLength = 9 / OutputReportByteLength = 2，
                 *      三个都带那 1 字节 ID 前缀。
                 *
                 *      所以：有 9 字节就写 [ID=0][8 字节报告]；
                 *      只有 8 字节（某些调用方按裸报告长度要）就直写报告。
                 */
                if (length > SCREENLINK_KEY_REPORT_SIZE) {
                    ((UCHAR *)buffer)[0] = 0;   /* report ID = 0 */
                    SL_Copy((UCHAR *)buffer + 1, report, SCREENLINK_KEY_REPORT_SIZE);
                    WdfRequestCompleteWithInformation(request, STATUS_SUCCESS,
                                                     length);
                } else {
                    SL_Copy(buffer, report, SCREENLINK_KEY_REPORT_SIZE);
                    WdfRequestCompleteWithInformation(request, STATUS_SUCCESS,
                                                     SCREENLINK_KEY_REPORT_SIZE);
                }
                /*
                 * ⚠️ 这里**故意不记日志**。
                 *
                 *   每次按键（按下 + 抬起）都会走到这里，一条按键就是两行 ——
                 *   用户正常打字时日志会以每秒几十行的速度增长，
                 *   既浪费磁盘，也会把真正的异常冲得看不见
                 *   （排查时翻 5000 行「报告已投递」什么也找不到）。
                 *
                 *   这个点是链路的核心证明（配合 LED 回传能证明按键进了系统），
                 *   所以保留靠 SLLogMsg 之外的开关：要查问题时把
                 *   SL_LOG_VERBOSE_REPORT 打开重编一次即可。
                 */
#if defined(SL_LOG_VERBOSE_REPORT)
                SLLog("报告已投递给 hidclass");
                SLLogStatus("投递长度", (NTSTATUS)length);
#endif
            } else {
                /* 缓冲区不够大是调用方的问题，但别把请求挂死 */
                SLLogStatus("投递失败，缓冲区异常", NT_SUCCESS(status) ? STATUS_INVALID_BUFFER_SIZE
                                                              : status);
                WdfRequestComplete(request, NT_SUCCESS(status) ? STATUS_INVALID_BUFFER_SIZE
                                                              : status);
            }
        }
        /* 循环：可能还有挂起的读请求 + 待发报告 */
    }
}

/* ------------------------------------------------------------------ */
/* IOCTL 处理                                                          */
/* ------------------------------------------------------------------ */

/*
 * 拷贝一段数据到请求的输出缓冲区。
 *
 * hidclass 要描述符/属性用的是 METHOD_NEITHER，经 MsHidUmdf 转接后
 * 在 UMDF 侧表现为正常的输出缓冲区（ReadOnly == FALSE）。
 */
static NTSTATUS RequestCopyToOutput(_In_ WDFREQUEST Request,
                                    _In_ const void *source,
                                    _In_ size_t length)
{
    NTSTATUS   status;
    WDFMEMORY  outputMemory = NULL;
    PVOID      buffer = NULL;
    size_t     bufferLength = 0;

    status = WdfRequestRetrieveOutputMemory(Request, &outputMemory);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    buffer = WdfMemoryGetBuffer(outputMemory, &bufferLength);
    if (bufferLength < length) {
        return STATUS_INVALID_BUFFER_SIZE;
    }

    SL_Copy(buffer, source, (ULONG)length);
    WdfRequestSetInformation(Request, length);
    return STATUS_SUCCESS;
}

/*
 * 取「App 写给设备」的 HID_XFER_PACKET（SET_FEATURE / SET_OUTPUT_REPORT）。
 *
 * MsHidUmdf 把原来那个带内嵌指针的 HID_XFER_PACKET 拆成了两个缓冲区：
 *
 *     reportBuffer  → 请求的**输入**缓冲区（App 写进来的报告内容）
 *     reportId      → 请求的**输出缓冲区长度**（UMDF 驱动对输出缓冲区没有读权限，
 *                      所以 MsHidUmdf 把 report id 塞进 OutputBufferLength）
 *
 * 完全照官方 vhidmini2\driver\umdf2\util.c 的
 * RequestGetHidXferPacket_ToWriteToDevice，别自己发挥：
 * 试着从输出缓冲区读 report id 会直接 access violation。
 */
static NTSTATUS GetXferPacketToWrite(_In_ WDFREQUEST Request,
                                     _In_ size_t OutputBufferLength,
                                     _Out_ HID_XFER_PACKET *Packet)
{
    NTSTATUS   status;
    WDFMEMORY  inputMemory = NULL;
    size_t     inputLength = 0;
    PVOID      inputBuffer = NULL;

    SL_Zero(Packet, sizeof(*Packet));

    /*
     * report id 藏在**输出缓冲区长度**里（不是输出缓冲区的内容：
     * UMDF 驱动对输出缓冲区没有读权限，去读会 access violation）。
     *
     * ⚠️ OutputBufferLength 必须用回调参数，**不能**去
     *    WdfRequestRetrieveOutputMemory 拿 —— SET_FEATURE 的请求在这里
     *    根本没有输出缓冲区（长度只被借用当 report id 传），
     *    retrieve 会直接返回 STATUS_BUFFER_TOO_SMALL (0xC0000023)，
     *    于是每一次注入都失败，用户看到的现象是"键盘完全不响应"。
     */
    Packet->reportId = (UCHAR)OutputBufferLength;

    /* 报告内容在输入缓冲区里 */
    status = WdfRequestRetrieveInputMemory(Request, &inputMemory);
    if (!NT_SUCCESS(status)) {
        return status;
    }
    inputBuffer = WdfMemoryGetBuffer(inputMemory, &inputLength);

    Packet->reportBuffer    = (PUCHAR)inputBuffer;
    Packet->reportBufferLen = (ULONG)inputLength;

    return STATUS_SUCCESS;
}

/*
 * 取「设备回给 App」的 HID_XFER_PACKET（GET_FEATURE / GET_INPUT_REPORT）。
 *
 * 方向和上面相反：
 *
 *     reportId      → 请求的**输入**缓冲区（1 字节）
 *     reportBuffer  → 请求的**输出**缓冲区（驱动往里写，App 读出来）
 */
static NTSTATUS GetXferPacketToRead(_In_ WDFREQUEST Request,
                                    _Out_ HID_XFER_PACKET *Packet)
{
    NTSTATUS   status;
    WDFMEMORY  inputMemory = NULL;
    WDFMEMORY  outputMemory = NULL;
    size_t     inputLength = 0;
    size_t     outputLength = 0;
    PVOID      inputBuffer = NULL;
    PVOID      outputBuffer = NULL;

    SL_Zero(Packet, sizeof(*Packet));

    status = WdfRequestRetrieveInputMemory(Request, &inputMemory);
    if (!NT_SUCCESS(status)) {
        return status;
    }
    inputBuffer = WdfMemoryGetBuffer(inputMemory, &inputLength);
    if (inputLength < sizeof(UCHAR)) {
        return STATUS_INVALID_BUFFER_SIZE;
    }
    Packet->reportId = *(PUCHAR)inputBuffer;

    status = WdfRequestRetrieveOutputMemory(Request, &outputMemory);
    if (!NT_SUCCESS(status)) {
        return status;
    }
    outputBuffer = WdfMemoryGetBuffer(outputMemory, &outputLength);

    Packet->reportBuffer    = (PUCHAR)outputBuffer;
    Packet->reportBufferLen = (ULONG)outputLength;

    return STATUS_SUCCESS;
}

VOID
EvtIoDeviceControl(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t OutputBufferLength,
    _In_ size_t InputBufferLength,
    _In_ ULONG IoControlCode)
{
    PDEVICE_CONTEXT ctx = g_Ctx;
    NTSTATUS        status = STATUS_NOT_IMPLEMENTED;

    UNREFERENCED_PARAMETER(Queue);
    UNREFERENCED_PARAMETER(OutputBufferLength);
    UNREFERENCED_PARAMETER(InputBufferLength);

    if (ctx == NULL) {
        WdfRequestComplete(Request, STATUS_INVALID_DEVICE_STATE);
        return;
    }

    /*
     * ⚠️ 入口日志只记**带内嵌指针 / 需要我们自己处理**的那几个，
     *    全部记的话 hidclass 轮询（GET_DESCRIPTOR 等）会瞬间刷爆日志。
     *
     * ⚠️ 而且只记**异常路径**。
     *
     *    以前这里每个 SET_FEATURE / READ_REPORT 都记一行，实测：
     *    一次 NumLock（按下+抬起）产生 8 行日志，用户正常打一百个字就是
     *    800 行 —— 既浪费磁盘，也把真正的异常淹没。
     *    现在只有 "拿到不该拿的 / 缓冲区不对 / 报告 ID 不对" 才记，
     *    正常流量**零日志**（要全量就把 SL_LOG_VERBOSE_REPORT 打开）。
     */
#if defined(SL_LOG_VERBOSE_IOCTL)
    switch (IoControlCode) {
    case IOCTL_HID_READ_REPORT:
    case IOCTL_HID_SET_FEATURE:
    case IOCTL_UMDF_HID_SET_FEATURE:
    case IOCTL_HID_GET_FEATURE:
    case IOCTL_UMDF_HID_GET_FEATURE:
    case IOCTL_HID_WRITE_REPORT:
    case IOCTL_UMDF_HID_SET_OUTPUT_REPORT:
        SLLogStatus("IOCTL", IoControlCode);
        break;
    default:
        break;
    }
#endif
    switch (IoControlCode) {

    /* ---- hidclass 要的三份"身份证" ---- */
    case IOCTL_HID_GET_DEVICE_DESCRIPTOR:
        status = RequestCopyToOutput(Request, &g_HidDescriptor, g_HidDescriptor.bLength);
        WdfRequestComplete(Request, status);
        return;

    case IOCTL_HID_GET_REPORT_DESCRIPTOR:
        /*
         * 描述符只在枚举时读一次（不是每帧），所以保留长度日志 ——
         * 它是排查"描述符被截断 / 解析错位"最可靠的手段
         * （hid-diag 拿到的是 hidclass 解析后的 caps，跟描述符不一致时
         * 得靠这里的真实长度判断谁错。正常 79 字节，首项 0x05/0x01）。
         */
#if defined(SL_LOG_VERBOSE_IOCTL)
        SLLogStatus("GET_REPORT_DESCRIPTOR len", (NTSTATUS)sizeof(g_ReportDescriptor));
        SLLogStatus("GET_REPORT_DESCRIPTOR head",
                    (NTSTATUS)((ULONG)g_ReportDescriptor[0] | ((ULONG)g_ReportDescriptor[1] << 8)));
#endif
        status = RequestCopyToOutput(Request, g_ReportDescriptor,
                                     sizeof(g_ReportDescriptor));
        if (!NT_SUCCESS(status)) {
            SLLogStatus("GET_REPORT_DESCRIPTOR 拷贝失败", status);
        }
        WdfRequestComplete(Request, status);
        return;

    case IOCTL_HID_GET_DEVICE_ATTRIBUTES:
        status = RequestCopyToOutput(Request, &ctx->HidAttributes,
                                     sizeof(HID_DEVICE_ATTRIBUTES));
        WdfRequestComplete(Request, status);
        return;

    /*
     * ---- hidclass 要"下一条输入报告" → 挂起来等按键 ----
     *
     * ⚠️ 这里**没有** IOCTL_UMDF_HID_READ_REPORT：MsHidUmdf 只转换带
     *    内嵌指针的那几个（GET/SET_FEATURE、SET_OUTPUT_REPORT、
     *    GET_INPUT_REPORT），READ_REPORT 是原样透传的。
     *    写一个不存在的宏会编译不过 —— 官方示例同样只 case IOCTL_HID_READ_REPORT。
     */
    case IOCTL_HID_READ_REPORT:
        /*
         * 不能在这里直接 complete（此刻多半没有报告），
         * 转进手动队列，等 SET_FEATURE 来配对。
         */
        status = WdfRequestForwardToIoQueue(Request, ctx->ReadQueue);
        if (!NT_SUCCESS(status)) {
            SLLogStatus("READ_REPORT 转队列失败", status);
            WdfRequestComplete(Request, status);
            return;
        }
        /* 可能报告早就到了（先按了键，系统后来才来读） */
        TryDeliverReport();
        return;

    /*
     * ---- 输出报告：系统发下来的指示灯状态 ----
     *
     * 描述符里声明了 1 字节 LED output report，不处理的话 Windows
     * 每次设指示灯都会失败（日志里会有一堆 HID 错误）。
     */
    case IOCTL_HID_WRITE_REPORT:
    case IOCTL_UMDF_HID_SET_OUTPUT_REPORT:
    {
        HID_XFER_PACKET packet;

        status = GetXferPacketToWrite(Request, OutputBufferLength, &packet);
        if (!NT_SUCCESS(status)) {
            SLLogStatus("SET_OUTPUT_REPORT 取缓冲区失败", status);
            WdfRequestComplete(Request, status);
            return;
        }
        if (packet.reportBufferLen < 1) {
            WdfRequestComplete(Request, STATUS_INVALID_BUFFER_SIZE);
            return;
        }

        ctx->LedState = packet.reportBuffer[0];
        /*
         * LED 状态**无条件**记一行 —— 但它在正常情况下本来就很少。
         *
         * 系统只在**指示灯真的变了**的时候才发输出报告（NumLock / CapsLock /
         * ScrollLock 翻转、登录界面切换），普通打字一个字都不发。
         * 所以这里不会刷屏，而且它是"按键真的进了系统"最可靠的证据
         * （跨会话、跨安全桌面都成立 —— 见 MfTest.exe hidkey 的判定逻辑）。
         */
        SLLogStatus("LED 状态回传", (NTSTATUS)ctx->LedState);
        WdfRequestSetInformation(Request, packet.reportBufferLen);
        WdfRequestComplete(Request, STATUS_SUCCESS);
        return;
    }

    /*
     * ---- 注入通道：厂商自定义 feature 报告（8 字节键盘状态） ----
     *
     * 用户态 VirtualHidInjector.cs 调 HidD_SetFeature(handle, report, 8)。
     * MsHidUmdf 把它转成 IOCTL_UMDF_HID_SET_FEATURE：
     *   reportBuffer = 请求的**输入**缓冲区（App 写入的数据）
     *   reportId     = 请求的 OutputBufferLength（UMDF 不允许读输出缓冲区，
     *                  所以 MsHidUmdf 把 report id 塞在长度里传下来）
     * 详见官方 vhidmini2\driver\umdf2\util.c 的注释。
     *
     * IOCTL_HID_SET_FEATURE 是内核态的名字，MsHidUmdf 转接后不会出现；
     * 一起写上只是为了和 vhidmini 的写法对齐（多写一个 case 没有副作用）。
     */
    case IOCTL_HID_SET_FEATURE:
    case IOCTL_UMDF_HID_SET_FEATURE:
    {
        HID_XFER_PACKET packet;

        status = GetXferPacketToWrite(Request, OutputBufferLength, &packet);
        if (!NT_SUCCESS(status)) {
            SLLogStatus("SET_FEATURE 取缓冲区失败", status);
            WdfRequestComplete(Request, status);
            return;
        }

        /*
         * Report ID 必须是 0：整份描述符里没有 Report ID 指令，
         * 所以 hidclass 派发过来的一定是 0 号报告。
         */
        if (packet.reportId != 0) {
            SLLogStatus("SET_FEATURE 报告 ID 不是 0", packet.reportId);
            WdfRequestComplete(Request, STATUS_INVALID_PARAMETER);
            return;
        }

        /*
         * 必须是整 8 字节。短了不要（半个键盘状态可能把键"卡住"）；
         * 长了用前 8 字节（将来加字段时不破坏兼容）。
         */
        if (packet.reportBufferLen < SCREENLINK_FEATURE_REPORT_SIZE) {
            SLLogStatus("SET_FEATURE 缓冲区太短", packet.reportBufferLen);
            WdfRequestComplete(Request, STATUS_INVALID_BUFFER_SIZE);
            return;
        }

        WdfWaitLockAcquire(ctx->Lock, NULL);
        SL_Copy(ctx->Report, packet.reportBuffer, SCREENLINK_KEY_REPORT_SIZE);
        ctx->HaveReport = TRUE;
        WdfWaitLockRelease(ctx->Lock);

        WdfRequestSetInformation(Request, packet.reportBufferLen);
        WdfRequestComplete(Request, STATUS_SUCCESS);

        TryDeliverReport();
        return;
    }

    /*
     * ---- GET_FEATURE：把当前键盘状态回读给用户态 ----
     *
     * VirtualHidInjector 不调它，但很多 HID 诊断工具会。回同样的 8 字节，
     * 不实现的话那些工具会报"设备不支持 feature 报告"。
     */
    case IOCTL_HID_GET_FEATURE:
    case IOCTL_UMDF_HID_GET_FEATURE:
    {
        HID_XFER_PACKET packet;

        status = GetXferPacketToRead(Request, &packet);
        if (!NT_SUCCESS(status)) {
            WdfRequestComplete(Request, status);
            return;
        }
        if (packet.reportId != 0) {
            WdfRequestComplete(Request, STATUS_INVALID_PARAMETER);
            return;
        }
        if (packet.reportBufferLen < SCREENLINK_FEATURE_REPORT_SIZE) {
            WdfRequestComplete(Request, STATUS_INVALID_BUFFER_SIZE);
            return;
        }

        WdfWaitLockAcquire(ctx->Lock, NULL);
        SL_Copy(packet.reportBuffer, ctx->Report, SCREENLINK_KEY_REPORT_SIZE);
        WdfWaitLockRelease(ctx->Lock);

        WdfRequestSetInformation(Request, SCREENLINK_FEATURE_REPORT_SIZE);
        WdfRequestComplete(Request, STATUS_SUCCESS);
        return;
    }

    default:
        SLLogStatus("未处理的 IOCTL", IoControlCode);
        WdfRequestComplete(Request, STATUS_NOT_IMPLEMENTED);
        return;
    }
}

/* 手动队列里的请求被取消（用户态关了句柄 / 系统撤回读请求）时要能回收 */
VOID
EvtIoCanceledOnQueue(_In_ WDFQUEUE Queue, _In_ WDFREQUEST Request)
{
    UNREFERENCED_PARAMETER(Queue);
    WdfRequestComplete(Request, STATUS_CANCELLED);
}

/* ------------------------------------------------------------------ */
/* 设备创建                                                            */
/* ------------------------------------------------------------------ */

NTSTATUS
EvtDeviceAdd(
    _In_ WDFDRIVER Driver,
    _Inout_ PWDFDEVICE_INIT DeviceInit)
{
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_IO_QUEUE_CONFIG   queueConfig;
    NTSTATUS              status;

    UNREFERENCED_PARAMETER(Driver);

    SLLog("EvtDeviceAdd enter");

    /*
     * 我们是 **UMDF HID miniport**：INF 里把 MsHidUmdf.sys 声明成函数驱动、
     * WUDFRd 作为**下层**过滤器（我们跑在 WUDFRd 里）。
     * 所以这里必须 WdfFdoInitSetFilter —— 电源策略归下层（MsHidUmdf）。
     * （官方 vhidmini2 示例对 KMDF/UMDF 两态都这么写。）
     */
    WdfFdoInitSetFilter(DeviceInit);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, DEVICE_CONTEXT);
    status = WdfDeviceCreate(&DeviceInit, &attributes, &g_Device);
    if (!NT_SUCCESS(status)) {
        SLLogStatus("WdfDeviceCreate 失败", status);
        return status;
    }

    g_Ctx = GetDeviceContext(g_Device);
    SL_Zero(g_Ctx, sizeof(*g_Ctx));
    g_Ctx->Device    = g_Device;
    g_Ctx->LedState  = 0;
    g_Ctx->HaveReport = FALSE;

    status = WdfWaitLockCreate(WDF_NO_OBJECT_ATTRIBUTES, &g_Ctx->Lock);
    if (!NT_SUCCESS(status)) {
        SLLogStatus("WdfWaitLockCreate 失败", status);
        return status;
    }

    /*
     * HID 身份。⚠️ 必须和 VirtualHidInjector.cs 的
     * VendorId=0x534C / ProductId=0x0001 逐字一致 ——
     * 用户态是靠 HID\VID_534C&PID_0001 这个硬件 id 找设备的。
     */
    SL_Zero(&g_Ctx->HidAttributes, sizeof(g_Ctx->HidAttributes));
    g_Ctx->HidAttributes.Size          = sizeof(HID_DEVICE_ATTRIBUTES);
    g_Ctx->HidAttributes.VendorID      = SCREENLINK_HID_VENDOR_ID;
    g_Ctx->HidAttributes.ProductID     = SCREENLINK_HID_PRODUCT_ID;
    g_Ctx->HidAttributes.VersionNumber = SCREENLINK_HID_VERSION;

    /* 默认队列：hidclass 的各类 IOCTL 都到这儿（并行，允许在回调里转队列） */
    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&queueConfig, WdfIoQueueDispatchParallel);
    queueConfig.EvtIoDeviceControl = EvtIoDeviceControl;
    status = WdfIoQueueCreate(g_Device, &queueConfig, WDF_NO_OBJECT_ATTRIBUTES,
                              &g_Ctx->DefaultQueue);
    if (!NT_SUCCESS(status)) {
        SLLogStatus("默认队列创建失败", status);
        return status;
    }

    /*
     * 手动队列：挂起等待按键的 IOCTL_HID_READ_REPORT。
     * ⚠️ 必须是 Manual —— Parallel/Sequential 队列会自动把请求交给回调，
     *    那样读请求永远"等不到"，因为回调里没有报告可给。
     */
    WDF_IO_QUEUE_CONFIG_INIT(&queueConfig, WdfIoQueueDispatchManual);
    queueConfig.EvtIoCanceledOnQueue = EvtIoCanceledOnQueue;
    status = WdfIoQueueCreate(g_Device, &queueConfig, WDF_NO_OBJECT_ATTRIBUTES,
                              &g_Ctx->ReadQueue);
    if (!NT_SUCCESS(status)) {
        SLLogStatus("读队列创建失败", status);
        return status;
    }

    SLLog("EvtDeviceAdd done —— 虚拟键盘已就绪");
    SLLogStatus("VID", SCREENLINK_HID_VENDOR_ID);
    SLLogStatus("PID", SCREENLINK_HID_PRODUCT_ID);

    return STATUS_SUCCESS;
}

/* ------------------------------------------------------------------ */
/* 卸载                                                                */
/* ------------------------------------------------------------------ */

/*
 * 设备对象销毁时把还在等的读请求都收掉。
 *
 * ⚠️ 不做的话：卸载驱动 / 移除设备时那些请求永远挂着，
 *    hidclass 那边会一直等 → 系统里留一个打不开的"幽灵键盘"，
 *    下次装驱动要重启才能恢复。
 */
VOID
EvtDeviceCleanup(_In_ WDFOBJECT DeviceObject)
{
    PDEVICE_CONTEXT ctx = GetDeviceContext(DeviceObject);
    WDFREQUEST      request = NULL;
    NTSTATUS        status;

    if (ctx == NULL || ctx->ReadQueue == NULL) {
        return;
    }

    for (;;) {
        status = WdfIoQueueRetrieveNextRequest(ctx->ReadQueue, &request);
        if (!NT_SUCCESS(status)) {
            break;
        }
        WdfRequestComplete(request, STATUS_CANCELLED);
    }

    SLLog("EvtDeviceCleanup —— 挂起的读请求已全部取消");
}

/* ------------------------------------------------------------------ */
/* 入口                                                                */
/* ------------------------------------------------------------------ */

/*
 * ⚠️ UMDF2 驱动是**普通的用户态 DLL**：
 *
 *     * PE 入口点必须是 **DllMain**（不是 FxDriverEntryUm！）
 *     * FxDriverEntryUm 只**导出**，WUDFHost 用 GetProcAddress 取到它再调用，
 *       它负责绑 WdfFunctions_020XX / WdfDriverGlobals，然后回调 DriverEntry。
 *
 *   写成 /SUBSYSTEM:NATIVE /ENTRY:FxDriverEntryUm 的话，加载器按 DllMain 的
 *   约定调用桩函数 —— (hInstance, DLL_PROCESS_ATTACH, 0)，加载器接口根本没传进来
 *   → WdfFunctions 为 NULL → DriverEntry 压根不执行（日志一行都没有），
 *   而设备报 Code 31（CM_PROB_FAILED_ADD）。这个坑踩过一次，别再踩。
 */
BOOL WINAPI DllMain(_In_ HINSTANCE Module, _In_ DWORD Reason, _In_ LPVOID Reserved)
{
    UNREFERENCED_PARAMETER(Module);
    UNREFERENCED_PARAMETER(Reason);
    UNREFERENCED_PARAMETER(Reserved);
    return TRUE;
}

NTSTATUS
DriverEntry(
    _In_ PDRIVER_OBJECT DriverObject,
    _In_ PUNICODE_STRING RegistryPath)
{
    WDF_DRIVER_CONFIG config;
    NTSTATUS          status;

    SLLog("DriverEntry");

    WDF_DRIVER_CONFIG_INIT(&config, EvtDeviceAdd);

    status = WdfDriverCreate(DriverObject, RegistryPath,
                             WDF_NO_OBJECT_ATTRIBUTES, &config,
                             WDF_NO_HANDLE);
    if (!NT_SUCCESS(status)) {
        SLLogStatus("WdfDriverCreate 失败", status);
        return status;
    }

    SLLog("DriverEntry done");
    return STATUS_SUCCESS;
}
