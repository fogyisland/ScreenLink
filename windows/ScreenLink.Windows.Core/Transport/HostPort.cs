namespace ScreenLink.Windows.Core.Transport;

/// <summary>
/// 解析用户手填的「地址」，允许带端口。
///
/// 为什么需要
/// ----------
/// 跨网段的两台机器之间常常做端口转发（路由器 / 跳板机 / 云主机安全组），
/// 转发的目标端口**不是 5000**。以前地址框只认 IP，端口写死在配置里，
/// 用户明明转发对了也连不上，而且界面上没有任何地方能改端口。
///
/// 支持的写法
/// ----------
/// | 输入 | 主机 | 端口 |
/// |---|---|---|
/// | `192.168.1.5` | 192.168.1.5 | 默认值 |
/// | `192.168.1.5:6000` | 192.168.1.5 | 6000 |
/// | `myhost.lan:6000` | myhost.lan | 6000 |
/// | `[fe80::1]:6000` | fe80::1 | 6000（IPv6 必须带方括号） |
/// | `fe80::1` | fe80::1 | 默认值（裸 IPv6 里的冒号不是端口分隔符） |
///
/// 端口非法（0 / &gt;65535 / 非数字）时**整条按主机处理**，端口用默认值 ——
/// 不静默截断成某个莫名其妙的端口（那样更难排查）。
/// </summary>
public static class HostPort
{
    /// <summary>解析地址。`input` 为空时返回 null。</summary>
    public static (string Host, int Port)? Parse(string? input, int defaultPort)
    {
        string s = (input ?? "").Trim();
        if (s.Length == 0) return null;

        int fallback = defaultPort > 0 ? defaultPort : 50000;

        // IPv6 带方括号：[::1]:6000  或  [::1]
        if (s.StartsWith('['))
        {
            int close = s.IndexOf(']');
            if (close > 0)
            {
                string v6 = s.Substring(1, close - 1);
                if (v6.Length == 0) return null;

                // ] 之后只能是 :port 或什么都没有
                string rest = s[(close + 1)..].Trim();
                if (rest.Length == 0) return (v6, fallback);
                if (!rest.StartsWith(':')) return (s, fallback);   // 写歪了 → 整条当主机
                if (TryParsePort(rest[1..], out int v6Port)) return (v6, v6Port);
                return (v6, fallback);
            }
            return (s, fallback);
        }

        // 裸 IPv6（多个冒号）→ 没有端口这一说
        int firstColon = s.IndexOf(':');
        if (firstColon < 0) return (s, fallback);
        if (s.IndexOf(':', firstColon + 1) >= 0) return (s, fallback);

        // host:port
        string host = s[..firstColon].Trim();
        string portText = s[(firstColon + 1)..].Trim();
        if (host.Length == 0) return null;

        if (TryParsePort(portText, out int port)) return (host, port);

        // 端口不合适 → 整条当主机名（用户可能真的有个带冒号的名字？极少，
        // 但至少别把 "192.168.1.5:" 这种笔误变成一个莫名端口）
        return (s, fallback);
    }

    private static bool TryParsePort(string text, out int port)
    {
        port = 0;
        if (text.Length == 0 || text.Length > 5) return false;
        foreach (char c in text)
            if (c < '0' || c > '9') return false;
        if (!int.TryParse(text, out port)) return false;
        return port is > 0 and <= 65535;
    }

    /// <summary>显示用：把主机和端口拼回用户可以再编辑的样子。</summary>
    public static string Format(string host, int port, int defaultPort)
    {
        if (host.Length == 0) return "";
        bool v6 = host.Contains(':') && !host.StartsWith('[');
        string h = v6 ? $"[{host}]" : host;
        return port == defaultPort ? h : $"{h}:{port}";
    }
}
