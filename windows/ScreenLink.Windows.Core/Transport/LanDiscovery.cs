using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace ScreenLink.Windows.Core.Transport;

/// <summary>
/// 局域网自动发现：找到平板的 IP。
///
/// 为什么需要
/// ----------
/// WiFi 模式下 Windows 是 TCP 客户端，得先知道住址。而平板的 IP 是
/// DHCP 发的，重启一次就可能从 192.168.31.103 变成 .117 —— 让用户每次
/// 都去平板上抄一遍 IP 是不现实的。
///
/// 协议（故意做得极简，UDP 单包往返）
/// --------------------------------
///   Windows → 广播 255.255.255.255:50001（以及每个网段的定向广播）
///       负载：<c>SCREENLINK-DISCOVER/1\n</c>
///
///   平板 → 单播回 Windows
///       负载：<c>SCREENLINK-HERE/1\nname=&lt;名字&gt;\nscreenlink=&lt;50000&gt;\n</c>
///
/// 用文本而不是二进制是为了能直接用 netcat / 手机抓包工具调试 ——
/// 这条链路出问题时，靠"看不见的二进制包"排查会非常痛苦。
///
/// 为什么不用 mDNS
/// ---------------
/// Android 侧的 NsdManager 在 MIUI 上被"网络助手"限制得很厉害
/// （注册的服务经常不广播），而且 .local 解析在部分路由器上要 5 秒以上。
/// 一个自建的 UDP 探测包 200 ms 就能回来，代码还只有几十行。
/// </summary>
public static class LanDiscovery
{
    /// <summary>探测包内容（末尾带换行，方便按行解析）。</summary>
    public const string ProbeText = "SCREENLINK-DISCOVER/1\n";

    /// <summary>应答包的固定前缀。</summary>
    public const string ReplyPrefix = "SCREENLINK-HERE/1";

    /// <summary>一台被发现的平板。</summary>
    public sealed record FoundTablet(string Address, string Name, int Port);

    /// <summary>
    /// 广播探测，等第一台平板回应。
    ///
    /// 返回 null 表示超时（没平板在听 / 被防火墙挡了 / 客户端隔离）。
    /// </summary>
    /// <param name="discoveryPort">平板监听的 UDP 端口（默认 50001）。</param>
    /// <param name="timeoutMs">最多等多久。</param>
    /// <param name="preferredHost">用户手填的地址；非空时先直接试它。</param>
    public static async Task<FoundTablet?> DiscoverAsync(
        int discoveryPort = 50001,
        int timeoutMs = 3000,
        string? preferredHost = null,
        CancellationToken ct = default)
    {
        var all = await DiscoverCoreAsync(discoveryPort, timeoutMs, preferredHost, stopOnFirst: true, ct);
        return all.Count > 0 ? all[0] : null;
    }

    /// <summary>
    /// 广播探测，收齐窗口期内的**所有**应答。
    ///
    /// 广播模式下要用这个：Windows 发一个探测包，局域网里**每台**平板都会
    /// 单播回一个（平板端的应答逻辑是"谁问回谁"，见 Android 的
    /// <c>LanDiscoveryResponder</c>），所以一次探测就能把全场平板都找出来。
    ///
    /// ⚠️ 收到多少台取决于网络环境：开了 AP 隔离 / 客户端隔离的路由器
    ///    可能一台都收不到；跨网段同理。所以发现失败时仍然是"一台都没有"，
    ///    不会给出误导性的部分结果。
    ///
    /// 结果按**首次应答顺序**返回（不是按地址排序）——
    /// 这样"第一台"就是最先应答的那台，和单台模式的直觉一致。
    /// </summary>
    public static Task<List<FoundTablet>> DiscoverAllAsync(
        int discoveryPort = 50001,
        int timeoutMs = 3000,
        string? preferredHost = null,
        CancellationToken ct = default)
        => DiscoverCoreAsync(discoveryPort, timeoutMs, preferredHost, stopOnFirst: false, ct);

    private static async Task<List<FoundTablet>> DiscoverCoreAsync(
        int discoveryPort,
        int timeoutMs,
        string? preferredHost,
        bool stopOnFirst,
        CancellationToken ct)
    {
        var result = new List<FoundTablet>();

        // 手填了地址就别广播了：用户已经告诉我们住址，
        // 直接试探（跨网段 / 客户端隔离时广播根本没用）。
        if (!string.IsNullOrWhiteSpace(preferredHost))
        {
            string host = preferredHost.Trim();
            if (IPAddress.TryParse(host, out _))
                return new List<FoundTablet> { new FoundTablet(host, host, 0) };  // 端口由调用方决定
        }

        byte[] probe = Encoding.UTF8.GetBytes(ProbeText);

        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        // 广播到"全局广播地址"以及每个网段的定向广播。
        //
        // ⚠️ 只发 255.255.255.255 在不少家用路由器上会被丢掉
        //    （尤其是开了 AP 隔离或者多网段的情况），
        //    所以把本机每块网卡的定向广播地址也发一遍。
        foreach (IPEndPoint ep in BroadcastTargets(discoveryPort))
        {
            try { await udp.SendAsync(probe, ep, ct); }
            catch (Exception) { /* 这块网卡不通，换下一块 */ }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            while (true)
            {
                UdpReceiveResult r = await udp.ReceiveAsync(timeoutCts.Token);
                string text = Encoding.UTF8.GetString(r.Buffer);
                FoundTablet? t = ParseReply(text, r.RemoteEndPoint.Address.ToString());
                if (t is null) continue;   // 不是我们的协议包 → 继续等

                // 同一台平板可能因为多网卡 / 定向广播回了两次 → 按地址去重
                if (seen.Add(t.Address))
                {
                    result.Add(t);
                    if (stopOnFirst) break;
                }
            }
        }
        catch (OperationCanceledException) { /* 窗口到了，正常结束 */ }
        catch (SocketException) { /* 收包出错，到此为止 */ }

        return result;
    }

    /// <summary>解析平板的应答；不是我们的包就返回 null。</summary>
    public static FoundTablet? ParseReply(string text, string remoteAddress)
    {
        if (!text.StartsWith(ReplyPrefix, StringComparison.Ordinal)) return null;

        string name = remoteAddress;
        int port = 0;

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            int eq = line.IndexOf('=');
            if (eq <= 0) continue;

            string key = line[..eq].Trim();
            string value = line[(eq + 1)..].Trim();

            if (key.Equals("name", StringComparison.OrdinalIgnoreCase) && value.Length > 0)
                name = value;
            else if (key.Equals("screenlink", StringComparison.OrdinalIgnoreCase))
                int.TryParse(value, out port);
        }

        return new FoundTablet(remoteAddress, name, port);
    }

    /// <summary>
    /// 本机所有网段的广播地址（含 255.255.255.255）。
    /// </summary>
    private static IEnumerable<IPEndPoint> BroadcastTargets(int port)
    {
        yield return new IPEndPoint(IPAddress.Broadcast, port);

        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); }
        catch { yield break; }

        foreach (NetworkInterface nic in nics)
        {
            // 只发"真的能跑 IP"的网卡：物理网卡 + 已连接的 WiFi
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch { continue; }

            foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IPAddress.IsLoopback(ua.Address)) continue;

                byte[]? bcast = DirectedBroadcast(ua.Address, ua.IPv4Mask);
                if (bcast is not null)
                    yield return new IPEndPoint(new IPAddress(bcast), port);
            }
        }
    }

    /// <summary>算定向广播地址（ip | ~mask）。</summary>
    private static byte[]? DirectedBroadcast(IPAddress address, IPAddress? mask)
    {
        if (mask is null) return null;

        byte[] ip = address.GetAddressBytes();
        byte[] m = mask.GetAddressBytes();
        if (ip.Length != 4 || m.Length != 4) return null;

        // 掩码全 0 或全 1 都不是有效网段
        bool anyZero = false, anyOne = false;
        foreach (byte b in m)
        {
            if (b != 0xFF) anyZero = true;
            if (b != 0x00) anyOne = true;
        }
        if (!anyZero || !anyOne) return null;

        var result = new byte[4];
        for (int i = 0; i < 4; i++)
            result[i] = (byte)(ip[i] | ~m[i]);
        return result;
    }

    /// <summary>
    /// 本机在局域网里的 IPv4 地址（给平板端「手动连接」抄用）。
    ///
    /// 只返回**私网**地址（192.168./10./172.16-31.），
    /// 并且排除回环、虚拟网卡（VPN/蓝牙/WSL/Hyper-V）——
    /// 把 `169.254.x.x`（APIPA）或 `172.x` 的 WSL 地址给用户去填，
    /// 只会让他白试半天。
    /// </summary>
    public static List<string> LocalAddresses()
    {
        var result = new List<string>();

        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); }
        catch { return result; }

        foreach (NetworkInterface nic in nics)
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

            // 名字里带这些的多半是虚拟网卡
            string name = (nic.Name + " " + nic.Description).ToLowerInvariant();
            if (name.Contains("bluetooth") || name.Contains("vpn") ||
                name.Contains("wsl") || name.Contains("hyper-v") ||
                name.Contains("virtual") || name.Contains("vmware") ||
                name.Contains("tap-") || name.Contains("loopback"))
                continue;

            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch { continue; }

            foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                string ip = ua.Address.ToString();
                if (IPAddress.IsLoopback(ua.Address)) continue;
                if (!IsPrivateV4(ip)) continue;

                if (!result.Contains(ip)) result.Add(ip);
            }
        }

        return result;
    }

    private static bool IsPrivateV4(string ip)
    {
        string[] parts = ip.Split('.');
        if (parts.Length != 4) return false;
        if (!int.TryParse(parts[0], out int a) || !int.TryParse(parts[1], out int b)) return false;

        if (a == 10) return true;                        // 10.0.0.0/8
        if (a == 192 && b == 168) return true;           // 192.168.0.0/16
        if (a == 172 && b >= 16 && b <= 31) return true; // 172.16.0.0/12
        return false;
    }

    /// <summary>
    /// 探测某个"IP:端口"到底有没有人在听。
    ///
    /// 用于：手填 IP 时给用户一个立刻的反馈（"连不上"比"一直在转圈"好），
    /// 以及 WiFi 模式下判断"这个地址还能不能用"。
    /// </summary>
    public static async Task<bool> ProbeTcpAsync(string host, int port, int timeoutMs = 1500,
                                                 CancellationToken ct = default)
    {
        if (!IPAddress.TryParse(host, out IPAddress? addr))
        {
            // 主机名：交给 DNS 解析（可能很慢，放进超时里）
            try
            {
                IPAddress[] all = await Dns.GetHostAddressesAsync(host, ct);
                addr = all.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            }
            catch { return false; }
            if (addr is null) return false;
        }

        using var client = new TcpClient();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            await client.ConnectAsync(addr, port, timeoutCts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }
}