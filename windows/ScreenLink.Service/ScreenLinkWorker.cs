using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ScreenLink.Windows.Core;
using ScreenLink.Windows.Core.Capture;
using ScreenLink.Windows.Core.Configuration;
using ScreenLink.Windows.Core.Diagnostics;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Service;

/// <summary>
/// 服务主循环。
///
/// 职责：
///   1. 加载配置（screenlink.json）；
///   2. 监控用户登录状态，在交互式会话中拉起 Agent；
///   3. Agent 意外退出时重新拉起；
///   4. 把日志写到 %ProgramData%\ScreenLink\logs。
///
/// 采集与编码都在 Agent 里完成（服务在 Session 0 无法访问桌面，见 SessionAgentManager 注释）。
/// </summary>
public sealed class ScreenLinkWorker : BackgroundService
{
    /// <summary>
    /// 当前生效的配置。
    ///
    /// ⚠️ 以前是 <c>readonly ServiceOptions _options</c> —— 进程内**只读一次**，
    ///    于是用户在主界面改「启用/停用投屏」「投哪个会话」「锁不锁会话」「日志目录」，
    ///    服务端**一概不理会**（Agent 每 10 秒热读，所以画质那部分能生效，
    ///    但服务自己管的那几项全部冻结在启动那一刻）。<c>Program.cs</c> 里那句
    ///    <c>reloadOnChange: true</c> 是死配置 —— 整个 Service 没有任何 IConfiguration 消费者。
    ///
    ///    现在每 5 秒重读一次；<c>Source</c> 这类影响运行形态的字段变了会记日志。
    /// </summary>
    private ServiceOptions _options;
    private readonly ILogger<ScreenLinkWorker> _logger;
    private readonly SessionAgentManager _agents;
    private DemoWindow? _demoWindow;

    /// <summary>演示窗口的 HWND（目标程序自己知道自己的句柄，最可靠）。</summary>
    private IntPtr _demoHwnd = IntPtr.Zero;
    private LogFileWriter? _fileLog;

    public ScreenLinkWorker(ServiceOptions options, ILogger<ScreenLinkWorker> logger)
    {
        _options = options;
        _logger = logger;
        _agents = new SessionAgentManager(
            ResolveAgentPath(options),
            OptionsStore.ConfigPath,
            msg => WriteLog(msg),
            // console = TigerVNC 服务模式：投物理控制台的画面，不投远程桌面
            preferConsole: options.AgentSession.Equals("console", StringComparison.OrdinalIgnoreCase),
            // 锁定后绝不许切到 RDP 远程桌面
            lockSession: options.LockSession);
    }

    /// <summary>
    /// 重新读一遍配置文件（每 5 秒一次）。
    ///
    /// 只更新服务自己管的那几项；画质/链路那部分由 Agent 各自热读，
    /// 不用服务转发。读失败就保持旧值 —— 配置写坏不应该让服务停摆。
    /// </summary>
    private void ReloadOptions()
    {
        ServiceOptions fresh;
        try
        {
            fresh = OptionsStore.Load();
        }
        catch (Exception ex)
        {
            WriteLog($"重读配置失败，继续用旧配置: {ex.Message}");
            return;
        }

        // ⚠️ 读不到配置（锁启用但还没拿到密钥 / I/O 出错）时返回的是**空默认值** ——
        //    拿它覆盖 _options 等于把用户的设置全换成默认值。
        if (!OptionsStore.LastLoadSucceeded)
        {
            if (OptionsStore.LoadWarning.Length > 0) WriteLog(OptionsStore.LoadWarning);
            return;
        }

        var old = _options;
        if (old.Enabled != fresh.Enabled)
            WriteLog($"配置变更：Enabled {old.Enabled} → {fresh.Enabled}");
        if (old.AutoLaunchAgent != fresh.AutoLaunchAgent)
            WriteLog($"配置变更：AutoLaunchAgent {old.AutoLaunchAgent} → {fresh.AutoLaunchAgent}");
        if (!old.Source.Equals(fresh.Source, StringComparison.OrdinalIgnoreCase))
            WriteLog($"配置变更：Source {old.Source} → {fresh.Source}"
                      + "（运行形态变了，需要重启服务才完全生效）");

        _options = fresh;

        // ⚠️ LockSession / AgentSession 是 SessionAgentManager 构造时就定死的，
        //    热改这里只能改发布行为；真要改"投哪个会话/锁不锁"，仍然需要重启服务。
        //    至少把变化记到日志里，别让用户以为改了没用。
        if (old.LockSession != fresh.LockSession)
            WriteLog($"配置变更：LockSession {old.LockSession} → {fresh.LockSession}"
                      + "（需重启服务才生效）");
        if (!old.AgentSession.Equals(fresh.AgentSession, StringComparison.OrdinalIgnoreCase))
            WriteLog($"配置变更：AgentSession {old.AgentSession} → {fresh.AgentSession}"
                      + "（需重启服务才生效）");
    }

    private static string ResolveAgentPath(ServiceOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.AgentPath))
            return options.AgentPath;

        string exeDir = AppContext.BaseDirectory;
        return Path.Combine(exeDir, "ScreenLink.Agent.exe");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SetupFileLog();

        try
        {
            await RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // 顶层兜底：任何未预期的异常都不该让服务反复崩溃重启
            WriteLog($"服务主循环异常退出: {ex}");
        }
        finally
        {
            try { _agents.StopAgent(); } catch { }
            try { _demoWindow?.Dispose(); } catch { }
            WriteLog("ScreenLink 服务已停止");
            CloseFileLog();
        }
    }

    /// <summary>
    /// 给**当前登录用户**加上"启动 / 停止服务"的权限。
    ///
    /// ⚠️ 只给**这一个用户**，不给 "Authenticated Users" ——
    ///    后者包含网络登录的用户，他们不该能控制这台机器上的服务。
    ///
    /// 服务是以 SYSTEM 跑的，改自己的 DACL 没问题。
    /// （老版本装的服务没有这条 ACE，托盘里的启停会退回到"弹 UAC"。）
    /// </summary>
    private void GrantUserServiceControl()
    {
        try
        {
            string? user = SessionAgentManager.EnumerateSessions()
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.UserName) &&
                                     !s.UserName.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                ?.UserName;
            if (string.IsNullOrWhiteSpace(user)) return;

            // ⚠️ **必须用 SID，不能用账号名**：
            //    账号名（中文）经命令行传给 sc.exe 会被按 ANSI 码页转换，
            //    SDDL 解析直接报 1337「指定的账户不存在」。SID 是纯 ASCII，没这个问题。
            string? sid = ResolveUserSid(user);
            if (string.IsNullOrWhiteSpace(sid)) return;
            string account = sid!;

            var (showCode, sd) = RunSc("sdshow ScreenLink");
            if (showCode != 0 || string.IsNullOrWhiteSpace(sd)) return;
            if (sd.Contains(account, StringComparison.OrdinalIgnoreCase)) return;   // 已经有了

            // ⚠️ 插进 **DACL 段**（D:(...)）的末尾，不是整个字符串的末尾 ——
            //    后面还有一段 S:(...)（SACL），插到那儿会得到非法的 SD（1804）。
            int daclStart = sd.IndexOf("D:(", StringComparison.Ordinal);
            if (daclStart < 0) return;
            int daclEnd = sd.IndexOf(')', daclStart);
            if (daclEnd < 0) return;

            string ace = "(A;;CCLCSWRPWPDTLOCRRC;;;" + account + ")";
            string newSd = sd.Substring(0, daclEnd + 1) + ace + sd.Substring(daclEnd + 1);

            var (setCode, setOut) = RunSc($"sdset ScreenLink \"{newSd}\"");
            if (setCode == 0)
                WriteLog($"已给 {user}（{account}）授予启停服务的权限（托盘菜单不再需要 UAC）");
            else
                WriteLog($"授予用户服务控制权限失败: {setOut}");
        }
        catch (Exception ex)
        {
            WriteLog($"设置用户的服务控制权限失败（不影响投屏）: {ex.Message}");
        }
    }

    /// <summary>把账号名解析成 SID（解析不了就返回 null）。</summary>
    private static string? ResolveUserSid(string userName)
    {
        try
        {
            var account = new System.Security.Principal.NTAccount(userName);
            var sid = account.Translate(typeof(System.Security.Principal.SecurityIdentifier))
                as System.Security.Principal.SecurityIdentifier;
            return sid?.Value;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>跑一条 sc.exe 命令，返回退出码和输出。</summary>
    private static (int ExitCode, string Output) RunSc(string args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return (-1, "");
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(8000);
            return (p.ExitCode, (stdout + stderr).Trim());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    /// <summary>
    /// 装回服务的「失败恢复」动作：崩溃后 5 秒 / 10 秒 / 30 秒各重启一次。
    ///
    /// ⚠️ 必须**每次服务启动都装一遍**：托盘里的「停止服务」会把恢复动作清掉
    ///    （否则服务被强杀后 SCM 会当成失败，20 秒后又把它拉回来 ——
    ///    用户看到的就是"点了停止服务，它又自己起来了"）。
    ///
    /// 服务是以 SYSTEM 运行的，改自己的恢复配置不需要额外权限。
    /// </summary>
    private void ArmFailureRecovery()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = "failure ScreenLink reset= 86400 " +
                            "actions= restart/5000/restart/10000/restart/30000",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p?.WaitForExit(5000);
        }
        catch (Exception ex)
        {
            WriteLog($"设置失败恢复动作失败（不影响功能）: {ex.Message}");
        }
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        SetupFileLog();

        WriteLog($"ScreenLink 服务启动 (Session {Environment.ProcessId})");
        WriteLog($"配置文件: {OptionsStore.ConfigPath}");

        // 装回「失败恢复」动作（服务崩溃后自动拉起来）。
        //
        // ⚠️ 「停止服务」时我们会把恢复动作**清掉** —— 否则服务进程被 SCM 强杀后
        //    会算成"服务失败"，20 秒后又被自动拉起来（用户看到的就是"停不掉"）。
        //    所以每次启动都要重新装回去。
        ArmFailureRecovery();

        // 给当前登录用户「启停服务」的权限（托盘菜单要用）。
        //
        // ⚠️ 为什么：托盘界面是**服务用用户令牌拉起来的**（托盘图标要出现在
        //    用户的任务栏里）→ 它没有管理员权限，`sc stop` 会拿到「拒绝访问」。
        //    以前只能弹 UAC（用户点「否」就变成"点了没反应"）。
        //    现在给**这一个用户**加一条 ACE（start/stop/change-config）→
        //    托盘里的启停是秒回、不用 UAC。
        GrantUserServiceControl();

        // ⚠️ 配置损坏被恢复时必须留痕：否则用户只会看到"设置全变了"，
        //    而日志里一条说明都没有（详见 ServiceOptions.Load 的注释）。
        if (OptionsStore.LoadWarning.Length > 0)
            WriteLog(OptionsStore.LoadWarning);

        // 开启"软件生成 SAS"策略 ——
        // 没有它，SendSAS(FALSE) 返回成功但**没有任何效果**
        // （Windows 默认只允许物理键盘产生安全注意序列）。
        // 这条策略是"从平板远程唤醒 Windows 登录界面"的前提。
        WriteLog(Win32.EnableSoftwareSas()
            ? "已开启 SoftwareSASGeneration=3（允许软件生成 SAS）"
            : "开启 SoftwareSASGeneration 失败（SendSAS 可能不生效）");

        // 收紧配置目录的 ACL ——
        //
        // ⚠️ 这个目录就是**界面 ↔ 代理的 IPC 通道**，而代理是 SYSTEM 身份。
        //    %ProgramData% 默认给 BUILTIN\Users 写权限（继承来的），
        //    任何本地用户都能往里丢请求，让 SYSTEM 身份的代理去读任意本地文件。
        //    收紧成"写权限只给当前登录的用户"之后，这条路就断了。
        //
        // 放在这里（服务 = SYSTEM）是因为改 ACL 需要权限。
        // 失败也不影响功能 —— 那时保持原样并记日志。
        RefreshConfigDirectoryAcl();

        // 配置密钥交接（界面设锁/改密码时把密钥交给服务）——
        // 没有它，服务读不懂加密后的配置（它拿不到用户的密码）。
        RefreshServiceConfigKey();

        // 清理上一次残留的代理进程。
        // 服务被强杀（Stop-Service -Force）时它来不及回收子进程，
        // 残留的代理会和新拉起的抢平板连接，导致画面异常。
        KillOrphanAgents();

        if (!_options.Enabled)
        {
            WriteLog("配置中 Enabled=false，服务保持运行但不启动投屏。");
        }

        // 诊断：首轮启动前先跑一次启动矩阵，定位 Agent 启动失败的原因
        if (Environment.GetEnvironmentVariable("SCREENLINK_DIAG") == "1")
        {
            try
            {
                LaunchDiagnostics.Run(4, ResolveAgentPath(_options), WriteLog);
            }
            catch (Exception ex)
            {
                WriteLog($"启动诊断失败: {ex.Message}");
            }
        }

        // ===== session0 模式：服务自己抓 Session 0 的桌面 =====
        //
        // 服务本来就跑在 Session 0，把采集线程绑到 Session 0 的
        // WinSta0\Default 就能抓到"以服务运行的程序"的画面 ——
        // 不需要跨会话、不需要用户登录。
        // （Session 0 无 DWM，所以只能用 GDI 采集。）
        // ===== 模式总控：session0 ↔ 代理模式，可随配置热切换 =====
        //
        // 为什么要"总控"而不是"一次性选模式"：
        //   session0 模式原先是直接 return 掉的 → 主循环（重读配置 / 起 Agent /
        //   取密钥）**永远不跑** → 用户在界面里改采集源也不生效，Agent 也起不来，
        //   只能重启服务。
        //   （还有一个死锁：配置读不出来 → 退回默认值 session0 → 进这条路 →
        //     永远拿不到密钥。）
        while (!stoppingToken.IsCancellationRequested)
        {
            RefreshServiceConfigKey();

            bool wantSession0 = _options.Enabled &&
                _options.Source.Equals("session0", StringComparison.OrdinalIgnoreCase);

            if (wantSession0)
            {
                // session0 采集路径：内部盯着配置，变了就 return
                await RunSession0ModeAsync(stoppingToken);
                continue;   // 重新判断模式
            }

            // 代理模式：内部盯着配置，变了就 return
            await RunAgentModeAsync(stoppingToken);
        }
    }

    /// <summary>
    /// 代理模式（跨会话采集）的主循环。
    ///
    /// 返回条件：配置改成了 session0（或停用投屏）→ 交回模式总控去切换。
    /// </summary>
    private async Task RunAgentModeAsync(CancellationToken stoppingToken)
    {
        // 每秒检查一次 Agent 状态与用户会话
        // （TigerVNC 的服务也是 1 秒一轮：控制台会话变了要立刻把服务器搬过去）
        int tick = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_options.Enabled && _options.AutoLaunchAgent)
                {
                    _agents.EnsureAgent();
                }
                else if (!_options.Enabled)
                {
                    // ⚠️ 配置热重载把 Enabled 改成 false 后，必须真正停掉正在跑的 Agent，
                    //    否则用户关闭投屏后画面依然继续推送。
                    _agents.StopAgent();
                }
            }
            catch (Exception ex)
            {
                WriteLog($"检查 Agent 失败: {ex.Message}");
            }

            // Ctrl+Alt+Del：只有 Session 0 的 SYSTEM 进程能用
            // sas.dll!SendSAS(FALSE) 发到物理控制台会话
            if (SessionCatalog.ConsumeCtrlAltDel())
            {
                bool ok = Win32.SendSecureAttentionSequence(asUser: false, out string detail);
                WriteLog($"Ctrl+Alt+Del（控制台会话）: {detail}");
            }

            // ⚠️ 每轮循环只自增一次 tick（以前在 224 行和 262 行各写了 ++tick，一轮加了两次）
            bool everyFiveSeconds = (++tick % 5 == 0);

            // 配置目录的 ACL 要**跟着登录状态走**：
            // 有人登录 → 给那个人写权限（界面进程要用）；
            // 人走了 → 收回来。
            // 每 5 秒看一眼就够（ACL 改动有开销，不能每秒做）。
            if (everyFiveSeconds) RefreshConfigDirectoryAcl();
            // 密钥交接每轮都看：用户刚设完锁时，服务要**尽快**拿到密钥，
            // 否则这几秒里配置读不出来（代理会拿默认值当真实配置用）。
            RefreshServiceConfigKey();

            // 把 svc 目录的权限摆对（只有 SYSTEM 能改 DACL ——
            // 界面要把密钥直接写进去，就得给拥有者写权限）
            if (everyFiveSeconds) EnsureConfigKeyDirectory();

            // 远程登录：登录成功后清掉注册表里的自动登录配置（明文密码不能长期留着）
            //
            // ⚠️ 顺序很重要：**必须登录成功才清标记**。
            //   以前是无条件先 ClearAutoLogonCleanup() 再判断成功与否 ——
            //   于是「密码输错」这条路径上标记被消费掉了，
            //   明文密码就**永远留在 HKLM\...\Winlogon\DefaultPassword** 里
            //   （任何能读注册表的本地进程都拿得到）。
            //
            // 现在：成功 → 清配置 + 清标记；
            //       失败 → 保留标记继续等，但超过 10 分钟就无条件清掉
            //               （不能让明文密码无限期留着）。
            if (SessionCatalog.HasAutoLogonCleanupRequest())
            {
                int console = (int)Win32.WTSGetActiveConsoleSessionId();
                string consoleUser = Win32.GetSessionUserName(console);
                if (!string.IsNullOrEmpty(consoleUser))
                {
                    Win32.ClearAutoLogon();
                    SessionCatalog.ClearAutoLogonCleanup();
                    WriteLog($"远程登录成功（控制台会话已有用户 {consoleUser}），已清除自动登录配置里的密码");
                }
                else if (SessionCatalog.AutoLogonCleanupAge() > TimeSpan.FromMinutes(10))
                {
                    // 超时兜底：登录没成功（密码错 / 用户取消了），
                    // 但明文密码不能一直留在注册表里。
                    Win32.ClearAutoLogon();
                    SessionCatalog.ClearAutoLogonCleanup();
                    WriteLog("远程登录超时（10 分钟未登录成功），已清除自动登录配置里的密码");
                }
            }

            // 发布会话目录：代理会把它转给平板端，平板端据此选择投哪个会话
            // （每 5 秒一次就够了，不用每秒写文件）
            if (everyFiveSeconds)
            {
                // 配置热重载：用户在主界面改了「启用/停用」「锁不锁会话」等服务端的项，
                // 以前要重启服务才生效（实际是永远不生效）。
                ReloadOptions();

                // 配置改成了 session0（或停用投屏）→ 退出代理模式，
                // 回模式总控去切（否则这一路会一直跑，配置改了也不生效）。
                if (!_options.Enabled ||
                    _options.Source.Equals("session0", StringComparison.OrdinalIgnoreCase))
                {
                    WriteLog("配置已切到 session0（或停用投屏），退出代理模式");
                    return;
                }

                try
                {
                    var sessions = SessionAgentManager.EnumerateSessions();

                    // 锁定时只发布当前这一个会话 ——
                    // 平板上就不会出现"切换会话"的入口，也就没有误切到 RDP 的机会。
                    if (_options.LockSession)
                    {
                        int current = _agents.CurrentSessionId;
                        sessions = sessions.Count > 0 && current > 0
                            ? sessions.Where(s => s.Id == current).ToList()
                            : sessions.Take(1).ToList();
                    }

                    SessionCatalog.WriteSessions(_agents.CurrentSessionId, sessions);
                }
                catch (Exception ex)
                {
                    WriteLog($"发布会话列表失败: {ex.Message}");
                }
            }

            try { await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // ⚠️ 停止时**先把自己的「失败恢复」动作清掉**。
        //
        // 为什么：服务进程里有些常驻线程不会自己退出（会话管理器、UI 宿主……），
        // `sc stop` 之后 SCM 会等一会儿、然后**强杀**我们 ——
        // 强杀在 SCM 看来是"服务失败"，于是恢复动作（restart/5000…）
        // 20 秒后又把它拉起来。用户看到的就是"点了停止服务，它又自己回来了"。
        //
        // ⚠️ 只能由**服务自己**清：界面进程没有改这个配置的权限
        //    （普通用户连 SERVICE_CHANGE_CONFIG 都未必有）。
        ClearFailureRecovery();

        _agents.Dispose();
        await base.StopAsync(cancellationToken);
    }

    /// <summary>清掉服务的「失败恢复」动作（停止时用，避免被自动拉回来）。</summary>
    private void ClearFailureRecovery()
    {
        try
        {
            RunSc("failure ScreenLink reset= 86400 actions= \"\"");
        }
        catch (Exception ex)
        {
            WriteLog($"清除失败恢复动作失败（服务仍会停止）: {ex.Message}");
        }
    }

    // ---------- 文件日志 ----------

    /// <summary>
    /// 收紧配置目录的 ACL（写权限只给当前登录的用户）。
    ///
    /// ⚠️ **必须跟着登录状态动态重算**：
    ///   * 服务启动时可能**还没人登录** → 那时按空列表收紧，
    ///     界面进程（跑在登录用户下）就写不进去了 → 整个应用像坏了；
    ///   * 人换了 / 走了 → 权限也要跟着换。
    ///
    /// 所以这里每次都重新枚举会话里的用户，集合没变就不动 ACL
    /// （改 ACL 有文件系统的开销，不能每秒做）。
    /// </summary>
    private void RefreshConfigDirectoryAcl()
    {
        try
        {
            var users = new List<string>();
            foreach (var s in SessionAgentManager.EnumerateSessions())
            {
                if (!string.IsNullOrWhiteSpace(s.UserName) &&
                    !s.UserName.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                    users.Add(s.UserName);
            }
            users.Sort(StringComparer.OrdinalIgnoreCase);

            string ownerSid = ResolveOwnerSid(users);
            string key = string.Join("|", users) + "#" + ownerSid;
            if (key == _lastAclUsers) return;      // 没变化 → 不动
            _lastAclUsers = key;

            ConfigDirectoryAcl.RestrictToUsers(users, ownerSid, WriteLog);
        }
        catch (Exception ex)
        {
            WriteLog($"更新配置目录权限失败（不影响功能）：{ex.Message}");
        }
    }

    /// <summary>
    /// 取回界面交接过来的**配置密钥**（锁启用时配置是加密的）。
    ///
    /// ⚠️ 界面设锁/改密码时会把密钥用机器密钥包一份，放到用户自己的 AppData；
    ///    服务（SYSTEM）捡起来存进只有它能读的目录，然后就能照常读写加密配置。
    /// </summary>
    /// <summary>
    /// 把「配置密钥目录」的权限摆对。
    ///
    /// <para>⚠⚠ <b>只能由服务（SYSTEM）做</b>：目录的所有者是 SYSTEM，
    /// 拥有者（界面）自己改不了 DACL（需要 WRITE_DAC）。
    /// 界面要能把密钥**直接写进去**，就得给拥有者写权限。</para>
    /// </summary>
    private void EnsureConfigKeyDirectory()
    {
        try
        {
            ScreenLink.Windows.Core.Configuration.ServiceKeyStore.EnsureKeyDirectory();
        }
        catch (Exception ex)
        {
            WriteLog($"准备配置密钥目录失败: {ex.Message}");
        }
    }

    private void RefreshServiceConfigKey()
    {
        try
        {
            // 密钥的「唯一真相」就是 svc\key.dat（界面直接写）——
            // 每轮读一下，变了就换。无需交接文件、也不会出现“新旧两把钥匙”。
            if (!ScreenLink.Windows.Core.Configuration.ServiceKeyStore.TryLoadKeyIfChanged(
                    ScreenLink.Windows.Core.Configuration.OptionsStore.SessionKey, out byte[]? key))
                return;
            if (key is null) return;

            ScreenLink.Windows.Core.Configuration.OptionsStore.SetSessionKey(key);
            WriteLog("已同步配置密钥（配置为加密存储）。");
        }
        catch (Exception ex)
        {
            WriteLog($"读取配置密钥失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 配置的**拥有者 SID**：第一个登录的用户，之后固定下来。
    ///
    /// ⚠️ 存在 **HKLM**：普通用户要能读到（界面要判断自己是不是拥有者），
    ///    但只有服务（SYSTEM）能写 —— 否则任何人都能把自己改成拥有者。
    ///
    /// 拥有者决定谁能**改**配置：其他人双击界面也只能看，改不动
    /// （配置目录的写权限只给拥有者）。
    /// </summary>
    private string ResolveOwnerSid(List<string> loggedInUsers)
    {
        try
        {
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                       @"Software\ScreenLink", writable: false))
            {
                string? existing = key?.GetValue("OwnerSid") as string;
                if (!string.IsNullOrWhiteSpace(existing)) return existing;
            }

            if (loggedInUsers.Count == 0) return "";

            // 第一个登录的用户当拥有者（列表已排序 → 取字典序最小 → 稳定）
            string ownerName = loggedInUsers[0];
            var sid = (System.Security.Principal.SecurityIdentifier)
                new System.Security.Principal.NTAccount(ownerName)
                    .Translate(typeof(System.Security.Principal.SecurityIdentifier));

            using (var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(@"Software\ScreenLink"))
            {
                if (key is not null) key.SetValue("OwnerSid", sid.Value);
            }
            WriteLog($"配置拥有者已确定：{ownerName}（{sid.Value}）");
            return sid.Value;
        }
        catch (Exception ex)
        {
            WriteLog($"确定配置拥有者失败（暂时不给任何普通用户写权限）: {ex.Message}");
            return "";
        }
    }

    /// <summary>上一次应用 ACL 时的登录用户集合（用来判断要不要重算）。</summary>
    private string _lastAclUsers = "";

    /// <summary>
    /// session0 模式：服务自己采集 Session 0 的桌面并推流。
    ///
    /// 流程：
    ///   1. 绑定到 Session 0 的 WinSta0\Default（OpenWindowStation →
    ///      SetProcessWindowStation → OpenDesktop → SetThreadDesktop）；
    ///   2. 建立 ADB 隧道；
    ///   3. 采集 → H.264 编码 → 推给平板；
    ///   4. 触摸/键盘直接注入到 Session 0 的窗口（PostMessage/SendInput）。
    /// </summary>
    private async Task RunSession0ModeAsync(CancellationToken stoppingToken)
    {
        WriteLog("=== session0 模式：在 Session 0 内直接采集并推流 ===");

        // 1) 绑定桌面
        if (!Win32.AttachToWindowStationAndDesktop("WinSta0", "Default", out string detail))
        {
            WriteLog($"绑定 Session 0 桌面失败: {detail}");
            WriteLog("无法在 Session 0 采集，改用会话代理模式");
            return;
        }
        WriteLog(detail);

        // 演示窗口：示范"服务如何在 Session 0 的 WinSta0\Default 上开窗口"，
        // 也是 Session 0 采集链路的自检目标。
        if (_options.ShowDemoWindow)
        {
            _demoWindow = new DemoWindow
            {
                OnError = WriteLog,
                // 窗口创建后直接把 HWND 交给采集端 ——
                // 不用靠 EnumWindows 去找（Session 0 的桌面枚举在别的线程上不可靠）。
                OnCreated = hwnd =>
                {
                    WriteLog($"演示窗口 HWND={hwnd}");
                    _demoHwnd = hwnd;
                },
            };
            _demoWindow.Start();
            WriteLog("已在 Session 0 的 WinSta0\\Default 上创建演示窗口");
        }

        // 诊断：Session 0 的桌面尺寸与窗口列表
        try
        {
            var (vx, vy, vw, vh) = ScreenCapture.GetVirtualScreen();
            WriteLog($"Session 0 虚拟桌面: {vw}×{vh} @ ({vx},{vy})");

            var wins = ScreenCapture.ListWindows();
            WriteLog($"Session 0 可见窗口 {wins.Count} 个: " +
                     string.Join(" | ", wins.Take(8).Select(w => $"{w.Title}[{w.ProcessName} {w.Width}×{w.Height}]")));
        }
        catch (Exception ex)
        {
            WriteLog($"Session 0 诊断失败: {ex.Message}");
        }

        // 2) 采集目标
        CaptureTarget? picked = null;
        if (!string.IsNullOrWhiteSpace(_options.Session0WindowTitle))
        {
            var win = ScreenCapture.ListWindows().FirstOrDefault(w =>
                w.Title.Contains(_options.Session0WindowTitle, StringComparison.OrdinalIgnoreCase));
            if (win is null)
            {
                WriteLog($"Session 0 里没找到标题包含「{_options.Session0WindowTitle}」的窗口，" +
                         "暂时抓整个 Session 0 桌面");
            }
            else
            {
                WriteLog($"采集 Session 0 窗口: {win.Title} ({win.Width}×{win.Height})");
                picked = new CaptureTarget
                {
                    Kind = SourceKind.Window,
                    WindowHandle = win.Handle,
                    X = win.Left,
                    Y = win.Top,
                    Width = win.Width,
                    Height = win.Height,
                    Title = win.Title,
                };
            }
        }

        CaptureTarget target = picked ?? CaptureTarget.VirtualScreen();

        // 3) 推流（WiFi 模式不依赖 adb）
        string? adbPath = AdbTunnel.FindAdb();
        bool wifiOnly = (_options.LinkMode ?? "auto").Trim().ToLowerInvariant()
            is "wifi" or "lan" or "network";
        if (adbPath is null && !wifiOnly)
        {
            WriteLog("找不到 adb.exe，无法建立 USB 隧道");
            return;
        }

        using var adb = new AdbTunnel(adbPath ?? "adb.exe");
        // 服务也没有控制台 —— AdbTunnel 的诊断要转发到服务日志
        adb.Log += WriteLog;
        var runner = new LinkSessionRunner(adb)
        {
            Fps = _options.Fps,
            Bitrate = _options.Bitrate,
            Sharpen = _options.Sharpen,
            MaxWidth = _options.MaxWidth,
            MaxHeight = _options.MaxHeight,
            TouchReturn = _options.TouchReturn,
            Target = target,
            LinkMode = _options.LinkMode,
            WifiHost = _options.WifiHost,
            // ⚠️ 协议端口**一个值管三个方向**（平板 listen / 电脑 listen / 电脑拨号）。
            WifiPort = _options.Port,
            IncomingPort = _options.Port,
            DevicePort = _options.Port,
            DiscoveryPort = _options.DiscoveryPort,
            DiscoveryTimeoutMs = _options.DiscoveryTimeoutMs,
            BroadcastMode = _options.BroadcastMode,
            BroadcastMaxPeers = _options.BroadcastMaxPeers,
            PairingCode = _options.PairingCode,
            DeviceIdHex = _options.DeviceId,
            AndroidPackage = _options.AndroidPackage,
            AndroidActivity = _options.AndroidActivity,

            // ⚠️ 要认指定的 USB 设备：机器上同时插着平板和**安卓模拟器**时，
            //    默认会挑 adb 列表里的第一个（可能是模拟器）→ 连上后发现没装我们的 App
            //    → 每秒"连上→断开"空转（实测日志里满屏 PeerClosed）。
            Serial = _options.AndroidSerial,
        };

        runner.Log += WriteLog;
        runner.StateChanged += s => WriteLog($"链路状态: {s}");
        runner.StatsReceived += (fps, ms) => WriteLog($"平板端: {fps} fps, 延迟 {ms:F1} ms");

        WriteLog("开始推流（Session 0 画面）…");
        runner.Start();

        // 演示窗口可能刚创建好，把它的 HWND 交给采集端
        if (_demoHwnd != IntPtr.Zero)
        {
            runner.Target = new CaptureTarget
            {
                Kind = SourceKind.Window,
                WindowHandle = _demoHwnd,
                Width = 640,
                Height = 400,
                Title = "ScreenLink - Session 0 演示窗口",
            };
            WriteLog($"开始采集演示窗口 hwnd={_demoHwnd}");
        }

        try
        {
            var lastTargetTitle = "";
            int s0tick = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(1000, stoppingToken);

                // ⚠️⚠️ session0 模式**也必须**取密钥 + 重读配置 ——
                //    否则这里就是个死胡同：
                //    配置读不出来 → 退回默认值（Source=session0）→ 进了这条路 →
                //    这条路又永远不读配置 → 永远拿不到密钥 → 永远读不出配置。
                //    （2026-12-25 实测踩过：用户设了锁 → 服务进 session0 模式 →
                //      交接密钥永远没人捡 → 代理读不懂配置 → 平板上画面都不对。）
                if ((++s0tick % 5) == 0)
                {
                    EnsureConfigKeyDirectory();
                    RefreshServiceConfigKey();
                    ReloadOptions();

                    // 配置已经不是 session0 了（或停用投屏）→
                    // 退出这条路径，让主流程去切模式。
                    if (!_options.Enabled ||
                        !_options.Source.Equals("session0", StringComparison.OrdinalIgnoreCase))
                    {
                        WriteLog("配置已切出 session0 模式，退出 session0 采集路径");
                        return;
                    }
                }

                // 目标窗口可能稍后才出现（服务刚启动、别的服务刚起），
                // 所以周期性重新解析，而不是只在启动时定一次。
                if (!string.IsNullOrWhiteSpace(_options.Session0WindowTitle))
                {
                    var win = ScreenCapture.ListWindows().FirstOrDefault(w =>
                        w.Title.Contains(_options.Session0WindowTitle, StringComparison.OrdinalIgnoreCase));
                    if (win is not null && win.Title != lastTargetTitle)
                    {
                        lastTargetTitle = win.Title;
                        WriteLog($"采集 Session 0 窗口: {win.Title} ({win.Width}×{win.Height})");
                        runner.Target = new CaptureTarget
                        {
                            Kind = SourceKind.Window,
                            WindowHandle = win.Handle,
                            X = win.Left,
                            Y = win.Top,
                            Width = win.Width,
                            Height = win.Height,
                            Title = win.Title,
                        };
                    }
                }

                WriteLog($"统计: {runner.MeasuredFps:F1} fps @ {runner.VideoSize.Width}x{runner.VideoSize.Height}" +
                         $" | 采集 {runner.LastCaptureMs:F1} ms, 编码 {runner.LastEncodeMs:F1} ms" +
                         $" | 链路往返(RTT) {runner.LinkRttMs:F1} ms");
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            try { await runner.StopAsync(); } catch { }
        }
    }

    /// <summary>
    /// 杀掉残留的代理进程（服务上次被强杀时留下的）。
    /// </summary>
    private void KillOrphanAgents()
    {
        try
        {
            var orphans = Process.GetProcessesByName("ScreenLink.Agent");
            int killed = 0;
            foreach (var p in orphans)
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                    killed++;
                }
                catch { /* 可能已经退出 */ }
                finally { p.Dispose(); }
            }
            if (killed > 0) WriteLog($"已清理 {killed} 个残留的代理进程");
        }
        catch (Exception ex)
        {
            WriteLog($"清理残留代理失败: {ex.Message}");
        }
    }

    private void SetupFileLog()
    {
        try
        {
            string dir = string.IsNullOrWhiteSpace(_options.LogDirectory)
                ? LogPaths.Directory
                : _options.LogDirectory;

            if (_fileLog is null)
            {
                // 服务 / 代理的日志都在同一个目录，淘汰时两个前缀一起算。
                _fileLog = new LogFileWriter(dir, "screenlink", new[] { "agent", "screenlink" });
            }
            else if (!string.Equals(_fileLog.CurrentPath is null ? null : Path.GetDirectoryName(_fileLog.CurrentPath), dir,
                                     StringComparison.OrdinalIgnoreCase))
            {
                // 用户改了「日志目录」→ 换地方重开（幂等，不会丢句柄）。
                _fileLog.Open(force: true, diagnostics: msg => _logger.LogWarning("{Message}", msg));
            }

            // ⚠️ 幂等：ExecuteAsync 和 RunAsync 都会调这里，以前第二次会把第一次的
            //    FileStream 直接覆盖掉（没 Dispose）→ 每启动一次丢一个句柄。
            _fileLog.Open(diagnostics: msg => _logger.LogWarning("{Message}", msg));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "无法创建文件日志");
        }
    }

    private void WriteLog(string message)
    {
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
        _logger.LogInformation("{Message}", message);
        // 多线程（服务主循环 + 演示窗口线程）会并发写；LogFileWriter 内部有锁。
        _fileLog?.Write(line);
    }

    private void CloseFileLog()
    {
        _fileLog?.Close();
        _fileLog = null;
    }
}
