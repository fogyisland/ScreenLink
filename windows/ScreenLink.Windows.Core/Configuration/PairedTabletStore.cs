using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenLink.Windows.Core.Configuration;

/// <summary>
/// 一台**连过 / 配过对**的平板。
///
/// Windows 端以前不记这个：配对凭据（配对码 + deviceId 派生出的密钥）只存在平板那边，
/// 平板按 deviceId 存"已配对的电脑"。所以"连接到已配对的平板"在 Windows 侧
/// 缺的不是密钥，而是**住址** —— 这个记录就是住址簿。
///
/// ⚠️ 这里只存**非敏感**信息（IP / adb 序列号 / 设备名）。密钥、凭据一律不进这个文件。
/// </summary>
public sealed record PairedTablet
{
    /// <summary>链路类型："usb" / "wifi"。</summary>
    public string Transport { get; init; } = "";

    /// <summary>WiFi = 平板的 IP；USB = adb 序列号。</summary>
    public string Address { get; init; } = "";

    /// <summary>WiFi 端口（平板监听的端口）；USB 恒为 0。</summary>
    public int Port { get; init; }

    /// <summary>平板自己报上来的名字（没有就空）。</summary>
    public string Name { get; init; } = "";

    /// <summary>最后一次连上的时间（Unix 毫秒）。</summary>
    public long LastConnectedUnixMs { get; init; }
}

/// <summary>
/// 「已配对 / 连过的平板」名单（<c>%ProgramData%\ScreenLink\paired-tablets.json</c>）。
///
/// * 写：代理（只有它持有链路，知道真的连上了、走的哪条路、对端是谁）。
/// * 读：Windows 界面（托盘右键「连接到」子菜单）。
///
/// ⚠️ 名单是**住址簿，不是白名单** —— 它只决定"菜单里列哪些、点了连哪里"，
/// 连接时仍然要过协议 v2 的配对认证（USB 隧道除外，那条路本来就只走 127.0.0.1）。
///
/// 写入是原子的（先写 .tmp 再改名），界面随时读到的都是完整文件；
/// 读不到 / 坏掉一律当"名单为空"（宁可少列几台，也不要因为一个坏文件让菜单报错）。
/// </summary>
public static class PairedTabletStore
{
    /// <summary>名单文件名。</summary>
    public const string FileName = "paired-tablets.json";

    /// <summary>最多记几台（超了丢最久没连的）。</summary>
    public const int MaxEntries = 16;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>名单完整路径。</summary>
    public static string Path => System.IO.Path.Combine(OptionsStore.ConfigDirectory, FileName);

    /// <summary>读名单（按"最近连过"排序）；文件不存在 / 坏掉返回空表。</summary>
    public static List<PairedTablet> Load()
    {
        var result = new List<PairedTablet>();
        try
        {
            if (!File.Exists(Path)) return result;

            string json = File.ReadAllText(Path);
            var raw = JsonSerializer.Deserialize<List<PairedTablet>>(json, JsonOptions);
            if (raw is null) return result;

            foreach (var t in raw)
            {
                if (!TryNormalize(t, out PairedTablet? clean) || clean is null) continue;
                result.Add(clean);
            }

            return result
                .OrderByDescending(t => t.LastConnectedUnixMs)
                .Take(MaxEntries)
                .ToList();
        }
        catch
        {
            // 名单只是"菜单里列什么"，坏了就当没有 —— 绝不能让它把界面搞崩
            return new List<PairedTablet>();
        }
    }

    /// <summary>
    /// 记一台（同一"链路 + 地址"只留最新的一条）。
    ///
    /// 返回是否真的写了盘（没变化时什么都不做，避免代理每秒写一次文件）。
    /// </summary>
    public static bool Record(PairedTablet tablet)
    {
        if (!TryNormalize(tablet, out PairedTablet? clean) || clean is null) return false;

        try
        {
            List<PairedTablet> all = Load();

            // 同一条链路 + 同一个地址 = 同一台平板（IP 会变、名字会变，链路+地址才是身份）
            all.RemoveAll(t =>
                t.Transport.Equals(clean.Transport, StringComparison.OrdinalIgnoreCase) &&
                t.Address.Equals(clean.Address, StringComparison.OrdinalIgnoreCase));

            all.Insert(0, clean);

            if (all.Count > MaxEntries) all.RemoveRange(MaxEntries, all.Count - MaxEntries);

            Directory.CreateDirectory(OptionsStore.ConfigDirectory);
            string tmp = Path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all, JsonOptions),
                              new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, Path, overwrite: true);
            return true;
        }
        catch
        {
            // 配置目录不可写时忽略（菜单少记一台而已，不影响连接）
            try { File.Delete(Path + ".tmp"); } catch { }
            return false;
        }
    }

    /// <summary>名单里某台平板的"身份"（链路 + 地址）。</summary>
    public static string KeyOf(string transport, string address)
        => (transport ?? "").Trim().ToLowerInvariant() + "|" + (address ?? "").Trim().ToLowerInvariant();

    /// <summary>
    /// 净化 + 校验一条记录。
    ///
    /// * 名字 / 地址里的控制字符（含换行）一律去掉 —— 它们会进菜单文字和日志，
    ///   留着等于给"伪造日志行 / 伪造界面文本"开门；
    /// * 长度截断（菜单塞不下超长文本，文件也不该被一条记录撑大）；
    /// * 链路类型只认 usb / wifi，端口必须是合法范围。
    /// </summary>
    private static bool TryNormalize(PairedTablet? raw, out PairedTablet? clean)
    {
        clean = null;
        if (raw is null) return false;

        string transport = (raw.Transport ?? "").Trim().ToLowerInvariant();
        if (transport is not ("usb" or "wifi")) return false;

        string address = Sanitize(raw.Address, 64);
        if (address.Length == 0) return false;

        int port = raw.Port;
        if (transport == "usb") port = 0;
        else if (port < 0 || port > 65535) return false;

        clean = new PairedTablet
        {
            Transport = transport,
            Address = address,
            Port = port,
            Name = Sanitize(raw.Name, 64),
            LastConnectedUnixMs = raw.LastConnectedUnixMs,
        };
        return true;
    }

    /// <summary>去掉控制字符 + 截断（保留原样的可打印字符）。</summary>
    private static string Sanitize(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";

        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (char c in value)
        {
            if (char.IsControl(c)) continue;
            sb.Append(c);
            if (sb.Length >= maxLength) break;
        }
        return sb.ToString().Trim();
    }
}
