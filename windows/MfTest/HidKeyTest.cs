using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Input;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 虚拟 HID 的**端到端**自检：走产品代码路径（<see cref="VirtualHidInjector.SendKey"/>），
/// 看按键到底有没有进系统。
///
/// # 为什么不能直接看 GetAsyncKeyState
///
/// 虚拟 HID 的输入由 win32k 送进**活动控制台会话**（登录界面所在的那个会话）。
/// 诊断工具通常跑在 RDP 会话里（也就是另一个会话），
/// 那里调 <c>GetAsyncKeyState</c> 永远是 0 —— 会得出"注入无效"的错误结论。
///
/// # 可靠信号：LED 状态回传
///
/// 按 NumLock 时，如果 win32k 真的处理了这个键，它会**翻转 NumLock**，
/// 然后通过输出报告（<c>IOCTL_HID_WRITE_REPORT</c>）把新的 LED 状态
/// 发回设备。驱动把每次收到的 LED 状态写进日志
/// （<c>LED 状态回传</c> 那行）。
///
/// 这个信号**跨会话**成立（LED 是设备级状态，不分会话），
/// 所以是"按键真的进了系统"的确凿证据。
///
/// 用法：MfTest.exe hidkey [轮数]
/// </summary>
internal static class HidKeyTest
{
    public static int Run(string[] args)
    {
        int rounds = args.Length > 1 ? int.Parse(args[1]) : 3;

        Console.WriteLine("=== 虚拟 HID 端到端自检 ===");
        Console.WriteLine();

        var injector = new VirtualHidInjector();
        bool available = injector.IsAvailable;
        Console.WriteLine($"  设备可用: {(available ? "是" : "否(驱动没装 / 打不开)")}");
        if (!available)
        {
            Console.WriteLine();
            Console.WriteLine("  先把驱动装上再测:");
            Console.WriteLine("    windows\\ScreenLink.VirtualHidUmdf\\build-umdf.ps1");
            return 1;
        }

        Console.WriteLine($"  设备路径: {VirtualHidInjector.DevicePathForDiagnostics ?? "(未知)"}");
        Console.WriteLine();

        string logPath = @"C:\ProgramData\ScreenLink\logs\hid-driver.log";
        long logStart = LogSize(logPath);
        Console.WriteLine($"  日志基线: {logStart} 字节  {logPath}");
        Console.WriteLine();

        Console.WriteLine($"  按 NumLock {rounds} 轮 (每轮: 按下 + 抬起)...");
        for (int i = 0; i < rounds; i++)
        {
            bool down = injector.SendKey(0x90 /* VK_NUMLOCK */, 0, true, KeyModifiers.None);
            Thread.Sleep(120);
            bool up = injector.SendKey(0x90, 0, false, KeyModifiers.None);
            Thread.Sleep(500);
            Console.WriteLine($"    第 {i + 1} 轮: 按下={down} 抬起={up}");
        }

        Thread.Sleep(300);
        injector.Dispose();

        // 看日志里新增了什么
        string added = LogReadFrom(logPath, logStart);
        Console.WriteLine();
        Console.WriteLine("  --- 驱动日志(本轮新增)---");
        if (added.Length == 0)
        {
            Console.WriteLine("    (没有新增内容 -- 这很可疑, SET_FEATURE 应该到达驱动)");
        }
        else
        {
            foreach (var line in added.Split('\n'))
            {
                var t = line.Trim();
                if (t.Length > 0) Console.WriteLine("    " + t);
            }
        }

        // LED 状态回传是"按键真的进系统了"的确凿证据
        int ledCount = CountOccurrences(added, "LED 状态回传");
        var ledStates = ExtractLedStates(added);

        Console.WriteLine();
        Console.WriteLine("  --- 判定 ---");
        Console.WriteLine($"    LED 状态回传次数: {ledCount}  状态=({string.Join(",", ledStates)})");

        // ⚠️ 别拿 "SET_FEATURE 到达驱动" 当判据：
        //    驱动里那条日志是**调试开关**（SL_LOG_VERBOSE_REPORT）控制的，
        //    发布构建里故意不记（正常打字每秒几十行会淹没有用信息）。
        //    所以只看 LED —— 它来自 win32k，是系统侧的确认，
        //    比"我们自己收到请求"强得多。
        bool pass = ledCount >= rounds;

        Console.WriteLine();
        Console.WriteLine(pass
            ? "  通过：按键真的进了系统（NumLock 被打过，LED 跟着翻转）"
            : "  失败：按键没进系统（详见上面的日志）");
        return pass ? 0 : 1;

        static long LogSize(string p)
        {
            try { return new FileInfo(p).Length; } catch { return 0; }
        }

        static string LogReadFrom(string p, long offset)
        {
            try
            {
                using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (offset >= fs.Length) return "";
                fs.Seek(offset, SeekOrigin.Begin);
                using var sr = new StreamReader(fs, System.Text.Encoding.UTF8);
                return sr.ReadToEnd();
            }
            catch
            {
                return "";
            }
        }

        static int CountOccurrences(string s, string sub)
        {
            int n = 0, i = 0;
            while ((i = s.IndexOf(sub, i, StringComparison.Ordinal)) >= 0) { n++; i += sub.Length; }
            return n;
        }

        static List<string> ExtractLedStates(string s)
        {
            var list = new List<string>();
            const string prefix = "LED 状态回传 0x";
            int i = 0;
            while ((i = s.IndexOf(prefix, i, StringComparison.Ordinal)) >= 0)
            {
                int start = i + prefix.Length;
                int end = start;
                while (end < s.Length && s[end] != '\r' && s[end] != '\n') end++;
                if (end > start) list.Add("0x" + s[start..end].Trim());
                i = end;
            }
            return list;
        }
    }
}
