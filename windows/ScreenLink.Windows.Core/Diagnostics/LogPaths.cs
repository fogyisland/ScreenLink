using System.Text.Json;
using ScreenLink.Windows.Core.Configuration;

namespace ScreenLink.Windows.Core.Diagnostics;

/// <summary>
/// 日志目录的唯一解析入口（服务 / 代理 / 界面三方共用）。
///
/// 规则：配置文件里的 <c>LogDirectory</c> 非空就用它，否则
/// <c>%ProgramData%\ScreenLink\logs</c>。
///
/// ⚠️ 以前这段逻辑散在三个工程里（<c>MainWindow.LogDirectory()</c>、
///    <c>Program.OpenLogFolder()</c>、<c>ScreenLinkWorker.SetupFileLog()</c>），
///    三份实现互相有细微差别（有的走 <c>SCREENLINK_CONFIG_DIR</c>、
///    有的写死了 <c>CommonApplicationData</c>）。用户改了「日志目录」之后，
///    「打开日志目录」按钮打开的可能是另一个地方 —— 用户会以为日志没写。
///    现在统一到这里，任何一处有改动都不会跑偏。
/// </summary>
public static class LogPaths
{
    /// <summary>默认日志目录名（相对配置目录）。</summary>
    public const string DefaultFolderName = "logs";

    /// <summary>当前生效的日志目录（绝对路径）。</summary>
    public static string Directory
    {
        get
        {
            try
            {
                // ⚠️ 配置可能是**加密**的（设置锁启用后）——
                //    直接 JsonDocument.Parse 会炸。用 OptionsStore 的只读接口，
                //    它认得加密格式；没密钥就返回 false → 退回默认目录。
                if (OptionsStore.TryReadConfigJson(out string text))
                {
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.TryGetProperty("LogDirectory", out var v) &&
                        v.ValueKind == JsonValueKind.String)
                    {
                        string s = v.GetString() ?? "";
                        if (s.Trim().Length > 0) return s;
                    }
                }
            }
            catch
            {
                // 配置文件坏了/读不到 → 退回默认目录（不能因为读日志路径把应用搞崩）
            }

            return Path.Combine(OptionsStore.ConfigDirectory, DefaultFolderName);
        }
    }

    /// <summary>
    /// 按 <paramref name="configPath"/>（<c>--config</c> 参数给的路径）推导日志目录。
    ///
    /// 代理在**配置目录被环境变量覆盖之前**就要建日志（那时候
    /// <see cref="Directory"/> 里的 <see cref="OptionsStore.ConfigPath"/> 可能还是默认值），
    /// 所以这里额外接受一个显式路径：如果它旁边的 <c>logs</c> 目录已存在，或者
    /// 默认目录不存在，就用它旁边的那个。
    /// </summary>
    public static string Resolve(string? configPath)
    {
        try
        {
            if (!string.IsNullOrEmpty(configPath))
            {
                string? cfgDir = Path.GetDirectoryName(configPath);
                if (!string.IsNullOrEmpty(cfgDir))
                {
                    string alt = Path.Combine(cfgDir, DefaultFolderName);
                    if (System.IO.Directory.Exists(alt) || !System.IO.Directory.Exists(Directory))
                        return alt;
                }
            }
        }
        catch
        {
        }

        return Directory;
    }
}
