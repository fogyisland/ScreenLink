using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ScreenLink.Windows.Core.Capture;

/// <summary>
/// 对比几种**读屏路径**的耗时 —— 找出最快的那个。
///
/// 必须在**真正采集的那个会话**里跑（不同会话的桌面不同，耗时差很多）。
///
/// 已知背景（2026-12-03 实测，1920×1080 物理控制台的安全桌面）：
///   * BitBlt 整屏            34.2 ms
///   * BitBlt 一半宽          17.0 ms   ← 跟面积成正比
///   * DIB 内存 → 托管数组     0.85 ms  ← 纯内存拷贝只要 0.85 ms
/// 也就是说 BitBlt 比 memcpy 慢 34 倍 —— 不是"拷贝慢"，是**取屏幕内容**这条路径慢。
/// 这个类负责把各种可能的取屏方式都试一遍，找出快的那条。
/// </summary>
public static class DcBench
{
    /// <summary>跑一遍各种读屏路径的对比，把结果写成文本返回。</summary>
    public static string Run()
    {
        var sb = new System.Text.StringBuilder();

        Win32.AttachThreadToDefaultDesktop(out string detail);
        sb.AppendLine($"  桌面: {detail}");
        sb.AppendLine($"  会话: {System.Diagnostics.Process.GetCurrentProcess().SessionId}");

        var (vx, vy, vw, vh) = ScreenCapture.GetVirtualScreen();
        sb.AppendLine($"  虚拟屏幕: {vw}x{vh} @ ({vx},{vy})");
        sb.AppendLine();

        IntPtr screenDC = Win32.GetDC(IntPtr.Zero);
        if (screenDC == IntPtr.Zero)
        {
            sb.AppendLine("  GetDC(NULL) 返回 0（这个会话没有屏幕？）");
            return sb.ToString();
        }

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

        const int N = 20;
        try
        {
            // ---- 1) 现在的做法：BitBlt + CAPTUREBLT ----
            int ok = 0;
            double t1 = Time(N, () =>
            {
                if (Win32.BitBlt(memDC, 0, 0, vw, vh, screenDC, vx, vy,
                        Win32.SRCCOPY | Win32.CAPTUREBLT)) ok++;
            });
            sb.AppendLine($"  1) BitBlt +CAPTUREBLT（现在的做法）: {t1:F2} ms（成功 {ok}/{N}）");

            // ---- 2) 去掉 CAPTUREBLT ----
            ok = 0;
            double t2 = Time(N, () =>
            {
                if (Win32.BitBlt(memDC, 0, 0, vw, vh, screenDC, vx, vy,
                        Win32.SRCCOPY)) ok++;
            });
            sb.AppendLine($"  2) BitBlt 不带 CAPTUREBLT          : {t2:F2} ms（成功 {ok}/{N}）");

            // ---- 3) GetDIBits 直接从屏幕 DC 取 ----
            ok = 0;
            var dibBuf = new byte[vw * vh * 4];
            var infoDown = info;          // GetDIBits 用正高度（自上而下）
            infoDown.biHeight = vh;
            double t3 = Time(N, () =>
            {
                int lines = Win32.GetDIBits(screenDC, IntPtr.Zero, 0, (uint)vh,
                                            dibBuf, ref infoDown, Win32.DIB_RGB_COLORS);
                if (lines != 0) ok++;
            });
            sb.AppendLine($"  3) GetDIBits(屏幕 DC)              : {t3:F2} ms（成功 {ok}/{N}）");

            // ---- 4) CreateDC("DISPLAY") ----
            IntPtr dispDC = CreateDisplayDC();
            if (dispDC != IntPtr.Zero)
            {
                ok = 0;
                double t4 = Time(N, () =>
                {
                    if (Win32.BitBlt(memDC, 0, 0, vw, vh, dispDC, vx, vy,
                            Win32.SRCCOPY)) ok++;
                });
                sb.AppendLine($"  4) CreateDC(DISPLAY) → BitBlt      : {t4:F2} ms（成功 {ok}/{N}）");
                ReleaseDC(IntPtr.Zero, dispDC);
            }

            // ---- 5) 显示器自己的 DC ----
            IntPtr monDC = FindPrimaryMonitorDC();
            if (monDC != IntPtr.Zero)
            {
                ok = 0;
                double t5 = Time(N, () =>
                {
                    if (Win32.BitBlt(memDC, 0, 0, vw, vh, monDC, 0, 0,
                            Win32.SRCCOPY)) ok++;
                });
                sb.AppendLine($"  5) 显示器 DC → BitBlt             : {t5:F2} ms（成功 {ok}/{N}）");
                ReleaseDC(IntPtr.Zero, monDC);
            }
            else
            {
                sb.AppendLine("  5) 显示器 DC                       : 拿不到");
            }

            // ---- 6) 小区域：看看"固定开销"有多大 ----
            ok = 0;
            double t6 = Time(N, () =>
            {
                if (Win32.BitBlt(memDC, 0, 0, 320, 240, screenDC, vx, vy,
                        Win32.SRCCOPY)) ok++;
            });
            sb.AppendLine($"  6) BitBlt 小区域 320x240           : {t6:F2} ms（成功 {ok}/{N}）");

            // ---- 7) StretchBlt 1:1 ----
            ok = 0;
            double t7 = Time(N, () =>
            {
                if (StretchBlt(memDC, 0, 0, vw, vh, screenDC, vx, vy, vw, vh,
                        Win32.SRCCOPY)) ok++;
            });
            sb.AppendLine($"  7) StretchBlt 1:1                  : {t7:F2} ms（成功 {ok}/{N}）");

            // ---- 8) 纯内存拷贝（理论下限） ----
            var buf = new byte[vw * vh * 4];
            double t8 = Time(N, () => Marshal.Copy(bits, buf, 0, buf.Length));
            sb.AppendLine($"  8) DIB 内存 → 托管数组（纯拷贝）    : {t8:F2} ms（{vw * vh * 4 / 1024 / 1024} MB）");

            // ---- 9) DXGI 桌面复制（GPU 路径）----
            using var dxgi = DxgiCapture.TryCreate();
            if (dxgi is null)
            {
                sb.AppendLine("  9) DXGI 桌面复制                    : 建不起来 —— " + DxgiCapture.LastCreateError);
            }
            else
            {
                sb.AppendLine($"  9) DXGI 桌面复制 {dxgi.Width}x{dxgi.Height}：");

                // 连取 3 秒，统计真实帧率和每帧耗时
                var nv12 = new byte[dxgi.Width * dxgi.Height * 3 / 2];
                int count = 0, timeouts = 0;
                double grabTotal = 0, convertTotal = 0;
                var deadline = Stopwatch.StartNew();
                while (deadline.ElapsedMilliseconds < 3000)
                {
                    var g = Stopwatch.StartNew();
                    if (!dxgi.TryBeginFrame(120, out IntPtr data, out int rowPitch))
                    {
                        timeouts++;
                        dxgi.EndFrame();
                        continue;
                    }
                    grabTotal += g.Elapsed.TotalMilliseconds;

                    var c = Stopwatch.StartNew();
                    ScreenCapture.BgraToNv12(data, nv12, dxgi.Width, dxgi.Height, rowPitch);
                    convertTotal += c.Elapsed.TotalMilliseconds;

                    dxgi.EndFrame();
                    count++;
                }
                double secs = Math.Max(0.001, deadline.Elapsed.TotalSeconds);
                sb.AppendLine($"     3 秒内取到 {count} 帧（超时 {timeouts} 次）= {count / secs:F1} fps");
                if (count > 0)
                {
                    sb.AppendLine($"     每帧：取帧 {grabTotal / count:F2} ms + 转换 {convertTotal / count:F2} ms" +
                                  $" = {(grabTotal + convertTotal) / count:F2} ms");
                }
                if (timeouts > 0)
                {
                    sb.AppendLine("     ⚠️ 有超时 → 画面长时间不变（DXGI 只在画面变化时给新帧）");
                }
            }
            // ---- 10) DXGI 到底在哪种情况下建得起来 ----
            sb.AppendLine("  10) DXGI 创建条件对比：");

            Probe("主线程（当前线程）", false);
            Probe("后台线程（不切桌面）", false, newThread: true);
            Probe("后台线程（切到输入桌面）", true, newThread: true);

            void Probe(string label, bool attach, bool newThread = false)
            {
                if (newThread)
                {
                    var t = new Thread(() => ProbeOne(label, attach));
                    t.Start();
                    t.Join(15000);
                }
                else
                {
                    ProbeOne(label, attach);
                }
            }

            void ProbeOne(string label, bool attach)
            {
                string attachInfo = "";
                if (attach) Win32.AttachThreadToDefaultDesktop(out attachInfo);
                var c = DxgiCapture.TryCreate();
                sb.AppendLine($"      {label,-24}: {(c != null ? "成功 " + c.Width + "x" + c.Height : "失败 —— " + DxgiCapture.LastCreateError)}");
                c?.Dispose();
            }
        }
        finally
        {
            Win32.DeleteObject(dib);
            Win32.DeleteDC(memDC);
            Win32.ReleaseDC(IntPtr.Zero, screenDC);
        }

        return sb.ToString();
    }
    private static double Time(int n, Action a)
    {
        a();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++) a();
        sw.Stop();
        return sw.Elapsed.TotalMilliseconds / n;
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
                                          IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, int rop);

    // ⚠️ CreateDC 在 **gdi32.dll**（不是 user32）—— 放错 DLL 会报
    //    "Unable to find an entry point named 'CreateDCW' in DLL 'user32.dll'"
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateDCW", ExactSpelling = true)]
    private static extern IntPtr CreateDCW(string lpDriverName, string lpDeviceName, string lpDevMode, IntPtr lpSecurityAttributes);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr lprc, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    private static IntPtr CreateDisplayDC() => CreateDCW("DISPLAY", null!, null!, IntPtr.Zero);

    /// <summary>拿到主显示器的 DC（比 GetDC(NULL) 更"接近"显示驱动）。</summary>
    private static IntPtr FindPrimaryMonitorDC()
    {
        IntPtr result = IntPtr.Zero;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMon, hdc, lprc, lParam) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                // 主显示器 = 第一个（flags & MONITORINFOF_PRIMARY）
                if ((mi.dwFlags & 1) != 0)
                {
                    result = GetDC(hMon);
                    return false;
                }
                if (result == IntPtr.Zero) result = GetDC(hMon);
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }
}
