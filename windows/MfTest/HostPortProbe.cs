using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 手填地址（host:port）解析的自测。
///
/// 为什么要有
/// ----------
/// 跨网段 / 端口转发时用户会填 `192.168.1.5:6000` 这种地址。解析规则两端各有一份
/// 实现（C# 的 <see cref="HostPort"/> 和 Kotlin 的 `HostPort.kt`），而这两份代码
/// 编译时互相看不见 —— 只有把**同一批用例**在两端各跑一遍才能保证不漂。
/// Android 侧对应 `HostPortTest.kt`（11 个用例，输入/期望必须与本文件一致）。
/// </summary>
public static class HostPortProbe
{
    private record Case(string Input, int Default, string? Host, int Port);

    public static int Run()
    {
        var cases = new[]
        {
            new Case("192.168.1.5",                  5000, "192.168.1.5",  5000),
            new Case("192.168.1.5:6000",             5000, "192.168.1.5",  6000),
            new Case("myhost.lan:7000",              5000, "myhost.lan",   7000),
            new Case("192.168.1.5",                  1234, "192.168.1.5",  1234),
            new Case("192.168.1.5:6000",             1234, "192.168.1.5",  6000),
            new Case("[fe80::1]:6000",               5000, "fe80::1",      6000),
            new Case("[fe80::1]",                    5000, "fe80::1",      5000),
            // 裸 IPv6 的冒号不是端口分隔符
            new Case("fe80::1",                      5000, "fe80::1",      5000),
            new Case("",                             5000, null,           0),
            new Case("   ",                          5000, null,           0),
            // 端口非法 → 整条当主机（不静默截断成莫名其妙的端口）
            new Case("192.168.1.5:0",                5000, "192.168.1.5:0",    5000),
            new Case("192.168.1.5:70000",            5000, "192.168.1.5:70000",5000),
            new Case("192.168.1.5:abc",              5000, "192.168.1.5:abc",  5000),
            new Case("192.168.1.5:",                 5000, "192.168.1.5:",     5000),
            new Case(":6000",                        5000, null,           0),
        };

        Console.WriteLine("== host:port 解析 ==");
        int pass = 0, fail = 0;
        foreach (var c in cases)
        {
            var got = HostPort.Parse(c.Input, c.Default);
            string gotText = got is { } g ? $"{g.Host}:{g.Port}" : "(null)";
            string wantText = c.Host is null ? "(null)" : $"{c.Host}:{c.Port}";

            bool ok = c.Host is null
                ? got is null
                : got is { } gg && gg.Host == c.Host && gg.Port == c.Port;

            if (ok) { pass++; Console.WriteLine($"  OK   '{c.Input}' (默认 {c.Default}) -> {gotText}"); }
            else { fail++; Console.WriteLine($"  FAIL '{c.Input}' (默认 {c.Default}) -> {gotText}，期望 {wantText}"); }
        }

        Console.WriteLine();
        Console.WriteLine("== Format 往返 ==");
        var fmts = new[]
        {
            ("192.168.1.5", 5000, 5000, "192.168.1.5"),
            ("192.168.1.5", 6000, 5000, "192.168.1.5:6000"),
            ("fe80::1",     6000, 5000, "[fe80::1]:6000"),
            ("",            5000, 5000, ""),
        };
        foreach (var (host, port, def, want) in fmts)
        {
            string got = HostPort.Format(host, port, def);
            if (got == want) { pass++; Console.WriteLine($"  OK   '{got}'"); }
            else { fail++; Console.WriteLine($"  FAIL 得到 '{got}'，期望 '{want}'"); }
        }

        Console.WriteLine();
        Console.WriteLine($"合计: {pass} 通过, {fail} 失败");
        return fail == 0 ? 0 : 1;
    }
}
