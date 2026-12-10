using System;
using System.IO;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 验证 FileNameProbe 发现的边界值在**真实文件系统**上的后果。
///
/// 这一步是关键：探针只说「路径字符串长这样」，这里要确认
/// 真的落盘时会发生什么 —— 是抛异常（安全）还是写到了别处（危险）。
///
/// 用法: MfTest.exe fname2
/// </summary>
internal static class FileNameProbe2
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        string root = Path.Combine(Path.GetTempPath(), "screenlink-fname-" + Guid.NewGuid().ToString("N")[..8]);
        string recvDir = Path.Combine(root, "Downloads", "ScreenLink");
        Directory.CreateDirectory(recvDir);

        Console.WriteLine("测试根目录: " + root);
        Console.WriteLine(new string('-', 78));

        // 每个用例：造一个临时源文件，模拟"收到一个文件"，尝试落盘
        var cases = new (string Label, string Name)[]
        {
            ("正常",              "normal.txt"),
            ("上跳 ..",           ".."),
            ("上跳 ../x",         "../evil.txt"),
            ("保留名 CON",        "CON"),
            ("保留名 NUL",        "NUL"),
            ("保留名 COM1",       "COM1"),
            ("带冒号",            "file:with:colons.txt"),
            ("带星号问号",        "file*star?.txt"),
            ("超长名",            new string('a', 300)),
            ("内嵌 NUL",          "null\0byte.txt"),
            ("结尾点",            "trailing."),
        };

        foreach (var (label, name) in cases)
        {
            // 造源文件（模拟 %TEMP% 里的 .part）
            string src = Path.Combine(root, Guid.NewGuid().ToString("N") + ".part");
            File.WriteAllText(src, "payload-from-peer");

            string result;
            string landed = "";

            try
            {
                string leaf = Path.GetFileName(name);
                string dest = Path.Combine(recvDir, leaf);

                // 模拟 Agent 的 UniquePath + File.Move
                if (File.Exists(dest))
                {
                    dest = Path.Combine(recvDir, Path.GetFileNameWithoutExtension(leaf) +
                            " (1)" + Path.GetExtension(leaf));
                }
                File.Move(src, dest, overwrite: false);
                landed = dest;
                result = "写入成功";
            }
            catch (Exception ex)
            {
                result = "抛异常: " + ex.GetType().Name + " — " + Trim(ex.Message);
                try { if (File.Exists(src)) File.Delete(src); } catch { }
            }

            // 检查有没有文件写到了接收目录**外面**
            string outside = "";
            try
            {
                foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                {
                    if (!f.StartsWith(recvDir, StringComparison.OrdinalIgnoreCase) &&
                        !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                        outside += "  ⚠ 逃逸文件: " + f + "\n";
                }
            }
            catch { }

            // 检查是否意外创建了目录（".." 会指向父目录本身）
            string createdDir = "";
            try
            {
                var dirs = Directory.GetDirectories(root, "*", SearchOption.AllDirectories);
                foreach (var d in dirs)
                    if (!d.StartsWith(recvDir, StringComparison.OrdinalIgnoreCase))
                        createdDir += "  ⚠ 多出目录: " + d + "\n";
            }
            catch { }

            Console.WriteLine($"[{label,-14}] {result}");
            if (landed.Length > 0)
                Console.WriteLine($"                 落到: {landed.Substring(Math.Min(root.Length, landed.Length))}");
            if (outside.Length > 0) Console.WriteLine(outside);
            if (createdDir.Length > 0) Console.WriteLine(createdDir);
        }

        // 清理
        try { Directory.Delete(root, true); } catch { }

        Console.WriteLine(new string('-', 78));
        Console.WriteLine("说明：");
        Console.WriteLine("  · 抛异常 = 安全（这次传输失败，但没写到别处）");
        Console.WriteLine("  · 逃逸文件/多出目录 = 危险（写到了接收目录之外）");
        return 0;
    }

    private static string Trim(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length > 60 ? s[..60] + "..." : s;
    }
}
