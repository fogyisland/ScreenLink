using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ScreenLink.Windows.Core.Capture;

/// <summary>
/// Win32 互操作：窗口枚举、屏幕捕获、坐标转换、鼠标注入。
/// 全部使用 P/Invoke，避免额外的 NuGet 依赖。
/// </summary>
public static class Win32
{
    // ---------- 窗口枚举 ----------

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);


    /// <summary>
    /// 按**设备名**创建显示设备 DC（CreateDC("DISPLAY", "\\.\DISPLAY105")）。
    ///
    /// 它直接映射显示驱动自己的帧缓冲，**不经过 DWM 合成** ——
    /// 对 IddCx 虚拟显示器来说，这条路可能比屏幕 DC 快很多。
    /// </summary>
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateDCW(string lpDriverName, string? lpDeviceName, IntPtr lpDevAttr, IntPtr lpSecurityAttributes);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_LAYERED = 0x00080000;
    private const int DWMWA_CLOAKED = 14;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    /// <summary>
    /// 判断窗口是否为不可见的 DWM 隐藏（Cloaked）窗口，或点击穿透的透明覆盖层
    /// （如 NVIDIA GeForce Overlay / 游戏 HUD / 录屏覆盖层）。
    /// 抓取这类窗口只会得到全黑画面。
    /// </summary>
    public static bool IsOverlayOrCloakedWindow(IntPtr hWnd)
    {
        try
        {
            if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;
        }
        catch { /* 忽略非 DWM 环境 */ }

        int exStyle = GetWindowLong(hWnd, GWL_EXSTYLE);
        // 透明 + 点击穿透（典型全屏 GPU 覆盖层，如 NVIDIA GeForce Overlay）
        if ((exStyle & WS_EX_TRANSPARENT) != 0 && (exStyle & WS_EX_LAYERED) != 0)
            return true;

        return false;
    }

    /// <summary>窗口是否仍然存在。</summary>
    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    /// <summary>当前前台窗口句柄。</summary>
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, char[] lpString, int nMaxCount);

    /// <summary>取窗口标题（诊断用）。</summary>
    public static string GetWindowTitle(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return "(无)";
        try
        {
            int len = GetWindowTextLength(hWnd);
            if (len <= 0) return "(空)";
            var sb = new char[len + 1];
            GetWindowText(hWnd, sb, sb.Length);
            return new string(sb, 0, len);
        }
        catch { return "(异常)"; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll")]
    public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    public static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    // ---------- 鼠标光标采集（补全 DXGI 桌面复制与 GDI BitBlt 缺失的硬件光标） ----------

    public const int CURSOR_SHOWING = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    public struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [DllImport("user32.dll")]
    public static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    public static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    public static extern int GetObjectBitmap(IntPtr hObject, int cbBuffer, out BITMAP lpvObject);

    // ---------- 高精度系统定时器（1 ms，避免 Thread.Sleep / Task.Delay 默认 15.6 ms 量化拖垮帧率） ----------

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeEndPeriod(uint uPeriod);

    public static void BeginHighResTimer()
    {
        try { timeBeginPeriod(1); } catch { }
    }

    public static void EndHighResTimer()
    {
        try { timeEndPeriod(1); } catch { }
    }

    // ---------- 屏幕 ----------

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X, Y;
    }

    // ---------- GDI 捕获 ----------

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    /// <summary>
    /// 取包含指定屏幕坐标的那块显示器的 **DC**。
    ///
    /// 用它而不是 <c>GetDC(NULL)</c>：后者是**整个虚拟屏幕**的 DC，
    /// 多显示器（尤其是有远程显示适配器时）BitBlt 会让 DWM 先把
    /// **所有显示器合成一整张**再取，慢得离谱
    /// （实测 36 ms，而直接取目标显示器只要 ~5 ms）。
    ///
    /// <c>EnumDisplayMonitors</c> 回调里给的 hdcMonitor 就是那块显示器自己的 DC，
    /// 拿来直接 BitBlt 即可（不用 ReleaseDC）。
    /// </summary>
    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lrcMonitor, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    /// <summary>
    /// 找到包含 (x, y) 的那块显示器，返回它的 DC（失败返回 0）。
    /// </summary>
    public static IntPtr FindMonitorDC(int x, int y)
    {
        IntPtr found = IntPtr.Zero;

        try
        {
            MonitorEnumProc cb = (IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lrcMonitor, IntPtr lParam) =>
            {
                try
                {
                    if (lrcMonitor != IntPtr.Zero)
                    {
                        var r = Marshal.PtrToStructure<RECT>(lrcMonitor);
                        if (x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom)
                        {
                            found = hdcMonitor;
                            return false;   // 找到了，停
                        }
                    }
                }
                catch { /* 忽略 */ }
                return true;                // 继续找
            };

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
        }
        catch
        {
            found = IntPtr.Zero;
        }

        return found;
    }

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindowDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    /// <summary>
    /// 创建 DIB section —— 拿到一块**可以直接写像素**的内存。
    ///
    /// 比 CreateCompatibleBitmap + GetDIBits 快一整帧：
    /// 后者要先 BitBlt 进 DDB，再由 GetDIBits 做一次 DDB→DIB 转换拷贝；
    /// 前者 BitBlt 直接落在我们自己的像素内存里。
    /// 2048×1216×4 = 10 MB/帧，30 fps 就是每秒省 300 MB 的内存搬运。
    /// （TigerVNC 的 DeviceFrameBuffer 就是这么做的。）
    /// </summary>
    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi,
        uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int w, int h,
                                     IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport("gdi32.dll")]
    public static extern bool GetObject(IntPtr hObject, int nSize, out BITMAPINFO lpObject);

    [DllImport("gdi32.dll", EntryPoint = "GetDIBits")]
    public static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines,
                                       byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFO
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public int biClrUsed, biClrImportant;
    }

    public const int SRCCOPY = 0x00CC0020;
    public const int CAPTUREBLT = 0x40000000;
    public const int DIB_RGB_COLORS = 0;
    public const uint PW_CLIENTONLY = 0x1;
    public const uint PW_RENDERFULLCONTENT = 0x2;

    // ---------- 鼠标注入（备选路径：直接发窗口消息） ----------

    public const int WM_MOUSEMOVE = 0x0200;

    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_LBUTTONUP = 0x0202;
    public const int WM_RBUTTONDOWN = 0x0204;
    public const int WM_RBUTTONUP = 0x0205;
    public const int WM_MOUSEWHEEL = 0x020A;
    public const int WM_CHAR = 0x0102;
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_KEYUP = 0x0101;
    public const int MK_LBUTTON = 0x0001;
    public const int MK_RBUTTON = 0x0002;

    public const uint CWP_SKIPINVISIBLE = 0x0001;
    public const uint CWP_ALL = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr ChildWindowFromPointEx(IntPtr hwndParent, POINT ptClient, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool ScreenToClient(IntPtr hWnd, ref POINT point);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetCursorPos(int x, int y);

    /// <summary>
    /// 读取当前鼠标指针的位置（虚拟桌面坐标）。
    ///
    /// 用来**验证注入是否真的落到了想去的地方**：
    /// SendInput 返回非 0 只说明事件进了输入队列，不代表光标真的在那儿。
    /// 用户反馈"点输入框总是差一点"时，这一行的偏差值能直接指认是
    /// 注入偏了，还是上游的坐标换算就错了。
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetCursorPos(out POINT p);

    // ---------- 键盘注入 ----------

    public const int INPUT_KEYBOARD = 1;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const uint KEYEVENTF_UNICODE = 0x0004;
    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }


    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    /// <summary>老式按键注入（走的是同一条输入队列，但行为有时和 SendInput 不同）。</summary>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    public const int INPUT_MOUSE = 0;
    public const uint MOUSEEVENTF_MOVE = 0x0001;
    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    public const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    /// <summary>滚轮（<c>mouseData</c> 里放的是 WHEEL_DELTA 的整数倍，一格 = 120）。</summary>
    public const uint MOUSEEVENTF_WHEEL = 0x0800;

    /// <summary>滚轮一格的 <c>mouseData</c> 值。</summary>
    public const int WHEEL_DELTA = 120;

    // ---------- 窗口信息 ----------

    public const int SM_CXSCREEN = 0;
    public const int SM_CYSCREEN = 1;
    public const int SM_CXVIRTUALSCREEN = 78;
    public const int SM_CYVIRTUALSCREEN = 79;
    public const int SM_XVIRTUALSCREEN = 76;
    public const int SM_YVIRTUALSCREEN = 77;

    /// <summary>启用 Per-Monitor DPI 感知，避免高分屏下坐标错位。</summary>
    public static void EnablePerMonitorDpi()
    {
        try
        {
            // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
            SetProcessDpiAwarenessContext(new IntPtr(-4));
        }
        catch { /* 旧系统忽略 */ }
    }

    // ---------- 显示器枚举 ----------

    /// <summary>DISPLAY_DEVICE 结构。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    public const int DD_GETDEVICELIST = 0x00000001;
    public const int ATTACH_TO_DESKTOP = 0x00000010;

    /// <summary>DISPLAY_DEVICE.StateFlags：设备已连接到桌面。</summary>
    public const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x1;
    /// <summary>DISPLAY_DEVICE.StateFlags：主显示器。</summary>
    public const int DISPLAY_DEVICE_PRIMARY_DEVICE = 0x4;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool EnumDisplayDevices(
        string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool EnumDisplaySettings(
        string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DEVMODE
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

    public const int DM_POSITION = 0x00000020;
    public const int DM_PELSWIDTH = 0x00080000;
    public const int DM_PELSHEIGHT = 0x00100000;

    // ---------- 安全注意序列（Ctrl+Alt+Del） ----------

    /// <summary>
    /// 锁定当前进程所在的会话（切到安全桌面 → 显示用户名/密码登录界面）。
    ///
    /// 这是"从平板远程登录工位机器"的关键一步：
    /// 桌面变黑 → 换成登录界面 → 采集线程切到输入桌面（Winlogon 的安全桌面）
    /// → 平板上就能看到用户名/密码输入框，直接在上面输入密码登录。
    ///
    /// 注意和 `SendSAS` 的区别：
    ///   * `LockWorkStation()` → **登录界面**（用户名/密码）
    ///   * `SendSAS(TRUE)`    → **安全选项菜单**（切换用户/注销/任务管理器）
    /// 用户要的是前者，所以 CAD 按钮优先用这个。
    ///
    /// 只能在**目标会话内**的进程上调用（它锁的是调用者所在的会话）。
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool LockWorkStation();

    /// <summary>物理控制台会话 id（0xFFFFFFFF = 没有控制台会话）。</summary>
    [DllImport("kernel32.dll")]
    public static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, uint sessionId,
        int infoClass, out IntPtr buffer, ref int bytesReturned);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    /// <summary>
    /// 会话里的登录用户名；没有登录用户返回空串。
    /// 用来判断"控制台会话里有没有人在用" ——
    /// 有人在用的时候**绝不能**自动锁屏（会打断人家工作）。
    /// </summary>
    public static string GetSessionUserName(int sessionId)
    {
        if (sessionId <= 0) return "";
        IntPtr buffer = IntPtr.Zero;
        try
        {
            int bytes = 0;
            if (WTSQuerySessionInformation(IntPtr.Zero, (uint)sessionId, 5 /*WTSUserName*/,
                    out buffer, ref bytes) && buffer != IntPtr.Zero)
            {
                return Marshal.PtrToStringUni(buffer) ?? "";
            }
        }
        catch { }
        finally { if (buffer != IntPtr.Zero) LocalFree(buffer); }
        return "";
    }

    /// <summary>当前进程所在会话 id。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    /// <summary>当前进程所在的会话 id（-1 = 取不到）。</summary>
    public static int GetCurrentSessionId()
    {
        uint sid;
        return ProcessIdToSessionId((uint)Environment.ProcessId, out sid) ? (int)sid : -1;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string lpLibFileName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    private delegate bool SendSASDelegate(bool asUser);

    /// <summary>
    /// 发送 Ctrl+Alt+Del（Secure Attention Sequence）。
    ///
    /// 走 `sas.dll!SendSAS`：
    ///   * `asUser = true`  → SAS 送到**调用进程所在会话**的当前桌面；
    ///     会话被锁定时送到的就是安全桌面（Winlogon），会弹出安全选项界面；
    ///   * `asUser = false` → SAS 送到**物理控制台会话**；
    ///     **只有 Session 0 的 SYSTEM 进程能这么用**（TigerVNC 的服务模式
    ///     就是这么做的：VNCServerService 收到 CAD 请求后调 `SendSAS(FALSE)`）。
    ///
    /// 为什么不用 `SendInput` 拼 Ctrl+Alt+Del：
    /// 这个序列被内核的 SAS 过滤器拦着，普通注入根本送不进去。
    ///
    /// 另外 Windows 11 24H2 起有 `SoftwareSASGeneration` 策略，
    /// 策略禁止时软件生成的 SAS 会被忽略 —— 返回值仍然是 true，
    /// 所以调用方最好配合屏幕是否有变化来判断。
    /// </summary>
    public static bool SendSecureAttentionSequence(bool asUser, out string detail)
    {
        detail = "";

        try
        {
            IntPtr sas = LoadLibrary("sas.dll");
            if (sas == IntPtr.Zero)
            {
                detail = $"LoadLibrary(sas.dll) 失败 err={Marshal.GetLastWin32Error()}";
                return false;
            }

            IntPtr proc = GetProcAddress(sas, "SendSAS");
            if (proc == IntPtr.Zero)
            {
                detail = "sas.dll 里没有 SendSAS";
                return false;
            }

            var send = (SendSASDelegate)Marshal.GetDelegateForFunctionPointer(proc, typeof(SendSASDelegate));
            bool ok = send(asUser);
            detail = ok
                ? $"SendSAS({(asUser ? "TRUE=本会话" : "FALSE=控制台会话")}) 已发送"
                : $"SendSAS 失败 err={Marshal.GetLastWin32Error()}";
            return ok;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    // ---------- 窗口站 / 桌面 ----------

    [DllImport("user32.dll")]
    public static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll")]
    public static extern IntPtr GetThreadDesktop();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(IntPtr hObj, int index, byte[] info, int len, out int returnLen);

    private const int UOI_NAME = 2;

    /// <summary>
    /// 当前线程所在桌面的名字。
    ///
    /// 诊断用：跨会话启动的进程如果桌面不对，
    /// GetDC(NULL) 拿到的 DC 就不是真正的显示设备 DC，BitBlt 会失败。
    /// </summary>
    public static string GetThreadDesktopName()
    {
        IntPtr h = GetThreadDesktop();
        if (h == IntPtr.Zero) return "(unknown)";
        string name = GetUserObjectName(h);
        return name.Length > 0 ? name : "(unknown)";
    }

    /// <summary>取窗口站/桌面对象的名字（失败返回空串）。</summary>
    private static string GetUserObjectName(IntPtr hObj)
    {
        try
        {
            if (hObj == IntPtr.Zero) return "";
            var buf = new byte[512];
            if (GetUserObjectInformationW(hObj, UOI_NAME, buf, buf.Length, out _))
                return System.Text.Encoding.Unicode.GetString(buf).TrimEnd('\0');
        }
        catch { }
        return "";
    }

    /// <summary>当前线程所在桌面的名字。</summary>
    public static string GetProcessWindowStationName()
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

    public const uint MAXIMUM_ALLOWED = 0x02000000;
    private const uint DESKTOP_READOBJECTS = 0x0001;
    private const uint DESKTOP_WRITEOBJECTS = 0x0100;
    private const uint DESKTOP_SWITCHDESKTOP = 0x0100;
    private const uint DESKTOP_CREATEWINDOW = 0x0200;

    /// <summary>
    /// 打开输入桌面时依次尝试的访问掩码。
    ///
    /// **踩过的坑**：经典写法
    /// `DESKTOP_READOBJECTS|DESKTOP_WRITEOBJECTS|DESKTOP_SWITCHDESKTOP`
    /// 在**服务/代理进程**里会直接 `ACCESS_DENIED (5)`。
    ///
    /// 原因：`DESKTOP_SWITCHDESKTOP` 和 `DESKTOP_WRITEOBJECTS` 是**同一个位**（0x100），
    /// 没法只要后者；而"切换桌面"这个权限只有交互式用户（和窗口站属主）才有。
    /// 于是非交互进程被拒 —— **采集线程从来没成功切到输入桌面**，
    /// 会话锁屏后抓到的还是锁屏前的旧桌面（看不到用户名/密码界面）。
    ///
    /// 逐级放宽就能打开：先要基本读写，实在不行只要读权限。
    ///
    /// ⚠️ 第一档必须是 **MAXIMUM_ALLOWED**：它给的是"调用者被允许的全部权限"，
    /// 包括 `DESKTOP_SWITCHDESKTOP`（切换桌面的能力）。
    /// 而 `SWITCHDESKTOP` 和 `WRITEOBJECTS` 是同一个位（0x100），
    /// 单独指定 `READOBJECTS|WRITEOBJECTS` 拿不到切换权限 ——
    /// 注入时输入队列不跟着走，SendInput 就会返回 ACCESS_DENIED。
    /// </summary>
    private static readonly uint[] InputDesktopAccess =
    {
        MAXIMUM_ALLOWED,
        DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS | DESKTOP_CREATEWINDOW,
        DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS,
        DESKTOP_READOBJECTS,
    };

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenWindowStation(string name, uint flags, uint inherit);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessWindowStation(IntPtr hWinSta);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenDesktop(string name, uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesk);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// 关闭桌面句柄（<see cref="OpenDesktop"/> / <see cref="OpenInputDesktop"/> 的产物）。
    ///
    /// ⚠️ **桌面句柄不能用 CloseHandle 关！**（2026-12-13 实测）
    ///    桌面 / 窗口站是 USER 对象，归 user32 的句柄表管，只能用
    ///    <c>CloseDesktop</c> / <c>CloseWindowStation</c> 释放。
    ///    `CloseHandle` 传桌面句柄会返回 **FALSE（err=6 = ERROR_INVALID_HANDLE）**
    ///    并且**句柄不会被释放** —— 而且是"静默失败"：没有异常、没有日志。
    ///
    ///    实测（300 次循环）：
    ///      * OpenInputDesktop + CloseHandle  → 句柄 +300（**全泄漏**）
    ///      * OpenInputDesktop + CloseDesktop → 句柄 +0
    ///
    ///    这条曾经让 Agent 每秒漏 10 个句柄（2 个采集线程 × 每 200ms 一次
    ///    `IsSecureDesktop()`），一小时 3.6 万个，长时间推流必然耗尽句柄。
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesk);

    /// <summary>
    /// 关闭窗口站句柄（<see cref="OpenWindowStation"/> 的产物）。
    ///
    /// ⚠️ 同上：必须用这个，不能用 `CloseHandle`。
    ///    （窗口站句柄在实测里 CloseHandle 恰好也能关掉，但那是未定义行为 ——
    ///      它本质上是 USER 对象，官方 API 是 CloseWindowStation。）
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseWindowStation(IntPtr hWinSta);

    /// <summary>
    /// 查询会话的连接状态（WTSConnectState）。
    ///
    /// 重要：**RDP 会话一旦断开**，Windows 会把该会话的输入桌面切换到
    /// 安全桌面（Winlogon），此时普通进程的 SendInput 会一律返回
    /// ACCESS_DENIED —— 触摸回传在这个状态下必然无效。
    /// 状态：0=活动 1=已连接 2=连接查询 3=影子 4=已断开 5=空闲 6=监听
    /// </summary>
    public static string GetSessionState(int sessionId)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            int bytes = 0;
            if (WTSQuerySessionInformationW(IntPtr.Zero, (uint)sessionId, 8 /*WTSConnectState*/,
                    out buffer, ref bytes) && buffer != IntPtr.Zero)
            {
                int state = Marshal.ReadInt32(buffer);
                return state switch
                {
                    0 => "活动",
                    1 => "已连接",
                    2 => "连接查询",
                    3 => "影子",
                    4 => "已断开",
                    5 => "空闲",
                    6 => "监听",
                    _ => $"未知({state})",
                };
            }
        }
        catch { }
        finally { if (buffer != IntPtr.Zero) LocalFree(buffer); }
        return "未知";
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass,
        out IntPtr buffer, ref int bytesReturned);

    /// <summary>
    /// 把当前**进程**绑定到指定窗口站的指定桌面。
    ///
    /// 用途：抓 Session 0（服务会话）里的窗口。
    /// 服务默认跑在非交互窗口站（Service-0x0-3e7$），
    /// 必须显式切到 Session 0 的 WinSta0\Default 才能抓到画面。
    ///
    /// 步骤（老牌 VNC 服务的标准做法）：
    ///   OpenWindowStation → SetProcessWindowStation → OpenDesktop → SetThreadDesktop
    ///
    /// 注意：Session 0 没有物理显卡输出（无 DWM），
    /// 所以 DXGI Desktop Duplication 在这里不可用，必须用 GDI 采集。
    /// </summary>
    public static bool AttachToWindowStationAndDesktop(string station, string desktop, out string detail)
    {
        detail = "";

        try
        {
            // 注意参数顺序：OpenWindowStation(name, dwFlags, dwDesiredAccess)
            // dwFlags 必须是 0(FALSE)，权限放在第三个参数 ——
            // 传错会直接 ACCESS_DENIED。
            IntPtr hWinSta = OpenWindowStation(station, 0, MAXIMUM_ALLOWED);
            if (hWinSta == IntPtr.Zero)
            {
                detail = $"OpenWindowStation(\"{station}\") 失败 err={Marshal.GetLastWin32Error()}";
                return false;
            }

            if (!SetProcessWindowStation(hWinSta))
            {
                detail = $"SetProcessWindowStation 失败 err={Marshal.GetLastWin32Error()}";
                CloseWindowStation(hWinSta);
                return false;
            }

            IntPtr hDesk = OpenDesktop(desktop, 0, false, MAXIMUM_ALLOWED);
            if (hDesk == IntPtr.Zero)
            {
                detail = $"OpenDesktop(\"{desktop}\") 失败 err={Marshal.GetLastWin32Error()}";
                CloseWindowStation(hWinSta);
                return false;
            }

            if (!SetThreadDesktop(hDesk))
            {
                detail = $"SetThreadDesktop 失败 err={Marshal.GetLastWin32Error()}";
                CloseDesktop(hDesk);
                CloseWindowStation(hWinSta);
                return false;
            }

            detail = $"已绑定到 {station}\\{desktop}" +
                     $"（窗口站 {GetProcessWindowStationName()}）";
            CloseDesktop(hDesk);
            CloseWindowStation(hWinSta);
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 把当前线程切到**当前会话的指定桌面**（不是输入桌面）。
    ///
    /// 与 AttachToWindowStationAndDesktop 的区别：
    ///   - 那个函数切的是**进程**的窗口站（用来进 Session 0 的 WinSta0）；
    ///   - 这个函数只切**线程的桌面**，窗口站保持不变。
    ///
    /// 用途：控制台会话被锁定时，输入桌面是 Winlogon 的安全桌面（锁屏），
    /// 而用户会话的 WinSta0\Default 里还留着最后一帧桌面画面。
    /// 需要"投用户桌面最后一帧"时用这个。
    ///
    /// 注意：窗口站名 "WinSta0" 是在**当前会话**里解析的，
    /// 所以必须先让进程本身就在目标会话里。
    /// </summary>
    public static bool AttachThreadToSessionDesktop(string station, string desktop, out string detail)
    {
        detail = "";

        try
        {
            IntPtr hWinSta = OpenWindowStation(station, 0, MAXIMUM_ALLOWED);
            if (hWinSta == IntPtr.Zero)
            {
                detail = $"OpenWindowStation(\"{station}\") 失败 err={Marshal.GetLastWin32Error()}";
                return false;
            }

            IntPtr hDesk = OpenDesktop(desktop, 0, false, MAXIMUM_ALLOWED);
            if (hDesk == IntPtr.Zero)
            {
                detail = $"OpenDesktop(\"{desktop}\") 失败 err={Marshal.GetLastWin32Error()}";
                CloseWindowStation(hWinSta);
                return false;
            }

            bool ok = SetThreadDesktop(hDesk);
            detail = ok
                ? $"已切到 {station}\\{desktop}（窗口站 {GetProcessWindowStationName()}）"
                : $"SetThreadDesktop 失败 err={Marshal.GetLastWin32Error()}";

            CloseDesktop(hDesk);
            CloseWindowStation(hWinSta);
            return ok;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    /// <summary>当前线程所在桌面的句柄（用于判断桌面有没有换）。</summary>
    public static IntPtr CurrentThreadDesktop() => GetThreadDesktop();

    /// <summary>
    /// 当前会话是不是停在 **Winlogon 的安全桌面**（锁屏 / 登录界面）。
    ///
    /// 判据：**输入桌面的名字**。
    ///   - "Default"  → 用户已登录并解锁，就是普通桌面
    ///   - "Winlogon" → 安全桌面（登录界面/锁屏画在这里）
    ///
    /// 之前用的是"当前线程的桌面句柄 ≠ OpenDesktop("Default") 的句柄"。
    /// 那个判据有两个毛病：
    ///   1. 依赖**调用线程**在哪个桌面上 —— 状态上报线程和采集线程
    ///      可能不在同一个桌面，结果时对时错，状态在"正常桌面/登录界面"之间乱翻。
    ///   2. `OpenDesktop("Default", ..., DESKTOP_READOBJECTS)` 在
    ///      SYSTEM 令牌下经常 ACCESS_DENIED，打不开就直接"当成不是安全桌面" ——
    ///      于是明明停在登录界面，却被判成正常桌面。
    ///
    /// 现在直接看输入桌面的名字，与调用线程无关，也不需要额外权限。
    /// </summary>
    /// <remarks>
    /// ⚠️ **判不出来的时候一律返回 true（保守地当作安全桌面）**。
    ///
    ///    这个方法以前在两处失败时都返回 false（"不是安全桌面"）：
    ///      * 打不开输入桌面（<c>OpenInputDesktop</c> 返回 0）；
    ///      * 抛异常。
    ///
    ///    而"判错成不是安全桌面"正是 <c>docs/SERVICE-ARCHITECTURE.md</c> 记录的那次
    ///    **40 多分钟断链**的唯一触发条件：黑帧 → 误判非安全桌面 → 切去抓 LogonUI 窗口
    ///    → 一帧都发不出去。宁可少切窗口，也不能切到 LogonUI 上去。
    ///
    ///    想知道"到底是判不出来、还是真的在安全桌面"，用
    ///    <see cref="TryIsSecureDesktop"/> —— 它把"未知"单独报出来，
    ///    调用方（比如 <c>ScreenCapture.IsOnSecureDesktop</c>）就能改用别的办法判断，
    ///    而不是被一个硬编码的 true/false 误导。
    /// </remarks>
    public static bool IsSecureDesktop() => TryIsSecureDesktop(out bool secure) ? secure : true;

    /// <summary>
    /// 判断输入桌面是不是安全桌面。返回值表示**有没有判出来**：
    /// <c>true</c> = 判出来了，结果在 <paramref name="isSecure"/>；
    /// <c>false</c> = **判不出来**（打不开句柄 / 读不到名字 / 抛异常）。
    /// </summary>
    public static bool TryIsSecureDesktop(out bool isSecure)
    {
        isSecure = false;
        IntPtr h = IntPtr.Zero;
        try
        {
            foreach (uint access in InputDesktopAccess)
            {
                h = OpenInputDesktop(0, false, access);
                if (h != IntPtr.Zero) break;
            }
            if (h == IntPtr.Zero) return false;   // 判不出来

            string name = GetUserObjectName(h);
            if (name.Length > 0)
            {
                isSecure = !name.Equals("Default", StringComparison.OrdinalIgnoreCase);
                return true;
            }

            // 名字读不出来 → 退回句柄比较
            IntPtr def = OpenDesktop("Default", 0, false, MAXIMUM_ALLOWED);
            if (def == IntPtr.Zero) return false;   // 判不出来
            bool same = h == def;
            CloseDesktop(def);   // ⚠️ 不能用 CloseHandle（桌面句柄，会静默泄漏）
            isSecure = !same;
            return true;
        }
        catch
        {
            // 判不出来 —— 别在这里猜，见上面 IsSecureDesktop 的 remarks
            return false;
        }
        finally
        {
            // ⚠️ **必须是 CloseDesktop**。
            //
            //    这里以前是 `CloseHandle(h)` —— 对桌面句柄**永远失败**（err=6），
            //    句柄既不释放也不报错。而这个方法在采集线程里**每 200ms 调一次**
            //    （2 个线程 → 每秒 10 个句柄），实测一小时泄漏 3.6 万个句柄，
            //    Agent 的 HandleCount 从 3.8k 涨到 17k 只用了十几分钟。
            //    而 CloseHandle 是静默失败，日志里一点痕迹都没有。
            if (h != IntPtr.Zero) CloseDesktop(h);
        }
    }

    /// <summary>
    /// 当前前台窗口所属的进程名（小写，不带扩展名）。
    ///
    /// 用来判断"现在是不是停在 Windows 登录界面"：
    /// 登录界面的窗口属于 LogonUI.exe / CredentialUIBroker.exe，
    /// 比按窗口标题猜（标题里带"登录"的应用窗口会误判）可靠得多。
    /// </summary>
    public static string GetForegroundProcessName()
    {
        try
        {
            return GetWindowProcessName(GetForegroundWindow());
        }
        catch { }
        return "";
    }

    /// <summary>
    /// 取窗口所属的进程名（小写，不带扩展名）。取不到返回空串。
    /// </summary>
    public static string GetWindowProcessName(IntPtr hWnd)
    {
        try
        {
            if (hWnd == IntPtr.Zero) return "";

            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0) return "";

            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return "";

            try
            {
                var sb = new System.Text.StringBuilder(512);
                int len = sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref len))
                {
                    string path = sb.ToString();
                    int slash = path.LastIndexOf('\\');
                    string file = slash >= 0 ? path[(slash + 1)..] : path;
                    int dot = file.LastIndexOf('.');
                    if (dot > 0) file = file[..dot];
                    return file.ToLowerInvariant();
                }
            }
            finally
            {
                CloseHandle(h);
            }
        }
        catch { }
        return "";
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint flags,
        System.Text.StringBuilder exeName, ref int size);

    /// <summary>
    /// CredentialTyper.exe 的路径（UI Automation 填登录密码用）。
    ///
    /// 装在程序目录旁边，由安装脚本用 Windows 自带的 csc.exe 编译
    /// （.NET Framework 4.x，UIAutomationClient 在 WPF 目录里，Windows 必带）。
    /// </summary>
    public static string CredentialTyperPath =>
        Path.Combine(AppContext.BaseDirectory, "CredentialTyper.exe");

    // ---------- 远程登录（绕过安全桌面） ----------

    /// <summary>EWX_LOGOFF：注销当前会话（回到登录界面）。</summary>
    private const uint EWX_LOGOFF = 0x00000004;

    /// <summary>
    /// 注销当前所在的会话。
    ///
    /// 用法：先在注册表里写好 AutoAdminLogon（用户名/密码），
    /// 再注销会话 —— 会话回到登录界面时，Windows 会**立刻自动登录**，
    /// 于是控制台会话里就有了登录用户：桌面开始渲染、输入也能注入了。
    ///
    /// 这是**不需要驱动、不需要凭据提供程序**的远程登录办法：
    /// 全部由 Windows 自己的机制完成。
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool ExitWindowsEx(uint flags);

    /// <summary>注销当前会话（会杀掉会话里的所有进程，包括我们自己）。</summary>
    public static bool LogoffCurrentSession() => ExitWindowsEx(EWX_LOGOFF);

    /// <summary>
    /// 写自动登录配置（AutoAdminLogon）。
    ///
    /// 注意：密码是明文存注册表的。登录成功后应当立即删除
    /// （见 <see cref="ClearAutoLogon"/>）。
    /// </summary>
    public static bool WriteAutoLogon(string userName, string password, string domain)
    {
        try
        {
            const string key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key, writable: true);
            if (k is null) return false;

            k.SetValue("AutoAdminLogon", "1");
            k.SetValue("DefaultUserName", userName);
            k.SetValue("DefaultPassword", password);
            k.SetValue("DefaultDomainName", domain ?? Environment.MachineName);
            return true;
        }
        catch { return false; }
    }

    /// <summary>清除自动登录配置（登录成功后调用，避免明文密码长期留在注册表）。</summary>
    public static void ClearAutoLogon()
    {
        try
        {
            const string key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key, writable: true);
            if (k is null) return;
            foreach (string name in new[] { "AutoAdminLogon", "DefaultUserName", "DefaultPassword", "DefaultDomainName" })
            {
                if (k.GetValue(name) is not null) k.DeleteValue(name, throwOnMissingValue: false);
            }
        }
        catch { }
    }

    /// <summary>
    /// 开启"软件生成 SAS"策略。
    ///
    /// 没有这条策略时，`SendSAS(FALSE)` **返回成功但没有效果** ——
    /// Windows 默认只允许物理键盘产生安全注意序列。
    ///
    /// 路径：HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System
    /// 值：SoftwareSASGeneration = 3（允许服务和应用程序生成 SAS）
    /// </summary>
    public static bool EnableSoftwareSas()
    {
        try
        {
            const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
            using var k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(key);
            if (k is null) return false;
            k.SetValue("SoftwareSASGeneration", 3, Microsoft.Win32.RegistryValueKind.DWord);
            return true;
        }
        catch { return false; }
    }

    /// <summary>LOGON32_LOGON_INTERACTIVE：交互式登录（会创建 logon session）。</summary>
    private const uint LOGON32_LOGON_INTERACTIVE = 2;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LogonUser(string lpszUsername, string lpszDomain,
        string lpszPassword, uint dwLogonType, out IntPtr phToken, IntPtr pLogonInfo);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess,
        IntPtr tokenAttributes, int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateToken(IntPtr existingToken, IntPtr tokenAttributes,
        out IntPtr newToken);

    /// <summary>
    /// 用用户名/密码直接换出一个用户令牌（相当于替用户登录一次）。
    ///
    /// 这是**绕过安全桌面**的唯一办法：
    /// - 安全桌面不接受注入的键盘（SendInput → ACCESS_DENIED）；
    /// - 凭据界面是 XAML 的，UI Automation 看不到它的控件；
    /// - 但 `LogonUser` 是**正当的登录 API** —— 它会创建 logon session，
    ///   拿到令牌之后我们就能在目标会话里以该用户启动桌面。
    ///
    /// 注意：`LogonUser` 失败多半是密码错（错误码 1326 ERROR_LOGON_FAILURE）。
    /// </summary>
    public static bool TryLogonUser(string userName, string domain, string password,
        out IntPtr token, out int error)
    {
        token = IntPtr.Zero;
        error = 0;

        try
        {
            if (!LogonUser(userName, domain ?? "", password,
                    LOGON32_LOGON_INTERACTIVE, out IntPtr tmpToken, IntPtr.Zero))
            {
                error = Marshal.GetLastWin32Error();
                token = IntPtr.Zero;
                return false;
            }

            // LogonUser 给的是临时令牌，要复制成主令牌才能 CreateProcessAsUser
            IntPtr primary;
            if (!DuplicateTokenEx(tmpToken, 0x02000000 /*MAXIMUM_ALLOWED*/, IntPtr.Zero,
                    2 /*SecurityImpersonation*/, 1 /*TokenPrimary*/, out primary))
            {
                error = Marshal.GetLastWin32Error();
                CloseHandle(tmpToken);
                return false;
            }
            CloseHandle(tmpToken);
            token = primary;
            return true;
        }
        catch (Exception ex)
        {
            error = -1;
            LastLogonError = ex.Message;
            return false;
        }
    }

    /// <summary>最近一次登录失败的描述。</summary>
    public static string LastLogonError { get; set; } = "";

    /// <summary>把当前线程切到**当前的输入桌面**上。
    ///
    /// 关键点（都是踩过的坑）：
    ///   1. 必须用 **OpenInputDesktop** —— 会话断开/锁定时输入桌面会变成安全桌面
    ///      （Winlogon），它的安全描述符只放行 LocalSystem 等少数账户，
    ///      普通用户令牌打开会 ACCESS_DENIED。
    ///   2. **不能缓存**：RDP 客户端重连时输入桌面会被重建（句柄变了），
    ///      缓存下来的句柄会指向旧桌面 → 注入静默失败。
    ///      所以每半秒重新 attach 一次。
    /// </summary>
    [ThreadStatic]
    private static IntPtr _attachedDesk;

    [ThreadStatic]
    private static long _attachedAt;

    /// <summary>
    /// 最近一次 attach 的结果描述（诊断用）。
    ///
    /// 关键问题：会话锁屏时输入桌面会从 `Default` 换成 Winlogon 的**安全桌面**，
    /// 而 `SetThreadDesktop` 在线程已经用过 USER32 函数（GetDC/BitBlt）之后
    /// 可能失败 —— 一旦失败，这个线程就永远抓在旧桌面上，
    /// 平板上看到的是"锁屏前最后一帧"而不是登录界面。
    /// </summary>
    public static string LastAttachDetail { get; private set; } = "";

    /// <summary>attach 结果变化时的回调（诊断用）。</summary>
    public static Action<string>? AttachChanged;

    /// <summary>切桌面是否成功（用于日志）。</summary>
    public static bool AttachThreadToDefaultDesktop(out string detail)
    {
        detail = "";

        try
        {
            long now = Stopwatch.GetTimestamp();

            // ⚠️ 不做"半秒内复用"的缓存 ——
            // 会话锁屏 / 切到登录界面时，输入桌面会**立刻**换成 Winlogon 的安全桌面，
            // 缓存会让注入还打在旧桌面上 → SendInput 被拒（err=5）。
            // OpenInputDesktop 本身很便宜，每次都重新 attach 才可靠。
            IntPtr hDesk = IntPtr.Zero;
            int lastErr = 0;
            foreach (uint access in InputDesktopAccess)
            {
                hDesk = OpenInputDesktop(0, false, access);
                if (hDesk != IntPtr.Zero) break;
                lastErr = Marshal.GetLastWin32Error();
            }

            if (hDesk == IntPtr.Zero)
            {
                detail = $"OpenInputDesktop 失败 err={lastErr}";
                _attachedDesk = IntPtr.Zero;
                if (detail != LastAttachDetail)
                {
                    LastAttachDetail = detail;
                    AttachChanged?.Invoke(detail);
                }
                return false;
            }

            bool ok = SetThreadDesktop(hDesk);
            if (!ok)
            {
                detail = $"SetThreadDesktop 失败 err={Marshal.GetLastWin32Error()}";
            }
            else
            {
                _attachedDesk = hDesk;
                _attachedAt = now;
                detail = $"已切到输入桌面（窗口站 {GetProcessWindowStationName()}，桌面 {GetThreadDesktopName()}）";
            }

            // ⚠️ **必须是 CloseDesktop**：这是桌面句柄，CloseHandle 会静默失败并泄漏。
            //    这里每次 attach 都会 open 一次，而 attach 在注入路径上是高频调用。
            CloseDesktop(hDesk);

            if (detail != LastAttachDetail)
            {
                LastAttachDetail = detail;
                AttachChanged?.Invoke(detail);
            }

            return ok;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }
}
