using System.Runtime.InteropServices;

namespace ScreenLink.Service;

/// <summary>
/// Session 0 里的演示窗口（可选）。
///
/// 用途有两个：
///   1. **端到端验证** Session 0 采集链路 —— 服务在 Session 0 的
///      WinSta0\Default 上开一个窗口，投到平板上就能看到内容；
///   2. **示范** 用户的"带界面的服务"要怎么做：服务默认跑在
///      非交互窗口站（Service-0x0-xxx$），窗口在那个站上，
///      从 WinSta0\Default 是看不到的 —— 必须像本类这样先
///      SetProcessWindowStation + SetThreadDesktop 切过去。
///
/// 纯 Win32（不用 WinForms），服务里零 UI 依赖。
/// </summary>
public sealed class DemoWindow : IDisposable
{
    private const string ClassName = "ScreenLinkDemoWindow";

    private Thread? _thread;
    private IntPtr _hwnd;
    private volatile bool _running;

    /// <summary>窗口过程委托（必须保持引用，否则会被 GC 回收导致崩溃）。</summary>
    private WndProcDelegate? _wndProcDelegate;

    /// <summary>错误回调（服务里转到日志）。</summary>
    public Action<string>? OnError;

    /// <summary>窗口创建后的回调（直接给出 HWND，避免跨线程枚举不到）。</summary>
    public Action<IntPtr>? OnCreated;

    public static bool Enabled { get; set; }

    /// <summary>在当前进程（Session 0）里创建并显示演示窗口。</summary>
    public void Start()
    {
        if (_running) return;
        _running = true;

        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "screenlink-demo-window",
        };
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            // 关键：**每个要创建窗口的线程都要自己切桌面**。
            // 新线程虽然继承窗口站，但桌面的继承并不可靠
            // （实测：主线程切到 WinSta0\Default 后，
            //   新线程创建出来的窗口在枚举里看不到，线程桌面名也是空的）。
            // 所以这里在创建窗口的线程上再切一次。
            if (!ScreenLink.Windows.Core.Capture.Win32.AttachToWindowStationAndDesktop(
                    "WinSta0", "Default", out string detail))
            {
                OnError?.Invoke($"演示窗口线程绑定桌面失败: {detail}");
            }
            else
            {
                OnError?.Invoke($"演示窗口线程已绑定: {detail}");
            }

            // 委托必须持有引用，否则 GC 回收后窗口过程会失效
            _wndProcDelegate = (WndProcDelegate)WndProc;

            var wndClass = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = GetModuleHandle(null),
                lpszClassName = ClassName,
                hCursor = LoadCursor(IntPtr.Zero, new IntPtr(32512)),  // IDC_ARROW
                hbrBackground = (IntPtr)(5 + 1),   // COLOR_WINDOW+1
            };

            if (RegisterClassEx(ref wndClass) == 0)
            {
                int err = Marshal.GetLastWin32Error();
                // 类可能已经注册过了（重复启动），忽略
                OnError?.Invoke($"RegisterClassEx 返回 0（err={err}，可能已注册）");
            }

            _hwnd = CreateWindowEx(
                0, ClassName, "ScreenLink - Session 0 演示窗口",
                0x10CF0000,   // WS_OVERLAPPEDWINDOW(0x00CF0000) | WS_VISIBLE(0x10000000)
                100, 100, 640, 400,
                IntPtr.Zero, IntPtr.Zero, wndClass.hInstance, IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                OnError?.Invoke($"CreateWindowEx 失败 err={err}（线程桌面={GetThreadDesktopName()}）");
                return;
            }

            OnError?.Invoke($"演示窗口已创建 hwnd={_hwnd}，线程桌面={GetThreadDesktopName()}");
            OnCreated?.Invoke(_hwnd);

            var msg = new MSG();
            while (_running && GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch (Exception ex)
        {
            OnError?.Invoke($"演示窗口失败: {ex.Message}");
        }
    }

    /// <summary>窗口消息处理。</summary>
    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case 0x0001:   // WM_DESTROY
                PostQuitMessage(0);
                return IntPtr.Zero;

            case 0x000F:   // WM_PAINT
                {
                    var ps = new PAINTSTRUCT();
                    IntPtr hdc = BeginPaint(hWnd, out ps);
                    try
                    {
                        var rect = new RECT();
                        GetClientRect(hWnd, ref rect);

                        // 白底
                        var brush = CreateSolidBrush(0x00FFFFFF);
                        IntPtr old = SelectObject(hdc, brush);
                        FillRect(hdc, ref rect, brush);
                        SelectObject(hdc, old);
                        DeleteObject(brush);

                        // 标题
                        SetBkMode(hdc, 1);   // TRANSPARENT
                        SetTextColor(hdc, 0x00202020);
                        string title = "ScreenLink · Session 0 采集演示";
                        TextOut(hdc, 24, 24, title, title.Length);

                        // 时钟
                        string clock = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                        SetTextColor(hdc, 0x00006060);
                        TextOut(hdc, 24, 64, clock, clock.Length);

                        string info = "这个窗口在 Session 0 的 WinSta0\\Default 上，\n" +
                                      "平板上显示的就是它 —— 说明 Session 0 采集链路通了。";
                        SetTextColor(hdc, 0x00404040);
                        TextOut(hdc, 24, 110, info, info.Length);
                    }
                    finally
                    {
                        EndPaint(hWnd, ref ps);
                    }
                    return IntPtr.Zero;
                }
        }

        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        _running = false;
        if (_hwnd != IntPtr.Zero)
        {
            PostMessage(_hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);  // WM_CLOSE
            _hwnd = IntPtr.Zero;
        }
    }

    // ---------- Win32 ----------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore;
        public int fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName,
        uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
        IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPs);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPs);

    [DllImport("user32.dll")]
    private static extern int GetClientRect(IntPtr hWnd, ref RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref RECT lpRect, IntPtr hbr);

    [DllImport("user32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("user32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SetTextColor(IntPtr hdc, uint color);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool TextOut(IntPtr hdc, int x, int y, string lpString, int c);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetThreadDesktop();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(IntPtr hObj, int index, byte[] info, int len, out int returnLen);

    private static string GetThreadDesktopName()
    {
        try
        {
            IntPtr h = GetThreadDesktop();
            if (h == IntPtr.Zero) return "";
            var buf = new byte[256];
            if (GetUserObjectInformationW(h, 2 /*UOI_NAME*/, buf, buf.Length, out _))
                return System.Text.Encoding.Unicode.GetString(buf).TrimEnd(' ');
        }
        catch { }
        return "";
    }
}
