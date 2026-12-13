using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ScreenLink.Windows.Core.Diagnostics;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 日志目录体检（<c>MfTest.exe logcheck [目录]</c>）。
///
/// **只读**：列出目录里每个日志文件、总占用，以及"按当前策略会被删掉哪些"，
/// 但**一个都不删**。用户在「打开日志目录」之前想先看看会发生什么时用它。
///
/// 为什么不直接跑 <see cref="LogRetention"/>：淘汰是有副作用的
/// （删文件），"看着删"必须有独立的只读路径 —— 两边规则一致才有意义，
/// 所以这里复用同一套判断（前缀 + 天数 + keepPath）。
/// </summary>
internal static class LogDirReport
{
    public static int Run(string? dir)
    {
        dir ??= LogPaths.Directory;

        Console.WriteLine($"=== 日志目录体检：{dir} ===");
        if (!Directory.Exists(dir))
        {
            Console.WriteLine("（目录不存在）");
            return 1;
        }

        var prefixes = new[] { "agent", "screenlink", "ui" };
        var cutoff = DateTime.Now.AddDays(-LogRetention.DefaultRetentionDays);

        var files = new List<(FileInfo info, string prefix)>();
        foreach (string prefix in prefixes)
        {
            foreach (var f in new DirectoryInfo(dir).GetFiles(prefix + "-*.log"))
                files.Add((f, prefix));
        }

        if (files.Count == 0)
        {
            Console.WriteLine("（没有日志文件）");
            return 0;
        }

        // 每个前缀的最新一份 = 保留（和 LogRetention 的规则一致）
        var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string currentDay = DateTime.Today.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        foreach (var (info, prefix) in files)
        {
            if (info.Name.Contains(currentDay, StringComparison.Ordinal)) protectedPaths.Add(info.FullName);
        }
        foreach (string prefix in prefixes)
        {
            var newest = files.Where(x => x.prefix == prefix)
                              .OrderByDescending(x => x.info.LastWriteTime)
                              .FirstOrDefault();
            if (newest.info is not null) protectedPaths.Add(newest.info.FullName);
        }

        Console.WriteLine($"{"文件",-34} {"大小",9}  写入时间            会被删？");
        Console.WriteLine(new string('-', 78));

        long total = 0;
        long reclaimable = 0;
        foreach (var (info, _) in files.OrderBy(x => x.info.LastWriteTime))
        {
            total += info.Length;
            bool isProtected = protectedPaths.Contains(info.FullName);
            bool tooOld = info.LastWriteTime < cutoff;
            bool willDelete = !isProtected && tooOld;
            if (willDelete) reclaimable += info.Length;

            Console.WriteLine($"{info.Name,-34} {Fmt(info.Length),9}  {info.LastWriteTime:yyyy-MM-dd HH:mm}   " +
                              (willDelete ? "会（超 " + LogRetention.DefaultRetentionDays + " 天）"
                                          : isProtected ? "不（受保护/最新）"
                                                        : "不（还在保留期内）"));
        }

        Console.WriteLine(new string('-', 78));
        Console.WriteLine($"合计 {files.Count} 个文件 / {Fmt(total)}");
        Console.WriteLine($"保留上限：{LogRetention.DefaultRetentionDays} 天、目录总量 {Fmt(LogRetention.DefaultMaxTotalBytes)}");

        // 按量规则：总量超了就从最旧的开始删
        var extraOverBudget = new List<string>();
        if (total > LogRetention.DefaultMaxTotalBytes)
        {
            long running = total;
            foreach (var (info, _) in files.OrderBy(x => x.info.LastWriteTime))
            {
                if (running <= LogRetention.DefaultMaxTotalBytes) break;
                if (protectedPaths.Contains(info.FullName)) continue;
                extraOverBudget.Add(info.Name);
                running -= info.Length;
            }
        }

        Console.WriteLine($"按天规则会释放：{Fmt(reclaimable)}");
        if (extraOverBudget.Count > 0)
        {
            Console.WriteLine($"按量规则还会删（总量超限）：{string.Join(", ", extraOverBudget)}");
        }

        Console.WriteLine();
        if (reclaimable == 0 && extraOverBudget.Count == 0)
            Console.WriteLine("=> 当前策略下**不会删任何文件**（都在保留期内）。");
        else
            Console.WriteLine($"=> 下次服务/代理启动（或跨天）时会删掉上面标「会」的。" +
                              $"预估释放 {Fmt(reclaimable)}。");

        return 0;
    }

    private static string Fmt(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024 / 1024:F1} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / 1024.0 / 1024:F2} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }
}
