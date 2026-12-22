using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Test;

/// <summary>GDI 采集诊断：定位 BitBlt / PrintWindow 失败的原因。</summary>
internal static class CaptureDiag
{
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var (x, y, w, h) = ScreenCapture.GetVirtualScreen();
        Console.WriteLine($"虚拟桌面: {w}×{h} @ ({x},{y})");
        Console.WriteLine($"SM_CXSCREEN={GetSM(0)} SM_CYSCREEN={GetSM(1)}");

        // 1) 屏幕 DC 的 BitBlt
        TestBitBlt(w, h, x, y, "整屏");

        // 2) 缩小的区域
        TestBitBlt(Math.Min(640, w), Math.Min(360, h), x, y, "左上 640×360");

        // 3) PrintWindow（找一个可见窗口）
        var windows = ScreenCapture.ListWindows();
        Console.WriteLine($"\n可见窗口数: {windows.Count}");
        foreach (var win in windows.Take(5))
            Console.WriteLine($"  {win.Title} ({win.ProcessName}) {win.Width}×{win.Height}");

        if (windows.Count > 0)
        {
            Console.WriteLine("\n=== PrintWindow 测试 ===");
            TestPrintWindow(windows[0]);
        }

        // 4) 看看 GDI 错误码
        Console.WriteLine($"\nGetLastWin32Error = {Marshal.GetLastWin32Error()}");

        // 5) DXGI 枚举 + 副屏 DuplicateOutput / DuplicateOutput1 诊断
        Console.WriteLine("\n=== DXGI 适配器与输出 ===");
        foreach (var d in ScreenCapture.ListDisplays().Where(d => d.IsAttached))
        {
            Console.WriteLine($"GDI Display[{d.Index}] {d.DeviceName} {d.Width}x{d.Height} @({d.Left},{d.Top}) Primary={d.IsPrimary} {d.DeviceString}");
            var cap = DxgiCapture.TryCreate(d.Left, d.Top, d.Width, d.Height);
            Console.WriteLine($"  DxgiCapture.TryCreate => {(cap != null ? $"OK {cap.DeviceName} {cap.Width}x{cap.Height}" : "FAIL: " + DxgiCapture.LastCreateError)}");
            if (cap == null && !string.IsNullOrEmpty(DxgiCapture.LastCreateDetail))
                Console.WriteLine($"  Detail: {DxgiCapture.LastCreateDetail}");
            cap?.Dispose();
        }
    }

    private static int GetSM(int i) => Win32.GetSystemMetrics(i);

    private static void TestBitBlt(int w, int h, int x, int y, string label)
    {
        IntPtr screenDC = Win32.GetDC(IntPtr.Zero);
        IntPtr memDC = IntPtr.Zero;
        try
        {
            memDC = Win32.CreateCompatibleDC(screenDC);
            IntPtr bmp = Win32.CreateCompatibleBitmap(screenDC, w, h);
            IntPtr old = Win32.SelectObject(memDC, bmp);

            bool ok = Win32.BitBlt(memDC, 0, 0, w, h, screenDC, x, y, Win32.SRCCOPY | Win32.CAPTUREBLT);
            Console.WriteLine($"BitBlt({label} {w}×{h}) -> {ok}, err={Marshal.GetLastWin32Error()}");

            // 读几个像素看看是不是全黑
            var info = new Win32.BITMAPINFO
            {
                biSize = Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            var buf = new byte[w * h * 4];
            int lines = Win32.GetDIBits(memDC, bmp, 0, (uint)h, buf, ref info, Win32.DIB_RGB_COLORS);
            Console.WriteLine($"  GetDIBits -> {lines} 行");
            if (lines > 0)
            {
                // 统计非零像素
                int nonZero = 0;
                for (int i = 0; i < buf.Length; i += 4)
                    if (buf[i] != 0 || buf[i + 1] != 0 || buf[i + 2] != 0) nonZero++;
                Console.WriteLine($"  非黑像素: {nonZero} / {w * h}");
            }

            Win32.SelectObject(memDC, old);
            Win32.DeleteObject(bmp);
        }
        finally
        {
            if (memDC != IntPtr.Zero) Win32.DeleteDC(memDC);
            Win32.ReleaseDC(IntPtr.Zero, screenDC);
        }
    }

    private static void TestPrintWindow(WindowInfo win)
    {
        IntPtr screenDC = Win32.GetDC(IntPtr.Zero);
        IntPtr memDC = Win32.CreateCompatibleDC(screenDC);
        try
        {
            IntPtr bmp = Win32.CreateCompatibleBitmap(screenDC, win.Width, win.Height);
            IntPtr old = Win32.SelectObject(memDC, bmp);

            bool ok = Win32.PrintWindow(win.Handle, memDC, Win32.PW_RENDERFULLCONTENT);
            Console.WriteLine($"PrintWindow -> {ok}, err={Marshal.GetLastWin32Error()}");

            var info = new Win32.BITMAPINFO
            {
                biSize = Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = win.Width,
                biHeight = -win.Height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            var buf = new byte[win.Width * win.Height * 4];
            int lines = Win32.GetDIBits(memDC, bmp, 0, (uint)win.Height, buf, ref info, Win32.DIB_RGB_COLORS);
            Console.WriteLine($"  GetDIBits -> {lines} 行");
            if (lines > 0)
            {
                int nonZero = 0;
                for (int i = 0; i < buf.Length; i += 4)
                    if (buf[i] != 0 || buf[i + 1] != 0 || buf[i + 2] != 0) nonZero++;
                Console.WriteLine($"  非黑像素: {nonZero} / {win.Width * win.Height}");
            }

            Win32.SelectObject(memDC, old);
            Win32.DeleteObject(bmp);
        }
        finally
        {
            Win32.DeleteDC(memDC);
            Win32.ReleaseDC(IntPtr.Zero, screenDC);
        }
    }
}
