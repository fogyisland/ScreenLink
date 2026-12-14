using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Core.Input;

/// <summary>
/// 虚拟 HID 后端的**用户态客户端**。
///
/// # 它解决什么
///
/// Windows 把**安全桌面**（Winlogon 的登录界面、UAC 弹窗）和普通桌面隔开了：
/// 安全桌面只接受**物理键盘**的输入，程序伪造的按键（`SendInput`）会被 SAS 过滤器
/// 直接拒掉（`err=5 ACCESS_DENIED`）。
///
/// 这个客户端把按键送给一个**真正的虚拟 HID 键盘设备**（内核驱动创建的），
/// 系统认不出它跟物理键盘的区别，于是安全桌面也接受它的输入。
///
/// # 通信方式：HID 的 feature 报告
///
/// 驱动（VHF 虚拟 HID 键盘）暴露的是一个标准 HID 键盘设备，
/// 它的键盘 collection 里带一个厂商自定义的 **feature 报告**（8 字节），
/// 拿它当注入通道：
///
///   平板键盘 ──TCP──> Windows 代理 ──HidD_SetFeature──> 驱动
///                                                      │
///                                          HID 栈 → 系统 → 安全桌面
///
/// feature 报告的**内容就是键盘报告**（1 修饰 + 1 保留 + 6 键码）。
///
/// 用 HID 自带的 feature 报告当通道、而不是自定义 IOCTL，
/// 是因为自定义 IOCTL 需要设备接口，而定义它的那两个结构体所在的头文件
/// **不在 NuGet 版 WDK 里**（完整 WDK 才有）。
/// HID 的 feature 报告是标准栈的一部分，谁都能用。
///
/// 驱动没装 / 打不开时 <see cref="IsAvailable"/> 为 false，
/// 上层会自动退回 SendInput —— **没装驱动完全不影响正常使用**。
/// </summary>
public sealed class VirtualHidInjector : IInputInjector, IDisposable
{
    /// <summary>虚拟 HID 设备的厂商/产品 ID（要和驱动一致）。</summary>
    private const ushort VendorId = 0x534C;   // 'SL'
    private const ushort ProductId = 0x0001;

    /// <summary>
    /// HID 设备接口的 GUID（拼路径时要用）。
    ///
    /// ⚠️ 是 <c>F16F</c>，不是 F16D —— 写错了就一条 HID 设备都找不到。
    /// </summary>
    private const string HidInterfaceGuid = "4d1e55b2-f16f-11cf-88cb-001111000030";

    /// <summary>
    /// 键盘报告长度：1 修饰 + 1 保留 + 6 键码。
    /// </summary>
    private const int KeyReportSize = 8;

    /// <summary>
    /// 送给 <c>HidD_SetFeature</c> 的缓冲区长度 = <see cref="KeyReportSize"/> + 1。
    ///
    /// # 为什么必须多 1 个字节
    ///
    /// 报告描述符里**没有** <c>Report ID</c> 指令（启动键盘不能有，有了 kbdhid 就不认），
    /// 但 Windows 的 HID 栈照样**在每条报告前面保留 1 字节**当 report ID 位：
    ///
    ///     HidP_GetCaps 实测（MfTest / hid-diag）：
    ///       InputReportByteLength   = 9   （8 字节键盘报告 + 1）
    ///       FeatureReportByteLength = 9   （8 字节注入报告 + 1）
    ///       OutputReportByteLength  = 2   （1 字节 LED     + 1）
    ///
    /// 所以 <c>HidD_SetFeature</c> 必须收 <b>9</b> 字节，首字节 = report ID = 0：
    ///
    ///     HidD_SetFeature(h, buf, 8)  → False, err=87  ERROR_INVALID_PARAMETER
    ///     HidD_SetFeature(h, buf, 9)  → True
    ///
    /// ⚠️ 这个错**极难从现象上看出来**：驱动那边一行日志都没有（请求在 hidclass
    ///    就被拒了），于是表现为"驱动装好了、IsAvailable=true、但按键完全没反应"。
    /// </summary>
    private const int FeatureReportSize = KeyReportSize + 1;

    public string Name => "虚拟HID";

    public bool IsHid => true;

    public bool IsAvailable
    {
        get
        {
            EnsureDevice();
            return _available;
        }
    }

    /// <summary>
    /// 诊断用：上一次成功打开的设备路径（未探测过 / 没装驱动时为 null）。
    ///
    /// <c>MfTest.exe hidkey</c> 会把它打出来 —— 出问题时
    /// "路径到底长什么样" 是最关键的一条信息
    /// （mshidumdf 的路径末尾带 <c>\kbd</c>，跟普通 HID 设备不一样）。
    /// </summary>
    public static string? DevicePathForDiagnostics { get; private set; }

    // ------------------------------------------------------------------
    // 状态
    // ------------------------------------------------------------------

    private SafeFileHandle? _device;
    private bool _available;

    /// <summary>
    /// 下次允许"再探一次驱动"的时间。
    ///
    /// 没有冷却的话，探测失败会**每次调用都做一遍全量 SetupAPI 枚举**
    /// （SetupDiGetClassDevs + 遍历所有 HID 设备 + CreateFile + GetAttributes）。
    /// 代理每 10 秒探一次还好，但驱动装了却打不开的时候，
    /// **每一个按键**都会触发一次全量枚举 —— 键盘输入会明显卡顿。
    ///
    /// 所以失败之后歇一会儿再探。
    /// </summary>
    private DateTime _nextProbeAt = DateTime.MinValue;

    /// <summary>探测失败后的冷却时间。</summary>
    private static readonly TimeSpan ProbeCooldown = TimeSpan.FromSeconds(10);

    /// <summary>当前按住的普通键（最多 6 个，和 HID 键盘报告一样）。</summary>
    private readonly List<byte> _pressed = new();

    private readonly object _lock = new();

    // ------------------------------------------------------------------
    // 发送
    // ------------------------------------------------------------------

    public bool SendKey(int vkCode, int unicodeChar, bool down, KeyModifiers modifiers)
    {
        EnsureDevice();
        if (!_available)
        {
            // 驱动没装 —— 退回现有方式
            return SendInputFallback.SendKey(vkCode, unicodeChar, down);
        }

        // 中文等非 ASCII 字符没法用 HID 表达（键盘只能说"按了哪个键"）
        if (!HidKeyboardMap.TryMap(vkCode, unicodeChar, modifiers, out byte usage, out bool needShift))
        {
            return SendInputFallback.SendKey(vkCode, unicodeChar, down);
        }

        lock (_lock)
        {
            byte mod = HidKeyboardMap.MapModifiers(modifiers);
            if (needShift) mod |= HidKeyboardMap.ModLeftShift;

            if (down)
            {
                if (!_pressed.Contains(usage) && _pressed.Count < 6)
                    _pressed.Add(usage);
            }
            else
            {
                _pressed.Remove(usage);
            }

            var report = new byte[FeatureReportSize];
            report[0] = 0;                   // report ID（描述符里没有 ID 指令，恒为 0）
            report[1] = mod;                 // 修饰键
            report[2] = 0;                   // 保留
            for (int i = 0; i < _pressed.Count && i < 6; i++)
                report[3 + i] = _pressed[i]; // 6 个同时按下的键

            return SendFeature(report);
        }
    }

    public int SendMouse(int desktopX, int desktopY, bool leftDown, bool leftUp,
                         bool rightDown = false, bool rightUp = false)
    {
        // 虚拟 HID 鼠标是"相对位移"，而我们传的是桌面绝对坐标 ——
        // 而且安全桌面本来就**允许**鼠标注入（SAS 过滤器只拦键盘）。
        // 所以鼠标一律走 SendInput。
        return SendInputFallback.SendMouse(desktopX, desktopY, leftDown, leftUp, rightDown, rightUp);
    }

    public int SendScroll(int delta)
    {
        // 虚拟 HID 驱动只有键盘报告，滚轮和鼠标一样走 SendInput。
        // （安全桌面允许鼠标注入，所以这里不会像键盘那样被 SAS 过滤器拦掉。）
        return SendInputFallback.SendScroll(delta);
    }

    /// <summary>把键盘报告送进驱动的 feature 报告。</summary>
    private bool SendFeature(byte[] report)
    {
        try
        {
            //
            // ⚠️ HidD_SetFeature 的第三个参数是**缓冲区长度**，不是 Report ID。
            //
            //   BOOLEAN HidD_SetFeature(HANDLE HidDeviceObject,
            //                           PVOID  ReportBuffer,
            //                           ULONG  ReportBufferLength);
            //
            //   以前这里传的是 ControlReportId（= 0），等于把长度写成 0，
            //   调用必然失败 → _available 被置 false → 永远退回 SendInput，
            //   虚拟 HID 通道一次都没真正通过。
            //
            // 长度必须是 FeatureReportSize（9），见那个常量的注释。
            //
            bool ok = HidD_SetFeature(_device!, report, (uint)report.Length);
            if (!ok)
            {
                _available = false;
                CloseDevice();
            }
            return ok;
        }
        catch (Exception)
        {
            _available = false;
            CloseDevice();
            return false;
        }
    }

    // ------------------------------------------------------------------
    // 设备查找
    // ------------------------------------------------------------------

    /// <summary>连一次驱动（失败不算错误，下次再试）。</summary>
    private void EnsureDevice()
    {
        if (_device is not null && !_device.IsInvalid) return;
        if (_available) return;

        // 冷却期 —— 别每次调用都做全量枚举
        if (DateTime.UtcNow < _nextProbeAt) return;

        try
        {
            string? path = FindHidDevicePath();
            if (path is null)
            {
                _nextProbeAt = DateTime.UtcNow + ProbeCooldown;
                return;
            }

            //
            // ⚠️ 只能用 GENERIC_WRITE 打开。
            //
            //    INF 里 Security 给的是 "D:P(A;;GA;;;BA)(A;;GA;;;SY)(A;;GA;;;UD)"，
            //    GA = 全权限，但实测：
            //      desiredAccess = 0              → 能打开
            //      GENERIC_WRITE (0x40000000)     → 能打开 ← 用它
            //      GENERIC_READ  (0x80000000)     → err=5 ACCESS_DENIED
            //      READ|WRITE    (0xC0000000)     → err=5 ACCESS_DENIED
            //
            //    hidclass 对"启动键盘"的 collection 只放行写访问（读要
            //    INJECT_EVENTS 那类特权）。HidD_SetFeature 只需要写，
            //    所以 GENERIC_WRITE 足够 —— 用 READ|WRITE 会直接打不开，
            //    _available 永远 false。
            //
            var h = CreateFile(path,
                               0x40000000 /* GENERIC_WRITE */,
                               3 /* FILE_SHARE_READ | FILE_SHARE_WRITE */,
                               IntPtr.Zero, 3 /* OPEN_EXISTING */,
                               0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                h.Dispose();
                _nextProbeAt = DateTime.UtcNow + ProbeCooldown;
                return;
            }
            _device = h;
            _available = true;
            DevicePathForDiagnostics = path;
            _nextProbeAt = DateTime.MinValue;
        }
        catch (Exception)
        {
            // 驱动没装 —— 这很正常
            _available = false;
            _nextProbeAt = DateTime.UtcNow + ProbeCooldown;
        }
    }

    /// <summary>
    /// 找到我们的虚拟 HID 键盘设备（按 VID/PID 匹配）。
    ///
    /// # 为什么必须走「设备接口」枚举，不能走「类枚举」
    ///
    /// 这条路上踩过两个坑，改了两次才走通：
    ///
    /// **坑 1：`SetupDiGetClassDevs(HIDClass)` + `SetupDiGetDeviceInstanceId` 找不到设备。**
    ///   `mshidumdf` 路线（UMDF HID miniport）生成的**子设备**实例 ID 是
    ///   <c>HID\HIDCLASS\1&amp;2D595CA7&amp;5&amp;0000</c> —— 里面**没有 VID/PID**！
    ///   VID/PID 只在 <c>HidD_GetAttributes</c> 里拿得到，
    ///   硬件 ID 里是 <c>HID\VID_534C&amp;UP:0001_U:0006</c>（带用法页，不是 PID）。
    ///   所以任何"按实例 ID 字符串找 vid_/pid_"的代码都会匹配到 0 个设备
    ///   → <see cref="IsAvailable"/> 永远 false → 永远退回 SendInput，
    ///   虚拟 HID 装了也等于没装（安全桌面照样打不了字）。
    ///
    /// **坑 2：`SetupDiGetClassDevs(接口 GUID, DIGCF_PRESENT|DIGCF_DEVICEINTERFACE)` 才对。**
    ///   漏了 <c>DIGCF_DEVICEINTERFACE</c>（0x10）只传 0x2 时，
    ///   <c>SetupDiGetDeviceInterfaceDetail</c> 会返回
    ///   <c>ERROR_INVALID_USER_BUFFER (1784)</c>，一条路径都拿不到。
    ///
    /// # 顺手解决的两个细节
    ///
    /// * 路径末尾带 <c>\kbd</c>（键盘 collection 后缀）。这是 hidclass 为
    ///   "启动键盘"子 collection 单独建的接口，**必须原样用**，
    ///   自己拼 <c>\\?\HID#...</c> 拼不出来。
    /// * 打开权限必须是 <c>GENERIC_WRITE</c>（0x40000000）。
    ///   INF 里的 Security 只给了 GA（全权限）给 BA/SY/UD，但实测
    ///   <c>GENERIC_READ</c>/<c>READ|WRITE</c> 一律 <c>err=5 ACCESS_DENIED</c>，
    ///   而 <c>GENERIC_WRITE</c> 和 <c>desiredAccess=0</c> 都能打开。
    ///   `HidD_SetFeature` 只需要写权限，所以用 GENERIC_WRITE。
    /// </summary>
    private static string? FindHidDevicePath()
    {
        Guid hidInterface = new(HidInterfaceGuid);
        IntPtr devInfo = IntPtr.Zero;
        try
        {
            // DIGCF_PRESENT(0x2) | DIGCF_DEVICEINTERFACE(0x10) —— 缺一不可
            devInfo = SetupDiGetClassDevsW(ref hidInterface, IntPtr.Zero, IntPtr.Zero, 0x12);
            if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1)) return null;

            for (uint i = 0; ; i++)
            {
                var ifd = new SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
                };

                if (!SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidInterface, i, ref ifd))
                    break;   // ERROR_NO_MORE_ITEMS

                // 第一次调用只为拿所需长度（会返回 false + 1784，正常）
                uint required = 0;
                SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifd, IntPtr.Zero, 0, out required, IntPtr.Zero);
                if (required == 0) continue;

                IntPtr buf = Marshal.AllocHGlobal((int)required);
                try
                {
                    // SP_DEVICE_INTERFACE_DETAIL_DATA.cbSize：
                    //   x64 = 8（DWORD + 4 字节对齐余量），x86 = 6（DWORD + 2 字节 wchar）
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);

                    uint got;
                    if (!SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifd, buf, required, out got, IntPtr.Zero))
                        continue;

                    // 路径从偏移 4 开始（cbSize 后面紧跟 wchar 数组）
                    string? path = Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4));
                    if (string.IsNullOrEmpty(path)) continue;

                    if (IsOurDevice(path))
                        return path;
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (devInfo != IntPtr.Zero && devInfo != new IntPtr(-1))
                SetupDiDestroyDeviceInfoList(devInfo);
        }

        return null;
    }

    /// <summary>
    /// 打开一次 + <c>HidD_GetAttributes</c>，确认 VID/PID 是我们的。
    ///
    /// 这是**唯一可靠**的判定方式：mshidumdf 生成的实例 ID 里没有 VID/PID。
    /// </summary>
    private static bool IsOurDevice(string path)
    {
        using var probe = CreateFile(path, 0x40000000u /* GENERIC_WRITE */,
                                    3 /* FILE_SHARE_READ|WRITE */,
                                    IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
        if (probe.IsInvalid) return false;

        var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
        if (!HidD_GetAttributes(probe, ref attr)) return false;

        return attr.VendorID == VendorId && attr.ProductID == ProductId;
    }

    private void CloseDevice()
    {
        try { _device?.Dispose(); } catch { }
        _device = null;
        _available = false;
    }

    /// <summary>
    /// 释放设备句柄。
    ///
    /// 探测驱动的时候会用临时实例开一次设备句柄 —— 不释放的话
    /// 每探一次就漏一个句柄（几百次之后进程句柄就见底了）。
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            CloseDevice();
        }
    }

    // ------------------------------------------------------------------
    // P/Invoke
    // ------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public int Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetClassDevsW")]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid classGuid, IntPtr enumerator, IntPtr hwnd, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiEnumDeviceInterfaces")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid,
        uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetDeviceInterfaceDetailW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize,
        out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetAttributes(SafeFileHandle hidDevice, ref HIDD_ATTRIBUTES attributes);

    /// <summary>
    /// <c>BOOLEAN HidD_SetFeature(HANDLE, PVOID ReportBuffer, ULONG ReportBufferLength)</c>
    ///
    /// ⚠️ 第三个参数是**缓冲区长度**，不是 Report ID。没有 reportId 参数。
    /// </summary>
    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_SetFeature(SafeFileHandle device, byte[] report, uint reportBufferLength);
}

/// <summary>SendInput 后端（被虚拟 HID 后端在不可用时调用）。</summary>
internal static class SendInputFallback
{
    public static bool SendKey(int vkCode, int unicodeChar, bool down)
        => ScreenLink.Windows.Core.Capture.ScreenCapture.InjectKey(vkCode, unicodeChar, down);

    public static int SendMouse(int desktopX, int desktopY, bool leftDown, bool leftUp,
                                bool rightDown = false, bool rightUp = false)
        => ScreenLink.Windows.Core.Capture.ScreenCapture.InjectMouse(
               desktopX, desktopY, leftDown, leftUp, rightDown, rightUp);

    public static int SendScroll(int delta)
        => ScreenLink.Windows.Core.Capture.ScreenCapture.InjectScroll(delta);
}
