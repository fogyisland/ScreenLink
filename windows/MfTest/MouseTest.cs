using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 诊断 SendInput 为什么返回 ACCESS_DENIED。
///
/// 最常见的原因是 **UIPI**（用户界面权限隔离）：
/// SendInput 只能注入到**完整性级别不高于自己**的窗口。
/// 如果前台窗口属于一个"以管理员身份运行"的程序（High IL），
/// 而注入方是普通权限（Medium IL），SendInput 就会返回 0 + ERROR_ACCESS_DENIED。
///
/// 这个探针打印：
///   - 本进程（注入方）的完整性级别
///   - 前台窗口所属进程及其完整性级别
///   - 两者对比
///
/// 用法: dotnet run -- mouse [x] [y]
/// </summary>
internal static class MouseTest
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out POINT p);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int len, out int returnLen);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("advapi32.dll")]
    private static extern uint GetSidSubAuthority(IntPtr sid, uint sub);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenIntegrityLevel = 25;

    /// <summary>取进程的完整性级别（"Medium"/"High"/"System"…）。</summary>
    private static string IntegrityOf(uint pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return "?";

        try
        {
            if (!OpenProcessToken(h, TOKEN_QUERY, out IntPtr token)) return "?";
            try
            {
                GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out int len);
                if (len <= 0) return "?";

                IntPtr buf = Marshal.AllocHGlobal(len);
                try
                {
                    if (!GetTokenInformation(token, TokenIntegrityLevel, buf, len, out _)) return "?";
                    IntPtr sid = Marshal.ReadIntPtr(buf);
                    IntPtr count = GetSidSubAuthorityCount(sid);
                    uint sub = GetSidSubAuthority(sid, (uint)(count.ToInt64() - 1));
                    return sub switch
                    {
                        0 => "Untrusted",
                        1 => "Low",
                        2 => "Medium",
                        3 => "High",
                        4 => "System",
                        _ => $"SID({sub})",
                    };
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(h); }
    }

    public static int Run(int x, int y)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var me = Process.GetCurrentProcess();
        Console.WriteLine($"本进程: {me.ProcessName} (PID {me.Id}), 会话 {me.SessionId}");
        Console.WriteLine($"  完整性级别 = {IntegrityOf((uint)me.Id)}");

        IntPtr fg = GetForegroundWindow();
        uint fgPid = 0;
        GetWindowThreadProcessId(fg, out fgPid);
        string fgName = "?";
        try { fgName = Process.GetProcessById((int)fgPid).ProcessName; } catch { }
        Console.WriteLine($"前台窗口: PID {fgPid} ({fgName}), 完整性级别 = {IntegrityOf(fgPid)}");

        Console.WriteLine($"窗口站 = {Win32.GetProcessWindowStationName()}");
        Console.WriteLine($"切桌面: {Win32.AttachThreadToDefaultDesktop(out string detail)} ({detail})");
        Console.WriteLine($"线程桌面 = {Win32.GetThreadDesktopName()}");

        GetCursorPos(out var before);
        Console.WriteLine($"移动前光标: ({before.X},{before.Y})");

        var (vLeft, vTop, vWidth, vHeight) = ScreenCapture.GetVirtualScreen();
        Console.WriteLine($"虚拟屏幕: {vWidth}x{vHeight} @ ({vLeft},{vTop})");

        // 方式 1：SetCursorPos（直接移动光标，不经过输入队列，也没有 UIPI 限制）
        bool ok1 = SetCursorPos(x, y);
        System.Threading.Thread.Sleep(300);
        GetCursorPos(out var after1);
        Console.WriteLine($"SetCursorPos({x},{y}) = {ok1}, err={Marshal.GetLastWin32Error()}, " +
                          $"光标现在 ({after1.X},{after1.Y})");

        // 方式 2：SendInput（完整注入，但受 UIPI / 焦点限制）
        int sent = ScreenCapture.InjectMouse(x, y, leftDown: false, leftUp: false);
        System.Threading.Thread.Sleep(300);
        GetCursorPos(out var after);
        Console.WriteLine($"SendInput 返回 {sent}, err={Marshal.GetLastWin32Error()}");
        Console.WriteLine($"移动后光标: ({after.X},{after.Y})");

        // 兜底路径验证：直接给指针下面的窗口发鼠标消息，
        // 看目标窗口会不会因此获得焦点（说明消息真的送到了）。
        IntPtr fgBefore = GetForegroundWindow();
        Console.WriteLine();
        Console.WriteLine("--- 验证窗口消息注入 ---");
        Console.WriteLine($"注入前前台窗口 PID = {GetWindowPid(fgBefore)}");

        bool ok = ScreenCapture.InjectMouseViaMessage(x, y, leftDown: true, leftUp: true);
        System.Threading.Thread.Sleep(600);

        IntPtr fgAfter = GetForegroundWindow();
        Console.WriteLine($"消息注入返回 {ok}");
        Console.WriteLine($"注入后前台窗口 PID = {GetWindowPid(fgAfter)}");
        Console.WriteLine(fgAfter != fgBefore
            ? "→ 目标窗口获得焦点，窗口消息注入有效"
            : "→ 前台窗口没变化（消息可能没被应用处理）");

        return 0;
    }

    private static uint GetWindowPid(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);
}
