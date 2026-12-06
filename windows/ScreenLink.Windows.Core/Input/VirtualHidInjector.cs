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
    /// 注入通道的 feature 报告 ID。
    ///
    /// 驱动用的报告描述符是**标准启动键盘**（不能带 Report ID，
    /// 带了就不是 boot keyboard，Windows 的 kbdhid 不认），
    /// 所以整份描述符里都没有 Report ID，feature 报告的 ID 就是 0。
    ///
    /// ⚠️ 只是**语义上**的 0：HidD_SetFeature 没有 reportId 参数，
    ///    见 <see cref="SendFeature"/>。
    /// </summary>
    private const ushort ControlReportId = 0;

    /// <summary>
    /// HID 设备接口的 GUID（拼路径时要用）。
    ///
    /// ⚠️ 是 <c>F16F</c>，不是 F16D —— 写错了就一条 HID 设备都找不到。
    /// </summary>
    private const string HidInterfaceGuid = "4d1e55b2-f16f-11cf-88cb-001111000030";

    /// <summary>键盘报告长度：1 修饰 + 1 保留 + 6 键码。</summary>
    private const int KeyReportSize = 8;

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

            var report = new byte[KeyReportSize];
            report[0] = mod;                 // 修饰键
            report[1] = 0;                  // 保留
            for (int i = 0; i < _pressed.Count && i < 6; i++)
                report[2 + i] = _pressed[i]; // 6 个同时按下的键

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

    /// <summary>把 8 字节的键盘报告送进驱动的 feature 报告。</summary>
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
            // 以前这里传的是 ControlReportId（= 0），等于把长度写成 0，
            // 调用必然失败 → _available 被置 false → 永远退回 SendInput，
            // 虚拟 HID 通道一次都没真正通过。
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

            var h = CreateFile(path,
                               0xC0000000 /* GENERIC_READ | GENERIC_WRITE */,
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
    /// ⚠️ 这里**不能**用"枚举 GUID_DEVINTERFACE_HID 设备接口"那条路：
    ///    在 Windows 11 上 <c>SetupDiGetDeviceInterfaceDetail</c> 会返回
    ///    ERROR_INVALID_USER_BUFFER（1784），一条路径都拿不到。
    ///
    ///    改走**HIDClass 类枚举 + 由实例 ID 拼路径**：
    ///    <list type="bullet">
    ///    <item><description><c>SetupDiGetClassDevs(HIDClass)</c> 拿到 HID 类设备</description></item>
    ///    <item><description>逐个取实例 ID（形如 <c>HID\VID_534C&amp;PID_0001\...</c>）</description></item>
    ///    <item><description>把实例 ID 变成 HID 设备路径
    ///        <c>\\?\HID#VID_534C&amp;PID_0001#...#{4D1E55B2-...}</c></description></item>
    ///    <item><description>用 <c>HidD_GetAttributes</c> 确认 VID/PID 对得上</description></item>
    ///    </list>
    /// </summary>
    private static string? FindHidDevicePath()
    {
        Guid hidClass = new("745a17a0-74d3-11d0-b6fe-00a0c90f57da");
        IntPtr devInfo = IntPtr.Zero;
        try
        {
            devInfo = SetupDiGetClassDevsW(ref hidClass, IntPtr.Zero, IntPtr.Zero, 0x2 /* DIGCF_PRESENT */);
            if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1)) return null;

            for (uint d = 0; ; d++)
            {
                var info = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };

                if (!SetupDiEnumDeviceInfo(devInfo, d, ref info)) return null;

                var idb = new StringBuilder(300);
                uint need;
                if (!SetupDiGetDeviceInstanceIdW(devInfo, ref info, idb, (uint)idb.Capacity, out need))
                    continue;

                string instanceId = idb.ToString();
                if (!instanceId.Contains("vid_" + VendorId.ToString("x4"), StringComparison.OrdinalIgnoreCase)
                    || !instanceId.Contains("pid_" + ProductId.ToString("x4"), StringComparison.OrdinalIgnoreCase))
                    continue;

                string? path = BuildHidPath(instanceId);
                if (path is null) continue;

                // 打开确认一下：路径对不对、是不是我们的设备
                using var probe = CreateFile(path, 0xC0000000, 3 /* FILE_SHARE_READ|WRITE */,
                                           IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (probe.IsInvalid) continue;

                var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                if (!HidD_GetAttributes(probe, ref attr)) continue;
                if (attr.VendorID != VendorId || attr.ProductID != ProductId) continue;

                return path;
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
    }

    /// <summary>
    /// 由设备实例 ID 拼出 HID 设备路径。
    ///
    /// 例：<c>USB\VID_0573&amp;PID_1573&amp;MI_03\6&amp;23293061&amp;0&amp;0003</c>
    ///   → <c>\\?\HID#VID_0573&amp;PID_1573&amp;MI_03#6&amp;23293061&amp;0&amp;0003#{4D1E55B2-...}</c>
    /// </summary>
    private static string? BuildHidPath(string instanceId)
    {
        int slash = instanceId.IndexOf('\\');
        if (slash < 0) return null;

        string rest = instanceId[(slash + 1)..].Replace('\\', '#');
        if (rest.Length == 0) return null;

        return $@"\\?\HID#{rest}#{{{HidInterfaceGuid}}}";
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
    private struct SP_DEVINFO_DATA
    {
        public int cbSize;
        public Guid ClassGuid;
        public uint DevInst;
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

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiEnumDeviceInfo", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetDeviceInstanceIdW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceIdW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        StringBuilder deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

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
