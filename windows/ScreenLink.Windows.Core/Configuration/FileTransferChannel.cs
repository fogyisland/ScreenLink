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

    /// <summary>平板发过来的文件落在哪（界面上的「打开接收目录」用它）。</summary>
    public static string ReceiveDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads", "ScreenLink");

    // ---------------- 界面侧：发请求 ----------------

    /// <summary>
    /// 请代理把这些文件发到平板。返回本次请求的 id（用来对上进度）。
    /// </summary>
    public static string RequestSend(IEnumerable<string> paths)
    {
        var req = new SendRequest
        {
            Id = Guid.NewGuid().ToString("N"),
            Paths = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList(),
        };
        WriteAtomic(RequestPath, JsonSerializer.Serialize(req, Json));
        return req.Id;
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