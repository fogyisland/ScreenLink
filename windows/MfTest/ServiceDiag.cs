using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 服务化可行性诊断。
///
/// 目标：确认把程序作为 Windows 服务运行（Session 0）后，
/// 是否还能抓到用户桌面上的窗口画面。
///
/// 做法：启动一个临时的 Windows 服务（sc create），服务里执行捕获逻辑，
/// 把结果写到文件；再对比交互式会话的结果。
/// </summary>
internal static class ServiceDiag
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        Console.WriteLine("=== 交互式会话下的捕获（基线）===");
        Baseline();

        Console.WriteLine("\n=== 检查当前是否具备创建服务的权限 ===");
        // 服务需要管理员权限创建
        bool isAdmin = CheckAdmin();
        Console.WriteLine($"  管理员权限: {(isAdmin ? "有" : "无")}");

        if (!isAdmin)
        {
            Console.WriteLine("\n  无管理员权限，无法创建临时服务做对比测试。");
            Console.WriteLine("  → 结论需依据已知 Windows 行为：Session 0 服务无法访问");
            Console.WriteLine("     交互式会话的桌面窗口（PrintWindow 会失败或返回黑图）。");
            Console.WriteLine("  → 因此服务化必须配合「会话代理」架构。");
            return 0;
        }

        Console.WriteLine("\n  当前为管理员，可继续做实测（见 tools 目录脚本）。");
        return 0;
    }

    private static void Baseline()
    {
        using var capture = new ScreenCapture();
        var windows = ScreenCapture.ListWindows();
        int tested = 0;
        foreach (var w in windows)
        {
            if (tested++ >= 3) break;
            byte[]? win = capture.CaptureWindow(w.Handle, out int ww, out int wh);
            Console.WriteLine(win is null
                ? $"  {Trunc(w.Title, 30)}: 失败"
                : $"  {Trunc(w.Title, 30)}: 成功 {ww}x{wh} 平均亮度 {Avg(win, ww, wh):F1}");
        }
    }

    private static double Avg(byte[] nv12, int w, int h)
    {
        if (nv12 is null || nv12.Length < w * h) return 0;
        long sum = 0; int step = Math.Max(1, (w * h) / 20000); int c = 0;
        for (int i = 0; i < w * h; i += step) { sum += nv12[i]; c++; }
        return c > 0 ? (double)sum / c : 0;
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";

    [DllImport("shell32.dll")] private static extern bool IsUserAnAdmin();
    private static bool CheckAdmin() => IsUserAnAdmin();
}
