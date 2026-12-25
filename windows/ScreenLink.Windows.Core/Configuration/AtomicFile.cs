using System;
using System.IO;
using System.Threading;

namespace ScreenLink.Windows.Core.Configuration;

/// <summary>
/// 配置文件（以及其它"多进程同时写"的文件）的**原子替换**。
///
/// <para>⚠️ 为什么要单独一个类：配置目录里有三个进程在读写同一个文件
/// （服务 / 代理 / 界面），而且每个都每秒轮询一次。
/// 替换文件的标准做法是"先写 .tmp，再改名"，
/// 但 Windows 的改名（<c>MoveFileEx(REPLACE_EXISTING)</c>）需要对目标文件有
/// **DELETE** 权限 —— 只要有别的进程正拿着这个文件（哪怕只是在读），
/// 这次改名就会抛 <c>IOException</c>（"另一个程序正在使用此文件"）。
///
/// <para>症状非常阴：平时好好的，**偶尔**"保存设置"失败、
/// 或者"启用密码"失败（锁文件写了、配置却没加密），
/// 而且只在服务/代理正忙（正好在读配置）的时候出现 ——
/// 现场几乎无法复现，事后日志里也只有一句 IOException。</para>
///
/// <para>解法两条一起上：</para>
/// <list type="number">
/// <item><b>读的时候用 <c>FileShare.ReadWrite | FileShare.Delete</c></b>
///       （见 <see cref="ConfigCrypto.OpenShared"/>）—— 读方不再挡着改名；</item>
/// <item><b>改名失败就重试</b>（几十毫秒一次，最多几次）——
///       万一还有别的进程（比如杀毒软件）开着文件，读方马上就松手了。</item>
/// </list>
/// </summary>
public static class AtomicFile
{
    /// <summary>改名的重试次数。</summary>
    private const int ReplaceAttempts = 12;

    /// <summary>两次重试之间的间隔（毫秒）。</summary>
    private const int ReplaceRetryDelayMs = 25;

    /// <summary>
    /// 把 <paramref name="tmpPath"/> 原子地替换成 <paramref name="path"/>。
    ///
    /// <para>失败时会把 .tmp 删掉（不留垃圾在配置目录里），
    /// 然后把最后一次的异常抛出去 —— 调用方要能知道"这次没写成"，
    /// 绝不能静默吞掉（静默吞掉 = 用户以为保存成功了，其实配置还是旧的）。</para>
    /// </summary>
    public static void Replace(string tmpPath, string path)
    {
        Exception? last = null;
        for (int attempt = 0; attempt < ReplaceAttempts; attempt++)
        {
            try
            {
                File.Move(tmpPath, path, overwrite: true);
                return;
            }
            catch (IOException ex)
            {
                // 共享冲突：还有别的进程拿着这个文件 —— 等一下再试
                last = ex;
                Thread.Sleep(ReplaceRetryDelayMs);
            }
            catch (UnauthorizedAccessException ex)
            {
                // 权限问题重试也没用，直接失败
                last = ex;
                break;
            }
        }

        try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        throw new IOException(
            $"替换文件失败（{ReplaceAttempts} 次重试后）：{path}", last);
    }
}
