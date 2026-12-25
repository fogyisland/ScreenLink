using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Core.Tools;

/// <summary>连续抓帧，统计相邻帧差异（判断画面有多静止）。</summary>
public static class FrameIdleProbe
{
    public static string Run(string? deviceName, int count, int intervalMs)
    {
        var sb = new System.Text.StringBuilder();
        var displays = ScreenCapture.ListDisplays();
        DisplayInfo? target = null;
        foreach (var d in displays)
        {
            if (!string.IsNullOrWhiteSpace(deviceName) &&
                d.DeviceName.Equals(deviceName, StringComparison.OrdinalIgnoreCase)) { target = d; break; }
        }
        target ??= displays.FirstOrDefault(d => d.IsAttached && d.Width >= 1920);
        if (target is null) { sb.AppendLine("找不到目标显示器"); return sb.ToString(); }

        int w = Math.Min(target.Width, 2880), h = Math.Min(target.Height, 1800);
        sb.AppendLine($"=== {target.DeviceName}  {w}x{h}  连抓 {count} 帧（间隔 {intervalMs} ms）===");

        IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
        IntPtr memDc = IntPtr.Zero, dib = IntPtr.Zero;
        try
        {
            memDc = Win32.CreateCompatibleDC(screenDc);
            var info = new Win32.BITMAPINFO
            {
                biSize = Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32, biCompression = 0,
            };
            dib = Win32.CreateDIBSection(screenDc, ref info, Win32.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
            Win32.SelectObject(memDc, dib);

            var prev = new byte[w * h];
            var cur = new byte[w * h];
            int sameCount = 0, nearCount = 0;
            var swAll = Stopwatch.StartNew();

            for (int i = 0; i < count; i++)
            {
                Win32.BitBlt(memDc, 0, 0, w, h, screenDc, target.Left, target.Top, Win32.SRCCOPY);
                // 只取亮度通道的抽样来判差异（步长 4 像素 = 每 4 个 BGRA 字节取 1）
                for (int p = 0, k = 0; k < prev.Length; k += 4, p++) cur[p] = Marshal.ReadByte(bits, k * 1);
                // 注意：上面按字节取的是 B 通道；判"有没有变化"够用

                if (i > 0)
                {
                    int diff = 0;
                    for (int p = 0; p < prev.Length; p++) { if (prev[p] != cur[p]) diff++; }
                    double pct = diff * 100.0 / prev.Length;
                    if (diff == 0) sameCount++;
                    else if (pct < 0.01) nearCount++;
                    if (i <= 12) sb.AppendLine($"  帧 {i,3}: 与上一帧差异 {pct,7:F4}%");
                }
                Array.Copy(cur, prev, prev.Length);
                if (i < count - 1) Thread.Sleep(intervalMs);
            }
            swAll.Stop();

            sb.AppendLine();
            sb.AppendLine($"  完全相同的相邻帧: {sameCount}/{count - 1}");
            sb.AppendLine($"  差异 < 0.01% 的   : {nearCount}/{count - 1}");
            sb.AppendLine($"  总耗时 {swAll.Elapsed.TotalMilliseconds:F0} ms");
            sb.AppendLine(sameCount + nearCount > (count - 1) / 2
                ? "  → 画面**大部分时间是静止的** ⇒ 『静止帧不编码』值得做"
                : "  → 画面一直在变 ⇒ 『静止帧不编码』收益有限");
        }
        finally
        {
            if (dib != IntPtr.Zero) Win32.DeleteObject(dib);
            if (memDc != IntPtr.Zero) Win32.DeleteDC(memDc);
            Win32.ReleaseDC(IntPtr.Zero, screenDc);
        }
        return sb.ToString();
    }
}
