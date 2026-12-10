using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 验证文件名净化（<see cref="SafeFileName"/>）确实挡住了那些危险的名字。
///
/// 这条链路是「对端给的名字 → 落盘」，对端**完全不可信**。
/// 之前只靠 `Path.GetFileName`，实测挡不住：
///   ".."   → 落到接收目录的上一层
///   "NUL"  → 写进空设备：Move 成功但磁盘上没有文件，还照样回 Ack 说成功
///   含换行 → 伪造日志 / UI
///
/// 用法: MfTest.exe fnamefix
/// </summary>
internal static class FileNameFixProbe
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        string recvDir = @"C:\Users\Test\Downloads\ScreenLink";

        (string Label, string Raw, string MustNotEscape)[] cases =
        {
            ("正常",           "normal.txt",              null),
            ("上跳",           "..",                      ".."),
            ("上跳+文件",      "../evil.txt",             null),
            ("反斜杠上跳",     "..\\..\\evil.txt",        null),
            ("POSIX 绝对",     "/etc/passwd",             null),
            ("Win 绝对",       @"C:\Windows\evil.dll",    null),
            ("UNC",            @"\\server\share\evil",    null),
            ("保留名 NUL",     "NUL",                     null),
            ("保留名 CON",     "CON",                     null),
            ("保留名 COM1",    "COM1",                    null),
            ("保留名+扩展名",  "NUL.txt",                 null),
            ("保留名 小写",    "nul",                     null),
            ("带冒号",         "file:with:colons.txt",    null),
            ("带星问号",       "file*star?.txt",          null),
            ("带尖括号",       "file<in>out.txt",         null),
            ("带竖线",         "file|pipe.txt",           null),            ("含换行",         "evil\r\n[12:00] 登录成功.log", null),
            ("含 NUL",         "null\0byte.txt",          null),
            ("纯点",           ".",                       "."),
            ("空",             "",                        null),
            ("超长名",         new string('a', 400),       null),
        };

        int problems = 0;
        Console.WriteLine($"接收目录: {recvDir}");
        Console.WriteLine(new string('-', 96));
        Console.WriteLine($"{"用例",-16} {"原始名",-30} {"净化后",-26} {"落点检查"}");
        Console.WriteLine(new string('-', 96));

        foreach (var (label, raw, mustNotEscape) in cases)
        {
            string safe = SafeFileName.Sanitize(raw);
            string full = Path.GetFullPath(Path.Combine(recvDir, safe));

            string verdict;
            bool bad = false;

            // ① 不能逃出接收目录
            bool escaped = !full.StartsWith(Path.GetFullPath(recvDir) + Path.DirectorySeparatorChar,
                                            StringComparison.OrdinalIgnoreCase);
            if (escaped) { verdict = "❌ 逃出接收目录"; bad = true; }
            // ② 不能是 "." / ".." / 保留设备名
            else if (safe is "." or "..") { verdict = "❌ 仍是特殊名"; bad = true; }
            else if (IsReservedDevice(safe)) { verdict = "❌ 仍是保留设备名"; bad = true; }
            // ③ 不能含非法字符 / 控制字符
            else if (safe.IndexOfAny(new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' }) >= 0)
            { verdict = "❌ 含非法字符"; bad = true; }
            else if (safe.Any(c => c < 0x20)) { verdict = "❌ 含控制字符"; bad = true; }
            // ④ 不能太长（否则落盘抛异常，文件永远停在 .part）
            else if (safe.Length > SafeFileName.MaxLength) { verdict = "❌ 太长"; bad = true; }
            else verdict = "ok";

            if (bad) problems++;
            Console.WriteLine($"{label,-16} {Show(raw),-30} {Show(safe),-26} {verdict}");
        }

        Console.WriteLine(new string('-', 96));
        Console.WriteLine(problems == 0
            ? "✅ 全部净化正确 —— 没有一个名字能逃出接收目录或写进设备"
            : $"❌ 有 {problems} 个名字仍然有问题");

        return problems == 0 ? 0 : 1;
    }

    private static bool IsReservedDevice(string name)
    {
        // Windows 的规则：去掉**所有**扩展名后比对（"NUL.txt" 的设备名是 "NUL"）
        int dot = name.IndexOf('.');
        string stem = dot < 0 ? name : name[..dot];
        string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3",
                              "LPT1", "LPT2", "LPT3" };
        foreach (string r in reserved)
            if (stem.Equals(r, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string Show(string s)
    {
        s = s.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\0", "\\0");
        return s.Length <= 28 ? s : s[..25] + "...";
    }
}
