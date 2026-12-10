using System.Text;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Core.Transport;

/// <summary>
/// **平板浏览电脑文件**（PC → 平板方向）的路径解析与目录列举。
///
/// 和 Android 端的 <c>FileBrowser</c> 对称：协议里传的是**相对路径**，
/// 不是 `D:\电影\a.mkv` 这种绝对路径。原因：
///   * 平板不该知道、也不该依赖 PC 的盘符布局（换台电脑就变了）；
///   * 绝对路径是跨端输入，直接暴露文件系统结构（`C:\Windows\...` 全都能猜）。
///
/// 相对路径的第一段是「共享目录的 id」，由 PC 端按配置顺序生成：
///   `share0` / `share1` / ...  →  <see cref="ServiceOptions.SharedFolders"/> 里对应的那条。
///
/// ⚠️ 所有路径最后都要过 <see cref="Resolve"/> 的两道检查：
///    ① **规范化前缀比对**（挡 `C:\a\..\..\b` 这类写法）；
///    ② **每一段都不能是 reparse point**（挡 junction / 符号链接）。
///    ⚠️ 只做 ① 是不够的 —— `Path.GetFullPath` 只做**词法**规范化，
///    **不解析 reparse point**，实测共享目录里放一个指向 System32 的
///    junction 就能绕过（见 <see cref="Resolve"/> 的注释）。
/// </summary>
public sealed class SharedFolderBrowser
{
    /// <summary>一个可浏览的根（对应一条共享目录配置）。</summary>
    private sealed class Share
    {
        public string Id = "";
        public string Name = "";
        public string FullPath = "";
    }

    private readonly List<Share> _shares = new();

    /// <summary>
    /// 用配置里的共享目录构造。
    ///
    /// 不存在的目录会被**跳过**（用户可能删了这个文件夹，或者插了个现在没插的 U 盘）——
    /// 跳过而不是报错，因为一条路径失效不该让整个功能不可用。
    /// </summary>
    public SharedFolderBrowser(IEnumerable<string>? folders)
    {
        int i = 0;
        foreach (string raw in folders ?? Enumerable.Empty<string>())
        {
            string p = (raw ?? "").Trim();
            if (p.Length == 0) continue;

            string full;
            try
            {
                full = Path.GetFullPath(p);
                if (!Directory.Exists(full)) continue;
            }
            catch
            {
                continue;   // 路径非法（非法字符 / 太长）→ 跳过
            }

            _shares.Add(new Share
            {
                Id = "share" + i,
                // 名字用目录名（"电影"），比整个路径短得多，平板上好显示
                Name = SafeName(full),
                FullPath = full,
            });
            i++;
        }
    }

    /// <summary>配置里有没有有效的共享目录。</summary>
    public bool HasShares => _shares.Count > 0;

    /// <summary>可浏览的根（平板端列目录时 relPath 传空串就拿到这个）。</summary>
    public IReadOnlyList<FileRoot> Roots()
        => _shares.Select(s => new FileRoot { Id = s.Id, Name = s.Name }).ToList();

    /// <summary>目录名（根目录如 `D:\` 退回成 `D 盘`，否则 Path.GetFileName 是空串）。</summary>
    private static string SafeName(string full)
    {
        string name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar));
        if (!string.IsNullOrEmpty(name)) return name;
        string? root = Path.GetPathRoot(full);
        return string.IsNullOrEmpty(root) ? full : root.TrimEnd('\\', '/');
    }

    /// <summary>
    /// 相对路径 → 真实绝对路径，并确认**没跑出共享目录**。
    ///
    /// 返回 null = 路径非法 / 不存在 / 越界（调用方按「找不到」处理，不要区分得太细 ——
    /// 区分"不存在"和"越界"等于告诉对方哪些路径是存在的）。
    /// </summary>
    public string? Resolve(string relPath)
    {
        var segs = SplitPath(relPath);
        if (segs is null || segs.Count == 0) return null;

        var share = _shares.FirstOrDefault(s => s.Id == segs[0]);
        if (share is null) return null;

        string full = share.FullPath;
        for (int i = 1; i < segs.Count; i++)
        {
            try { full = Path.Combine(full, segs[i]); }
            catch { return null; }
        }

        try
        {
            // 规范化 + 前缀比对：这一步才是真正的安全边界
            string canonRoot = Path.GetFullPath(share.FullPath);
            string canonFile = Path.GetFullPath(full);

            if (canonFile.Equals(canonRoot, StringComparison.OrdinalIgnoreCase)) return canonRoot;

            string prefix = canonRoot.EndsWith(Path.DirectorySeparatorChar)
                ? canonRoot
                : canonRoot + Path.DirectorySeparatorChar;

            if (!canonFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;

            // ⚠️⚠️ 光靠 GetFullPath **挡不住 junction / symlink**。
            //
            // GetFullPath 只做**词法**规范化（消 ..、消重复分隔符），
            // **不解析 reparse point**（junction / 符号链接 / 挂载点）。
            // 实测（MfTest.exe sharedir）：共享目录里放一个指向
            // C:\Windows\System32 的 junction，前缀比对**照样通过**，
            // 于是能列出 System32 的 4755 项并下载里面的 hosts 文件。
            //
            // 所以这里补一道：路径的**每一段**都不能是 reparse point。
            // 保守但有效 —— 共享目录里出现 junction 本来就不常见。
            if (HasReparsePoint(share.FullPath, canonFile)) return null;

            return canonFile;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 路径上有没有 reparse point（junction / 符号链接 / 挂载点）。
    ///
    /// 从共享目录根开始，逐段检查每一级目录的属性。
    /// 找到目标文件本身是 reparse point 也要挡（文件级符号链接）。
    /// </summary>
    private static bool HasReparsePoint(string root, string fullPath)
    {
        try
        {
            string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);

            // 目标本身
            try
            {
                var attr = File.GetAttributes(fullPath);
                if ((attr & FileAttributes.ReparsePoint) != 0) return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch { /* 拿不到属性就当没有 */ }

            // 逐级目录
            string cur = rootFull;
            string rel = fullPath.Length > rootFull.Length
                ? fullPath[(rootFull.Length + 1)..]
                : "";

            foreach (string seg in rel.Split(
                         new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                cur = Path.Combine(cur, seg);
                try
                {
                    var attr = File.GetAttributes(cur);
                    if ((attr & FileAttributes.ReparsePoint) != 0) return true;
                }
                catch (FileNotFoundException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
                catch { /* 拿不到属性就当没有 */ }
            }

            return false;
        }
        catch
        {
            return true;   // 判不出来一律当成有 reparse point（保守）
        }
    }

    /// <summary>
    /// 把相对路径切成段。空串 = 空列表（表示"列根"）。
    ///
    /// 任何一段非法（`..` / 含分隔符 / 空的中间段）就整条拒掉。
    /// </summary>
    public static List<string>? SplitPath(string relPath)
    {
        string trimmed = (relPath ?? "").Trim().Trim('/');
        if (trimmed.Length == 0) return new List<string>();

        var segs = trimmed.Split('/').ToList();
        foreach (string seg in segs)
        {
            if (seg.Length == 0 || seg == "." || seg == "..") return null;
            if (seg.Contains('\\') || seg.Contains('\0')) return null;
        }
        return segs;
    }

    /// <summary>
    /// 列一个目录。返回 null = 路径非法 / 不存在 / 不是目录。
    ///
    /// ⚠️ 会碰磁盘（几千个文件要几百毫秒），**别在 UI / 接收循环线程上直接调**。
    /// </summary>
    public List<FileEntry>? List(string relPath)
    {
        var segs = SplitPath(relPath);
        if (segs is null) return null;

        // 列根：把共享目录本身当条目列出来（PC 端不暴露盘符，只暴露这几个文件夹）
        if (segs.Count == 0)
        {
            return _shares.Select(s => new FileEntry
            {
                Name = s.Name,
                Size = 0,
                IsDir = true,
                ModifiedUnixMs = 0,
            }).ToList();
        }

        string? dir = Resolve(relPath);
        if (dir is null || !Directory.Exists(dir)) return null;

        var outList = new List<FileEntry>();
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
            {
                string name = Path.GetFileName(entry);
                if (name.Length == 0) continue;

                bool isDir;
                long size = 0;
                long mtime = 0;
                try
                {
                    var info = new FileInfo(entry);
                    isDir = (info.Attributes & FileAttributes.Directory) != 0;
                    // 用 DateTimeOffset 转 Unix ms（DateTime 上没这个方法）
                    mtime = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    size = isDir ? 0 : info.Length;
                }
                catch
                {
                    // 单个条目读不到（权限 / 被占用 / 刚被删）→ 跳过，别让整个目录失败
                    continue;
                }

                outList.Add(new FileEntry
                {
                    Name = name,
                    Size = size,
                    IsDir = isDir,
                    ModifiedUnixMs = mtime,
                });
            }
        }
        catch (Exception)
        {
            return null;
        }

        // 目录在前，同类按名字排（和 Android 端 FileBrowser 一致）
        outList.Sort((a, b) =>
        {
            if (a.IsDir != b.IsDir) return a.IsDir ? -1 : 1;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return outList;
    }

    /// <summary>
    /// 打开一个文件准备回传给平板。返回 null = 非法 / 不存在 / 是目录 / 打不开。
    ///
    /// 返回的是 FileStream（调用方负责 Dispose），**流式发**，不整文件读进内存。
    /// </summary>
    public FileStream? Open(string relPath)
    {
        string? path = Resolve(relPath);
        if (path is null || !File.Exists(path)) return null;

        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read,
                                  FileShare.ReadWrite | FileShare.Delete,
                                  64 * 1024, FileOptions.SequentialScan);
        }
        catch
        {
            return null;
        }
    }
}
