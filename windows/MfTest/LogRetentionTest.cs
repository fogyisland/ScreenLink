using System;
using System.Globalization;
using System.IO;
using ScreenLink.Windows.Core.Diagnostics;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 日志保留策略自测（<c>MfTest.exe logret</c>）。
///
/// 在一份临时目录里造出"20 天前 / 3 天前 / 今天"的模拟日志，然后跑
/// <see cref="LogRetention.Purge"/>，逐条断言结果。
///
/// 为什么需要它：淘汰逻辑一旦写错（比如把"正在写的文件"删了、
/// 或者把当天的唯一一份删了），用户第二天会发现**日志凭空消失** ——
/// 那是最难排查的一类 bug（没有日志可看）。
/// </summary>
internal static class LogRetentionTest
{
    public static int Run()
    {
        int failures = 0;
        string dir = Path.Combine(Path.GetTempPath(), "screenlink-logret-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);

        try
        {
            Console.WriteLine($"=== 日志淘汰自测（目录 {dir}）===");

            // ---- 用例 1：按天 ----
            Console.WriteLine("\n[1] 按天淘汰（保留 14 天）");
            ResetDir(dir, new (string name, int daysAgo, int bytes)[]
            {
                ("agent-20260101.log",      30, 1000),
                ("agent-20260201.log",      20, 1000),
                ("agent-20260301.log",       3, 1000),
                ("agent-20260302.log",       0, 1000),
            });

            int d1 = LogRetention.Purge(dir, new[] { "agent", "screenlink" },
                TimeSpan.FromDays(14), 0, keepPath: null,
                log: m => Console.WriteLine("    " + m));

            var left1 = ListNames(dir);
            failures += Assert(d1 == 2, $"[1] 应删 2 个（30 天前 / 20 天前），实际 {d1}");
            failures += Assert(!left1.Contains("agent-20260101.log") && !left1.Contains("agent-20260201.log"),
                "[1] 过期文件应消失");
            failures += Assert(left1.Contains("agent-20260301.log") && left1.Contains("agent-20260302.log"),
                "[1] 保留期内的应还在");
            Console.WriteLine($"    剩余: {string.Join(", ", left1)}");

            // ---- 用例 2：正在写的文件永不删 ----
            Console.WriteLine("\n[2] keepPath 保护（即使它很旧）");
            ResetDir(dir, new (string name, int daysAgo, int bytes)[]
            {
                ("agent-20260101.log", 40, 500),
                ("agent-20260301.log", 20, 500),
                ("agent-20260302.log",  0, 500),
            });
            string keep = Path.Combine(dir, "agent-20260101.log");

            int d2 = LogRetention.Purge(dir, new[] { "agent", "screenlink" },
                TimeSpan.FromDays(14), 0, keepPath: keep,
                log: m => Console.WriteLine("    " + m));

            var left2 = ListNames(dir);
            failures += Assert(File.Exists(keep), "[2] keepPath 指向的文件必须还在（它是最旧的，但不能删）");
            failures += Assert(d2 == 1, $"[2] 应只删那个 20 天的，实际 {d2}：{string.Join(", ", left2)}");
            Console.WriteLine($"    剩余: {string.Join(", ", left2)}");

            // ---- 用例 3：按量淘汰（从最旧开始）----
            Console.WriteLine("\n[3] 按量淘汰（总量上限 3 KB，每份 1 KB）");
            ResetDir(dir, new (string name, int daysAgo, int bytes)[]
            {
                ("agent-20260210.log", 10, 1024),
                ("agent-20260211.log",  9, 1024),
                ("agent-20260212.log",  8, 1024),
                ("agent-20260213.log",  7, 1024),
                ("agent-20260214.log",  6, 1024),
                ("agent-20260215.log",  0, 1024),
            });

            int d3 = LogRetention.Purge(dir, new[] { "agent", "screenlink" },
                TimeSpan.FromDays(365), 3L * 1024, keepPath: null,
                log: m => Console.WriteLine("    " + m));

            var left3 = ListNames(dir);
            long total3 = LogRetention.TotalBytes(dir, new[] { "agent", "screenlink" });
            failures += Assert(total3 <= 3 * 1024, $"[3] 总量应 ≤ 3 KB，实际 {total3}");
            failures += Assert(d3 == 3, $"[3] 应删 3 个（6 份 → 3 份），实际 {d3}");
            failures += Assert(left3.Contains("agent-20260215.log"), "[3] 最新的那份不能被删");
            Console.WriteLine($"    剩余: {string.Join(", ", left3)}（{total3} 字节）");

            // ---- 用例 4：只剩一份时绝不动 ----
            Console.WriteLine("\n[4] 只有一份文件时不删（哪怕超量）");
            ResetDir(dir, new (string name, int daysAgo, int bytes)[]
            {
                ("agent-20260215.log", 0, 900_000),
            });

            int d4 = LogRetention.Purge(dir, new[] { "agent", "screenlink" },
                TimeSpan.FromDays(1), 1024, keepPath: null,
                log: m => Console.WriteLine("    " + m));

            failures += Assert(d4 == 0, $"[4] 只剩一份时不许删，实际删了 {d4} 个");
            failures += Assert(ListNames(dir).Contains("agent-20260215.log"), "[4] 那份文件必须还在");
            Console.WriteLine($"    剩余: {string.Join(", ", ListNames(dir))}");

            // ---- 用例 5：不碰无关文件 ----
            Console.WriteLine("\n[5] 不碰目录里的无关文件");
            ResetDir(dir, new (string name, int daysAgo, int bytes)[]
            {
                ("agent-20260101.log", 30, 500),
                ("agent-20260302.log",  0, 500),
            });
            File.WriteAllText(Path.Combine(dir, "save-frame.flag"), "1");
            File.WriteAllText(Path.Combine(dir, "notes.txt"), "user data");

            int d5 = LogRetention.Purge(dir, new[] { "agent", "screenlink" },
                TimeSpan.FromDays(14), 0, keepPath: null,
                log: m => Console.WriteLine("    " + m));

            failures += Assert(File.Exists(Path.Combine(dir, "save-frame.flag")),
                "[5] save-frame.flag 必须还在（不是我们的日志）");
            failures += Assert(File.Exists(Path.Combine(dir, "notes.txt")),
                "[5] notes.txt 必须还在");
            failures += Assert(d5 == 1, $"[5] 只该删 1 个过期日志，实际 {d5}");
            Console.WriteLine($"    剩余: {string.Join(", ", ListNames(dir))}");

            // ---- 用例 6：多前缀共享预算 ----
            Console.WriteLine("\n[6] agent 与 screenlink 共享预算");
            ResetDir(dir, new (string name, int daysAgo, int bytes)[]
            {
                ("agent-20260210.log",     10, 2048),
                ("screenlink-20260211.log", 9, 2048),
                ("agent-20260215.log",      0, 2048),
                ("screenlink-20260215.log", 0, 2048),
            });

            int d6 = LogRetention.Purge(dir, new[] { "agent", "screenlink" },
                TimeSpan.FromDays(365), 3L * 1024, keepPath: null,
                log: m => Console.WriteLine("    " + m));

            long total6 = LogRetention.TotalBytes(dir, new[] { "agent", "screenlink" });
            var left6 = ListNames(dir);
            // ⚠️ 总量上限是**软**上限：两个前缀各自的最新一份都必须保留，
            //    所以最多会超出「(前缀数-1) × 单份大小」。保护数据优先于硬上限。
            failures += Assert(total6 <= 2 * 2048, $"[6] 总量应是两份最新之和（≤4 KB，软上限），实际 {total6}");
            failures += Assert(left6.Contains("agent-20260215.log") && left6.Contains("screenlink-20260215.log"),
                "[6] 两个前缀各自的最新一份都必须保留");
            failures += Assert(!left6.Contains("agent-20260210.log") && !left6.Contains("screenlink-20260211.log"),
                "[6] 旧的两份应被删掉");
            Console.WriteLine($"    剩余: {string.Join(", ", left6)}（{total6} 字节）");

            // ---- 用例 9：按天删掉的文件不能污染按量统计 ----
            // 规则 1 删掉文件后，规则 2 统计总量时**重新扫描目录**。
            // 复用旧 FileInfo 的话，已删文件的 Length 会抛 FileNotFoundException
            // （实测 FileInfo 不缓存 Exists），只能靠 try/catch 兜着 —— 重扫更直白。
            // 造法：6 份各 1 KB，30/20 天的先被按天删；剩 4 KB 正好等于上限 → 按量应再删 0 个。
            Console.WriteLine("\n[9] 按天删掉的文件不该让按量规则多删");
            ResetDir(dir, new (string name, int daysAgo, int bytes)[]
            {
                ("agent-20260101.log", 30, 1024),
                ("agent-20260110.log", 20, 1024),
                ("agent-20260201.log", 10, 1024),
                ("agent-20260205.log",  5, 1024),
                ("agent-20260208.log",  2, 1024),
                ("agent-20260210.log",  0, 1024),
            });

            int d9 = LogRetention.Purge(dir, new[] { "agent", "screenlink" },
                TimeSpan.FromDays(14), 4L * 1024, keepPath: null,
                log: m => Console.WriteLine("    " + m));

            var left9 = ListNames(dir);
            failures += Assert(d9 == 2, $"[9] 只该按天删 2 个，实际删了 {d9}");
            failures += Assert(left9.Length == 4, $"[9] 剩下的 4 KB 正好在预算内，应保留 4 个，实际 {left9.Length}");
            failures += Assert(left9.Contains("agent-20260201.log") && left9.Contains("agent-20260205.log"),
                "[9] 预算内的文件不该被按量规则删掉");
            Console.WriteLine($"    剩余: {string.Join(", ", left9)}");

            // ---- 用例 7：LogFileWriter 幂等 + 按天滚动 ----
            Console.WriteLine("\n[7] LogFileWriter 幂等打开");
            ResetDir(dir, Array.Empty<(string, int, int)>());
            var writer = new LogFileWriter(dir, "ui");
            writer.Open();
            string? p1 = writer.CurrentPath;
            writer.Open();   // 第二次必须什么都不做
            writer.Open();
            failures += Assert(p1 == writer.CurrentPath, $"[7] 重复 Open 不应换文件：{p1} vs {writer.CurrentPath}");
            writer.Write("hello");
            writer.Write("world");
            writer.Close();

            string? content = null;
            try { content = File.ReadAllText(p1!); } catch { }
            failures += Assert(content is not null && content.Contains("hello") && content.Contains("world"),
                "[7] 两行都应写进文件");
            Console.WriteLine($"    {p1}: {(content ?? "").Replace("\r\n", " | ")}");

            // ---- 用例 8：LogPaths 解析 ----
            Console.WriteLine("\n[8] LogPaths 解析（配置里 LogDirectory 覆盖）");
            string cfgDir = Path.Combine(dir, "cfg");
            Directory.CreateDirectory(cfgDir);
            string cfgPath = Path.Combine(cfgDir, "screenlink.json");
            File.WriteAllText(cfgPath,
                "{ \"LogDirectory\": \"" + Path.Combine(dir, "custom").Replace("\\", "\\\\") + "\" }");
            Environment.SetEnvironmentVariable("SCREENLINK_CONFIG_DIR", cfgDir);
            string resolved = LogPaths.Directory;
            failures += Assert(resolved.EndsWith("custom", StringComparison.OrdinalIgnoreCase),
                "[8] 应识别配置里的 LogDirectory，实际 " + resolved);

            // Resolve 的语义：--config 路径旁边的 logs 目录优先 —— 但只在
            // 「它已经存在」或「默认目录还不存在」时才优先（代理启动早期要用）。
            string early = LogPaths.Resolve(cfgPath);
            failures += Assert(early == Path.Combine(cfgDir, "logs"),
                "[8a] 默认目录不存在时，Resolve 应选 configPath 旁边的 logs，实际 " + early);

            // 把默认目录建出来之后，Resolve 就该退回它。
            Directory.CreateDirectory(resolved);
            string later = LogPaths.Resolve(cfgPath);
            failures += Assert(later == resolved,
                "[8b] 默认目录存在后，Resolve 应退回它，实际 " + later);
            Console.WriteLine($"    Directory={resolved}");
            Environment.SetEnvironmentVariable("SCREENLINK_CONFIG_DIR", null);

            Console.WriteLine();
            if (failures == 0) Console.WriteLine("=== 全部通过 ===");
            else Console.WriteLine($"=== 失败 {failures} 项 ===");
            return failures == 0 ? 0 : 1;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void ResetDir(string dir, (string name, int daysAgo, int bytes)[] files)
    {
        foreach (string f in Directory.GetFiles(dir)) { try { File.Delete(f); } catch { } }
        foreach (var (name, daysAgo, bytes) in files)
        {
            string path = Path.Combine(dir, name);
            var buf = new byte[bytes];
            File.WriteAllBytes(path, buf);
            File.SetLastWriteTime(path, DateTime.Now.AddDays(-daysAgo));
        }
    }

    private static string[] ListNames(string dir) =>
        Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray()!;

    private static int Assert(bool ok, string message)
    {
        if (ok) { Console.WriteLine("    ✓ " + message.Replace("应", "应")); return 0; }
        Console.WriteLine("    ✗ " + message);
        return 1;
    }
}
