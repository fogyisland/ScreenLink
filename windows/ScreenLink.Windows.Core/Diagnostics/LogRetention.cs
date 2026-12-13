namespace ScreenLink.Windows.Core.Diagnostics;

/// <summary>
/// 日志文件的保留策略（按天淘汰 + 总量封顶）。
///
/// ⚠️ 为什么需要它：代理和服务都只按天**新建**文件（<c>agent-20261213.log</c>），
///    **从来不删**。实测一周就堆到 27 个文件 / 84 MB，而且只会越来越多 ——
///    日志目录长在 <c>%ProgramData%</c> 里，最终会把用户的盘占满。
///
/// 两条淘汰规则：
///   1. **按天**：超过 <paramref name="maxAge"/> 的删掉（默认 14 天）；
///   2. **按量**：整个目录超过 <paramref name="maxTotalBytes"/> 时，从最旧的开始删
///      （默认 128 MB）。
///
/// 安全约束（都很重要）：
///   * **正在写的那个文件永远不删**（<c>keepPath</c>）；
///   * 每个前缀（<c>agent</c> / <c>screenlink</c>）**最新的那个文件永远不删**
///     —— 否则「按量」规则在小目录上可能把当天唯一的一份删掉；
///   * 删不掉的文件（被别的进程打开 / 权限不足）**跳过而不是报错**。
/// </summary>
public static class LogRetention
{
    /// <summary>默认保留天数。</summary>
    public const int DefaultRetentionDays = 14;

    /// <summary>默认日志目录总量上限：128 MB。</summary>
    public const long DefaultMaxTotalBytes = 128L * 1024 * 1024;

    /// <summary>
    /// 执行一次淘汰。
    /// </summary>
    /// <param name="directory">日志目录。</param>
    /// <param name="prefixes">文件名前缀（不含日期和扩展名），如 <c>agent</c> / <c>screenlink</c>。</param>
    /// <param name="maxAge">最长保留时间。</param>
    /// <param name="maxTotalBytes">目录总量上限（0 = 不限制）。</param>
    /// <param name="keepPath">当前正在写的文件（绝对路径，可为 null）。</param>
    /// <param name="log">诊断回调（可选，不要回调到日志本身）。</param>
    /// <returns>删掉的文件数。</returns>
    public static int Purge(
        string directory,
        IReadOnlyCollection<string> prefixes,
        TimeSpan maxAge,
        long maxTotalBytes,
        string? keepPath = null,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return 0;
        if (prefixes.Count == 0) return 0;

        List<FileInfo> files;
        try
        {
            var di = new DirectoryInfo(directory);
            files = new List<FileInfo>();
            foreach (string prefix in prefixes)
            {
                if (string.IsNullOrWhiteSpace(prefix)) continue;
                // 只认 <前缀>-YYYYMMDD.log，别碰目录里的其它文件（save-frame.flag 之类）。
                foreach (var f in di.GetFiles(prefix + "-*.log", SearchOption.TopDirectoryOnly))
                {
                    files.Add(f);
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"日志淘汰：扫描目录失败（{ex.Message}）");
            return 0;
        }

        if (files.Count <= 1) return 0;

        // ---- 每个前缀的最新一份 = 必须保留 ----
        var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(keepPath)) protectedPaths.Add(keepPath);
        foreach (string prefix in prefixes)
        {
            FileInfo? newest = null;
            foreach (var f in files)
            {
                if (!f.Name.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase)) continue;
                if (newest is null || f.LastWriteTime > newest.LastWriteTime) newest = f;
            }
            if (newest is not null) protectedPaths.Add(newest.FullName);
        }

        int deleted = 0;

        // ---- 规则 1：按天 ----
        DateTime cutoff = DateTime.Now - maxAge;
        foreach (var f in files)
        {
            if (protectedPaths.Contains(f.FullName)) continue;
            if (f.LastWriteTime >= cutoff) continue;
            if (TryDelete(f, log)) deleted++;
        }

        // ---- 规则 2：按量 ----
        if (maxTotalBytes > 0)
        {
            // ⚠️ 这里**重新扫描目录**，不复用上面那批 FileInfo：
            //    规则 1 已经删掉的文件仍然留在那个列表里，直接累加它们的 Length
            //    会抛 FileNotFoundException（实测：FileInfo 不缓存 Exists，
            //    删掉后 Exists=false、Length 抛异常），只能靠 try/catch 兜着；
            //    重扫一次拿到的正好是活下来的那批文件，逻辑直白，也不依赖
            //    FileInfo 的缓存语义。
            long total = 0;
            var alive = new List<FileInfo>();
            try
            {
                var di = new DirectoryInfo(directory);
                foreach (string prefix in prefixes)
                {
                    if (string.IsNullOrWhiteSpace(prefix)) continue;
                    foreach (var f in di.GetFiles(prefix + "-*.log", SearchOption.TopDirectoryOnly))
                    {
                        alive.Add(f);
                        total += f.Length;
                    }
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"日志淘汰：按量统计失败（{ex.Message}）");
                return deleted;
            }

            // 从最旧的开始删，直到降到上限以下
            foreach (var f in alive.OrderBy(x => x.LastWriteTime))
            {
                if (total <= maxTotalBytes) break;
                if (protectedPaths.Contains(f.FullName)) continue;
                long len = 0;
                try { len = f.Length; } catch { }
                if (!TryDelete(f, log)) continue;
                deleted++;
                total -= len;
            }
        }

        if (deleted > 0) log?.Invoke($"日志淘汰：删除 {deleted} 个过期文件，现在共 {CountFiles(directory, prefixes)} 个");
        return deleted;
    }

    /// <summary>当前目录里匹配前缀的文件数（诊断用）。</summary>
    public static int CountFiles(string directory, IReadOnlyCollection<string> prefixes)
    {
        try
        {
            if (!Directory.Exists(directory)) return 0;
            var di = new DirectoryInfo(directory);
            int n = 0;
            foreach (string prefix in prefixes)
            {
                foreach (var unused in di.GetFiles(prefix + "-*.log", SearchOption.TopDirectoryOnly))
                    n++;
            }
            return n;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>当前目录里匹配前缀的文件总字节数（诊断用）。</summary>
    public static long TotalBytes(string directory, IReadOnlyCollection<string> prefixes)
    {
        try
        {
            if (!Directory.Exists(directory)) return 0;
            var di = new DirectoryInfo(directory);
            long n = 0;
            foreach (string prefix in prefixes)
            {
                foreach (var f in di.GetFiles(prefix + "-*.log", SearchOption.TopDirectoryOnly))
                    n += f.Length;
            }
            return n;
        }
        catch
        {
            return 0;
        }
    }

    private static bool TryDelete(FileInfo f, Action<string>? log)
    {
        try
        {
            f.Delete();
            return true;
        }
        catch (Exception ex)
        {
            // 文件被别的进程打开（界面正在读）→ 下一轮再删，不要报错刷屏。
            log?.Invoke($"日志淘汰：跳过 {f.Name}（{ex.GetType().Name}）");
            return false;
        }
    }
}
