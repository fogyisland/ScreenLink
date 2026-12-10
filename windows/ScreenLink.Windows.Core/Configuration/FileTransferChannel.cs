using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenLink.Windows.Core.Configuration;

/// <summary>
/// 「文件传递」窗口（界面进程）与代理（真正持有链路的进程）之间的共享文件。
///
/// 为什么又用文件：界面进程和代理进程**不在同一个会话里**
/// （代理由服务用 CreateProcessAsUser 拉进控制台会话，界面可能在别的会话），
/// 整个项目没有命名管道 / 共享内存，一律走 <see cref="OptionsStore.ConfigDirectory"/> 下的文件。
///
/// 两个文件，各自只有一个写者，避免抢同一份文件：
///   file-send-request.json  界面写、代理读（想发哪些文件）
///   file-transfer.json      代理写、界面读（当前进度 + 最近传输记录）
///
/// 以前的 <c>send-file.flag</c>（写一行路径）仍然保留兼容，
/// 但界面已经改走这里 —— 因为 flag 既不能一次发多个文件，也没有任何进度回传。
/// </summary>
public static class FileTransferChannel
{
    /// <summary>界面 → 代理：待发送文件清单。</summary>
    public const string RequestFileName = "file-send-request.json";

    /// <summary>代理 → 界面：当前进度 + 最近传输记录。</summary>
    public const string StatusFileName = "file-transfer.json";

    /// <summary>界面 → 代理：想看平板上的哪个目录 / 想下载哪个文件。</summary>
    public const string BrowseRequestPrefix = "file-browse-request-";

    /// <summary>代理 → 界面：目录列表结果 / 下载结果。</summary>
    public const string BrowseResultPrefix = "file-browse-result-";

    /// <summary>历史记录最多保留多少条。</summary>
    public const int MaxRecords = 100;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string RequestPath => Path.Combine(OptionsStore.ConfigDirectory, RequestFileName);

    public static string StatusPath => Path.Combine(OptionsStore.ConfigDirectory, StatusFileName);

    /// <summary>某个浏览请求对应的文件（每个请求一个文件，见类的注释）。</summary>
    public static string BrowseRequestPath(string id) =>
        Path.Combine(OptionsStore.ConfigDirectory, BrowseRequestPrefix + SafeId(id) + ".json");

    /// <summary>某个浏览请求对应的结果文件。</summary>
    public static string BrowseResultPath(string id) =>
        Path.Combine(OptionsStore.ConfigDirectory, BrowseResultPrefix + SafeId(id) + ".json");

    /// <summary>平板发过来的文件落在哪（界面上的「打开接收目录」用它）。</summary>
    public static string ReceiveDirectory =>
        !string.IsNullOrEmpty(ReceiveDirectoryOverride)
            ? ReceiveDirectoryOverride!
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads", "ScreenLink");

    /// <summary>
    /// 接收目录的**覆盖值**（由服务启动代理时传进来）。
    ///
    /// ⚠️ 为什么需要它：代理是用 **winlogon 的 SYSTEM 令牌**启动的
    ///    （TigerVNC 的做法 —— 注入输入不受 UIPI / 安全桌面限制），
    ///    所以代理进程里的 `UserProfile` 是
    ///    `C:\Windows\System32\config\systemprofile`，**不是登录用户的主目录**。
    ///    于是"平板发来的文件"会落到一个用户根本找不到的地方，
    ///    而界面进程（跑在登录用户下）算出来的是另一个路径 ——
    ///    两边对不上，「打开接收目录」打开的是空目录。
    ///
    /// 服务知道目标会话里是哪个用户，会把他的 `Downloads\ScreenLink`
    /// 通过 `--receive-dir` 传给代理，这里就是那个值的落点。
    /// </summary>
    public static string? ReceiveDirectoryOverride { get; set; }

    /// <summary>
    /// 把 id 净化成**只能落在配置目录里**的形式。
    ///
    /// ⚠️ 为什么必须净化（这是个真的提权原语，不是理论风险）：
    ///
    ///   1. C:\ProgramData\ScreenLink 的 ACL 里有
    ///      BUILTIN\Users:(I)(CI)(WD,AD,WEA,WA)
    ///      —— **普通本地用户有写权限 + 建子目录权限**（实测 icacls 确认）。
    ///   2. 代理（Agent）是用 **winlogon 的 SYSTEM 令牌**启动的。
    ///   3. 这个目录正是 Agent 读指令、写回执的地方，而
    ///      BrowseRequest.Id / BrowseResult.Id 来自**请求 JSON 的内容**
    ///      （不是文件名），也就是说完全由写请求文件的人控制。
    ///
    ///   于是 id = "..\..\..\..\Windows\Temp\pwned" 会让
    ///   Path.Combine(ConfigDirectory, prefix + id + ".json")
    ///   拼出 C:\Windows\Temp\pwned.json —— **以 SYSTEM 身份写到配置目录之外**。
    ///   实测（MfTest.exe ipc）确认 4/4 种写法都能逃逸。
    ///
    /// 修法：id 只允许 32 位十六进制（我们生成的就是 Guid.NewGuid():N），
    /// 其它一律退化成固定的非法标记 —— 路径就永远落在配置目录内。
    /// </summary>
    private static string SafeId(string id)
    {
        if (!string.IsNullOrEmpty(id) && id.Length == 32)
        {
            bool allHex = true;
            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) { allHex = false; break; }
            }
            if (allHex) return id;
        }
        // 非法 id → 落到一个**固定的、不会与真实请求撞名**的文件名。
        // 不抛异常：界面那边可能正在等这个结果，抛了反而让流程卡住。
        return "invalid";
    }

    // ---------------- 界面侧：发请求 ----------------

    /// <summary>
    /// 请代理把这些文件发到平板。返回本次请求的 id（用来对上进度）。
    /// </summary>
    /// <param name="target">发给哪台平板：空 = 主平板；非空 = 副屏 id（= 地址）。</param>
    public static string RequestSend(IEnumerable<string> paths, string target = "")
    {
        var req = new SendRequest
        {
            Id = Guid.NewGuid().ToString("N"),
            Paths = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList(),
            Target = target ?? "",
        };
        WriteAtomic(RequestPath, JsonSerializer.Serialize(req, Json));
        return req.Id;
    }

    // ---------------- 界面侧：浏览平板文件 ----------------
    //
    // ⚠️ 每个请求一个文件（不是共用一个），原因：
    //    * 用户可能连点两个文件 → 两个请求同时在飞，共用一个文件会互相覆盖；
    //    * 代理处理请求要花时间（列目录 1~2 秒、下载几十 MB 更久），
    //      这期间界面可能又发了新请求 —— 共用一个文件的话新请求会被旧的清掉。
    // 代理扫目录把 `file-browse-request-*.json` 全取走，结果写回同名的 result 文件。

    /// <summary>请代理列平板的某个目录（<paramref name="relPath"/> 为空 = 列可浏览的根）。</summary>
    public static string RequestBrowseList(string relPath, string target = "")
    {
        string id = Guid.NewGuid().ToString("N");
        var req = new BrowseRequest
        {
            Id = id,
            Kind = "list",
            RelPath = relPath ?? "",
            Target = target ?? "",
        };
        WriteAtomic(BrowseRequestPath(id), JsonSerializer.Serialize(req, Json));
        return id;
    }

    /// <summary>请代理把平板的某个文件下载到电脑（落到接收目录）。</summary>
    public static string RequestBrowseDownload(string relPath, string target = "")
    {
        string id = Guid.NewGuid().ToString("N");
        var req = new BrowseRequest
        {
            Id = id,
            Kind = "get",
            RelPath = relPath ?? "",
            Target = target ?? "",
        };
        WriteAtomic(BrowseRequestPath(id), JsonSerializer.Serialize(req, Json));
        return id;
    }

    /// <summary>
    /// 列出所有待处理的浏览请求（代理用）。
    ///
    /// 按写入时间排序 —— 先来的先处理，界面上的操作顺序才不会乱。
    ///
    /// 返回值第二项是**坏文件的个数**：解析不了的请求会被直接删掉
    /// （不然它会被每秒重读一次，永远读不出来，日志里还一点痕迹都没有）。
    /// </summary>
    public static (List<BrowseRequest> Requests, int Invalid) ReadBrowseRequests()
    {
        var outList = new List<BrowseRequest>();
        int invalid = 0;
        try
        {
            if (!Directory.Exists(OptionsStore.ConfigDirectory)) return (outList, invalid);
            var files = Directory.GetFiles(OptionsStore.ConfigDirectory, BrowseRequestPrefix + "*.json");
            foreach (var f in files.OrderBy(f => File.GetLastWriteTimeUtc(f)))
            {
                BrowseRequest? req = null;
                try
                {
                    string text = File.ReadAllText(f);
                    req = JsonSerializer.Deserialize<BrowseRequest>(text, Json);
                }
                catch { /* 坏文件 */ }

                if (req is null)
                {
                    invalid++;
                    try { File.Delete(f); } catch { }
                    continue;
                }
                outList.Add(req);
            }
        }
        catch { }
        return (outList, invalid);
    }

    /// <summary>删掉某个浏览请求文件（代理取走之后）。</summary>
    public static void ClearBrowseRequest(string id)
    {
        try
        {
            string path = BrowseRequestPath(id);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    /// <summary>读某个浏览请求的结果（界面每 0.5 秒调一次）。</summary>
    public static BrowseResult? ReadBrowseResult(string id)
    {
        try
        {
            string path = BrowseResultPath(id);
            if (!File.Exists(path)) return null;
            string text = File.ReadAllText(path);
            if (text.Length == 0) return null;
            return JsonSerializer.Deserialize<BrowseResult>(text, Json);
        }
        catch { return null; }
    }

    /// <summary>读完之后删掉结果文件（一个结果只读一次）。</summary>
    public static void ClearBrowseResult(string id)
    {
        try
        {
            string path = BrowseResultPath(id);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    /// <summary>供代理落盘浏览结果用。</summary>
    public static void WriteBrowseResult(BrowseResult result)
        => WriteAtomic(BrowseResultPath(result.Id), JsonSerializer.Serialize(result, Json));

    /// <summary>
    /// 清掉过期的浏览请求 / 结果文件。
    ///
    /// 什么时候会留下孤儿：代理进程被杀掉（结果没人写）、或者界面在结果回来之前
    /// 就关掉了窗口（结果没人读）。这些文件不会自己消失，会在 ProgramData 里越积越多。
    /// </summary>
    public static void CleanupBrowseFiles(TimeSpan maxAge)
    {
        try
        {
            if (!Directory.Exists(OptionsStore.ConfigDirectory)) return;
            var cutoff = DateTime.UtcNow - maxAge;
            foreach (var f in Directory.GetFiles(OptionsStore.ConfigDirectory, BrowseRequestPrefix + "*.json"))
            {
                try { if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f); } catch { }
            }
            foreach (var f in Directory.GetFiles(OptionsStore.ConfigDirectory, BrowseResultPrefix + "*.json"))
            {
                try { if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    /// <summary>读待处理请求（代理用）。</summary>
    public static SendRequest? ReadRequest()
    {
        try
        {
            if (!File.Exists(RequestPath)) return null;
            string text = File.ReadAllText(RequestPath);
            return JsonSerializer.Deserialize<SendRequest>(text, Json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>删掉请求文件（代理取走之后）。</summary>
    public static void ClearRequest()
    {
        try { if (File.Exists(RequestPath)) File.Delete(RequestPath); }
        catch { }
    }

    // ---------------- 代理侧：写状态 ----------------

    /// <summary>读当前状态（界面每 0.5 秒调一次）。文件不存在 / 坏的都返回 null。</summary>
    public static TransferStatus? ReadStatus()
    {
        try
        {
            if (!File.Exists(StatusPath)) return null;
            // 代理是"先写 .tmp 再改名"，理论上不会读到半截；
            // 但杀进程 / 断电时可能留下坏文件，这里再兜一次。
            string text = File.ReadAllText(StatusPath);
            if (text.Length == 0) return null;
            return JsonSerializer.Deserialize<TransferStatus>(text, Json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>供 <see cref="TransferReporter"/> 落盘用。</summary>
    internal static void WriteStatus(TransferStatus status)
        => WriteAtomic(StatusPath, JsonSerializer.Serialize(status, Json));

    /// <summary>
    /// 先写同目录的 .tmp 再改名 —— 界面任何时刻读到的都是完整文件。
    /// （直接 WriteAllText 会被界面的轮询读到半截 JSON。）
    /// </summary>
    private static void WriteAtomic(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(OptionsStore.ConfigDirectory);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, overwrite: true);
        }
        catch { /* 写不进去就算了，别因为一个状态文件把传输搞崩 */ }
    }
}

/// <summary>界面 → 代理的发送请求。</summary>
public sealed class SendRequest
{
    public string Id { get; set; } = "";

    /// <summary>要发送的本地文件绝对路径（按顺序发）。</summary>
    public List<string> Paths { get; set; } = new();

    /// <summary>
    /// 发给**哪台**平板：空 = 主平板；非空 = 广播模式下那台副屏的 id（= 它的地址）。
    ///
    /// 空串是"主平板"而不是"所有平板" —— 广播时"发给所有"会把同一个文件
    /// 发 N 遍（N 台平板各存一份），这通常是用户不想要的。
    /// 想发给全部就用"全部平板"这个显式选项（界面会展开成 N 次请求）。
    /// </summary>
    public string Target { get; set; } = "";
}

/// <summary>界面 → 代理的浏览 / 下载请求。</summary>
public sealed class BrowseRequest
{
    public string Id { get; set; } = "";

    /// <summary>"list" = 列目录；"get" = 下载文件。</summary>
    public string Kind { get; set; } = "list";

    /// <summary>平板上的相对路径（"" = 列根）。</summary>
    public string RelPath { get; set; } = "";

    /// <summary>查哪台平板：空 = 主平板；非空 = 副屏 id（= 地址）。</summary>
    public string Target { get; set; } = "";
}

/// <summary>代理 → 界面的浏览结果。</summary>
public sealed class BrowseResult
{
    /// <summary>对应请求的 id（界面用它判断结果是不是自己当前想问的）。</summary>
    public string Id { get; set; } = "";

    /// <summary>"list" / "get"。</summary>
    public string Kind { get; set; } = "list";

    /// <summary>列的是哪个相对路径 / 下载的是哪个。</summary>
    public string RelPath { get; set; } = "";

    /// <summary>失败原因（技术细节，界面用本地化文案兜底）。</summary>
    public string Error { get; set; } = "";

    /// <summary>
    /// 机器可读的错误码（界面据此选本地化文案，不依赖 <see cref="Error"/> 的措辞）。
    /// 空串 = 成功。取值：not_connected / timeout / not_found / io_error。
    /// </summary>
    public string ErrorCode { get; set; } = "";

    /// <summary>可浏览的根（只有列根时非空）。</summary>
    public List<BrowseRootInfo> Roots { get; set; } = new();

    /// <summary>目录条目。</summary>
    public List<BrowseEntryInfo> Entries { get; set; } = new();

    /// <summary>下载完成后的本地路径（kind=get 时用）。</summary>
    public string SavedPath { get; set; } = "";

    /// <summary>Unix ms。</summary>
    public long Stamp { get; set; }
}

/// <summary>平板上的一个可浏览根。</summary>
public sealed class BrowseRootInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>平板目录里的一个条目。</summary>
public sealed class BrowseEntryInfo
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public bool IsDir { get; set; }
    public long ModifiedUnixMs { get; set; }
}

/// <summary>代理 → 界面的状态与历史。</summary>
public sealed class TransferStatus
{
    /// <summary>这份状态的写入时刻（Unix ms），界面用来判断代理还在不在写。</summary>
    public long Stamp { get; set; }

    /// <summary>idle / sending / done / failed。</summary>
    public string State { get; set; } = "idle";

    /// <summary>给用户看的一句话（失败原因等）。</summary>
    public string Message { get; set; } = "";

    /// <summary>本批一共几个文件。</summary>
    public int Total { get; set; }

    /// <summary>本批已完成几个。</summary>
    public int Done { get; set; }

    /// <summary>正在发的文件名。</summary>
    public string CurrentFile { get; set; } = "";

    /// <summary>正在发的文件已发字节数。</summary>
    public long CurrentBytes { get; set; }

    /// <summary>正在发的文件总字节数。</summary>
    public long CurrentTotalBytes { get; set; }

    /// <summary>最近传输记录（最新在前）。</summary>
    public List<TransferRecord> History { get; set; } = new();
}

/// <summary>一条传输记录（进 / 出各一条）。</summary>
public sealed class TransferRecord
{
    /// <summary>out = 电脑发到平板；in = 平板发到电脑。</summary>
    public string Direction { get; set; } = "out";

    public string Name { get; set; } = "";

    public long Size { get; set; }

    /// <summary>落盘路径（in 有值；out 是源文件路径）。</summary>
    public string Path { get; set; } = "";

    /// <summary>Unix ms。</summary>
    public long At { get; set; }

    public bool Ok { get; set; } = true;

    public string Message { get; set; } = "";
}