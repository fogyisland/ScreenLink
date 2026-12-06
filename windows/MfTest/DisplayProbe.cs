using System.Runtime.InteropServices;
using System.Text;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 显示适配器探针：看看 "Microsoft Remote Display Adapter" 这些
/// 0×0 的显示设备能不能被"点亮"（ChangeDisplaySettingsEx / SetDisplayConfig）。
///
/// 背景：这台机器的 USB-C 口是 DP 输出，EnumDisplayDevices 能看到
/// DISPLAY2/DISPLAY3，但分辨率是 0×0（没接显示器）。
/// Windows 自带一个 IddCx 间接显示驱动 "Microsoft Remote Display Adapter"，
/// 如果能让它工作，就等于"程序模拟出一个显示器"。
///
/// 用法：MfTest.exe disp
/// </summary>
internal static class DisplayProbe
{
    public static void Run()
    {
        Console.OutputEncoding = Encoding.UTF8;

        Console.WriteLine("=== EnumDisplayDevices ===");
        for (int i = 0; ; i++)
        {
            var dd = new DISPLAY_DEVICE
            {
                cb = Marshal.SizeOf<DISPLAY_DEVICE>(),
                DeviceName = "", DeviceString = "", DeviceID = "", DeviceKey = "",
            };
            if (!EnumDisplayDevices(null, (uint)i, ref dd, 0)) break;

            int w = 0, h = 0, bpp = 0, freq = 0;
            var dm = MakeDevMode();
            if (EnumDisplaySettings(dd.DeviceName, -1, ref dm))
            {
                w = dm.dmPelsWidth; h = dm.dmPelsHeight; bpp = dm.dmBitsPerPel; freq = dm.dmDisplayFrequency;
            }

            Console.WriteLine($"[{i}] {dd.DeviceString} ({dd.DeviceName}) {w}x{h}@{freq} {bpp}bpp " +
                              $"flags=0x{dd.StateFlags:X} id={dd.DeviceID}");

            // 列出这个设备支持的所有模式
            int modeCount = 0;
            for (int m = 0; m < 64; m++)
            {
                var mode = MakeDevMode();
                if (!EnumDisplaySettings(dd.DeviceName, m, ref mode)) break;
                modeCount++;
                if (m < 8 || mode.dmPelsWidth >= 1920)
                    Console.WriteLine($"      模式[{m}] {mode.dmPelsWidth}x{mode.dmPelsHeight}@{mode.dmDisplayFrequency} " +
                                      $"bpp={mode.dmBitsPerPel} flags=0x{mode.dmFields:X}");
            }
            Console.WriteLine($"      共 {modeCount} 个模式");
        }

        Console.WriteLine();
        Console.WriteLine("=== 尝试给未连接的设备设置分辨率（ChangeDisplaySettingsEx）===");
        for (int i = 0; ; i++)
        {
            var dd = new DISPLAY_DEVICE
            {
                cb = Marshal.SizeOf<DISPLAY_DEVICE>(),
                DeviceName = "", DeviceString = "", DeviceID = "", DeviceKey = "",
            };
            if (!EnumDisplayDevices(null, (uint)i, ref dd, 0)) break;

            var cur = MakeDevMode();
            if (EnumDisplaySettings(dd.DeviceName, -1, ref cur) && cur.dmPelsWidth > 0) continue;   // 已经亮着

            Console.WriteLine($"-- 尝试点亮 {dd.DeviceName} ({dd.DeviceString})");

            // 找一个 1920x1080 的模式
            var dm = MakeDevMode();
            bool found = false;
            for (int m = 0; m < 64; m++)
            {
                var cand = MakeDevMode();
                if (!EnumDisplaySettings(dd.DeviceName, m, ref cand)) break;
                if (cand.dmPelsWidth == 1920 && cand.dmPelsHeight == 1080) { dm = cand; found = true; break; }
            }

            if (!found)
            {
                // 没有现成模式就直接写尺寸
                dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL | DM_DISPLAYFREQUENCY;
                dm.dmPelsWidth = 1920;
                dm.dmPelsHeight = 1080;
                dm.dmBitsPerPel = 32;
                dm.dmDisplayFrequency = 60;
            }

            int ret = ChangeDisplaySettingsEx(dd.DeviceName, ref dm, IntPtr.Zero,
                CDS_UPDATEREGISTRY | CDS_RESET, IntPtr.Zero);
            Console.WriteLine($"   ChangeDisplaySettingsEx = {ret} (0 = 成功; 常见错误: 4 失败/8 不支持/87 参数)");
        }
    }

    private static DEVMODE MakeDevMode() => new()
    {
        dmDeviceName = new string('\0', 32),
        dmFormName = new string('\0', 32),
        dmSize = (short)Marshal.SizeOf<DEVMODE>(),
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY;
        public int dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2;
        public int dmPanningWidth, dmPanningHeight;
    }

    private const int DM_BITSPERPEL = 0x00040000;
    private const int DM_PELSWIDTH = 0x00080000;
    private const int DM_PELSHEIGHT = 0x00100000;
    private const int DM_DISPLAYFREQUENCY = 0x00400000;
    private const uint CDS_UPDATEREGISTRY = 0x00000001;
    private const uint CDS_RESET = 0x40000000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string? lpszDeviceName, ref DEVMODE lpDevMode,
        IntPtr hwnd, uint dwflags, IntPtr lParam);
}
