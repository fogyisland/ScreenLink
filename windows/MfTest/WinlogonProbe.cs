using System.Runtime.InteropServices;
using System.Text;

namespace ScreenLink.Windows.Test;

/// <summary>
/// Session 0 中捕获「登录界面」的可行性探针。
///
/// 背景：
///   - Session 0 是 Logon 会话，winlogon.exe 与安全桌面（Secure Desktop）都在其中；
///   - 开机/锁屏后的用户名密码输入框，就是 winlogon 画在安全桌面上的；
///   - 但服务进程位于窗口站 Service-0x0-xxxx$，与 winlogon 的 Winlogon 窗口站隔离。
///
/// 经典手法：显式 OpenWindowStation("Winlogon") → SetProcessWindowStation
///          → OpenDesktop("Default") → SetThreadDesktop → CreateDC("DISPLAY")
///          → BitBlt 即可抓到安全桌面内容。
///
/// 本探针在 Session 0 中实测该链路是否可行。
/// </summary>
internal static class WinlogonProbe
{
    public static int Run(string[] args)
    {
        string outPath = args.Length > 1 ? args[1] : @"C:\ProgramData\ScreenLink\winlogon-probe.txt";

        var sb = new StringBuilder();
        sb.AppendLine($"SessionId = {GetCurrentSessionId()}");
        sb.AppendLine($"UserInteractive = {Environment.UserInteractive}");
        sb.AppendLine($"ProcessWindowStation = {GetProcessWindowStationName()}");
        sb.AppendLine();

        // 1) 枚举所有窗口站
        sb.AppendLine("=== 枚举窗口站 ===");
        List<(string Name, IntPtr Handle)> stations = new();
        EnumWindowStations((namePtr, handle) =>
            {
                stations.Add((ReadObjectName(namePtr), handle));
            return true;
        }, IntPtr.Zero);
        foreach (var (name, _) in stations)
            sb.AppendLine($"  {name}");
        sb.AppendLine();

        // 2) 逐个尝试打开并抓取桌面
        foreach (var (name, _) in stations)
        {
            sb.AppendLine($"=== 尝试窗口站: {name} ===");

            IntPtr hWinSta = OpenWindowStation(name, MAXIMUM_ALLOWED, 0);
            if (hWinSta == IntPtr.Zero)
            {
                sb.AppendLine($"  OpenWindowStation 失败: err={Marshal.GetLastWin32Error()}");
                continue;
            }

            if (!SetProcessWindowStation(hWinSta))
            {
                sb.AppendLine($"  SetProcessWindowStation 失败: err={Marshal.GetLastWin32Error()}");
                CloseWindowStation(hWinSta);
                continue;
            }
            sb.AppendLine("  SetProcessWindowStation: OK");

            // 枚举该窗口站下的桌面
            List<(string Name, IntPtr Handle)> desktops = new();
            EnumDesktops((dnamePtr, dhandle) => { desktops.Add((ReadObjectName(dnamePtr), dhandle)); return true; }, IntPtr.Zero);
            foreach (var (dname, dhandle) in desktops)
                sb.AppendLine($"    桌面: {dname}");

            // 抓取 Default 桌面
            IntPtr hDesk = OpenDesktop("Default", 0, false, DESKTOP_READOBJECTS | DESKTOP_SWITCHDESKTOP);
            if (hDesk == IntPtr.Zero)
            {
                sb.AppendLine($"  OpenDesktop(Default) 失败: err={Marshal.GetLastWin32Error()}");
                CloseWindowStation(hWinSta);
                continue;
            }

            if (!SetThreadDesktop(hDesk))
                sb.AppendLine($"  SetThreadDesktop 失败: err={Marshal.GetLastWin32Error()}");

            // 从该桌面创建 DC 并抓一张
            IntPtr hdc = CreateDC("DISPLAY", null, null, IntPtr.Zero);
            if (hdc == IntPtr.Zero)
            {
                sb.AppendLine($"  CreateDC(DISPLAY) 失败: err={Marshal.GetLastWin32Error()}");
                CloseDesktop(hDesk);
                CloseWindowStation(hWinSta);
                continue;
            }

            int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
            IntPtr memDc = CreateCompatibleDC(hdc);
            IntPtr bmp = CreateCompatibleBitmap(hdc, w, h);
            IntPtr old = SelectObject(memDc, bmp);

            bool ok = BitBlt(memDc, 0, 0, w, h, hdc, 0, 0, SRCCOPY | CAPTUREBLT);
            sb.AppendLine($"  BitBlt {w}x{h} -> {(ok ? "OK" : $"失败 err={Marshal.GetLastWin32Error()}")}");

            if (ok)
            {
                var info = new BITMAPINFO
                {
                    biSize = Marshal.SizeOf<BITMAPINFO>(),
                    biWidth = w,
                    biHeight = -h,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0,
                };
                var buf = new byte[w * h * 4];
                int lines = GetDIBits(memDc, bmp, 0, (uint)h, buf, ref info, DIB_RGB_COLORS);
                sb.AppendLine($"  GetDIBits -> {lines} 行");
                if (lines > 0)
                {
                    long sum = 0; int step = Math.Max(1, (w * h) / 20000); int c = 0;
                    for (int i = 0; i < w * h; i += step) { sum += buf[i]; c++; }
                    double avg = c > 0 ? (double)sum / c : 0;
                    sb.AppendLine($"  平均亮度 = {avg:F1}{(avg < 4 ? "  (全黑)" : "  (有内容!)")}");
                }
            }

            SelectObject(memDc, old);
            DeleteObject(bmp);
            DeleteDC(memDc);
            DeleteDC(hdc);
            CloseDesktop(hDesk);
            CloseWindowStation(hWinSta);
            sb.AppendLine();
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllText(outPath, sb.ToString());
        }
        catch { }

        Console.WriteLine(sb.ToString());
        return 0;
    }

    // ---------- Win32 ----------

    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const uint DESKTOP_READOBJECTS = 0x0001;
    private const uint DESKTOP_SWITCHDESKTOP = 0x0100;
    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const int DIB_RGB_COLORS = 0;

    /// <summary>读取 USEROBJECT 名字（EnumWindowStations 回调传的是指针）。</summary>
    private static string ReadObjectName(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return "(null)";
        try
        {
            int len = 0;
            while (len < 512 && Marshal.ReadInt16(ptr, len) != 0) len += 2;
            if (len == 0) return "(empty)";
            return Marshal.PtrToStringUni(ptr, len) ?? "(?)";
        }
        catch { return "(err)"; }
    }

    private delegate bool EnumWindowStationProc(IntPtr name, IntPtr handle);
    private delegate bool EnumDesktopProc(IntPtr name, IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumWindowStations(EnumWindowStationProc cb, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumDesktops(EnumDesktopProc cb, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenWindowStation(string name, uint flags, uint inherit);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessWindowStation(IntPtr hWinSta);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenDesktop(string name, uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesk);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(IntPtr hObj, int index, byte[] info, int len, out int returnLen);

    private const int UOI_NAME = 2;

    private static string GetProcessWindowStationName()
    {
        try
        {
            IntPtr h = GetProcessWindowStation();
            if (h == IntPtr.Zero) return "(unknown)";
            var buf = new byte[512];
            if (GetUserObjectInformationW(h, UOI_NAME, buf, buf.Length, out _))
                return System.Text.Encoding.Unicode.GetString(buf).TrimEnd('\0');
        }
        catch { }
        return "(unknown)";
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseWindowStation(IntPtr h);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr h);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDC(string driver, string? device, string? spec, IntPtr param);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);

    [DllImport("gdi32.dll", EntryPoint = "GetDIBits", SetLastError = true)]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFO info, uint usage);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public int biClrUsed, biClrImportant;
    }

    [DllImport("kernel32.dll")] private static extern uint ProcessIdToSessionId(uint pid, out uint sid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();

    private static int GetCurrentSessionId()
    {
        uint sid;
        return ProcessIdToSessionId(GetCurrentProcessId(), out sid) == 0 ? -1 : (int)sid;
    }

}
