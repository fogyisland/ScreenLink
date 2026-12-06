using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 以 Session 0（服务会话）身份运行，检测捕获能力。
///
/// 由 Windows 服务宿主拉起；结果写入文件供对比。
/// </summary>
internal static class Session0Probe
{
    public static int Run(string[] args)
    {
        string outPath = args.Length > 1 ? args[1] : @"C:\ProgramData\ScreenLink\session0-probe.txt";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"SessionId = {GetCurrentSessionId()}");
        sb.AppendLine($"Interactive = {Environment.UserInteractive}");

        try
        {
            var (vx, vy, vw, vh) = ScreenCapture.GetVirtualScreen();
            sb.AppendLine($"VirtualScreen = {vw}x{vh} @ {vx},{vy}");

            using var capture = new ScreenCapture();

            byte[]? region = capture.CaptureRegion(vx, vy, vw, vh, out int rw, out int rh);
            sb.AppendLine(region is null
                ? "ScreenDC: FAILED (null)"
                : $"ScreenDC: OK {rw}x{rh} avg={Avg(region, rw, rh):F1}");

            var windows = ScreenCapture.ListWindows();
            sb.AppendLine($"Windows visible = {windows.Count}");
            int tested = 0;
            foreach (var w in windows)
            {
                if (tested++ >= 5) break;
                byte[]? win = capture.CaptureWindow(w.Handle, out int ww, out int wh);
                sb.AppendLine(win is null
                    ? $"  [{Trunc(w.Title, 40)}] FAILED"
                    : $"  [{Trunc(w.Title, 40)}] OK {ww}x{wh} avg={Avg(win, ww, wh):F1}");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"EXCEPTION: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllText(outPath, sb.ToString());
        }
        catch { }

        return 0;
    }

    private static double Avg(byte[] nv12, int w, int h)
    {
        if (nv12 is null || nv12.Length < w * h) return 0;
        long sum = 0; int step = Math.Max(1, (w * h) / 20000); int c = 0;
        for (int i = 0; i < w * h; i += step) { sum += nv12[i]; c++; }
        return c > 0 ? (double)sum / c : 0;
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";

    [DllImport("kernel32.dll")] private static extern uint ProcessIdToSessionId(uint pid, out uint sid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();

    private static int GetCurrentSessionId()
    {
        uint sid;
        return ProcessIdToSessionId(GetCurrentProcessId(), out sid) == 0 ? -1 : (int)sid;
    }
}
