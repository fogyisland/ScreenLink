using System.Runtime.InteropServices;

namespace ScreenLink.Windows.Core.Capture;

/// <summary>
/// 控制台会话的显示模式（分辨率）枚举与切换。
///
/// 为什么需要
/// ----------
/// 「原始分辨率」的上限就是**Windows 桌面有多少像素**。
/// 平板是 3048×2032，而物理显示器只声明 1920×1080，
/// 所以 1:1 模式只能显示 1920×1072（占屏宽 63%）。
/// 给显示器加自定义分辨率（EDID 覆盖）之后，还得有人把桌面**切**到新模式上 ——
/// 切换必须在**控制台会话**里做（我们自己的 RDP 会话里切的是远程显示适配器，
/// 跟物理屏无关）。
///
/// 代理就跑在控制台会话里，所以由它来执行。
/// </summary>
public static class DisplayModes
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int ENUM_REGISTRY_SETTINGS = -2;

    private const int DM_PELSWIDTH = 0x00080000;
    private const int DM_PELSHEIGHT = 0x00100000;
    private const int DM_DISPLAYFREQUENCY = 0x00400000;
    private const int DM_BITSPERPEL = 0x00040000;

    private const int CDS_UPDATEREGISTRY = 0x00000001;
    private const int CDS_GLOBAL = 0x00000008;
    private const int CDS_RESET = 0x40000000;

    /// <summary>ChangeDisplaySettings 的返回值。</summary>
    public const int DISP_CHANGE_SUCCESSFUL = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    public struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    private const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x1;

    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum,
                                                  ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern bool EnumDisplaySettings(string? lpszDeviceName, int iModeNum,
                                                   ref DEVMODE lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern int ChangeDisplaySettings(ref DEVMODE lpDevMode, int dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern int ChangeDisplaySettingsEx(string? lpszDeviceName, ref DEVMODE lpDevMode,
                                                      IntPtr hwnd, int dwFlags, IntPtr lParam);

    private static DEVMODE NewDevMode()
    {
        var dm = new DEVMODE();
        dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        return dm;
    }

    /// <summary>连着桌面的显示设备名（第一块，即主屏）。</summary>
    public static string? PrimaryDevice()
    {
        var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE)) };
        for (uint i = 0; EnumDisplayDevices(null, i, ref dd, 0); i++)
        {
            if ((dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0)
                return dd.DeviceName;
            dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE)) };
        }
        return null;
    }

    /// <summary>当前模式（宽x高@刷新率）。</summary>
    public static string Current()
    {
        string? dev = PrimaryDevice();
        var dm = NewDevMode();
        if (!EnumDisplaySettings(dev, ENUM_CURRENT_SETTINGS, ref dm)) return "未知";
        return $"{dm.dmPelsWidth}x{dm.dmPelsHeight}@{dm.dmDisplayFrequency}Hz";
    }

    /// <summary>
    /// 列出指定显示器的可用模式（只列宽 >= 1280 的，免得刷屏）。
    /// </summary>
    public static List<string> ListForDevice(string? deviceName)
    {
        var result = new List<string>();
        string? dev = string.IsNullOrWhiteSpace(deviceName) ? PrimaryDevice() : deviceName;

        var seen = new HashSet<string>();
        var dm = NewDevMode();
        for (int i = 0; EnumDisplaySettings(dev, i, ref dm); i++)
        {
            if (dm.dmPelsWidth < 1280) continue;
            string key = $"{dm.dmPelsWidth}x{dm.dmPelsHeight}@{dm.dmDisplayFrequency}";
            if (seen.Add(key)) result.Add(key);
        }
        result.Sort();
        return result;
    }

    /// <summary>
    /// 列出主屏可用模式（只列宽 >= 1280 的，免得刷屏）。
    /// </summary>
    public static List<string> List() => ListForDevice(PrimaryDevice());

    /// <summary>
    /// 切主屏到指定模式。
    ///
    /// 返回 (是否成功, 说明)。失败时说明里带 Windows 的错误码含义 ——
    /// "模式不存在"和"驱动拒绝"要能一眼分清。
    /// </summary>
    public static (bool ok, string message) Set(int width, int height, int hz = 0)
        => SetForDevice(PrimaryDevice(), width, height, hz);

    /// <summary>
    /// 指定显示器**当前**的模式（宽x高@刷新率）；取不到返回 (0,0,0)。
    /// </summary>
    public static (int Width, int Height, int Hz) CurrentModeOf(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return (0, 0, 0);
        var dm = NewDevMode();
        if (!EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref dm))
            return (0, 0, 0);
        return (dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency);
    }

    /// <summary>
    /// 指定显示器上**有没有**这个模式（宽x高@刷新率）。
    ///
    /// ⚠️ 用途：虚拟屏的设备节点重启后，驱动要过几秒才会重新宣告模式
    ///    （实测 2~5 秒）。这时立刻去切会得到"模式不在可用列表里"，
    ///    所以要先轮询等它出现。
    /// </summary>
    public static bool HasMode(string? deviceName, int width, int height, int hz = 0)
    {
        string? dev = string.IsNullOrWhiteSpace(deviceName) ? PrimaryDevice() : deviceName;
        if (dev is null) return false;

        var probe = NewDevMode();
        bool sizeMatch = false;

        for (int i = 0; EnumDisplaySettings(dev, i, ref probe); i++)
        {
            if (probe.dmPelsWidth != width || probe.dmPelsHeight != height) continue;
            sizeMatch = true;
            if (hz <= 0 || probe.dmDisplayFrequency == hz) return true;
        }

        // 刷新率对不上也认（自定义模式常被报成 59/0 之类）—— 尺寸对就行
        return sizeMatch;
    }

    /// <summary>
    /// 把指定显示器（主屏或副屏）切到指定分辨率与刷新率。
    /// </summary>
    public static (bool ok, string message) SetForDevice(string? deviceName, int width, int height, int hz = 0)
    {
        string? dev = string.IsNullOrWhiteSpace(deviceName) ? PrimaryDevice() : deviceName;
        if (dev is null) return (false, "找不到连着桌面的显示设备");

        // 先确认这个模式真的在列表里 —— 不在的话直接切换会得到
        // DISP_CHANGE_BADMODE（-2），但那样分不清是"模式没有"还是"驱动拒绝"
        var target = NewDevMode();
        bool found = false;
        var probe = NewDevMode();
        for (int i = 0; EnumDisplaySettings(dev, i, ref probe); i++)
        {
            if (probe.dmPelsWidth != width || probe.dmPelsHeight != height) continue;
            if (hz > 0 && probe.dmDisplayFrequency != hz) continue;
            target = probe;
            found = true;
            break;
        }

        if (!found)
        {
            // ⚠️ 刷新率对不上也再试一次（自定义模式常被报成 59 / 0 之类）——
            //    尺寸对得上就算有这个模式。
            var probe2 = NewDevMode();
            for (int i = 0; EnumDisplaySettings(dev, i, ref probe2); i++)
            {
                if (probe2.dmPelsWidth != width || probe2.dmPelsHeight != height) continue;
                target = probe2;
                found = true;
                break;
            }
        }

        if (!found)
        {
            return (false, $"模式 {width}x{height}" + (hz > 0 ? $"@{hz}" : "") +
                           " 不在可用列表里（EDID 覆盖可能没生效，或需要重启显示驱动）");
        }

        target.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY | DM_BITSPERPEL;

        int rc = ChangeDisplaySettingsEx(dev, ref target, IntPtr.Zero,
                                         CDS_UPDATEREGISTRY | CDS_GLOBAL, IntPtr.Zero);

        return rc switch
        {
            DISP_CHANGE_SUCCESSFUL => (true, $"已切到 {width}x{height}@{target.dmDisplayFrequency}Hz"),
            -1 => (false, "需要重启显示器才能生效"),
            -2 => (false, "模式不被支持（驱动拒绝）"),
            -3 => (false, "无法写入注册表"),
            -4 => (false, "显卡不支持该模式"),
            -5 => (false, "显卡不支持该刷新率"),
            -6 => (false, "模式与当前显示配置冲突"),
            _ => (false, $"ChangeDisplaySettings 返回 {rc}"),
        };
    }
}
