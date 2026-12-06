using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Test;

/// <summary>
/// Session 0 捕获能力诊断。
///
/// Windows 服务运行在 Session 0（服务会话），与用户的交互式桌面（Session 1+）
/// 隔离。在 Session 0 中：
///   - GetDC(NULL) 拿到的屏幕 DC 通常抓不到内容（黑图）；
///   - PrintWindow 对其他进程的窗口也可能失败。
///
/// 这个诊断用于确定服务化后是否需要"会话代理"（在用户会话中运行的辅助进程）。
/// </summary>
internal static class SessionDiag
{
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 当前进程所在的会话 ID
        int sessionId = GetCurrentSessionId();
        Console.WriteLine($"当前进程 SessionId = {sessionId}");
        Console.WriteLine(sessionId == 0
            ? "  → 当前处于 Session 0（服务会话）"
            : "  → 当前处于交互式用户会话");
        Console.WriteLine();

        // 1) 屏幕 DC 抓取
        var (vx, vy, vw, vh) = ScreenCapture.GetVirtualScreen();
        Console.WriteLine($"=== 屏幕 DC 抓取 ({vw}x{vh} @ {vx},{vy}) ===");
        using var capture = new ScreenCapture();
        byte[]? region = capture.CaptureRegion(vx, vy, vw, vh, out int rw, out int rh);
        Console.WriteLine(region is null
            ? "  结果: 失败（返回 null）"
            : $"  结果: 成功 {rw}x{rh}，亮度统计: {AnalyzeBrightness(region, rw, rh)}");

        // 2) 窗口抓取
        Console.WriteLine("\n=== 窗口抓取 (PrintWindow) ===");
        var windows = ScreenCapture.ListWindows();
        Console.WriteLine($"  可见窗口数: {windows.Count}");
        int tested = 0;
        foreach (var w in windows)
        {
            if (tested++ >= 4) break;
            byte[]? win = capture.CaptureWindow(w.Handle, out int ww, out int wh);
            Console.WriteLine(win is null
                ? $"  {Truncate(w.Title, 34)}: 失败"
                : $"  {Truncate(w.Title, 34)}: 成功 {ww}x{wh}，亮度统计: {AnalyzeBrightness(win, ww, wh)}");
        }
    }

    /// <summary>统计 NV12 帧的平均亮度（用于判断是否为黑图）。</summary>
    private static string AnalyzeBrightness(byte[] nv12, int width, int height)
    {
        if (nv12 is null || nv12.Length < width * height) return "N/A";
        long sum = 0;
        int ySize = width * height;
        int step = Math.Max(1, ySize / 20000);
        int count = 0;
        for (int i = 0; i < ySize; i += step) { sum += nv12[i]; count++; }
        double avg = count > 0 ? (double)sum / count : 0;
        string verdict = avg < 4 ? "  ← 几乎全黑" : avg < 20 ? "  ← 偏暗" : "  ← 有内容";
        return $"平均亮度 {avg:F1}{verdict}";
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s.Substring(0, max) + "…";

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint ProcessIdToSessionId(uint processId, out uint sessionId);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    private static int GetCurrentSessionId()
    {
        uint sid;
        if (ProcessIdToSessionId(GetCurrentProcessId(), out sid) != 0) return (int)sid;
        return -1;
    }
}
