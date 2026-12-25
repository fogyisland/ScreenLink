using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ScreenLink.Windows.Core.Diagnostics;

/// <summary>
/// **连接审计日志**：谁连过这台电脑、什么时候连的、连了多久、配对成没成功。
///
/// <para>写到 <c>%ProgramData%\ScreenLink\logs\audit-YYYYMMDD.log</c>（按天分文件）。
/// 一行一条，人能直接读，也方便 grep / 导入表格。</para>
///
/// <para>记什么：
/// <list type="bullet">
/// <item><b>连接建立 / 断开</b> —— 来源 IP、连接时间、连接时长、传输方式（USB/WiFi）、设备名；</item>
/// <item><b>配对（匹配）操作</b> —— 成功 / 失败、来源 IP、失败原因（没配对 / 密钥不符）。</item>
/// </list>
///
/// <para>⚠️ **写日志绝不能影响主流程**：任何异常都吞掉（最多写一行到 Debug）。
/// 审计日志是"给人看证据"的，不是关键路径。</para>
///
/// <para>⚠️ <b>配对码本身不记</b> —— 只记"成功/失败"。
/// 审计日志在配置目录里（普通用户可读），记配对码等于把凭据写在半公开的地方。</para>
/// </summary>
public static class ConnectionAudit
{
    private static readonly object Gate = new();

    /// <summary>审计日志所在目录（和普通日志同一个）。</summary>
    public static string LogDirectory => LogPaths.Resolve(null);

    /// <summary>今天的审计日志文件。</summary>
    public static string TodayFile =>
        Path.Combine(LogDirectory, $"audit-{DateTime.Now:yyyyMMdd}.log");

    /// <summary>
    /// 连接建立。
    /// </summary>
    /// <param name="transport">传输方式（usb / wifi）。</param>
    /// <param name="remote">对端地址（IP:端口，或 127.0.0.1:端口）。</param>
    /// <param name="device">设备名（平板型号），没有就空。</param>
    /// <param name="authenticated">是否通过了配对认证。</param>
    public static void Connect(string transport, string remote, string? device, bool authenticated)
        => Write("连接建立", transport, remote, device,
            $"认证={(authenticated ? "通过" : "未通过")}");

    /// <summary>
    /// 连接断开（带连接时长）。
    /// </summary>
    public static void Disconnect(string transport, string remote, string? device,
                                  TimeSpan duration, string? reason)
        => Write("连接结束", transport, remote, device,
            $"时长={FormatDuration(duration)}" + (string.IsNullOrEmpty(reason) ? "" : $" 原因={reason}"));

    /// <summary>
    /// 配对（匹配）操作的结果。
    /// </summary>
    /// <param name="remote">对端地址。</param>
    /// <param name="device">设备名（已知就填）。</param>
    /// <param name="success">配对是否成功。</param>
    /// <param name="detail">失败原因 / 补充说明。</param>
    public static void Pairing(string remote, string? device, bool success, string? detail)
        => Write(success ? "配对成功" : "配对失败", "-", remote, device,
            (string.IsNullOrEmpty(detail) ? "" : detail + " "));

    /// <summary>
    /// 读最近的审计记录（给界面用）。最新的在最后。
    /// </summary>
    /// <param name="maxLines">最多读多少行。</param>
    public static IReadOnlyList<string> ReadRecent(int maxLines = 500)
    {
        var result = new List<string>();
        try
        {
            if (!System.IO.Directory.Exists(LogDirectory)) return result;

            // 先今天的，再往回找昨天/前天的（最多 3 天）
            var files = new List<string>();
            for (int day = 0; day < 3; day++)
            {
                string f = Path.Combine(LogDirectory, $"audit-{DateTime.Now.AddDays(-day):yyyyMMdd}.log");
                if (File.Exists(f)) files.Add(f);
            }
            if (files.Count == 0) return result;

            foreach (string f in files)
            {
                string[] lines;
                try { lines = File.ReadAllLines(f, Encoding.UTF8); }
                catch { continue; }
                for (int i = lines.Length - 1; i >= 0 && result.Count < maxLines; i--)
                {
                    if (!string.IsNullOrWhiteSpace(lines[i])) result.Add(lines[i]);
                }
                if (result.Count >= maxLines) break;
            }
            result.Reverse();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ConnectionAudit] 读取失败: {ex.Message}");
        }
        return result;
    }

    /// <summary>
    /// 审计日志文件的总大小（给界面显示"占了多少磁盘"）。
    /// </summary>
    public static long TotalBytes()
    {
        try
        {
            if (!System.IO.Directory.Exists(LogDirectory)) return 0;
            long sum = 0;
            foreach (string f in System.IO.Directory.GetFiles(LogDirectory, "audit-*.log"))
            {
                try { sum += new FileInfo(f).Length; } catch { }
            }
            return sum;
        }
        catch { return 0; }
    }

    /// <summary>写一行（任何异常都吞掉 —— 审计日志不能影响主流程）。</summary>
    private static void Write(string action, string transport, string remote,
                              string? device, string detail)
    {
        try
        {
            string ip = ExtractIp(remote);
            var sb = new StringBuilder();
            sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.Append("  ").Append(action.PadRight(8));
            sb.Append("  传输=").Append(string.IsNullOrEmpty(transport) ? "-" : transport);
            sb.Append("  来源IP=").Append(ip);
            sb.Append("  设备=").Append(string.IsNullOrWhiteSpace(device) ? "-" : device);
            if (!string.IsNullOrEmpty(detail)) sb.Append("  ").Append(detail);
            sb.AppendLine();

            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(TodayFile, sb.ToString(), new UTF8Encoding(false));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ConnectionAudit] 写日志失败: {ex.Message}");
        }
    }

    /// <summary>从 "1.2.3.4:5678" 里取出 IP。</summary>
    private static string ExtractIp(string remote)
    {
        if (string.IsNullOrWhiteSpace(remote)) return "-";
        int colon = remote.LastIndexOf(':');
        string ip = colon > 0 ? remote[..colon] : remote;
        // IPv6 的 [::1]:1234
        if (ip.StartsWith('[') && ip.EndsWith(']')) ip = ip[1..^1];
        return ip.Length == 0 ? "-" : ip;
    }

    private static string FormatDuration(TimeSpan d)
    {
        if (d < TimeSpan.Zero) d = TimeSpan.Zero;
        return d.TotalHours >= 1
            ? $"{(int)d.TotalHours}小时{d.Minutes}分"
            : (d.TotalMinutes >= 1 ? $"{d.Minutes}分{d.Seconds}秒" : $"{d.Seconds}秒");
    }
}
