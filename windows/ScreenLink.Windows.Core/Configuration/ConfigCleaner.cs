using System;
using System.IO;

namespace ScreenLink.Windows.Core.Configuration;

/// <summary>
/// **彻底清理**配置目录（<c>%ProgramData%\ScreenLink</c>）。
///
/// <para>用于"卸载时连配置一起删"（MSI 的 <c>REMOVECONFIG=1</c> 走这条路）。
/// 删掉的东西：配置（screenlink.json）、设置锁（ui-lock.dat）、服务侧密钥
/// （svc\key.dat）、日志、会话目录、已配对平板名单……</para>
///
/// <para>⚠️ 删了之后：配对码和 deviceId 都没了 → 平板要**重新配对**才能连（WiFi 模式）。
/// 所以默认的卸载**不删**配置，只有显式要求才删。</para>
///
/// <para>⚠️ 必须由 **SYSTEM / 管理员**跑：配置目录里有别人（普通用户）写不了的文件，
/// 而且服务可能还在跑（文件被占用）。</para>
/// </summary>
public static class ConfigCleaner
{
    /// <summary>配置目录（%ProgramData%\ScreenLink）。</summary>
    public static string ConfigDirectory => OptionsStore.ConfigDirectory;

    /// <summary>
    /// 删掉整个配置目录。
    /// </summary>
    /// <returns>成功 = true；失败时 <paramref name="error"/> 有原因。</returns>
    public static bool Run(out string error)
    {
        error = "";
        string dir = ConfigDirectory;
        try
        {
            if (!Directory.Exists(dir))
            {
                error = "配置目录不存在（本来就是干净的）";
                return true;
            }

            // 服务可能刚被停掉、文件句柄还没释放 —— 重试几次
            for (int attempt = 1; attempt <= 5; attempt++)
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                    if (!Directory.Exists(dir))
                    {
                        error = "";
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    if (attempt < 5) System.Threading.Thread.Sleep(600);
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>命令行入口（`ScreenLink.exe --clean-config`）。</summary>
    public static int RunWorker()
    {
        bool ok = Run(out string error);
        Console.WriteLine(ok
            ? $"[clean-config] 已删除配置目录：{ConfigDirectory}（{error}）"
            : $"[clean-config] 删除失败：{ConfigDirectory} —— {error}");
        return ok ? 0 : 1;
    }
}
