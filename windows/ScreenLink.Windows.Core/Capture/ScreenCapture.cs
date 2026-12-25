using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Core.Capture;

/// <summary>可采集的窗口。</summary>
public sealed record WindowInfo(IntPtr Handle, string Title, string ProcessName, int Left, int Top, int Width, int Height);

/// <summary>
/// 可采集的显示器（显示适配器输出）。
///
/// 这也是"把程序模拟成显示器"的落点：
/// 装上虚拟显示器驱动（IddCx）之后，它会作为一个普通的显示设备出现，
/// 这里就能枚举到、选中它、并单独采集它的画面。
/// </summary>
public sealed record DisplayInfo(
    string DeviceName,      // "\\.\DISPLAY1"
    string DeviceString,    // 友好名称，如 "Generic PnP Monitor"
    string DeviceId,        // 设备 ID（可用来识别虚拟显示器）
    int Index,              // 序号（EnumDisplayDevices 的 iDevNum）
    int Left, int Top, int Width, int Height,
    bool IsPrimary,
    bool IsAttached);

/// <summary>
/// 屏幕/窗口采集器。
///
/// 采用 GDI 抓屏（BitBlt / PrintWindow）：
///   * 无需 D3D11 设备，在虚拟机、远程桌面、服务器环境下都能工作；
///   * PrintWindow 配合 PW_RENDERFULLCONTENT 可以抓到被遮挡窗口的内容。
///
/// 输出为 32 位 BGRA 位图，再转换为 NV12 供 H.264 编码器使用。
/// </summary>
public sealed class ScreenCapture : IDisposable
{
    /// <summary>
    /// 计算输出尺寸 —— 采集流程与「流参数兜底」共用同一套规则：
    ///   1. 按 maxWidth/maxHeight 等比缩小；
    ///   2. 向下对齐到 16 的倍数（与 H.264 宏块对齐一致）。
    /// 两条路径必须一致，否则平板端解码器尺寸会和实际码流对不上。
    /// </summary>
    public static (int Width, int Height) ComputeOutputSize(int srcWidth, int srcHeight,
                                                             int maxWidth, int maxHeight)
    {
        int w = srcWidth, h = srcHeight;

        if (maxWidth > 0 || maxHeight > 0)
        {
            double scale = 1.0;
            if (maxWidth > 0 && w > maxWidth) scale = Math.Min(scale, (double)maxWidth / w);
            if (maxHeight > 0 && h > maxHeight) scale = Math.Min(scale, (double)maxHeight / h);
            if (scale < 1.0)
            {
                w = (int)(w * scale);
                h = (int)(h * scale);
            }
        }

        w &= ~15;
        h &= ~15;
        if (w <= 0) w = 16;
        if (h <= 0) h = 16;
        return (w, h);
    }
    private readonly object _lock = new();
    private IntPtr _memDC;
    private IntPtr _bitmap;
    private IntPtr _oldBitmap;

    /// <summary>DIB section 的像素内存指针（我们自己的一块内存，BitBlt 直接写进来）。</summary>
    private IntPtr _dibBits;

    private int _bitmapWidth, _bitmapHeight;

    /// <summary>建位图时所在的桌面（桌面变了必须重建 GDI 对象）。</summary>
    private IntPtr _bitmapDesk = IntPtr.Zero;

    /// <summary>BGRA 抓屏缓冲（复用）。</summary>
    private byte[] _bgra = Array.Empty<byte>();

    /// <summary>BGRA 抓屏缓冲（第二个，交替用 —— 转换线程还在读上一个时不能被覆盖）。</summary>
    private byte[] _bgraAlt = Array.Empty<byte>();

    /// <summary>NV12 输出缓冲（复用）。</summary>
    private byte[] _nv12 = Array.Empty<byte>();



    /// <summary>缩放后的 BGRA 中间缓冲（复用）。</summary>
    private byte[] _scaled = Array.Empty<byte>();

    // 缩放用的列范围表（缓存，避免每帧重新分配）
    private static readonly object _scaleTableLock = new();
    private static int[]? _scaleX0;
    private static int[]? _scaleX1;
    private static int _scaleSrcW;
    private static int _scaleDstW;

    // ------------------------------------------------------------------
    // 缩放（把"裁剪"纠正成"缩放"）
    // ------------------------------------------------------------------
    //
    // 为什么要专门写这个
    // ----------------
    // 以前"限制分辨率"的实现方式是**直接缩小采集矩形**：
    //     width = width * (maxWidth / width)   ← 采集区域变小
    // 结果是 2560×1440 的屏幕配 1920 上限时，**只推左上角 1920×1440 那一块**，
    // 右边和下边整个桌面都没了 —— 这是"裁剪"，不是"缩放"。
    //
    // 同样地，PrintWindow 画进一个更小的 DC 也只是被**裁掉**，不会缩放。
    //
    // 现在改成：按原始尺寸采集 → 用 box filter 缩放 → 再转 NV12。
    // box filter（面积平均）对降采样比双线性更抗锯齿，4K→1080p 这种大比例
    // 也不会出现摩尔纹。

    /// <summary>
    /// Box filter 降采样 BGRA（BGRA32，4 字节/像素）。
    ///
    /// 只做**缩小**（dst ≤ src）。放大不在这条路径上 —— 放大不会增加细节，
    /// 只会让编码器白费码率，所以采集端永远不放大。
    /// </summary>
    /// <param name="src">源像素。</param>
    /// <param name="srcWidth">源宽。</param>
    /// <param name="srcHeight">源高。</param>
    /// <param name="dst">目标缓冲（长度 ≥ dstWidth*dstHeight*4）。</param>
    /// <param name="dstWidth">目标宽（≤ 源宽）。</param>
    /// <param name="dstHeight">目标高（≤ 源高）。</param>
    public static void ScaleBgraBox(byte[] src, int srcWidth, int srcHeight,
                                     byte[] dst, int dstWidth, int dstHeight)
    {
        if (dstWidth >= srcWidth && dstHeight >= srcHeight) return;
        if (dstWidth <= 0 || dstHeight <= 0) return;

        // 每个目标像素对应源里的一个矩形区域：
        //   x ∈ [dx*srcW/dstW, (dx+1)*srcW/dstW)
        // 先把每列的起止算好，避免每个像素都做除法。
        // （缓存起来：每帧都 new int[dstWidth] 会白白制造垃圾）
        int[] x0;
        int[] x1;
        lock (_scaleTableLock)
        {
            if (_scaleX0 is null || _scaleX0.Length < dstWidth || _scaleSrcW != srcWidth || _scaleDstW != dstWidth)
            {
                _scaleX0 = new int[dstWidth];
                _scaleX1 = new int[dstWidth];
                for (int dx = 0; dx < dstWidth; dx++)
                {
                    _scaleX0[dx] = (int)((long)dx * srcWidth / dstWidth);
                    int e = (int)((long)(dx + 1) * srcWidth / dstWidth);
                    if (e <= _scaleX0[dx]) e = _scaleX0[dx] + 1;
                    if (e > srcWidth) e = srcWidth;
                    _scaleX1[dx] = e;
                }
                _scaleSrcW = srcWidth;
                _scaleDstW = dstWidth;
            }
            x0 = _scaleX0!;
            x1 = _scaleX1!;
        }

        unsafe
        {
            fixed (byte* s = src)
            fixed (byte* d = dst)
            {
                for (int dy = 0; dy < dstHeight; dy++)
                {
                    int sy0 = (int)((long)dy * srcHeight / dstHeight);
                    int sy1 = (int)((long)(dy + 1) * srcHeight / dstHeight);
                    if (sy1 <= sy0) sy1 = sy0 + 1;
                    if (sy1 > srcHeight) sy1 = srcHeight;
                    int rows = sy1 - sy0;

                    byte* drow = d + (long)dy * dstWidth * 4;

                    for (int dx = 0; dx < dstWidth; dx++)
                    {
                        int xa = x0[dx], xb = x1[dx];
                        int cols = xb - xa;

                        long sumB = 0, sumG = 0, sumR = 0;
                        for (int y = sy0; y < sy1; y++)
                        {
                            byte* row = s + (long)y * srcWidth * 4;
                            for (int x = xa; x < xb; x++)
                            {
                                sumB += row[x * 4 + 0];
                                sumG += row[x * 4 + 1];
                                sumR += row[x * 4 + 2];
                            }
                        }

                        long n = (long)rows * cols;
                        byte* p = drow + (long)dx * 4;
                        p[0] = (byte)(sumB / n);
                        p[1] = (byte)(sumG / n);
                        p[2] = (byte)(sumR / n);
                        p[3] = 255;
                    }
                }
            }
        }
    }

    /// <summary>
    /// 缩放到 (dstWidth, dstHeight)，用内部复用的中间缓冲。
    ///
    /// 返回的可能是 <paramref name="src"/> 本身（尺寸相同时不缩放）。
    /// </summary>
    private byte[] ScaleBgra(byte[] src, int srcWidth, int srcHeight, int dstWidth, int dstHeight)
    {
        if (dstWidth == srcWidth && dstHeight == srcHeight) return src;

        int need = dstWidth * dstHeight * 4;
        if (_scaled.Length < need) _scaled = new byte[need];

        ScaleBgraBox(src, srcWidth, srcHeight, _scaled, dstWidth, dstHeight);
        return _scaled;
    }

    public ScreenCapture()
    {
        Win32.EnablePerMonitorDpi();
    }

    /// <summary>列出当前可见且有标题的顶层窗口。</summary>
    public static List<WindowInfo> ListWindows()
    {
        var result = new List<WindowInfo>();
        IntPtr desktop = Win32.GetDesktopWindow();

        Win32.EnumWindows((hWnd, _) =>
        {
            if (hWnd == desktop) return true;
            if (!Win32.IsWindowVisible(hWnd)) return true;
            if (Win32.IsOverlayOrCloakedWindow(hWnd)) return true;

            int len = Win32.GetWindowTextLength(hWnd);
            if (len <= 0) return true;

            var sb = new char[len + 1];
            Win32.GetWindowText(hWnd, sb, sb.Length);
            // 注意：new string(sb) 会带上结尾的 '\0'，Trim() 去不掉它，
            // 导致标题后面多一个 NUL，标题匹配（Contains/Equals）全部失效。
            string title = new string(sb, 0, len).Trim();
            if (title.Length == 0) return true;

            if (!Win32.GetWindowRect(hWnd, out var rect)) return true;
            int w = rect.Width, h = rect.Height;
            if (w <= 0 || h <= 0) return true;

            uint pid;
            Win32.GetWindowThreadProcessId(hWnd, out pid);
            string process = "unknown";
            try
            {
                process = Process.GetProcessById((int)pid).ProcessName;
            }
            catch { /* 进程可能已退出 */ }

            result.Add(new WindowInfo(hWnd, title, process, rect.Left, rect.Top, w, h));
            return true;
        }, IntPtr.Zero);

        return result;
    }

    /// <summary>虚拟桌面尺寸（多显示器）。</summary>
    public static (int Left, int Top, int Width, int Height) GetVirtualScreen()
    {
        int left = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int top = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int w = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
        int h = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);
        if (w <= 0 || h <= 0)
        {
            left = top = 0;
            w = Win32.GetSystemMetrics(Win32.SM_CXSCREEN);
            h = Win32.GetSystemMetrics(Win32.SM_CYSCREEN);
        }
        return (left, top, w, h);
    }

    /// <summary>
    /// 枚举当前会话里的显示设备（显示适配器输出）。
    ///
    /// 注意：枚举到的设备是**当前进程所在会话**的显示设备 ——
    /// 代理跑在控制台会话时，列出来的就是控制台的那块屏。
    /// </summary>
    public static List<DisplayInfo> ListDisplays()
    {
        var result = new List<DisplayInfo>();

        for (int i = 0; ; i++)
        {
            var dd = new Win32.DISPLAY_DEVICE
            {
                cb = Marshal.SizeOf<Win32.DISPLAY_DEVICE>(),
                DeviceName = "",
                DeviceString = "",
                DeviceID = "",
                DeviceKey = "",
            };

            if (!Win32.EnumDisplayDevices(null, (uint)i, ref dd, 0))
                break;

            int left = 0, top = 0, width = 0, height = 0;
            var mode = new Win32.DEVMODE
            {
                dmDeviceName = new string('\0', 32),
                dmFormName = new string('\0', 32),
                dmSize = (short)Marshal.SizeOf<Win32.DEVMODE>(),
            };
            if (Win32.EnumDisplaySettings(dd.DeviceName, -1 /*ENUM_CURRENT_SETTINGS*/, ref mode))
            {
                left = mode.dmPositionX;
                top = mode.dmPositionY;
                width = mode.dmPelsWidth;
                height = mode.dmPelsHeight;
            }

            result.Add(new DisplayInfo(
                DeviceName: dd.DeviceName,
                DeviceString: dd.DeviceString,
                DeviceId: dd.DeviceID,
                Index: i,
                Left: left, Top: top, Width: width, Height: height,
                IsPrimary: (dd.StateFlags & Win32.DISPLAY_DEVICE_PRIMARY_DEVICE) != 0,
                IsAttached: (dd.StateFlags & Win32.DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0));
        }

        return result;
    }

    /// <summary>
    /// 判断一帧 NV12 是否"全黑"。
    ///
    /// 用于检测「屏幕 DC 抓不到画面」的情况 —— 远程桌面（RDP）会话里
    /// GetDC(NULL) 拿到的是空 DC，BitBlt 出来是全黑。
    /// </summary>
    public static bool IsBlank(byte[]? nv12)
    {
        if (nv12 is null || nv12.Length == 0) return true;
        int ySize = (nv12.Length / 3) * 2;
        return IsBlankLuma(nv12, ySize);
    }

    /// <summary>
    /// 按实际帧尺寸 <paramref name="width"/>×<paramref name="height"/> 判断一帧 NV12 是否全黑。
    ///
    /// ⚠️ 复用池里的缓冲数组长度常大于当前帧的 <c>width * height * 3 / 2</c>
    ///    （例如缩小输出时，数组仍是原分辨率尺寸）。必须只扫描前 <c>width * height</c> 字节的
    ///    Y 亮度平面，否则会越界读到后面值为 128 的 UV 色度平面，导致全黑帧永远被误判为“不黑”。
    /// </summary>
    public static bool IsBlank(byte[]? nv12, int width, int height)
    {
        if (nv12 is null || nv12.Length == 0 || width <= 0 || height <= 0) return true;
        int ySize = Math.Min(nv12.Length, width * height);
        return IsBlankLuma(nv12, ySize);
    }

    /// <summary>
    /// 判定"全黑"的平均亮度阈值（0~255）。
    ///
    /// ⚠️ 帧判定（<see cref="IsBlankLuma"/>）和区域探测（<see cref="IsRegionBlank"/>）
    /// 必须用**同一个**阈值，否则会出现"探针说这块屏有画面、采集循环说全黑"
    /// 这种自相矛盾的状态（那会让恢复逻辑来回切）。
    /// </summary>
    private const int BlankLumaThreshold = 4;

    /// <summary>区域探测的取样块边长（像素）。</summary>
    private const int ProbePatch = 32;

    private static bool IsBlankLuma(byte[] nv12, int ySize)
    {
        if (ySize <= 0) return true;
        int step = Math.Max(1, ySize / 4096);
        int sum = 0, n = 0;
        for (int i = 0; i < ySize; i += step)
        {
            sum += nv12[i];
            n++;
        }
        return n == 0 || sum / n < BlankLumaThreshold;
    }

    /// <summary>
    /// 一次性探测某块桌面区域的平均亮度（0~255），**不走采集流水线**。
    ///
    /// 用途：窗口兜底期间每隔几秒问一次"原来投的那块屏现在有画面了吗"，
    /// 有就切回去（见 <c>LinkSessionRunner.TryRecoverToOrigin</c>）。
    ///
    /// ⚠️ 为什么必须是一次性的 GDI BitBlt、而不是复用 <see cref="ScreenCapture"/> 实例：
    /// 实例背后是 DXGI 桌面复制 + 多线程流水线，采一次别的区域/尺寸会把它整个重置，
    /// 正在推流的画面会卡一下。五个 32×32 的取样块只要 ~1 ms，代价可以忽略。
    ///
    /// 取样点：中心 + 四象限中心。返回 -1 = 探测失败（拿不到屏幕 DC / 区域无效）。
    /// </summary>
    public static int ProbeRegionLuma(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return -1;

        IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return -1;

        IntPtr memDc = IntPtr.Zero;
        IntPtr bmp = IntPtr.Zero;
        IntPtr old = IntPtr.Zero;
        try
        {
            memDc = Win32.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return -1;

            int patchW = Math.Min(ProbePatch, width);
            int patchH = Math.Min(ProbePatch, height);

            bmp = Win32.CreateCompatibleBitmap(screenDc, patchW, patchH);
            if (bmp == IntPtr.Zero) return -1;
            old = Win32.SelectObject(memDc, bmp);

            var info = new Win32.BITMAPINFO
            {
                biSize = Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = patchW,
                biHeight = -patchH,      // 负数 = 自上而下（和采集路径一致）
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            var buf = new byte[patchW * patchH * 4];

            long sum = 0;
            long count = 0;

            for (int i = 0; i < 5; i++)
            {
                double fx = i switch { 0 => 0.5, 1 => 0.25, 2 => 0.75, 3 => 0.25, _ => 0.75 };
                double fy = i switch { 0 => 0.5, 1 => 0.25, 2 => 0.25, 3 => 0.75, _ => 0.75 };

                int px = x + (int)((width - patchW) * fx);
                int py = y + (int)((height - patchH) * fy);

                if (!Win32.BitBlt(memDc, 0, 0, patchW, patchH, screenDc, px, py, Win32.SRCCOPY))
                    continue;

                int lines = Win32.GetDIBits(memDc, bmp, 0, (uint)patchH, buf, ref info,
                                            (uint)Win32.DIB_RGB_COLORS);
                if (lines <= 0) continue;

                for (int p = 0; p < patchW * patchH * 4; p += 4)
                {
                    sum += buf[p] + buf[p + 1] + buf[p + 2];
                    count += 3;
                }
            }

            return count == 0 ? -1 : (int)(sum / count);
        }
        catch
        {
            // 探测只是辅助手段：失败一律当"没探到"，绝不能让它把推流打断。
            return -1;
        }
        finally
        {
            if (old != IntPtr.Zero) Win32.SelectObject(memDc, old);
            if (bmp != IntPtr.Zero) Win32.DeleteObject(bmp);
            if (memDc != IntPtr.Zero) Win32.DeleteDC(memDc);
            Win32.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// 某块桌面区域现在是不是"全黑"（阈值与帧判定一致）。
    ///
    /// ⚠️ 探测失败（<see cref="ProbeRegionLuma"/> 返回 -1）按"没有画面"处理 ——
    /// 绝不能因为探测失败就认为画面恢复了，那会把用户从能看的窗口采集
    /// 切回一块抓不到画面的屏。
    /// </summary>
    public static bool IsRegionBlank(int x, int y, int width, int height)
    {
        int luma = ProbeRegionLuma(x, y, width, height);
        return luma < 0 || luma < BlankLumaThreshold;
    }

    /// <summary>
    /// 采集指定桌面区域，返回 NV12 数据。
    ///
    /// 宽高会被对齐到偶数：NV12 的色度平面按 2×2 下采样，尺寸为奇数时
    /// 编码器输入尺寸与标准 w*h*3/2 不一致，容易出问题。
    ///
    /// ⚠️ 实现是**多线程流水线**（见 <see cref="ThreadedCapture"/>）：
    /// 读屏的开销可以并行（实测单线程 33.8 ms、两线程并行 17.1 ms/帧），
    /// 所以用两个**错开时间**的采集线程 + 一个颜色转换线程。
    /// </summary>
    /// <param name="maxWidth">最大宽度（超过则等比缩小）。传 0 表示不限制。</param>
    /// <param name="maxHeight">最大高度（超过则等比缩小）。传 0 表示不限制。</param>
    /// <param name="sharpen">预锐化强度（0 = 关闭）。见 <see cref="SharpenLuma"/>。</param>
    /// <param name="targetFps">目标帧率（决定采集线程的节奏）。</param>
    public byte[]? CaptureRegion(int x, int y, int width, int height, out int outWidth, out int outHeight,
                                 int maxWidth = 0, int maxHeight = 0, double sharpen = 0, int targetFps = 30)
    {
        lock (_lock)
        {
            outWidth = outHeight = 0;

            // ⚠️ 这里**不再缩小采集矩形**。
            // 以前是 `width = width * scale`（直接采一小块）—— 那是**裁剪**：
            // 2560×1440 的屏幕配 1920 上限时，只推左上角那一块，右边下边全没了。
            // 现在改成：按原始尺寸采集，最后再**缩放**（见 ScaleBgraBox）。
            int srcWidth = width, srcHeight = height;
            var (outW, outH) = ComputeOutputSize(srcWidth, srcHeight, maxWidth, maxHeight);

            _engine.UpdateParameters(x, y, srcWidth, srcHeight, outW, outH, sharpen);
            _engine.TargetFps = Math.Clamp(targetFps, 5, 90);
            _engine.ThreadCount = CaptureThreads;

            var (nv12, w, h) = _engine.TryTakeFrame();
            if (nv12 is null)
            {
                LastCaptureError = _engine.LastError.Length > 0
                    ? _engine.LastError
                    : "采集线程还没产出第一帧";
                return null;
            }

            LastCaptureError = "";
            string dxgiNote = _engine.DxgiError.Length > 0 ? $"  ⚠ DXGI 不可用：{_engine.DxgiError}" : "";
            LastTimings = $"{_engine.CapturePath}：取帧 {_engine.LastBitBltMs:F1} ms + 转换 {_engine.LastConvertMs:F1} ms" +
                          $"（{_engine.ThreadCount} 个采集线程，转换在后台）{dxgiNote}";

            outWidth = w;
            outHeight = h;
            return nv12;
        }
    }

    /// <summary>多线程采集引擎（实例级，单例使用）。</summary>
    private readonly ThreadedCapture _engine = new();

    /// <summary>
    /// 采集线程数。
    ///
    /// 实测（Intel N150，控制台会话停在登录界面）：
    /// | 线程数 | 代理 CPU（单核） | 帧率 |
    /// |---|---|---|
    /// | 1 | 90% | 19 fps |
    /// | **2** | **120%** | **26 fps** ← 默认 |
    /// | 3 | 120% | 26 fps（没好处） |
    ///
    /// 读屏的开销**理论上是能并行的**（基准测试里两线程 17.1 ms/帧），
    /// 但真跑起来两个线程的 BitBlt 会互相抢带宽，总时间反而变长。
    /// 所以默认 2 个线程。
    /// </summary>
    public int CaptureThreads { get; set; } = 2;

    /// <summary>
    /// 暂停采集（没人在看的时候别读屏）。
    ///
    /// 采集线程是**常驻**的：不管平板接没接，它都在按 25 fps 读屏幕 ——
    /// 没人看的时候这是白烧 1.3 个核。
    /// </summary>
    public bool Paused
    {
        get => _engine.Paused;
        set => _engine.Paused = value;
    }


    /// <summary>
    /// 采集路径基准测试 —— 回答"为什么只有 18 fps"和"能不能到 30 fps"。
    ///
    /// 必须在**真正采集的那个会话里**跑（代理所在会话），否则量的是别的桌面的耗时。
    ///
    /// 测的项目：
    ///   1. BitBlt 整屏（当前实现）
    ///   2. BitBlt 小区域（1/16 面积）—— 判断耗时是"按面积"还是"固定开销"
    ///   3. BitBlt 从 GetDC(NULL)（整个虚拟屏幕）
    ///   4. 不带 CAPTUREBLT 的 BitBlt
    ///   5. GetDIBits（把像素读进托管数组）
    ///   6. BGRA→NV12 转换
    ///   7. 预锐化
    /// </summary>
    public static string BenchmarkCapture(int iterations = 40)
    {
        var sb = new System.Text.StringBuilder();

        Win32.AttachThreadToDefaultDesktop(out string deskDetail);
        sb.AppendLine($"  桌面: {deskDetail}");

        var (vx, vy, vw, vh) = GetVirtualScreen();
        sb.AppendLine($"  虚拟屏幕: {vw}×{vh} @ ({vx},{vy})");
        sb.AppendLine($"  显示设备: {string.Join(", ", ListDisplays().Select(d => $"{d.DeviceName} {d.Width}x{d.Height}"))}");
        sb.AppendLine();

        // 建一块和虚拟屏幕一样大的 DIB
        IntPtr screenDC = Win32.GetDC(IntPtr.Zero);
        IntPtr memDC = Win32.CreateCompatibleDC(screenDC);
        var info = new Win32.BITMAPINFO
        {
            biSize = Marshal.SizeOf<Win32.BITMAPINFO>(),
            biWidth = vw,
            biHeight = -vh,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0,
        };
        IntPtr dib = Win32.CreateDIBSection(screenDC, ref info, Win32.DIB_RGB_COLORS,
                                            out IntPtr bits, IntPtr.Zero, 0);
        Win32.SelectObject(memDC, dib);

        var bgra = new byte[vw * vh * 4];
        var nv12 = new byte[vw * vh * 3 / 2];

        try
        {
            // 1) 整屏 BitBlt
            int okCount = 0;
            double t1 = Time(iterations, () =>
            {
                if (Win32.BitBlt(memDC, 0, 0, vw, vh, screenDC, vx, vy, Win32.SRCCOPY | Win32.CAPTUREBLT))
                    okCount++;
            });
            sb.AppendLine($"  1) BitBlt 整屏 {vw}×{vh}          : {t1:F2} ms（成功 {okCount}/{iterations}）" +
                          (okCount < iterations ? "  ← **BitBlt 失败！这次测量不算数**" : ""));

            // 2) 小区域（面积的 1/16）
            int sw = vw / 4, sh = vh / 4;
            double t2 = Time(iterations, () =>
            {
                Win32.BitBlt(memDC, 0, 0, sw, sh, screenDC, vx, vy, Win32.SRCCOPY | Win32.CAPTUREBLT);
            });
            sb.AppendLine($"  2) BitBlt 小区域 {sw}×{sh}（1/16 面积）: {t2:F1} ms" +
                          (t2 < t1 * 0.6 ? "  ← 耗时随面积缩放（是拷贝成本）" : "  ← 面积减到 1/16 时间几乎不变（**固定开销**）"));

            // 3) 不带 CAPTUREBLT
            double t3 = Time(iterations, () =>
            {
                Win32.BitBlt(memDC, 0, 0, vw, vh, screenDC, vx, vy, Win32.SRCCOPY);
            });
            sb.AppendLine($"  3) BitBlt 整屏（不带 CAPTUREBLT）  : {t3:F1} ms");

            // 4) GetDIBits（DIB section 是 memcpy）
            var dibInfo = new Win32.BITMAPINFO
            {
                biSize = Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = vw,
                biHeight = -vh,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            double t4 = Time(iterations, () =>
            {
                Win32.GetDIBits(memDC, dib, 0, (uint)vh, bgra, ref dibInfo, Win32.DIB_RGB_COLORS);
            });
            sb.AppendLine($"  4) GetDIBits（像素进托管数组）      : {t4:F1} ms");

            // 5) BGRA → NV12
            int cw = vw & ~15, ch = vh & ~15;
            double t5 = Time(iterations, () => BgraToNv12(bgra, nv12, cw, ch));
            sb.AppendLine($"  5) BGRA→NV12 转换                   : {t5:F1} ms");

            // 6) 预锐化
            double t6 = Time(iterations, () => SharpenLuma(nv12, cw, ch, 0.6));
            sb.AppendLine($"  6) 预锐化                           : {t6:F1} ms");

            // 7) 其它可能的读屏路径 —— 找有没有比 BitBlt 快的
            sb.AppendLine("  --- 其它读屏路径 ---");

            // 7a) GetDIBits 直接从屏幕 DC 取（不经中间 DIB）
            int ok7 = 0;
            var directInfo = new Win32.BITMAPINFO
            {
                biSize = Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = vw,
                biHeight = -vh,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            double t7 = Time(iterations, () =>
            {
                if (Win32.GetDIBits(screenDC, IntPtr.Zero, 0, (uint)vh, bgra, ref directInfo,
                                    Win32.DIB_RGB_COLORS) != 0) ok7++;
            });
            sb.AppendLine($"  7a) GetDIBits 直接取屏幕 DC          : {t7:F2} ms（成功 {ok7}/{iterations}）");

            // 7b) BitBlt 到 16 位 DIB（转换路径不一样，可能更快）
            IntPtr dc16 = Win32.CreateCompatibleDC(screenDC);
            var info16 = new Win32.BITMAPINFO
            {
                biSize = Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = vw,
                biHeight = -vh,
                biPlanes = 1,
                biBitCount = 16,
                biCompression = 0,
            };
            IntPtr dib16 = Win32.CreateDIBSection(screenDC, ref info16, Win32.DIB_RGB_COLORS,
                                                  out _, IntPtr.Zero, 0);
            Win32.SelectObject(dc16, dib16);
            int ok8 = 0;
            double t8 = Time(iterations, () =>
            {
                if (Win32.BitBlt(dc16, 0, 0, vw, vh, screenDC, vx, vy, Win32.SRCCOPY | Win32.CAPTUREBLT))
                    ok8++;
            });
            sb.AppendLine($"  7b) BitBlt 到 16 位 DIB              : {t8:F2} ms（成功 {ok8}/{iterations}）");
            Win32.DeleteObject(dib16);
            Win32.DeleteDC(dc16);

            // 7c) 连续两次 BitBlt（第二次是不是因为缓存变快？）
            double t9 = Time(Math.Max(4, iterations / 4), () =>
            {
                Win32.BitBlt(memDC, 0, 0, vw, vh, screenDC, vx, vy, Win32.SRCCOPY | Win32.CAPTUREBLT);
                Win32.BitBlt(memDC, 0, 0, vw, vh, screenDC, vx, vy, Win32.SRCCOPY | Win32.CAPTUREBLT);
            });
            sb.AppendLine($"  7c) 连续两次 BitBlt（每次）          : {t9:F2} ms");

            // 7d) 两个线程**并行** BitBlt —— 如果读屏是 CPU 上的活儿，
            //     并行就能把吞吐翻倍（那 30 fps 就有戏了）；
            //     如果是 GPU 读回（被显卡串行化），并行也不会快。
            {
                IntPtr dcB = Win32.CreateCompatibleDC(screenDC);
                IntPtr dibB = Win32.CreateDIBSection(screenDC, ref info, Win32.DIB_RGB_COLORS,
                                                    out _, IntPtr.Zero, 0);
                Win32.SelectObject(dcB, dibB);

                int rounds = Math.Max(4, iterations / 4);
                var swPar = System.Diagnostics.Stopwatch.StartNew();
                for (int r = 0; r < rounds; r++)
                {
                    var t1w = new Thread(() => Win32.BitBlt(memDC, 0, 0, vw, vh, screenDC, vx, vy,
                                                          Win32.SRCCOPY | Win32.CAPTUREBLT));
                    var t2w = new Thread(() => Win32.BitBlt(dcB, 0, 0, vw, vh, screenDC, vx, vy,
                                                          Win32.SRCCOPY | Win32.CAPTUREBLT));
                    t1w.Start(); t2w.Start();
                    t1w.Join(); t2w.Join();
                }
                swPar.Stop();
                double perFrame = swPar.Elapsed.TotalMilliseconds / (rounds * 2);
                sb.AppendLine($"  7d) 两线程并行 BitBlt（每帧摊到）    : {perFrame:F2} ms" +
                              (perFrame < t1 * 0.75
                                  ? "  ← **并行有效！读屏可以并行**"
                                  : "  ← 并行没帮助（读屏被显卡/驱动串行化）"));

                Win32.DeleteObject(dibB);
                Win32.DeleteDC(dcB);
            }

            double total = t1 + t4 + t5 + t6;
            sb.AppendLine();
            sb.AppendLine($"  合计 {total:F1} ms → 理论上限 {1000.0 / total:F1} fps");
            sb.AppendLine($"  若把 5)+6) 挪到别的线程（流水线）→ 理论上限 {1000.0 / (t1 + t4):F1} fps");
        }
        finally
        {
            Win32.DeleteObject(dib);
            Win32.DeleteDC(memDC);
            Win32.ReleaseDC(IntPtr.Zero, screenDC);
        }

        return sb.ToString();
    }

    /// <summary>重复执行 n 次，返回平均耗时（毫秒）。</summary>
    private static double Time(int n, Action action)
    {
        action();   // 预热
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < n; i++) action();
        sw.Stop();
        return sw.Elapsed.TotalMilliseconds / n;
    }

    /// <summary>最近一次采集失败的原因（空串 = 上次成功）。</summary>
    public static string LastCaptureError { get; private set; } = "";

    /// <summary>
    /// 最近一次采集各段的耗时（诊断用）。
    ///
    /// 带宽从来不是瓶颈 —— USB 几十 Gbps，实际只跑 4~5 Mbps、
    /// 发送 0.2 ms。帧率上不去是**抓屏 + 颜色转换**太慢。
    /// </summary>
    public static string LastTimings { get; private set; } = "";

    /// <summary>
    /// 只做原始抓取（不缩放、不转 NV12），返回 BGRA。
    /// 诊断用：可以把"采集本身"和"编码之后"分开看，判断画面糊在哪一步。
    /// </summary>
    public byte[]? CaptureWindowBgra(IntPtr hwnd, out int outWidth, out int outHeight)
    {
        lock (_lock)
        {
            outWidth = outHeight = 0;
            if (hwnd == IntPtr.Zero) return null;

            if (!Win32.GetClientRect(hwnd, out var clientRect)) return null;
            int srcWidth = clientRect.Width;
            int srcHeight = clientRect.Height;
            if (srcWidth <= 0 || srcHeight <= 0) return null;

            EnsureBitmap(srcWidth, srcHeight);

            IntPtr hdc = Win32.GetDC(hwnd);
            bool ok;
            try
            {
                ok = Win32.PrintWindow(hwnd, _memDC, Win32.PW_RENDERFULLCONTENT);
                if (!ok)
                    ok = Win32.BitBlt(_memDC, 0, 0, srcWidth, srcHeight, hdc, 0, 0, Win32.SRCCOPY);
            }
            finally
            {
                Win32.ReleaseDC(hwnd, hdc);
            }
            if (!ok) return null;

            int lines = ReadPixels(srcHeight, _bgra);
            if (lines == 0) return null;

            outWidth = srcWidth;
            outHeight = srcHeight;
            return _bgra;
        }
    }

    /// <summary>
    /// 采集指定窗口，返回 NV12 数据（不含窗口边框，捕获客户区）。
    ///
    /// 宽高会向下对齐到 16 的倍数，与 H.264 编码器要求的宏块对齐一致，
    /// 避免"采集尺寸 ≠ 编码尺寸"导致编码器反复重建。
    ///
    /// 关键实现：**直接按输出尺寸建位图**，让 PrintWindow 触发 DWM 用 GPU
    /// 把窗口渲染缩放到目标尺寸。
    /// 比"原生尺寸抓取 + CPU 双线性缩放"快得多（RDP 会话里实测原生抓取要 50~175ms，
    /// 而按目标尺寸直接渲染只要 ~30ms），画质也更好（GPU 缩放）。
    ///
    /// </summary>
    /// <param name="maxWidth">最大宽度（超过则等比缩小）。传 0 表示不限制。</param>
    /// <param name="maxHeight">最大高度（超过则等比缩小）。传 0 表示不限制。</param>
    /// <param name="scale">附加缩放系数（0~1）。用于帧率不够时自动降分辨率。</param>
    public byte[]? CaptureWindow(IntPtr hwnd, out int outWidth, out int outHeight,
                                 int maxWidth = 0, int maxHeight = 0, double scale = 1.0)
    {
        lock (_lock)
        {
            outWidth = outHeight = 0;
            if (hwnd == IntPtr.Zero) return null;

            if (!Win32.GetClientRect(hwnd, out var clientRect)) return null;
            int srcWidth = clientRect.Width;
            int srcHeight = clientRect.Height;
            if (srcWidth <= 0 || srcHeight <= 0) return null;

            // 计算输出尺寸（向下对齐到 16，与编码器的宏块对齐一致）
            var (outW, outH) = ComputeOutputSize(srcWidth, srcHeight, maxWidth, maxHeight);

            // 帧率不够时的自适应降分辨率
            if (scale > 0 && scale < 0.999)
            {
                outW = Math.Max(16, ((int)(outW * scale)) & ~15);
                outH = Math.Max(16, ((int)(outH * scale)) & ~15);
            }

            // ⚠️ 位图必须开成**窗口的原始尺寸**，不能开成输出尺寸：
            //    PrintWindow 把窗口画进 DC 时是按窗口自己的坐标画的，
            //    DC 比窗口小 → 内容被**裁掉**（而不是缩放）。
            //    缩放留到最后一步自己做（见 ScaleBgraBox）。
            EnsureBitmap(srcWidth, srcHeight);

            IntPtr hdc = Win32.GetDC(hwnd);
            bool ok = false;
            try
            {
                // PW_RENDERFULLCONTENT 让被遮挡的窗口也能正确渲染
                ok = Win32.PrintWindow(hwnd, _memDC, Win32.PW_RENDERFULLCONTENT);
                if (!ok)
                {
                    // 回退：BitBlt 窗口 DC
                    ok = Win32.BitBlt(_memDC, 0, 0, srcWidth, srcHeight, hdc, 0, 0, Win32.SRCCOPY);
                }
            }
            finally
            {
                Win32.ReleaseDC(hwnd, hdc);
            }
            if (!ok) return null;

            int lines = ReadPixels(srcHeight, _bgra);
            if (lines == 0) return null;

            // 缩放（自适应降分辨率 / 上限裁剪都走这里）
            byte[] bgra = _bgra;
            bool needScale = outW != srcWidth;
            if (needScale)
            {
                bgra = ScaleBgra(_bgra, srcWidth, srcHeight, outW, outH);
                BgraToNv12(bgra, _nv12, outW, outH);
            }
            else
            {
                // 宽度一致 → 只是高度被裁（16 对齐），按源行距读
                BgraToNv12(_bgra, _nv12, outW, outH, srcWidth, srcHeight);
            }

            LastTimings = $"窗口采集 (PrintWindow {srcWidth}×{srcHeight} → {outW}×{outH})";
            outWidth = outW;
            outHeight = outH;
            return _nv12;
        }
    }

    /// <summary>
    /// 取一份最近一帧的 BGRA 拷贝（调试用：把"采集到的画面"存成图片，
    /// 以便和平板上显示的内容对比）。
    /// </summary>
    public byte[]? CopyLastBgra()
    {
        lock (_lock)
        {
            return _engine.CopyLastBgra();
        }
    }

    /// <summary>请求留一份当前帧的副本（存 PNG 用）。</summary>
    public void RequestSnapshot() => _engine.RequestSnapshot();

    /// <summary>最近一帧的宽（调试用）。</summary>
    public int LastFrameWidth => _engine.LastWidth;

    /// <summary>最近一帧的高（调试用）。</summary>
    public int LastFrameHeight => _engine.LastHeight;

    private int _lastFrameWidth;
    private int _lastFrameHeight;

    /// <summary>最近一次抓到的 BGRA 缓冲（流水线交替，诊断/存帧用）。</summary>
    private byte[]? _lastBgra;

    private void EnsureBitmap(int width, int height)
    {
        // 桌面变了也要重建！
        //
        // 会话锁屏时输入桌面会从 Default 换成 Winlogon 的安全桌面，
        // 采集线程虽然 SetThreadDesktop 过去了，但**之前建的 DC 和 DIB section
        // 仍然绑在旧桌面上** —— 不重建的话 BitBlt 抓到的还是锁屏前的画面，
        // 平板上就永远看不到用户名/密码登录界面。
        IntPtr curDesk = Win32.CurrentThreadDesktop();

        if (_memDC != IntPtr.Zero && _bitmapWidth == width &&
            _bitmapHeight == height && _bitmapDesk == curDesk)
            return;

        ReleaseBitmap();

        IntPtr screenDC = Win32.GetDC(IntPtr.Zero);
        try
        {
            _memDC = Win32.CreateCompatibleDC(screenDC);

            // 用 DIB section 而不是 CreateCompatibleBitmap：
            // BitBlt 直接写进我们自己的像素内存，省掉 GetDIBits 的
            // DDB→DIB 转换拷贝（10 MB/帧 @30fps 就是 300 MB/s 的差别）。
            var info = new Win32.BITMAPINFO
            {
                biSize = Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = width,
                biHeight = -height,   // 负数 = 自上而下
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,    // BI_RGB
            };

            _bitmap = Win32.CreateDIBSection(screenDC, ref info, Win32.DIB_RGB_COLORS,
                out _dibBits, IntPtr.Zero, 0);
            if (_bitmap == IntPtr.Zero)
            {
                // 兜底：老办法
                _bitmap = Win32.CreateCompatibleBitmap(screenDC, width, height);
                _dibBits = IntPtr.Zero;
            }

            _oldBitmap = Win32.SelectObject(_memDC, _bitmap);
            _bitmapWidth = width;
            _bitmapHeight = height;
            _bitmapDesk = curDesk;
        }
        finally
        {
            Win32.ReleaseDC(IntPtr.Zero, screenDC);
        }

        int needed = width * height * 4;
        if (_bgra.Length < needed) _bgra = new byte[needed];
        // 第二个缓冲（交替用，转换线程读上一个时不能被覆盖）
        if (_bgraAlt.Length < needed) _bgraAlt = new byte[needed];

        // NV12 大小：Y 平面 + 两个色度平面（宽高已对齐到偶数）
        int nv12Size = width * height * 3 / 2;
        if (_nv12.Length < nv12Size) _nv12 = new byte[nv12Size];
    }

    /// <summary>
    /// 把位图像素取到托管数组。
    ///
    /// 有 DIB section 时直接 memcpy（一次），否则退回 GetDIBits。
    ///
    /// ⚠️ **必须指定目标缓冲**：采集是流水线的（抓屏 ∥ 颜色转换），
    ///    抓屏线程和转换线程要**交替**用两块 BGRA 缓冲 ——
    ///    转换线程还在读上一块的时候，抓屏线程正在写这一块。
    ///    以前固定写 `_bgra`，导致交出去的那块根本没内容（转换出的是垃圾 → 闪屏）。
    /// </summary>
    private int ReadPixels(int height, byte[] target)
    {
        int bytes = _bitmapWidth * height * 4;

        _lastFrameWidth = _bitmapWidth;
        _lastFrameHeight = height;
        _lastBgra = target;

        if (_dibBits != IntPtr.Zero)
        {
            Marshal.Copy(_dibBits, target, 0, bytes);
            return height;
        }

        var info = new Win32.BITMAPINFO
        {
            biSize = Marshal.SizeOf<Win32.BITMAPINFO>(),
            biWidth = _bitmapWidth,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0,
        };
        return Win32.GetDIBits(_memDC, _bitmap, 0, (uint)height, target, ref info, Win32.DIB_RGB_COLORS);
    }

    private void ReleaseBitmap()
    {
        if (_memDC != IntPtr.Zero)
        {
            if (_oldBitmap != IntPtr.Zero) Win32.SelectObject(_memDC, _oldBitmap);
            if (_bitmap != IntPtr.Zero) Win32.DeleteObject(_bitmap);
            Win32.DeleteDC(_memDC);
        }
        _memDC = IntPtr.Zero;
        _bitmap = IntPtr.Zero;
        _dibBits = IntPtr.Zero;
        _oldBitmap = IntPtr.Zero;
        _bitmapDesk = IntPtr.Zero;
        _bitmapWidth = _bitmapHeight = 0;
    }

    /// <summary>
    /// BGRA → NV12 转换，**直接读 DIB section 的像素内存**（不做任何拷贝）。
    ///
    /// 为什么要有这个重载
    /// ------------------
    /// 常规路径是 `BitBlt → DIB section → GetDIBits（拷到托管数组）→ 转换`，
    /// 中间那次拷贝是 **8 MB 读 + 8 MB 写**。
    /// 平时只要 2 ms，但**多线程采集时**（两个线程同时抢内存带宽），
    /// 实测能涨到 20~40 ms —— 一帧的周期直接被它拖垮。
    ///
    /// 直接从 DIB 的像素内存转，既省掉这 16 MB 的搬运，
    /// 又因为数据刚被 BitBlt 写过、还在缓存里，转换本身也更快。
    /// </summary>
    /// <param name="src">源像素内存（DIB section 的 bits 指针）。</param>
    /// <param name="nv12">输出 NV12。</param>
    /// <param name="width">输出宽度。</param>
    /// <param name="height">输出高度。</param>
    /// <param name="srcStride">源每行的字节数（= 源宽 × 4）。</param>
    // 融合面积平均（Area-Box）缩放 + NV12 转换的水平区间查表缓存（避免每帧分配数组）
    private static readonly object _fusedScaleLock = new();
    private static int[]? _fusedX0;
    private static int[]? _fusedX1;
    private static int _fusedSrcW, _fusedDstW;

    // 预计算定点数倒数表 inv[n] = round(65536 / n)，消除像素内循环的整数除法
    private static readonly int[] _invTable64 = BuildInvTable64();
    private static int[] BuildInvTable64()
    {
        var t = new int[65];
        t[0] = 0;
        for (int i = 1; i < t.Length; i++) t[i] = (65536 + i / 2) / i;
        return t;
    }

    /// <summary>
    /// **融合多线程面积平均（Area-Box）缩放 + BGRA → NV12**（直接从显存/DIB 指针读取，零中间缓冲）。
    ///
    /// 为什么用 Area-Box 而不是 2×2 双线性：
    ///   在高分屏（如 2880×1800 → 1728×1072 或 2200×1376）缩小显示时，2×2 双线性会漏采
    ///   1px 细笔画，导致中文字体边缘虚化/忽粗忽细。面积平均把目标像素覆盖的每一个源像素
    ///   都纳入计算（配合定点数倒数查表消除除法 + Parallel.For 多核并行），
    ///   既保留完整字体笔画，又只需 ~4~6 ms（零 21MB 中间拷贝）。
    /// </summary>
    public static unsafe void ScaleAndBgraToNv12(
        IntPtr src, int srcStride, int srcX, int srcY, int srcW, int srcH,
        byte[] nv12, int dstW, int dstH)
    {
        if (src == IntPtr.Zero || dstW <= 0 || dstH <= 0 || srcW <= 0 || srcH <= 0) return;
        if (nv12.Length < dstW * dstH * 3 / 2) return;

        int[] x0, x1;
        lock (_fusedScaleLock)
        {
            if (_fusedX0 is null || _fusedX0.Length < dstW || _fusedSrcW != srcW || _fusedDstW != dstW)
            {
                _fusedX0 = new int[dstW];
                _fusedX1 = new int[dstW];
                for (int dx = 0; dx < dstW; dx++)
                {
                    int xa = (int)((long)dx * srcW / dstW);
                    int xb = (int)((long)(dx + 1) * srcW / dstW);
                    if (xb <= xa) xb = xa + 1;
                    if (xb > srcW) xb = srcW;
                    _fusedX0[dx] = xa;
                    _fusedX1[dx] = xb;
                }
                _fusedSrcW = srcW;
                _fusedDstW = dstW;
            }
            x0 = _fusedX0!;
            x1 = _fusedX1!;
        }

        int ySize = dstW * dstH;
        int pairs = (dstH + 1) / 2;
        int[] invTab = _invTable64;
        nint srcBase = (nint)((byte*)src + (long)srcY * srcStride + (long)srcX * 4);

        fixed (byte* dstPtr = nv12)
        {
            nint dstAddr = (nint)dstPtr;
            int chunks = pairs >= 128 ? Math.Min(pairs, Math.Max(2, Environment.ProcessorCount * 2)) : 1;

            Action<int> processBand = band =>
            {
                int ryStart = band * pairs / chunks;
                int ryEnd = (band + 1) * pairs / chunks;
                byte* s = (byte*)srcBase;
                byte* dst = (byte*)dstAddr;

                for (int ry = ryStart; ry < ryEnd; ry++)
                {
                    int y = ry * 2;
                    int y1 = y + 1 < dstH ? y + 1 : dstH - 1;

                    int sy0a = (int)((long)y * srcH / dstH);
                    int sy1a = (int)((long)(y + 1) * srcH / dstH);
                    if (sy1a <= sy0a) sy1a = sy0a + 1;
                    if (sy1a > srcH) sy1a = srcH;
                    int rowsA = sy1a - sy0a;

                    int sy0b = (int)((long)y1 * srcH / dstH);
                    int sy1b = (int)((long)(y1 + 1) * srcH / dstH);
                    if (sy1b <= sy0b) sy1b = sy0b + 1;
                    if (sy1b > srcH) sy1b = srcH;
                    int rowsB = sy1b - sy0b;

                    byte* rowBaseA = s + (long)sy0a * srcStride;
                    byte* rowBaseB = s + (long)sy0b * srcStride;
                    byte* yRow0 = dst + (long)y * dstW;
                    byte* yRow1 = dst + (long)y1 * dstW;
                    byte* uvRow = dst + ySize + (long)ry * dstW;

                    for (int x = 0; x < dstW; x += 2)
                    {
                        int ox1 = x + 1 < dstW ? x + 1 : dstW - 1;
                        int xa0 = x0[x], cols0 = x1[x] - xa0;
                        int xa1 = x0[ox1], cols1 = x1[ox1] - xa1;

                        // 先顺序读行 A 的相邻两列，再顺序读行 B —— 显著降低显存 staging 缓存未命中
                        SampleAreaBox(rowBaseA + (long)xa0 * 4, srcStride, rowsA, cols0, invTab, out int b00, out int g00, out int r00);
                        SampleAreaBox(rowBaseA + (long)xa1 * 4, srcStride, rowsA, cols1, invTab, out int b01, out int g01, out int r01);
                        SampleAreaBox(rowBaseB + (long)xa0 * 4, srcStride, rowsB, cols0, invTab, out int b10, out int g10, out int r10);
                        SampleAreaBox(rowBaseB + (long)xa1 * 4, srcStride, rowsB, cols1, invTab, out int b11, out int g11, out int r11);

                        // BT.709 全范围 Y（0~255）
                        yRow0[x]   = ClampByte((54 * r00 + 183 * g00 + 18 * b00 + 128) >> 8);
                        yRow0[ox1] = ClampByte((54 * r01 + 183 * g01 + 18 * b01 + 128) >> 8);
                        yRow1[x]   = ClampByte((54 * r10 + 183 * g10 + 18 * b10 + 128) >> 8);
                        yRow1[ox1] = ClampByte((54 * r11 + 183 * g11 + 18 * b11 + 128) >> 8);

                        int avgB = (b00 + b01 + b10 + b11) >> 2;
                        int avgG = (g00 + g01 + g10 + g11) >> 2;
                        int avgR = (r00 + r01 + r10 + r11) >> 2;

                        uvRow[x]     = ClampByte(((-29 * avgR - 99 * avgG + 128 * avgB) >> 8) + 128);
                        uvRow[x + 1] = ClampByte(((128 * avgR - 116 * avgG - 12 * avgB) >> 8) + 128);
                    }
                }
            };

            if (chunks > 1)
                Parallel.For(0, chunks, processBand);
            else
                processBand(0);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static unsafe void SampleAreaBox(
        byte* p0, int stride, int rows, int cols, int[] invTab,
        out int b, out int g, out int r)
    {
        if (rows == 1)
        {
            if (cols == 1)
            {
                b = p0[0]; g = p0[1]; r = p0[2];
                return;
            }
            if (cols == 2)
            {
                b = (p0[0] + p0[4] + 1) >> 1;
                g = (p0[1] + p0[5] + 1) >> 1;
                r = (p0[2] + p0[6] + 1) >> 1;
                return;
            }
        }
        else if (rows == 2)
        {
            byte* p1 = p0 + stride;
            if (cols == 1)
            {
                b = (p0[0] + p1[0] + 1) >> 1;
                g = (p0[1] + p1[1] + 1) >> 1;
                r = (p0[2] + p1[2] + 1) >> 1;
                return;
            }
            if (cols == 2)
            {
                b = (p0[0] + p0[4] + p1[0] + p1[4] + 2) >> 2;
                g = (p0[1] + p0[5] + p1[1] + p1[5] + 2) >> 2;
                r = (p0[2] + p0[6] + p1[2] + p1[6] + 2) >> 2;
                return;
            }
        }

        int sB = 0, sG = 0, sR = 0;
        for (int rIdx = 0; rIdx < rows; rIdx++)
        {
            byte* row = p0 + (long)rIdx * stride;
            for (int c = 0; c < cols; c++, row += 4)
            {
                sB += row[0]; sG += row[1]; sR += row[2];
            }
        }
        int n = rows * cols;
        if (n < 65)
        {
            int inv = invTab[n];
            b = (sB * inv + 32768) >> 16;
            g = (sG * inv + 32768) >> 16;
            r = (sR * inv + 32768) >> 16;
        }
        else
        {
            b = sB / n; g = sG / n; r = sR / n;
        }
    }

    public static unsafe void BgraToNv12(IntPtr src, byte[] nv12, int width, int height, int srcStride)
    {
        if (src == IntPtr.Zero || nv12.Length < width * height * 3 / 2) return;

        int ySize = width * height;
        int maxX = width;
        int maxY = height;
        int pairs = (maxY + 1) / 2;
        nint srcAddr = src;

        fixed (byte* dstPtr = nv12)
        {
            nint dstAddr = (nint)dstPtr;
            Action<int> processPair = ry =>
            {
                byte* s = (byte*)srcAddr;
                byte* dst = (byte*)dstAddr;
                int y = ry * 2;
                int y1 = y + 1 < maxY ? y + 1 : maxY - 1;
                byte* row0 = s + (long)y * srcStride;
                byte* row1 = s + (long)y1 * srcStride;
                byte* yRow = dst + (long)y * width;
                byte* yRow1 = dst + (long)y1 * width;
                byte* uvRow = dst + ySize + (long)ry * width;

                for (int x = 0; x < maxX; x += 2)
                {
                    int x1 = x + 1 < maxX ? x + 1 : maxX - 1;

                    byte* p00 = row0 + (long)x * 4;
                    byte* p01 = row0 + (long)x1 * 4;
                    byte* p10 = row1 + (long)x * 4;
                    byte* p11 = row1 + (long)x1 * 4;

                    // BT.709 全范围（见 BgraToNv12(byte[]...) 的注释）
                    yRow[x]   = ClampByte(((54 * p00[2] + 183 * p00[1] + 18 * p00[0] + 128) >> 8));
                    yRow[x1]  = ClampByte(((54 * p01[2] + 183 * p01[1] + 18 * p01[0] + 128) >> 8));
                    yRow1[x]  = ClampByte(((54 * p10[2] + 183 * p10[1] + 18 * p10[0] + 128) >> 8));
                    yRow1[x1] = ClampByte(((54 * p11[2] + 183 * p11[1] + 18 * p11[0] + 128) >> 8));

                    int avgB = (p00[0] + p01[0] + p10[0] + p11[0]) >> 2;
                    int avgG = (p00[1] + p01[1] + p10[1] + p11[1]) >> 2;
                    int avgR = (p00[2] + p01[2] + p10[2] + p11[2]) >> 2;

                    uvRow[x]     = ClampByte(((-29 * avgR - 99 * avgG + 128 * avgB) >> 8) + 128);
                    uvRow[x + 1] = ClampByte(((128 * avgR - 116 * avgG - 12 * avgB) >> 8) + 128);
                }
            };

            if (pairs >= 128)
                Parallel.For(0, pairs, processPair);
            else
                for (int ry = 0; ry < pairs; ry++) processPair(ry);
        }
    }

    /// <summary>
    /// BGRA → NV12 转换（**全范围 0~255 + BT.709**）。
    ///
    /// 宽高为偶数时色度平面恰为 (w/2)×(h/2)，总大小 = w*h*3/2，
    /// 与 Media Foundation 编码器期望的输入尺寸一致。
    ///
    /// ⚠️ 三个容易错的地方（都踩过）：
    ///
    /// **① NV12 的色度是「交错」的**（U,V,U,V,...），
    /// 不是 I420 那种 U 平面 + V 平面分离存放。
    /// 写成分离的 → 编码器按 NV12 解读 → **色度全错，颜色发紫/发绿**
    /// （Windows 登录界面那种蓝紫渐变最明显）。
    ///
    /// **② 源缓冲的行距是 srcWidth**，不是输出宽度。
    /// 屏幕 1920×1080 而 H.264 要求 16 的倍数 → 输出 1920×1072，
    /// 如果按 1072 读源数据，每行都会错位 → 画面逐行剪切 + 色度算错。
    ///
    /// **③ 必须用「全范围」而不是 limited（16~235）**。
    /// 早先这里用的是 BT.601 limited（Y = 0.299R+0.587G+0.114B **+16**），
    /// 但 GDI 抓屏拿到的是 0~255 的 sRGB：
    ///   - limited 把亮部压到 235、暗部抬到 16 → **白白浪费 36 级亮度**，
    ///     编码器量化后渐变出现台阶（用户说的"色深不如显示器"）；
    ///   - 解码端若按 full 解读，会把 16~235 再拉开 → 暗部发灰、对比度低。
    /// 现在统一成全范围 + BT.709，并且在编码器的媒体类型上**显式声明**
    /// （MF_MT_VIDEO_NOMINAL_RANGE = 0_255、MF_MT_YUV_MATRIX = BT709），
    /// 让平板端的 MediaCodec 按同样的规则还原。
    ///
    /// BT.709 系数（8.8 定点）：
    ///   Y  =  0.2126R + 0.7152G + 0.0722B        （+128 舍入）
    ///   Cb = -0.1146R - 0.3854G + 0.5000B + 128
    ///   Cr =  0.5000R - 0.4542G - 0.0458B + 128
    /// </summary>
    /// <param name="width">输出宽度（NV12 里的）。</param>
    /// <param name="height">输出高度（NV12 里的）。</param>
    /// <param name="srcWidth">源 BGRA 的行距（0 = 与 width 相同）。</param>
    /// <param name="srcHeight">源 BGRA 的行数（0 = 与 height 相同）。</param>
    public static void BgraToNv12(byte[] bgra, byte[] nv12, int width, int height,
                                  int srcWidth = 0, int srcHeight = 0)
    {
        if (srcWidth <= 0) srcWidth = width;
        if (srcHeight <= 0) srcHeight = height;

        int ySize = width * height;
        int maxX = Math.Min(width, srcWidth);
        int maxY = Math.Min(height, srcHeight);

        // ⚠️ 这里必须用裸指针：C# 的带边界检查的数组访问 + 每像素 12 次
        //    索引乘法要 8 ms/帧（1920×1072），改成指针后 ~3 ms。
        //    采集整体只有 ~50 ms，这一段占了 1/6，值得优化。
        unsafe
        {
            fixed (byte* src = bgra)
            fixed (byte* dst = nv12)
            {
                for (int y = 0; y < maxY; y += 2)
                {
                    int y1 = y + 1 < maxY ? y + 1 : maxY - 1;
                    byte* row0 = src + (long)y * srcWidth * 4;
                    byte* row1 = src + (long)y1 * srcWidth * 4;
                    byte* yRow = dst + (long)y * width;
                    byte* yRow1 = dst + (long)y1 * width;

                    for (int x = 0; x < maxX; x += 2)
                    {
                        int x1 = x + 1 < maxX ? x + 1 : maxX - 1;

                        // 取 2×2 块（越界处复用边缘像素）
                        byte* p00 = row0 + (long)x * 4;
                        byte* p01 = row0 + (long)x1 * 4;
                        byte* p10 = row1 + (long)x * 4;
                        byte* p11 = row1 + (long)x1 * 4;

                        // BT.709 **全范围**（0~255）—— 见方法注释③
                        //
                        // 系数（8.8 定点，缩放 256 倍后取整）：
                        //   Y  = ( 54R + 183G +  18B + 128) >> 8   → 0.2109/0.7148/0.0703
                        //   Cb = (-29R -  99G + 128B + 128) >> 8   → -0.1133/-0.3867/ 0.5
                        //   Cr = (128R - 116G -  12B + 128) >> 8   →  0.5   /-0.4531/-0.0469
                        //
                        // ⚠️ 这里**不能加 16 / 减 16**：那是 limited range 的做法，
                        //    会白白吃掉 36 级亮度（= 色深变浅 + 渐变出台阶）。
                        yRow[x]  = ClampByte(((54 * p00[2] + 183 * p00[1] + 18 * p00[0] + 128) >> 8));
                        yRow[x1] = ClampByte(((54 * p01[2] + 183 * p01[1] + 18 * p01[0] + 128) >> 8));
                        yRow1[x] = ClampByte(((54 * p10[2] + 183 * p10[1] + 18 * p10[0] + 128) >> 8));
                        yRow1[x1] = ClampByte(((54 * p11[2] + 183 * p11[1] + 18 * p11[0] + 128) >> 8));

                        // 色度：4 个像素平均
                        int avgB = (p00[0] + p01[0] + p10[0] + p11[0]) >> 2;
                        int avgG = (p00[1] + p01[1] + p10[1] + p11[1]) >> 2;
                        int avgR = (p00[2] + p01[2] + p10[2] + p11[2]) >> 2;

                        // NV12：**交错**存放 U,V（每行 width 字节 = width/2 对 UV）
                        //
                        // ⚠️⚠️ 色度的 +128 是**中心偏移**（0.5 = 128/256），
                        //    必须在移位**外面**：((-29R-99G+128B) >> 8) + 128
                        //    写成 (-29R-99G+128B+128) >> 8 等于把偏移也除了 256
                        //    → Cb 变成 ~1 而不是 ~129 → **整个画面发绿**（踩过）。
                        int ci = (y / 2) * width + (x / 2) * 2;
                        dst[ySize + ci]     = ClampByte(((-29 * avgR - 99 * avgG + 128 * avgB) >> 8) + 128);
                        dst[ySize + ci + 1] = ClampByte(((128 * avgR - 116 * avgG - 12 * avgB) >> 8) + 128);
                    }
                }
            }
        }
    }

    private static byte ClampByte(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);

    // ------------------------------------------------------------------
    // 锐化（预锐化，抵消平板端的放大模糊）
    // ------------------------------------------------------------------
    //
    // 为什么需要它
    // ------------
    // Windows 源是 1920×1072，平板是 3048×2032，横屏铺满时画面被**放大 1.6×**。
    // 平板的 SurfaceView 用显示器的缩放器做插值（双线性），插值本身就是一次模糊 ——
    // 文字边缘被抹平，这就是"看起来不精细"的**主要原因**。
    //
    // 码率再高也救不回来：源里就没有那么多细节，是插值把边缘糊掉的。
    //
    // 怎么办
    // ------
    // 在**编码之前**先把画面锐化一下（unsharp mask），提前把边缘"顶回来"，
    // 抵消掉平板端那次插值带来的模糊 —— 这是图像缩放的标准做法
    // （"pre-sharpen before upscale"）。
    //
    // 只锐化**亮度平面（Y）**：色度是 2×2 下采样的，锐化色度只会放大色块噪点。
    //
    // 参数
    // ----
    // amount = 0 → 不处理；0.4~0.8 比较自然；再大就会出白边（halo）。
    //
    [ThreadStatic]
    private static byte[]? _sharpenBuf;

    /// <summary>
    /// 对 NV12 的亮度平面做一次 unsharp mask（原地修改）。
    /// </summary>
    /// <param name="nv12">NV12 数据（Y 平面在前）。</param>
    /// <param name="width">宽度。</param>
    /// <param name="height">高度。</param>
    /// <param name="amount">锐化强度，0 = 不处理。</param>
    public static void SharpenLuma(byte[] nv12, int width, int height, double amount)
    {
        if (amount <= 0 || width < 3 || height < 3) return;

        int ySize = width * height;
        if (nv12.Length < ySize) return;

        var buf = _sharpenBuf;
        if (buf is null || buf.Length < ySize)
        {
            buf = new byte[ySize];
            _sharpenBuf = buf;
        }

        int amt = (int)(amount * 256);        // 定点化：避免每像素一次浮点
        if (amt <= 0) return;

        int chunks = height >= 256 ? Math.Min(height, Math.Max(2, Environment.ProcessorCount * 2)) : 1;

        // 并行拷贝原 Y 平面到临时缓冲（替代单线程 3.3 MB BlockCopy）
        if (chunks > 1)
        {
            Parallel.For(0, chunks, band =>
            {
                int off = band * ySize / chunks;
                int len = (band + 1) * ySize / chunks - off;
                Buffer.BlockCopy(nv12, off, buf, off, len);
            });
        }
        else
        {
            Buffer.BlockCopy(nv12, 0, buf, 0, ySize);
        }

        unsafe
        {
            fixed (byte* pOut = nv12)
            fixed (byte* pSrc = buf)
            {
                nint outAddr = (nint)pOut;
                nint srcAddr = (nint)pSrc;
                int lastX = width - 1;
                int lastY = height - 1;

                Action<int> processBand = band =>
                {
                    int yStart = band * height / chunks;
                    int yEnd = (band + 1) * height / chunks;
                    for (int y = yStart; y < yEnd; y++)
                    {
                        byte* row = (byte*)outAddr + (long)y * width;
                        byte* src = (byte*)srcAddr + (long)y * width;
                        byte* up = (byte*)srcAddr + (long)(y > 0 ? y - 1 : 0) * width;
                        byte* down = (byte*)srcAddr + (long)(y < lastY ? y + 1 : lastY) * width;

                        SharpenPixel(row, src, up, down, 0, width, amt);
                        for (int x = 1; x < lastX; x++)
                        {
                            int c = src[x];
                            int l = src[x - 1], r = src[x + 1], u = up[x], d = down[x];

                            // CAS 风格对比度自适应锐化（Contrast-Adaptive Sharpening）
                            int minV = c, maxV = c;
                            if (l < minV) minV = l; else if (l > maxV) maxV = l;
                            if (r < minV) minV = r; else if (r > maxV) maxV = r;
                            if (u < minV) minV = u; else if (u > maxV) maxV = u;
                            if (d < minV) minV = d; else if (d > maxV) maxV = d;

                            int contrast = maxV - minV;
                            if (contrast <= 2) { row[x] = (byte)c; continue; }

                            int blur = (l + r + u + d) >> 2;
                            int gain = contrast > 140 ? (amt * 3) >> 2 : amt;
                            int v = c + (((c - blur) * gain) >> 8);

                            int overshoot = contrast >> 4;
                            if (overshoot > 10) overshoot = 10;
                            int lo = minV - overshoot;
                            int hi = maxV + overshoot;
                            if (v < lo) v = lo;
                            else if (v > hi) v = hi;
                            row[x] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
                        }
                        SharpenPixel(row, src, up, down, lastX, width, amt);
                    }
                };

                if (chunks > 1)
                    Parallel.For(0, chunks, processBand);
                else
                    processBand(0);
            }
        }
    }

    /// <summary>锐化一个边界像素（左右邻居夹住自己）。</summary>
    private static unsafe void SharpenPixel(byte* row, byte* src, byte* up, byte* down,
                                            int x, int width, int amt)
    {
        int c = src[x];
        int l = src[x > 0 ? x - 1 : 0];
        int r = src[x < width - 1 ? x + 1 : width - 1];
        int blur = (l + r + up[x] + down[x]) >> 2;
        int v = c + (((c - blur) * amt) >> 8);
        row[x] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
    }

    /// <summary>
    /// 把桌面绝对坐标注入为鼠标事件（用于触摸回传）。
    ///
    /// 注意：SendInput 要求调用线程**挂在输入桌面上**，
    /// 否则会静默失败（返回 0）。触摸事件是在 TCP 接收线程上处理的，
    /// 那个线程默认不在输入桌面上 —— 所以这里先切一次
    /// （AttachThreadToDefaultDesktop 内部按线程缓存，代价可忽略）。
    /// </summary>
    /// <returns>SendInput 实际注入的事件数；0 表示失败。</returns>
    public static int InjectMouse(int desktopX, int desktopY, bool leftDown, bool leftUp,
                                  bool rightDown = false, bool rightUp = false)
    {
        bool attached = Win32.AttachThreadToDefaultDesktop(out string attachDetail);

        // 注意：**不要**因为在安全桌面就改走窗口消息。
        // 实测（控制台会话停在登录界面时）：
        //   鼠标 SendInput → **成功**（SAS 过滤器只拦键盘，不拦鼠标）
        //   键盘 SendInput → err=5 ACCESS_DENIED（被 SAS 过滤器拦掉）
        // 走 PostMessage 反而更糟（XAML 界面不处理窗口消息）。
        // 所以鼠标一律用 SendInput。
        var (vLeft, vTop, vWidth, vHeight) = GetVirtualScreen();

        // 归一化到 0..65535（MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK 期望的坐标系：
        // 0 对应 vLeft，65535 对应 vLeft + vWidth - 1）
        int nx = (int)Math.Round(((double)(desktopX - vLeft) / Math.Max(1, vWidth - 1)) * 65535.0);
        int ny = (int)Math.Round(((double)(desktopY - vTop) / Math.Max(1, vHeight - 1)) * 65535.0);
        nx = Math.Clamp(nx, 0, 65535);
        ny = Math.Clamp(ny, 0, 65535);

        var inputs = new List<Win32.INPUT>();

        if (leftDown || leftUp || rightDown || rightUp)
        {
            inputs.Add(new Win32.INPUT
            {
                type = Win32.INPUT_MOUSE,
                u = new Win32.InputUnion
                {
                    mi = new Win32.MOUSEINPUT
                    {
                        dx = nx,
                        dy = ny,
                        dwFlags = Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK
                                  | (leftDown ? Win32.MOUSEEVENTF_LEFTDOWN : 0)
                                  | (leftUp ? Win32.MOUSEEVENTF_LEFTUP : 0)
                                  | (rightDown ? Win32.MOUSEEVENTF_RIGHTDOWN : 0)
                                  | (rightUp ? Win32.MOUSEEVENTF_RIGHTUP : 0),
                    },
                },
            });
        }
        else
        {
            inputs.Add(new Win32.INPUT
            {
                type = Win32.INPUT_MOUSE,
                u = new Win32.InputUnion
                {
                    mi = new Win32.MOUSEINPUT
                    {
                        dx = nx,
                        dy = ny,
                        dwFlags = Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK,
                    },
                },
            });
        }

        int sent = (int)Win32.SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Win32.INPUT>());
        if (sent == 0)
        {
            // SendInput 走的是会话的输入队列，会被这些情况挡住：
            //   - 会话输入桌面被安全桌面接管（RDP 断开）
            //   - 会话里没有持有焦点的窗口（前台窗口是 Idle）
            //   - UIPI（注入方完整性级别低于目标窗口）
            //
            // 退一步：直接把鼠标消息发给指针下面的窗口 ——
            // 这是远程控制类工具的经典做法，不经过输入队列，也就不受上面几条限制。
            sent = PostMouseToWindow(desktopX, desktopY, leftDown, leftUp, rightDown, rightUp) ? 1 : 0;
            LastInjectMode = sent > 0 ? "窗口消息" : "";
        }
        else
        {
            LastInjectMode = "SendInput";
        }

        if (sent == 0)
        {
            int sessionId = GetCurrentSessionId();
            LastInjectError = $"SendInput 失败 err={Marshal.GetLastWin32Error()}，" +
                              $"会话{sessionId}状态={Win32.GetSessionState(sessionId)}，" +
                              $"切桌面={attached}({attachDetail})";
        }
        return sent;
    }

    /// <summary>
    /// 注入滚轮事件（用于触摸回传）。
    /// </summary>
    /// <param name="delta">滚动格数，正 = 向上/远离用户，负 = 向下。</param>
    /// <returns>SendInput 实际注入的事件数；0 表示失败。</returns>
    /// <remarks>
    /// ⚠️ 这段逻辑以前在 <c>LinkSessionRunner.InjectScroll</c> 里，**直接构造
    ///    <c>Win32.INPUT</c> 调 <c>SendInput</c>，完全绕开 <c>IInputInjector</c>** ——
    ///    结果就是选了虚拟 HID 后端时滚轮仍然走 SendInput，在安全桌面上必然失效。
    ///    现在收进注入后端，抽象才真正生效。
    /// </remarks>
    public static int InjectScroll(int delta)
    {
        // 滚轮和鼠标按键一样，SendInput 需要调用线程挂在输入桌面上。
        Win32.AttachThreadToDefaultDesktop(out _);

        var inputs = new[]
        {
            new Win32.INPUT
            {
                type = Win32.INPUT_MOUSE,
                u = new Win32.InputUnion
                {
                    mi = new Win32.MOUSEINPUT
                    {
                        // 一格 = WHEEL_DELTA(120)
                        mouseData = unchecked((uint)delta * Win32.WHEEL_DELTA),
                        dwFlags = Win32.MOUSEEVENTF_WHEEL,
                    },
                },
            },
        };

        int sent = (int)Win32.SendInput(1, inputs, Marshal.SizeOf<Win32.INPUT>());
        if (sent == 0)
        {
            LastInjectError = $"滚轮 SendInput 失败 err={Marshal.GetLastWin32Error()}";
        }
        return sent;
    }

    /// <summary>最近一次注入用的方式（诊断用）。</summary>
    public static string LastInjectMode { get; private set; } = "";

    /// <summary>
    /// 当前是不是停在 **Windows 登录界面**（Winlogon 的安全桌面）。
    ///
    /// ⚠️ 这时**注入的输入进不去**：
    /// * 键盘：`SendInput` 返回 `ACCESS_DENIED (5)`（安全桌面只接受物理键盘和 SAS）；
    /// * **鼠标**：按键会被 **SAS 过滤器**丢掉 ——
    ///   实测（2026-12-03）：鼠标**移动**能进去（登录界面上的按钮会出现悬停高亮），
    ///   但**按键（Down/Up）被丢弃** → 看得见鼠标动、点不动。
    ///   `SendInput` 的返回值仍然是"成功"（事件进了输入队列），所以不能只看返回值。
    ///
    /// 只有**虚拟 HID 驱动**（真·硬件级输入，SAS 过滤器认不出来）能点登录界面。
    /// 平板端要据此提示用户，而不是让人对着没反应的界面猜。
    /// </summary>
    public static bool IsOnSecureDesktop()
    {
        // 桌面名不是 "Default" → 在 Winlogon 的安全桌面上。
        //
        // ⚠️ 这里用 TryIsSecureDesktop 而不是 IsSecureDesktop：
        //    后者在"判不出来"时会保守地返回 true，会把下面那套更准的兜底**短路掉**，
        //    于是明明在正常桌面上也会被当成登录界面（平板端一直提示"点不动"）。
        //    所以要先把"判不出来"和"真的是安全桌面"区分开。
        if (Win32.TryIsSecureDesktop(out bool secure)) return secure;

        // 桌面名读不出来时的兜底：**看前台窗口属于哪个进程**。
        //
        // ⚠️ 之前这里是按窗口**标题**猜的（标题含"登录"/"Sign in"/"Lock"）。
        // 问题很大：任何标题里带"登录"的应用窗口（很多国产软件的登录框）
        // 都会被误判成安全桌面 → 状态在"正常桌面/登录界面"之间反复乱翻，
        // 平板端的提示和输入可用性判断跟着一起乱跳。
        //
        // 登录界面真正的窗口属于 LogonUI.exe / CredentialUIBroker.exe，
        // 用进程名判断不会误伤普通应用。
        string proc = Win32.GetForegroundProcessName();
        return proc == "logonui" || proc == "credentialuibroker";
    }

    /// <summary>
    /// 判断一个窗口是不是 Windows 登录界面（LogonUI）的窗口。
    ///
    /// 登录界面画在 **Winlogon 的安全桌面**上（或至少不是我们采集线程所在的桌面），
    /// `PrintWindow` 只能抓到黑屏 —— 把采集目标切到它身上，
    /// 就等于"一帧都发不出去"，平板端画面永久冻结、fps 变 0。
    ///
    /// **这正是"连一段时间就断链"的根因**（实测 16:54:50 切到「Windows 登录」
    /// 窗口后，画面立刻冻住，之后 40 多分钟 fps 一直是 0）。
    ///
    /// 判据：先看标题，再看**进程名**（LogonUI.exe / CredentialUIBroker.exe）。
    /// 进程名最可靠 —— 标题会被本地化，而且普通应用也可能带"登录"字样。
    /// </summary>
    public static bool IsLogonWindow(WindowInfo win)
    {
        if (win is null) return false;

        string title = win.Title ?? "";
        if (title.Contains("Windows 登录", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("Windows 安全", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("Windows Hello", StringComparison.OrdinalIgnoreCase) ||
            title.Equals("Windows Logon", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            string proc = Win32.GetWindowProcessName(win.Handle);
            return proc == "logonui" || proc == "credentialuibroker";
        }
        catch
        {
            return false;
        }
    }

    /// <summary>最近一次键盘注入的诊断信息。</summary>
    public static string LastInjectDiag { get; private set; } = "";

    private static int _injectDiagCount;

    /// <summary>
    /// 注入一个键盘事件。
    ///
    /// 优先用字符注入（KEYEVENTF_UNICODE）：不依赖 Windows 的键盘布局，
    /// 中文/符号都能正确打出来。
    /// 没有字符时按虚拟键码注入（功能键、方向键、Enter 等）。
    /// </summary>
    /// <param name="vkCode">Windows 虚拟键码（VK_*）。</param>
    /// <param name="unicodeChar">字符的 Unicode 码点；0 表示没有字符。</param>
    /// <param name="down">true = 按下，false = 抬起。</param>
    public static bool InjectKey(int vkCode, int unicodeChar, bool down)
    {
        // **注入前必须重新 attach 到输入桌面** ——
        // 会话锁屏/切到登录界面时，输入桌面会换成 Winlogon 的安全桌面，
        // 不跟着走的话 SendInput 会被系统直接拒（err=5）。
        Win32.AttachThreadToDefaultDesktop(out _);

        var inputs = new List<Win32.INPUT>();

        if (unicodeChar > 0)
        {
            // 字符注入：wVk=0, wScan=Unicode 码点, KEYEVENTF_UNICODE
            inputs.Add(new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                u = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT
                    {
                        wVk = 0,
                        wScan = (ushort)unicodeChar,
                        dwFlags = Win32.KEYEVENTF_UNICODE | (down ? 0u : Win32.KEYEVENTF_KEYUP),
                        time = 0,
                        dwExtraInfo = IntPtr.Zero,
                    },
                },
            });
        }
        else if (vkCode > 0)
        {
            inputs.Add(new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                u = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT
                    {
                        wVk = (ushort)vkCode,
                        wScan = 0,
                        dwFlags = (down ? 0u : Win32.KEYEVENTF_KEYUP),
                        time = 0,
                        dwExtraInfo = IntPtr.Zero,
                    },
                },
            });
        }
        else
        {
            return false;
        }

        uint sent = Win32.SendInput((uint)inputs.Count, inputs.ToArray(),
            Marshal.SizeOf<Win32.INPUT>());

        // keybd_event 用的虚拟键码（字符注入时用对应字符的 VK）
        byte vkCodeForLegacy = unicodeChar > 0
            ? (byte)(char.ToUpperInvariant((char)unicodeChar) is char c && c is >= 'A' and <= 'Z'
                ? c - 'A' + 0x41
                : 0)
            : (byte)vkCode;

        bool usedFallback = false;
        if (sent == 0)
        {
            // SendInput 被拒（多半是安全桌面不接收注入的输入）。
            int err1 = Marshal.GetLastWin32Error();

            // 退一步：直接把按键消息发给前台窗口（不走输入队列）。
            // 凭据界面（"Windows 登录"）是个 DirectUI 窗口，
            // WM_CHAR 有可能生效 —— 试一下总没坏处。
            IntPtr hwnd = Win32.GetForegroundWindow();
            if (hwnd != IntPtr.Zero)
            {
                if (unicodeChar > 0)
                    Win32.PostMessage(hwnd, Win32.WM_CHAR, (IntPtr)unicodeChar, IntPtr.Zero);
                else
                    Win32.PostMessage(hwnd, down ? Win32.WM_KEYDOWN : Win32.WM_KEYUP,
                        (IntPtr)vkCode, IntPtr.Zero);
                LastInjectMode = "窗口消息(键盘)";
                LastInjectError = $"SendInput 被拒 err={err1}，改用窗口消息";
                sent = 1;
                usedFallback = true;
            }
            else if (vkCodeForLegacy != 0)
            {
                Win32.keybd_event(vkCodeForLegacy, 0, down ? 0u : Win32.KEYEVENTF_KEYUP, 0);
                LastInjectMode = "keybd_event";
                LastInjectError = $"SendInput 被拒 err={err1}，改用 keybd_event";
                sent = 1;
                usedFallback = true;
            }
            else
            {
                LastInjectError = $"SendInput 失败 err={err1}（键盘）";
            }
        }
        else
        {
            LastInjectMode = "SendInput(键盘)";
            LastInjectError = "";
        }

        // 诊断：注入到哪儿了？（锁屏时前台窗口是凭据界面，
        // 注入不进去的话多半是 SendInput 被安全桌面挡了。）
        if (++_injectDiagCount <= 3 || _injectDiagCount % 20 == 0)
        {
            IntPtr fg = Win32.GetForegroundWindow();
            LastInjectDiag = $"SendInput={sent}{(usedFallback ? "(fallback)" : "")} 前台窗口={fg} " +
                             $"标题=\"{Win32.GetWindowTitle(fg)}\" 桌面={Win32.GetThreadDesktopName()} " +
                             $"错误={LastInjectError}";
        }

        return sent != 0;
    }

    /// <summary>
    /// 直接把鼠标消息发给指针下面的窗口（SendInput 的备选路径）。
    ///
    /// 不经过会话输入队列，所以会话没有焦点窗口、或者输入桌面被安全桌面接管时也能用
    /// （远程控制类工具的经典做法）。
    /// </summary>
    public static bool InjectMouseViaMessage(int desktopX, int desktopY, bool leftDown, bool leftUp)
        => PostMouseToWindow(desktopX, desktopY, leftDown, leftUp);

    /// <summary>
    /// 直接把鼠标消息发给指针下面的窗口（SendInput 的备选路径）。
    ///
    /// 不经过会话输入队列，所以会话没有焦点窗口、或者输入桌面被安全桌面接管时也能用。
    /// </summary>
    private static bool PostMouseToWindow(int desktopX, int desktopY, bool leftDown, bool leftUp,
                                          bool rightDown = false, bool rightUp = false)
    {
        var screenPt = new Win32.POINT { X = desktopX, Y = desktopY };

        IntPtr hwnd = Win32.WindowFromPoint(screenPt);
        if (hwnd == IntPtr.Zero) return false;

        // 找最深的子窗口（点按钮时命中的是子控件）
        var clientPt = screenPt;
        Win32.ScreenToClient(hwnd, ref clientPt);
        IntPtr target = Win32.ChildWindowFromPointEx(hwnd, clientPt,
            Win32.CWP_SKIPINVISIBLE | Win32.CWP_ALL);
        if (target == IntPtr.Zero) target = hwnd;

        var pt = new Win32.POINT { X = desktopX, Y = desktopY };
        Win32.ScreenToClient(target, ref pt);

        int lParam = (pt.Y << 16) | (pt.X & 0xFFFF);
        IntPtr wParam = leftDown ? (IntPtr)Win32.MK_LBUTTON : IntPtr.Zero;
        IntPtr wParamRight = rightDown ? (IntPtr)Win32.MK_RBUTTON : IntPtr.Zero;

        bool ok = Win32.PostMessage(target, Win32.WM_MOUSEMOVE, wParam, (IntPtr)lParam);
        if (leftDown)
            ok &= Win32.PostMessage(target, Win32.WM_LBUTTONDOWN, wParam, (IntPtr)lParam);
        if (leftUp)
            ok &= Win32.PostMessage(target, Win32.WM_LBUTTONUP, IntPtr.Zero, (IntPtr)lParam);
        if (rightDown)
            ok &= Win32.PostMessage(target, Win32.WM_RBUTTONDOWN, wParamRight, (IntPtr)lParam);
        if (rightUp)
            ok &= Win32.PostMessage(target, Win32.WM_RBUTTONUP, IntPtr.Zero, (IntPtr)lParam);

        return ok;
    }

    /// <summary>当前进程所在的会话 id。</summary>
    public static int GetCurrentSessionId()
    {
        uint sid = 0;
        return ProcessIdToSessionId(GetCurrentProcessId(), out sid) == 0 ? -1 : (int)sid;
    }

    [DllImport("kernel32.dll")]
    private static extern uint ProcessIdToSessionId(uint pid, out uint sid);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    /// <summary>最近一次注入失败的原因（诊断用）。</summary>
    public static string LastInjectError { get; private set; } = "";

    public void Dispose()
    {
        lock (_lock)
        {
            // 停掉采集线程和颜色转换线程
            _engine.Dispose();
            ReleaseBitmap();
        }
    }
}
