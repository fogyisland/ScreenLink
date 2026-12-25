using ScreenLink.Windows.Core;
using ScreenLink.Windows.Core.Configuration;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Agent;

/// <summary>
/// 界面（托盘右键）发下来的即时请求 + 「已配对 / 连过的平板」名单维护
/// （<see cref="Program"/> 的分部）。
///
/// 两件事都必须在**代理**里做：只有它持有链路，知道"真的连上了吗、走的哪条路、对端是谁"。
/// 界面进程只负责把用户的意图写成配置文件 / flag 文件。
/// </summary>
internal static partial class Program
{
    /// <summary>上次写进名单的那台平板的"身份"（链路 + 地址）。</summary>
    private static string _lastPairedKey = "";

    /// <summary>上次写进名单的名字 / 端口（变了要重写，否则菜单里显示的是旧名字）。</summary>
    private static string _lastPairedName = "";
    private static int _lastPairedPort;

    /// <summary>上次写名单文件的时刻。</summary>
    private static DateTime _lastPairedWriteAt = DateTime.MinValue;

    /// <summary>同一台平板最多多久重写一次名单（刷新"最近连过"时间），秒。</summary>
    private const int PairedRewriteIntervalSeconds = 300;

    /// <summary>
    /// 处理托盘「连接到」写下来的 <c>connect-now.flag</c>。
    ///
    /// 界面那边已经把选中的平板写进 <c>screenlink.json</c>（连接方式 / 地址 / 序列号），
    /// 这里只负责"立刻生效"：调用方拿到 true 之后会立刻套用配置并重连
    /// （不等 10 秒那一轮）。
    ///
    /// 顺带清掉平板端的「已手动退出」标记 —— 那个标记的作用是
    /// "别自动把用户关掉的 App 拉起来"，不是"用户主动点了连接也不许连"。
    /// 不清的话，用户在平板上点过「完全退出」之后，从托盘点「连接到」会毫无反应。
    ///
    /// 返回 true = 收到了一次请求（调用方应该立刻套配置 + 重连 + 重写健康文件）。
    /// </summary>
    private static async Task<bool> TryConnectNowAsync(ServiceOptions options, AdbTunnel adb)
    {
        string flag = Path.Combine(OptionsStore.ConfigDirectory, "connect-now.flag");
        try
        {
            if (!File.Exists(flag)) return false;
            File.Delete(flag);   // 一次性请求，先删再干（干失败了也不重复触发）
            Log("收到界面请求：立即按当前配置连接平板");

            try
            {
                string? serial = options.AndroidSerial;
                if (string.IsNullOrWhiteSpace(serial))
                {
                    List<string> devices = await adb.ListDevicesAsync();
                    serial = devices.FirstOrDefault();
                }
                if (!string.IsNullOrWhiteSpace(serial))
                    await adb.ClearAndroidQuitMarkerAsync(serial);
            }
            catch (Exception ex)
            {
                // 标记清不掉不影响连接本身（平板上重新打开 App 也会自己清）
                Log($"清除平板端「已手动退出」标记失败（不影响连接）: {ex.Message}");
            }

            return true;
        }
        catch (Exception ex)
        {
            Log($"处理立即连接请求失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 链路真的连上了就记进「已配对 / 连过的平板」名单
    /// （<c>%ProgramData%\ScreenLink\paired-tablets.json</c>）。
    ///
    /// ⚠️ 只有 <see cref="LinkSessionRunner.IsLinkConnected"/> 为真才记 ——
    /// TCP 连上 ≠ 能用：一条还没过配对认证的连接不能进名单，
    /// 否则用户点一次就连上一台"根本没配过对的设备"。
    ///
    /// 名单只是**住址簿**（托盘「连接到」菜单列什么、点了连哪里），
    /// 连接时照样要过协议 v2 的配对认证（USB 隧道除外）。
    /// </summary>
    private static void TryRecordPairedTablet(LinkSessionRunner runner)
    {
        if (!runner.IsLinkConnected) return;

        string transport = (runner.ActiveTransport ?? "").Trim().ToLowerInvariant();
        if (transport is not ("usb" or "wifi")) return;

        // USB 记 adb 序列号（换 USB 口 / 换线都不变）；WiFi 记 IP + 端口
        string address = transport == "usb" ? runner.ActiveSerial : runner.PrimaryAddress;
        if (string.IsNullOrWhiteSpace(address)) return;

        string name = runner.TabletDisplayName ?? "";
        int port = transport == "wifi" ? runner.PrimaryPort : 0;
        string key = PairedTabletStore.KeyOf(transport, address);

        var now = DateTime.UtcNow;

        // 同一台、名字端口没变、且还没到重写周期 → 什么都不做（别每秒写一次文件）
        bool unchanged = key == _lastPairedKey
                         && name == _lastPairedName
                         && port == _lastPairedPort
                         && (now - _lastPairedWriteAt).TotalSeconds < PairedRewriteIntervalSeconds;
        if (unchanged) return;

        bool isNew = key != _lastPairedKey;

        bool written = PairedTabletStore.Record(new PairedTablet
        {
            Transport = transport,
            Address = address,
            Port = port,
            Name = name,
            LastConnectedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });

        if (!written) return;   // 配置目录不可写：下次再试

        _lastPairedKey = key;
        _lastPairedName = name;
        _lastPairedPort = port;
        _lastPairedWriteAt = now;

        if (isNew)
        {
            Log($"已记入「已配对 / 连过的平板」: {(name.Length > 0 ? name : "（未命名）")}" +
                $"（{transport.ToUpperInvariant()} {address}{(port > 0 ? ":" + port : "")}）");
        }
    }
}
