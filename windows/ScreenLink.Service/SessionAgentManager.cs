using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Configuration;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Service;

/// <summary>
/// 会话代理管理器。
///
/// 为什么需要代理：
/// Windows 服务运行在 Session 0（服务会话），与用户的交互式桌面隔离。
/// 实测（Session 0 / SYSTEM）：
///   - GetDC(NULL) 抓屏幕失败；
///   - EnumWindows 枚举到 0 个窗口；
///   - 虚拟屏幕被降级成 1024x768。
/// 而在交互式会话（Session 1+）中一切正常。
///
/// 因此架构为：
///   服务（Session 0，常驻、无人值守）
///     └─ 监控用户登录状态 → 在活动会话中拉起 Agent 进程
///          └─ Agent（交互式会话）：采集 + 编码 + 经 ADB 隧道推流
///
/// Agent 用 WTSQueryUserToken + CreateProcessAsUser 在目标会话中启动，
/// 这样它天然继承用户身份，能访问该会话的桌面。
/// </summary>
public sealed class SessionAgentManager : IDisposable
{
    private readonly string _agentPath;
    private readonly string _configPath;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private bool _disposed;

    /// <summary>
    /// 是否把代理放进**物理控制台会话**（TigerVNC 服务模式）。
    ///
    /// false = 放进当前活动的交互式会话（远程时通常就是 RDP 会话）。
    /// true  = 放进 WTSGetActiveConsoleSessionId() 返回的控制台会话 ——
    ///         投的是物理显示器上的画面，**不是远程桌面的内容**。
    ///
    /// 注意：控制台没人登录、又没接显示器时，采集会一直是黑的；
    /// 这种情况下会自动退回交互式会话（见 CheckConsoleFallback），
    /// 除非锁定了会话（_lockSession）。
    /// </summary>
    private bool _preferConsole;

    /// <summary>
    /// 锁定会话：绝不许切到别的会话（尤其是 RDP 远程桌面）。
    /// </summary>
    private readonly bool _lockSession;

    /// <summary>控制台会话"一直没画面"的起始时刻。</summary>
    private DateTime? _blankSince;

    /// <summary>已经自动退回过几次（避免来回切）。</summary>
    private int _consoleFallbacks;

    /// <summary>锁定模式下的提示只打一次。</summary>
    private bool _lockWarned;

    public SessionAgentManager(string agentPath, string configPath, Action<string> log,
        bool preferConsole = false, bool lockSession = false)
    {
        _agentPath = agentPath;
        _configPath = configPath;
        _log = log;
        _preferConsole = preferConsole;
        _lockSession = lockSession;
    }

    /// <summary>当前是否打算投物理控制台会话。</summary>
    public bool PreferConsole => _preferConsole;

    /// <summary>是否锁定了会话（锁定后不会切到 RDP 远程桌面）。</summary>
    public bool LockSession => _lockSession;

    /// <summary>
    /// Agent 进程 ID（用 CreateProcessAsUser 启动，不能用 Process 对象跟踪 —— 
    /// 那个进程不属于当前对象，访问 HasExited 会抛异常）。
    /// </summary>
    private int _agentPid;

    /// <summary>当前 Agent 所在的会话 id（0 = 还没有 Agent）。</summary>
    public int CurrentSessionId
    {
        get { lock (_lock) return _currentSessionId; }
    }


    /// <summary>
    /// 检查是否需要拉起 Agent：
    ///   - 用户已登录（存在活动会话）；
    ///   - Agent 未运行；
    /// 满足则启动。
    ///
    /// Agent 意外退出（崩溃）时会自动重启，但有退避与次数上限，避免无限重启循环。
    /// </summary>
    public void EnsureAgent()
    {
        lock (_lock)
        {
            if (_disposed) return;

            // 托盘图标（设置窗口）要挂在**有任务栏的会话**里 ——
            // 和代理分开管：代理守物理控制台会话，设置窗口守用户所在的会话。
            EnsureControlPanel();

            // 调试钩子：%ProgramData%\ScreenLink\stale-session.flag 里写一个会话号，
            // 强制把"当前会话"指向它 —— 用来模拟"物理控制台会话被销毁重建、
            // 服务还指着旧会话号"的情况（2026-12-02 的 0fps 就是这个）。
            // 文件删掉即恢复正常。
            ApplyStaleSessionDebug();

            // 平板端请求切换会话：杀掉当前代理，稍后在目标会话里重新拉起
            int requested = SessionCatalog.ReadRequestedSession();
            if (requested > 0 && requested != _currentSessionId)
            {
                if (_lockSession)
                {
                    // 锁定中：绝不许切到别的会话（尤其不能切到 RDP 远程桌面）
                    _log($"已锁定到会话 {_currentSessionId}，忽略平板端切换到会话 {requested} 的请求");
                    SessionCatalog.ClearRequestedSession();
                }
                else if (CanLaunchIn(requested))
                {
                    _log($"平板端请求切换到会话 {requested}");
                    StopAgent();
                    _currentSessionId = requested;
                    _restartCount = 0;
                    SessionCatalog.ClearRequestedSession();
                }
                else
                {
                    // 目标会话没人登录 —— 退回自动选择，别卡在投不出画面
                    _log($"会话 {requested} 不可用（没有登录用户），继续投当前会话");
                    SessionCatalog.ClearRequestedSession();
                }
            }

            // Agent 已在运行就不用管
            if (_agentPid != 0 && IsProcessAlive(_agentPid))
            {
                CheckConsoleFallback();
                CheckConsoleSessionChanged();
                return;
            }

            // 已经启动过但已退出：崩溃则退避后重启
            if (_agentPid != 0)
            {
                CheckAgentExit();

                // 原会话的用户登出了 → 退回自动选择
                if (_currentSessionId > 0 && !CanLaunchIn(_currentSessionId))
                {
                    _log($"会话 {_currentSessionId} 已不可用，改为自动选择会话");
                    _currentSessionId = 0;
                    _restartCount = 0;
                }

                // ⚠️ **代理是被会话销毁弄死的**（物理控制台会话重建，会话号会变）——
                // 这时最该做的不是"在旧会话里重启"，而是**重新确认控制台会话**。
                //
                // 实测（2026-12-02 18:29）：控制台会话 3 被销毁、变成 2，
                // Windows 连带杀掉了会话 3 里的代理。
                // 而 `CheckConsoleSessionChanged()` 原来**只在代理活着时**才调用，
                // 于是 `_currentSessionId` 一直指着已经不存在的 3，
                // 服务每秒 CreateProcessAsUser 一次、每次 ACCESS_DENIED(5)，
                // 投屏再也起不来（平板端一直 0 fps）。
                //
                // 所以这里也要检查一次：会话号变了就搬家。
                if (_preferConsole)
                {
                    uint consoleNow = GetPhysicalConsoleSessionId();
                    if (consoleNow != 0 && consoleNow != 0xFFFFFFFF &&
                        (int)consoleNow != _currentSessionId)
                    {
                        // 立刻搬家，不等 5 秒去抖 ——
                        // 代理已经死了，没什么可抖的（抖的是"要不要换个会话投"）。
                        _pendingConsoleSession = 0;
                        _pendingConsoleSince = null;
                        _log($"物理控制台会话从 {_currentSessionId} 变成了 {consoleNow}"
                            + "（旧会话已消失），把代理搬过去");
                        _currentSessionId = 0;    // 让下一次 EnsureAgent 在新会话里重新拉起
                        _restartCount = 0;
                        _nextStartAt = DateTime.UtcNow;
                        _agentPid = 0;
                        return;
                    }
                }

                // 代理主动退出（退出码 0，比如平板端请求切换会话）不算崩溃，不消耗重启预算
                if (_lastExitCode == 0)
                {
                    _nextStartAt = DateTime.UtcNow;
                    _agentPid = 0;
                    return;
                }

                if (_restartCount >= MaxRestarts)
                {
                    // ⚠️ 不能在这里彻底放弃 —— 一放弃，投屏就**永远**起不来了，
                    // 平板端只能一直显示 fps=0，用户只能手动重启服务。
                    //
                    // 改成"冷却一段时间后继续尝试"：
                    //   * 短时间内连续崩溃 → 退避拉长（30 秒），避免疯狂重启；
                    //   * 冷却结束后重启预算清零，再给满机会。
                    _log($"Agent 连续退出 {_restartCount} 次，冷却 30 秒后继续尝试"
                        + "（设备/会话恢复后会自动重连）");
                    _nextStartAt = DateTime.UtcNow.AddSeconds(30);
                    _restartCount = 0;
                    _agentPid = 0;
                    return;
                }

                _restartCount++;
                int delay = Math.Min(5 * _restartCount, 30);
                _log($"Agent 已退出，{delay} 秒后重启（第 {_restartCount}/{MaxRestarts} 次）");
                _nextStartAt = DateTime.UtcNow.AddSeconds(delay);
                _agentPid = 0;
                return;
            }

            // 退避等待中
            if (_nextStartAt.HasValue)
            {
                if (DateTime.UtcNow < _nextStartAt.Value) return;
                _nextStartAt = null;
            }

            // 决定用哪个会话：平板端指定的优先，否则按配置选
            uint sessionId;
            bool isConsole;

            if (_currentSessionId > 0)
            {
                sessionId = (uint)_currentSessionId;

                // ⚠️ 会话可能已经被销毁了（物理控制台会话重建 → 会话号变）。
                // 这时不能对着死会话硬拉 —— CreateProcessAsUser 会 ACCESS_DENIED(5)，
                // 而且**永远不会成功**。直接退回自动选择。
                if (!SessionExists((int)sessionId))
                {
                    _log($"会话 {_currentSessionId} 已经不存在了，改为自动选择会话");
                    _currentSessionId = 0;
                    _restartCount = 0;
                    _nextStartAt = DateTime.UtcNow;
                    return;
                }

                isConsole = sessionId == GetPhysicalConsoleSessionId();
            }
            else if (_preferConsole)
            {
                // TigerVNC 模式：物理控制台会话。
                // 远程（RDP）连入时，控制台会话通常处于"已断开/已锁定"状态，
                // 但它仍然是真实存在、并且绑定着物理显示器的那个会话。
                if (!TryGetConsoleSession(out sessionId, out isConsole, _log))
                {
                    LogOnce("没有物理控制台会话，暂时无法投屏");
                    _restartCount = 0;
                    return;
                }
            }
            else if (!TryGetActiveSession(out sessionId, out isConsole, _log))
            {
                // 没人登录（例如 RDP 会话已注销、控制台也没人）——
                // 这不是故障，只是暂时没画面可投。等有人登录后会自动开始。
                LogOnce("当前没有已登录的用户会话，等待登录后自动启动投屏");
                _restartCount = 0;   // 没画面可投不算崩溃，重置重启预算
                return;
            }

            if (!File.Exists(_agentPath))
            {
                _log($"找不到 Agent 程序: {_agentPath}");
                return;
            }

            if (!StartInSession(sessionId, isConsole))
            {
                // 启动失败：不能每秒重试同一个（可能已经不存在的）会话 ——
                // 那会刷屏而且永远起不来。退避 + 重新选会话。
                _log($"在会话 {sessionId} 启动 Agent 失败，5 秒后重试（会重新选择会话）");
                _currentSessionId = 0;
                _nextStartAt = DateTime.UtcNow.AddSeconds(5);
            }
        }
    }

    /// <summary>
    /// 控制台会话变了就搬家（TigerVNC 服务模式的做法）。
    ///
    /// TigerVNC 的服务每秒比对一次 `WTSGetActiveConsoleSessionId()`：
    /// 一旦控制台会话换了（用户注销/登录、切换控制台），
    /// 就把服务器进程停掉，在**新的控制台会话**里重新拉起来 ——
    /// 这样投的永远是"现在物理显示器上显示的东西"。
    ///
    /// 对我们同理：控制台会话换了，代理必须跟着搬，
    /// 否则会一直投一个已经不存在的旧会话。
    /// </summary>
    private void CheckConsoleSessionChanged()
    {
        if (!_preferConsole) return;

        // ⚠️ 用"按窗口站名识别"的物理控制台会话，而不是 WTSGetActiveConsoleSessionId()。
        //
        // 后者在 RDP 连入时会在多个会话之间来回跳（实测 1→2→1→3→1→2→1→3，
        // 2.5 小时跳了 7 次）。每次跳动都会 StopAgent() → TCP 链路断 →
        // 平板上 fps 变 0、整段画面卡住，还得等代理重启 + 重新建隧道才能恢复。
        uint console = GetPhysicalConsoleSessionId(_log);
        if (console == 0 || console == 0xFFFFFFFF) return;

        if ((int)console == _currentSessionId)
        {
            // 会话号稳定了 → 清掉待确认的候选。
            _pendingConsoleSession = 0;
            _pendingConsoleSince = null;
            return;
        }

        // 再加一层去抖：要求新会话号连续稳定一段时间才认账。
        // 真·会话切换（用户注销/登录）会持续稳定几秒以上，照样能跟上；
        // 而瞬时抖动会被这个窗口滤掉。
        const int consoleStableMs = 5000;

        if (_pendingConsoleSession != (int)console)
        {
            // 候选变了 → 重新开始计时。
            _pendingConsoleSession = (int)console;
            _pendingConsoleSince = DateTime.UtcNow;
            _log($"物理控制台会话从 {_currentSessionId} 变成了 {console}，"
                + $"{consoleStableMs / 1000} 秒内不再变化才搬家（防抖动）");
            return;
        }

        if (!_pendingConsoleSince.HasValue) return;
        if ((DateTime.UtcNow - _pendingConsoleSince.Value).TotalMilliseconds < consoleStableMs) return;

        _pendingConsoleSession = 0;
        _pendingConsoleSince = null;

        _log($"物理控制台会话从 {_currentSessionId} 变成了 {console}（已稳定），把代理搬过去");
        StopAgent();
        _currentSessionId = 0;    // 让下一次 EnsureAgent 在新会话里重新拉起
        _restartCount = 0;
    }

    /// <summary>待确认的新控制台会话号（0 = 无）。用于去抖。</summary>
    private int _pendingConsoleSession;

    /// <summary>待确认的新控制台会话号从什么时候开始保持不变。</summary>
    private DateTime? _pendingConsoleSince;

    /// <summary>
    /// 调试钩子：把"当前会话"强行指到一个（多半已经不存在的）会话号。
    ///
    /// 用来验证"物理控制台会话被销毁重建"之后的恢复路径：
    /// 服务应该发现旧会话没了 → 重新挑一个新的控制台会话 → 把代理搬过去，
    /// 而不是对着死会话反复 `CreateProcessAsUser` 失败（err=5）直到天荒地老。
    ///
    /// 用法：写一个 `stale-session.flag`，内容是会话号（例如 3）。
    /// 删掉文件即恢复正常。
    /// </summary>
    private void ApplyStaleSessionDebug()
    {
        string flag = Path.Combine(OptionsStore.ConfigDirectory, "stale-session.flag");
        if (!File.Exists(flag)) { _staleSessionDebugApplied = 0; return; }

        int id;
        try
        {
            string txt = File.ReadAllText(flag).Trim();
            if (!int.TryParse(txt, out id) || id <= 0) return;
        }
        catch { return; }

        // 只在"内容变了"的时候应用一次 —— 否则每次循环都会把它重新设回去，
        // 把正常的恢复流程搅乱。
        if (_staleSessionDebugApplied == id) return;
        _staleSessionDebugApplied = id;

        _currentSessionId = id;
        _log($"调试: 把当前会话强行指向 {id}（stale-session.flag）");
    }

    /// <summary>上次通过调试钩子强行设置的会话号（0 = 没设过）。</summary>
    private int _staleSessionDebugApplied;

    /// <summary>
    /// 控制台会话的兜底：一直采不到画面就退回交互式会话。
    ///
    /// 典型场景：远程连进来时，控制台会话被注销/锁定，又没接显示器 ——
    /// 那块屏是黑的，投过去平板就一直黑屏。
    /// 这时退回"当前活动的交互式会话"（至少能看到用户正在用的桌面）。
    ///
    /// 判断依据是代理写的心跳文件（agent-health.txt）：
    /// 连续 15 秒报告"没有画面"就切换。
    /// </summary>
    private void CheckConsoleFallback()
    {
        if (!_preferConsole) return;

        if (_lockSession)
        {
            // 锁定中：即使控制台是黑屏也不切走 —— 切了就会变成 RDP 远程桌面，
            // 那正是要避免的。黑屏比投错画面好（用户知道该去修控制台）。
            if (!_lockWarned)
            {
                _lockWarned = true;
                _log("已锁定到控制台会话：控制台没有画面时也不会切到 RDP 远程桌面");
            }
            return;
        }

        var health = SessionCatalog.ReadHealth();
        if (health is null) return;          // 代理还没写心跳，等下一次

        if (health.HasFrames)
        {
            if (_blankSince.HasValue)
            {
                _log("控制台会话已能采到画面");
                _blankSince = null;
            }
            return;
        }

        _blankSince ??= DateTime.UtcNow;

        if ((DateTime.UtcNow - _blankSince.Value).TotalSeconds < 15) return;

        // 一直黑 → 退回交互式会话
        _preferConsole = false;
        _blankSince = null;
        _consoleFallbacks++;

        _log($"控制台会话连续 15 秒采不到画面（{health.Note}），自动退回交互式会话");
        if (_consoleFallbacks >= 3)
            _log("已连续退回 3 次，不再自动切回控制台会话（请检查控制台是否有用户登录/接显示器）");

        StopAgent();
        _currentSessionId = 0;    // 让下一次 EnsureAgent 重新挑会话
    }

    /// <summary>
    /// 拿到目标会话的 SYSTEM 令牌 —— 走 **winlogon.exe 的令牌**（TigerVNC 的做法）。
    ///
    /// 原理：每个会话里都有一个 winlogon.exe（包括没人登录的控制台会话），
    /// 它跑在 Session 0 的 SYSTEM 身份下，但**进程本身就在目标会话里**。
    /// 它的令牌天然满足：
    ///   * SessionId 已经是目标会话 → 不用改（省掉 SeDebugPrivilege 的依赖）；
    ///   * 是 SYSTEM 身份 → 注入输入不受 UIPI / 安全桌面限制。
    ///
    /// 参考：TigerVNC `win/winvnc/VNCServerService.cxx`
    ///   GetLogonPid(sessionId) → OpenProcess(winlogon) → OpenProcessToken
    ///
    /// 相比我们原来"复制服务令牌再改 SessionId"的做法，这条路：
    ///   * 不需要 SeDebugPrivilege；
    ///   * 不需要 SetTokenInformation(TokenSessionId=12)（那个枚举值一错就 87）；
    ///   * 不需要 AdjustTokenPrivileges（那个 TOKEN_PRIVILEGES 布局在内核里
    ///     和文档不一致，用错布局会让**所有**权限都报 1300）。
    /// </summary>
    private static bool TryGetSessionLogonToken(int sessionId, out IntPtr token, out string detail)
    {
        token = IntPtr.Zero;
        detail = "";

        IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot == INVALID_HANDLE_VALUE)
        {
            detail = $"CreateToolhelp32Snapshot 失败 err={Marshal.GetLastWin32Error()}";
            return false;
        }

        uint logonPid = 0;
        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };

            if (Process32First(snapshot, ref entry))
            {
                do
                {
                    if (!entry.szExeFile.Equals("winlogon.exe", StringComparison.OrdinalIgnoreCase))
                        continue;

                    uint sid;
                    if (ProcessIdToSessionId(entry.th32ProcessID, out sid) && sid == (uint)sessionId)
                    {
                        logonPid = entry.th32ProcessID;
                        break;
                    }
                } while (Process32Next(snapshot, ref entry));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        if (logonPid == 0)
        {
            detail = $"会话 {sessionId} 里没找到 winlogon.exe";
            return false;
        }

        // 只需要查询权限打开进程 —— 不像 TigerVNC 那样要 PROCESS_ALL_ACCESS
        // （那个需要 SeDebugPrivilege，这里能省则省）。
        IntPtr proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, logonPid);
        if (proc == IntPtr.Zero)
        {
            detail = $"OpenProcess(winlogon {logonPid}) 失败 err={Marshal.GetLastWin32Error()}";
            return false;
        }

        try
        {
            const uint access = TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY |
                               TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID;

            if (!OpenProcessToken(proc, access, out token) || token == IntPtr.Zero)
            {
                detail = $"OpenProcessToken(winlogon) 失败 err={Marshal.GetLastWin32Error()}";
                token = IntPtr.Zero;
                return false;
            }

            detail = $"会话 {sessionId} 的 winlogon.exe (PID {logonPid}) 的 SYSTEM 令牌";
            return true;
        }
        finally
        {
            CloseHandle(proc);
        }
    }

    /// <summary>
    /// 造一个"属于目标会话的 SYSTEM 主令牌"。
    ///
    /// 做法（Microsoft 官方远程协助方案）：
    ///   1. 复制服务自己的令牌（服务是 LocalSystem 跑的）；
    ///   2. 用 SetTokenInformation 把它的 SessionId 改成目标会话；
    ///   3. 用它 CreateProcessAsUser 启动代理。
    ///
    /// 好处：代理在用户会话里以 SYSTEM 身份运行 ——
    ///   - 能打开输入桌面（安全桌面 Winlogon 只放行 LocalSystem）；
    ///   - 注入输入不受 UIPI 限制（可以操作任何权限级别的窗口）。
    /// </summary>
    private static bool TryCreateSessionSystemToken(int sessionId,
        out IntPtr systemToken, out IntPtr sessionToken)
    {
        systemToken = IntPtr.Zero;
        sessionToken = IntPtr.Zero;

        try
        {
            if (!OpenProcessToken(GetCurrentProcess(),
                    TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_QUERY |
                    TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID |
                    TOKEN_ADJUST_PRIVILEGES,
                    out systemToken))
            {
                _lastTokenError = $"OpenProcessToken 失败 err={Marshal.GetLastWin32Error()}";
                return false;
            }

            if (!DuplicateTokenEx(systemToken, MAXIMUM_ALLOWED, IntPtr.Zero,
                    SecurityImpersonation, TokenPrimary, out sessionToken))
            {
                _lastTokenError = $"DuplicateTokenEx 失败 err={Marshal.GetLastWin32Error()}";
                sessionToken = IntPtr.Zero;
                return false;
            }

            // TokenSessionId = 14
            // 注意：改令牌会话 ID 需要 **SeDebugPrivilege**，
            // 而 LocalSystem 令牌里这个权限默认是**禁用的** —— 必须先启用，
            // 否则 SetTokenInformation 返回 ERROR_INVALID_PARAMETER(87)。
            if (!EnableDebugPrivilege(systemToken))
            {
                if (string.IsNullOrEmpty(_lastTokenError))
                    _lastTokenError = "无法启用 SeDebugPrivilege";
                sessionToken = IntPtr.Zero;
                return false;
            }

            int sid = sessionId;
            if (!SetTokenInformation(sessionToken, TokenSessionId, ref sid, sizeof(int)))
            {
                _lastTokenError = $"SetTokenInformation(TokenSessionId={sessionId}) 失败 " +
                                 $"err={Marshal.GetLastWin32Error()}";
                sessionToken = IntPtr.Zero;
                return false;
            }

            _lastTokenError = "";
            return true;
        }
        catch (Exception ex)
        {
            _lastTokenError = ex.Message;
            sessionToken = IntPtr.Zero;
            return false;
        }
    }

    /// <summary>最近一次创建 SYSTEM 会话令牌失败的原因。</summary>
    private static string _lastTokenError = "";

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID_AND_ATTRIBUTES
    {
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public uint Control;
        public LUID_AND_ATTRIBUTES Privilege;
    }

    /// <summary>
    /// TOKEN_INFORMATION_CLASS.TokenSessionId = **12**。
    ///
    /// 千万别用 14 —— 那是 TokenSessionReference（要求传指针），
    /// 传整数会返回 ERROR_INVALID_PARAMETER(87)。
    /// </summary>
    private const int TokenSessionId = 12;

    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY2 = 0x0008;

    /// <summary>启用令牌的 SeDebugPrivilege（改会话 ID 必需）。</summary>
    private static bool EnableDebugPrivilege(IntPtr token)
    {
        // 注意：LookupPrivilegeValue 的第三个参数是**调用方分配的 LUID**（PLUID），
        // 不能声明成 out IntPtr（那会被当成从内核拷数据出来）。
        LUID luid;
        if (!LookupPrivilegeValue(null, "SeDebugPrivilege", out luid))
        {
            _lastTokenError = $"LookupPrivilegeValue 失败 err={Marshal.GetLastWin32Error()}";
            return false;
        }

        // TOKEN_PRIVILEGES 有两种布局，必须都试：
        //
        //   A) { DWORD count; DWORD control; LUID_AND_ATTRIBUTES priv[] }  数组在偏移 8
        //      —— 文档和绝大多数示例的写法
        //   B) { DWORD count; LUID_AND_ATTRIBUTES priv[] }                数组在偏移 4
        //      —— GetTokenInformation 实际返回的布局（实测本机内核按这个解析，
        //         340 字节 = 4 + 28×12，正好没有 Control 字段）
        //
        // 用错布局时内核读到的 LUID 是 {0,0} → 一律返回 1300(NOT_ALL_ASSIGNED)，
        // 表现就是"系统里没有 SeDebugPrivilege"——极具误导性。
        if (TryAdjustPrivileges(token, luid, withControl: true)) return true;
        if (TryAdjustPrivileges(token, luid, withControl: false)) return true;

        _lastTokenError = "SeDebugPrivilege 打不开（两种 TOKEN_PRIVILEGES 布局都失败）";
        return false;
    }

    /// <summary>
    /// 用指定布局调用 AdjustTokenPrivileges 打开一个权限。
    /// </summary>
    private static bool TryAdjustPrivileges(IntPtr token, LUID luid, bool withControl)
    {
        int size = withControl ? 20 : 16;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(buf, 0, 1);                                   // PrivilegeCount
            int off = 4;
            if (withControl)
            {
                Marshal.WriteInt32(buf, 4, 0);                               // Control
                off = 8;
            }
            Marshal.WriteInt32(buf, off, unchecked((int)luid.LowPart));
            Marshal.WriteInt32(buf, off + 4, luid.HighPart);
            Marshal.WriteInt32(buf, off + 8, 2 /*SE_PRIVILEGE_ENABLED*/);

            // 先把 last error 清零：AdjustTokenPrivileges 成功时不一定把它置 0，
            // 残留的旧值会被误读成 ERROR_NOT_ALL_ASSIGNED(1300)。
            Marshal.SetLastSystemError(0);

            if (!AdjustTokenPrivileges(token, false, buf, size, IntPtr.Zero, IntPtr.Zero))
                return false;

            int err = Marshal.GetLastWin32Error();
            return err != 1300;   // 1300 = 该令牌里没有这个权限（说明布局猜错了）
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>
    /// 列出令牌里实际拥有的权限名（诊断用）。
    /// 全程用托管数组拷贝，避免越界读原生内存。
    /// </summary>
    private static string DescribeTokenPrivileges(IntPtr token)
    {
        try
        {
            if (!GetTokenInformation(token, 3 /*TokenPrivileges*/, IntPtr.Zero, 0, out int len))
            {
                if (len <= 0 || len > 64 * 1024) return "(读取失败)";
            }
            if (len <= 0 || len > 64 * 1024) return "(长度异常)";

            byte[] raw;
            IntPtr buf = Marshal.AllocHGlobal(len);
            try
            {
                if (!GetTokenInformation(token, 3, buf, len, out _)) return "(读取失败)";
                raw = new byte[len];
                Marshal.Copy(buf, raw, 0, len);
            }
            finally { Marshal.FreeHGlobal(buf); }

            // 结构：GetTokenInformation 返回的是
            //   { DWORD PrivilegeCount; LUID_AND_ATTRIBUTES Privilege[]; }
            // **没有 Control 字段**（实测本机 340 字节 = 4 + 28×12）。
            // LUID_AND_ATTRIBUTES = { LUID Luid (8 字节); DWORD Attributes; } = 12 字节
            const int entrySize = 12;
            int count = BitConverter.ToInt32(raw, 0);
            if (count < 0 || count > 1024) return $"(权限数量异常: {count})";

            // 数组起点：有 Control 的布局是 8，没有的是 4 —— 按长度反推
            int arrayOffset = (raw.Length == 4 + count * entrySize) ? 4 : 8;

            var names = new List<string>();
            for (int i = 0; i < count; i++)
            {
                int off = arrayOffset + i * entrySize;
                if (off + entrySize > raw.Length) break;

                var luid = new LUID
                {
                    LowPart = BitConverter.ToUInt32(raw, off),
                    HighPart = BitConverter.ToInt32(raw, off + 4),
                };

                var name = new System.Text.StringBuilder(256);
                int len2 = name.Capacity;
                // 注意：第二个参数是 **PLUID（指针）**，
                // 必须声明成 ref/byref —— 按值传会导致被调方解引用野指针（访问冲突）。
                if (LookupPrivilegeName(null, ref luid, name, ref len2))
                    names.Add($"{name}");
                else
                    names.Add($"Luid({luid.LowPart})");
            }

            return names.Count > 0 ? string.Join(", ", names) : "(空)";
        }
        catch (Exception ex)
        {
            return $"(异常: {ex.Message})";
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeName(string? systemName, ref LUID luid,
        System.Text.StringBuilder name, ref int returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges,
        IntPtr newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    /// <summary>在指定会话中启动 Agent。</summary>
    /// <summary>
    /// 在指定会话里启动 Agent。
    /// </summary>
    /// <returns>true = 启动成功；false = 失败（调用方需要退避并重新选会话）。</returns>
    private bool StartInSession(uint sessionId, bool isConsole)
    {
        string userToken = GetSessionUserName(sessionId);

        _log($"在会话 {sessionId} 中启动 Agent（用户: {userToken}，{(isConsole ? "控制台会话" : "RDP/网络会话")}）");

        IntPtr token = IntPtr.Zero;          // 用户令牌（可能拿不到）
        IntPtr envBlock = IntPtr.Zero;
        bool ownsEnvBlock = false;
        try
        {
            bool gotUser = WTSQueryUserToken(sessionId, out token) && token != IntPtr.Zero;
            if (!gotUser)
            {
                token = IntPtr.Zero;
                // 控制台会话经常没人登录（远程时控制台被注销/锁定）。
                // 这不代表"不能投" —— 我们可以用 SYSTEM 令牌进这个会话。
                _log($"会话 {sessionId} 没有登录用户（WTSQueryUserToken err={Marshal.GetLastWin32Error()}），" +
                     "尝试用 SYSTEM 令牌启动");
            }

            // 关键：用**服务自己的 SYSTEM 令牌**（改掉 SessionId）来启动代理。
            //
            // 原因（实测 + 官方方案）：
            //   会话断开/锁定时，输入桌面会变成安全桌面（Winlogon），
            //   它的安全描述符只放行 LocalSystem 等少数账户 ——
            //   普通用户令牌调用 OpenInputDesktop 会 ACCESS_DENIED，
            //   于是 SendInput 全部静默失败（触摸回传完全没反应）。
            //   换成 SYSTEM 令牌后，注入不再受 UIPI / 安全桌面限制。
            //
            // 参考：Microsoft Q&A "Supported Windows 11 integration for remote
            // assistance at the physical console lock screen" ——
            // "have your LocalSystem service start a helper in the console session with a
            //  SYSTEM token. To do this, set the session ID on a copy of the service token
            //  with SetTokenInformation, then call CreateProcessAsUser."
            IntPtr launchToken = token;
            IntPtr systemToken = IntPtr.Zero;
            IntPtr sessionToken = IntPtr.Zero;

            // ① 首选：**winlogon.exe 的令牌**（TigerVNC 的做法）
            //    会话 id 天然正确 + SYSTEM 身份，不需要 SeDebugPrivilege。
            if (TryGetSessionLogonToken((int)sessionId, out IntPtr logonToken, out string logonDetail))
            {
                launchToken = logonToken;
                _log($"使用 {logonDetail}（SYSTEM，SessionId 天然正确）");
            }
            else if (TryCreateSessionSystemToken((int)sessionId, out systemToken, out sessionToken))
            {
                // ② 次选：复制服务自己的令牌再改 SessionId
                //    （要 SeDebugPrivilege，还踩过 TokenSessionId=12 的坑）
                launchToken = sessionToken;
                _log("使用 SYSTEM 令牌（改 SessionId）启动代理，以获得输入注入权限");
            }
            else
            {
                _log($"无法创建 SYSTEM 会话令牌（{_lastTokenError}）");
                if (!gotUser)
                {
                    _log("该会话既没有用户令牌、也无法创建 SYSTEM 令牌，本次放弃启动");
                    return false;
                }
                _log("退回用户令牌启动");
            }

            // 创建环境块（用完即销毁）
            // 用户令牌拿不到时（控制台无人登录），退而用 SYSTEM 令牌，
            // 再不行就手工拼一个最小环境块。
            IntPtr envToken = gotUser ? token : launchToken;
            if (!CreateEnvironmentBlock(out envBlock, envToken, false))
            {
                _log($"CreateEnvironmentBlock 失败: {Marshal.GetLastWin32Error()}，改用最小环境块");
                envBlock = BuildMinimalEnvironmentBlock();
                ownsEnvBlock = true;
            }

            // 目标会话的交互式桌面。
            //
            // 重要：lpDesktop 必须留空（null）！
            // 实测（诊断矩阵，2026-12-01）：
            //   lpDesktop=null                        → 正常启动
            //   lpDesktop="WinSta0\Default"            → 0xC0000142 (STATUS_DLL_INIT_FAILED)
            //   lpDesktop="RDP-Tcp#0\WinSta0\Default"  → 0xC0000142
            // 原因：lpDesktop 里的窗口站名必须是**目标会话里真实存在的窗口站**，
            // 而跨会话启动时指定路径会导致 USER32 初始化失败。
            // 留空时系统会自动把进程放到该会话的默认窗口站/桌面（WinSta0\Default），
            // 正是我们需要的。
            var startupInfo = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = null,
                dwFlags = STARTF_USESHOWWINDOW,
                wShowWindow = 0, // SW_HIDE：Agent 无界面
            };
            _log("目标桌面: (默认，会话自带的 WinSta0\\Default)");

            string commandLine = $"\"{_agentPath}\" --config \"{_configPath}\" --session {sessionId}";

            // 告诉代理「平板发来的文件」该落在哪 ——
            // 代理跑在 SYSTEM 身份下，它自己算出来的 UserProfile 是
            // systemprofile，用户根本找不到（见 ResolveUserProfileDir 的注释）。
            //
            // ⚠️ 要用**有人登录的那个会话**的用户，不是代理所在会话的：
            //    实测（本机 2026-12-10）物理控制台会话停在登录界面、**没有登录用户**，
            //    而操作者人在 RDP 会话里 —— 按代理的会话去查会得到 "unknown"，
            //    路径就又退回 systemprofile 了。
            //    托盘图标也是放在"有任务栏的那个会话"里的，规则一致。
            string receiveDir = ResolveReceiveDirectory();
            if (receiveDir.Length > 0)
            {
                commandLine += $" --receive-dir \"{receiveDir}\"";
                _log($"接收目录: {receiveDir}");
            }

            _log($"启动命令: {commandLine}");

            if (!CreateProcessAsUser(launchToken, null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_UNICODE_ENVIRONMENT | CREATE_NEW_PROCESS_GROUP | CREATE_NO_WINDOW,
                    envBlock, null, ref startupInfo, out PROCESS_INFORMATION pi))
            {
                int err = Marshal.GetLastWin32Error();
                _log($"CreateProcessAsUser 失败: {err}");

                // ⚠️ err=5 (ACCESS_DENIED) 最常见的原因是**目标会话已经不存在了**
                // （物理控制台会话被销毁重建，会话号会变）。
                // 这种情况下对着旧会话重试永远失败 —— 必须换个会话。
                if (err == 5)
                {
                    bool exists = SessionExists((int)sessionId);
                    _log(exists
                        ? $"会话 {sessionId} 还在，但拒绝访问（err=5）—— 换个会话再试"
                        : $"会话 {sessionId} 已经不存在了（控制台会话被重建）—— 换到新的控制台会话");
                    _currentSessionId = 0;
                }
                return false;
            }

            _agentPid = (int)pi.dwProcessId;
            _agentHandle = pi.hProcess;   // 保留句柄，用于取退出码
            _startedAt = DateTime.UtcNow;
            _currentSessionId = (int)sessionId;
            _restartCount = 0;            // 成功启动过就算恢复
            _log($"Agent 已启动，PID={_agentPid}");
            CloseHandle(pi.hThread);
            return true;
        }
        catch (Exception ex)
        {
            _log($"启动 Agent 异常: {ex.Message}");
            return false;
        }
        finally
        {
            if (envBlock != IntPtr.Zero)
            {
                if (ownsEnvBlock) Marshal.FreeHGlobal(envBlock);
                else DestroyEnvironmentBlock(envBlock);
            }
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    /// <summary>
    /// 确保「设置窗口」（托盘图标的宿主）在**有任务栏的那个会话**里跑着。
    ///
    /// 为什么不能放在代理所在的会话
    /// ------------------------------
    /// 托盘图标必须挂在 **explorer.exe 的通知区**上，而 explorer 只存在于
    /// **有用户登录的会话**里。
    ///
    /// 实测（本机，2026-12-03）：
    /// * 物理控制台会话（4）停在**登录界面** → 没有 explorer → **没有通知区**
    ///   → 代理在那个会话里建图标，图标建出来了但**永远显示不出来**；
    /// * 操作者人在 **RDP 会话（1）** → 那儿才有任务栏。
    ///
    /// 所以：**推流留在物理控制台会话**（投的必须是物理显示器上的画面），
    /// **托盘图标放到有人登录的会话**（用户才看得见）。
    ///
    /// 界面程序自己是单实例的，所以多拉几次也只会剩一个进程 ——
    /// 第二个实例会通知第一个"把窗口显示出来"然后自己退出。
    /// </summary>
    public void EnsureControlPanel()
    {
        // 没人登录任何会话 → 没有任务栏 → 图标没地方显示，等有人登录再说
        if (!TryGetActiveSession(out uint sessionId, out _, null))
        {
            if (_controlPanelSession != 0)
            {
                _log("没有已登录的会话了，托盘图标随之失效");
                _controlPanelSession = 0;
            }
            return;
        }

        // 已经在目标会话里跑着了 → 什么都不用做
        if (_controlPanelSession == sessionId && IsControlPanelRunningIn((int)sessionId))
            return;

        // 别每秒都试（启动失败时会刷屏）
        if (DateTime.UtcNow < _controlPanelNextTry) return;
        _controlPanelNextTry = DateTime.UtcNow.AddSeconds(30);

        string? exe = FindControlPanelExe();
        if (exe is null)
        {
            LogOnce("找不到 ScreenLink.exe（设置窗口），任务栏图标不可用");
            return;
        }

        if (LaunchControlPanel(exe, sessionId))
        {
            _controlPanelSession = sessionId;
            _log($"托盘图标已放到会话 {sessionId}（有任务栏的那个会话）");
        }
    }

    /// <summary>设置窗口的可执行文件路径（和代理同目录）。</summary>
    private string? FindControlPanelExe()
    {
        try
        {
            string dir = Path.GetDirectoryName(_agentPath) ?? "";
            foreach (string name in new[] { "ScreenLink.exe", "ScreenLink.Windows.exe" })
            {
                string candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch { }
        return null;
    }

    /// <summary>目标会话里是不是已经有一个设置窗口在跑。</summary>
    private static bool IsControlPanelRunningIn(int sessionId)
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("ScreenLink"))
            {
                using (p)
                {
                    try { if (p.SessionId == sessionId) return true; }
                    catch { /* 进程可能刚好退出了 */ }
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 在指定会话里启动设置窗口（--tray = 只缩在通知区，不弹窗）。
    ///
    /// 用**用户自己的令牌**启动 —— 这样它的托盘图标就属于那个用户的 shell，
    /// 能正常显示在那个用户的任务栏里。
    /// </summary>
    private bool LaunchControlPanel(string exe, uint sessionId)
    {
        IntPtr token = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;
        bool ownsEnvBlock = false;
        try
        {
            if (!WTSQueryUserToken(sessionId, out token) || token == IntPtr.Zero)
            {
                _log($"会话 {sessionId} 拿不到用户令牌，托盘图标无法启动");
                return false;
            }

            if (!CreateEnvironmentBlock(out envBlock, token, false))
            {
                envBlock = BuildMinimalEnvironmentBlock();
                ownsEnvBlock = true;
            }

            var startupInfo = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = null,        // 必须留空（见 StartInSession 的注释）
                dwFlags = STARTF_USESHOWWINDOW,
                wShowWindow = 0,        // SW_HIDE
            };

            string commandLine = $"\"{exe}\" --tray";
            if (!CreateProcessAsUser(token, null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_UNICODE_ENVIRONMENT | CREATE_NEW_PROCESS_GROUP | CREATE_NO_WINDOW,
                    envBlock, null, ref startupInfo, out PROCESS_INFORMATION pi))
            {
                _log($"启动设置窗口失败: {Marshal.GetLastWin32Error()}（会话 {sessionId}）");
                return false;
            }

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return true;
        }
        catch (Exception ex)
        {
            _log($"启动设置窗口异常: {ex.Message}");
            return false;
        }
        finally
        {
            if (envBlock != IntPtr.Zero)
            {
                if (ownsEnvBlock) Marshal.FreeHGlobal(envBlock);
                else DestroyEnvironmentBlock(envBlock);
            }
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    /// <summary>
    /// 手工拼一个最小环境块（给 CreateEnvironmentBlock 失败时兜底）。
    /// 格式：若干 "KEY=VALUE\0"，最后再多一个 \0 结束。
    /// </summary>
    private static IntPtr BuildMinimalEnvironmentBlock()
    {
        var sb = new System.Text.StringBuilder();

        void Add(string key, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            sb.Append(key).Append('=').Append(value).Append('\0');
        }

        string sysRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        Add("SystemRoot", sysRoot);
        Add("windir", sysRoot);
        Add("SystemDrive", Environment.GetEnvironmentVariable("SystemDrive") ?? "C:");
        Add("ComSpec", Path.Combine(sysRoot, @"System32\cmd.exe"));
        Add("PATH", Path.Combine(sysRoot, @"System32") + ";" + Path.Combine(sysRoot, @"System32\Wbem"));
        Add("TEMP", Path.Combine(sysRoot, @"Temp"));
        Add("TMP", Path.Combine(sysRoot, @"Temp"));
        Add("ProgramFiles", Environment.GetEnvironmentVariable("ProgramFiles") ?? @"C:\Program Files");
        Add("ProgramData", Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData");
        Add("PUBLIC", Environment.GetEnvironmentVariable("PUBLIC") ?? @"C:\Users\Public");
        Add("USERPROFILE", Environment.GetEnvironmentVariable("SystemDrive") is string drive
            ? Path.Combine(drive + @"\", "Windows", "System32", "config", "systemprofile")
            : @"C:\Windows\System32\config\systemprofile");

        // StringToHGlobalUni 会自动补一个结尾的 \0，
        // 加上我们自己写的最后一个 \0，正好是环境块要求的双 \0 结束。
        return Marshal.StringToHGlobalUni(sb.ToString());
    }

    /// <summary>Agent 进程句柄（用于查询退出码）。</summary>
    private IntPtr _agentHandle = IntPtr.Zero;

    /// <summary>连续重启次数（达到上限后不再自动重启）。</summary>
    private int _restartCount;

    /// <summary>Agent 自动重启次数上限。</summary>
    private const int MaxRestarts = 5;

    /// <summary>下次允许启动 Agent 的时刻（退避用）。</summary>
    private DateTime? _nextStartAt;

    /// <summary>设置窗口（托盘图标的宿主）当前在哪个会话。0 = 还没起来。</summary>
    private uint _controlPanelSession;

    /// <summary>下次尝试拉起设置窗口的时刻（失败时退避 30 秒）。</summary>
    private DateTime _controlPanelNextTry = DateTime.MinValue;

    /// <summary>当前 Agent 所在（或即将启动）的会话 id。0 = 自动选择。</summary>
    private int _currentSessionId;

    /// <summary>成功运行一段时间后，重启计数清零（说明不是崩溃循环）。</summary>
    private DateTime? _startedAt;

    /// <summary>Agent 上一次的退出码（0 = 主动退出）。</summary>
    private int _lastExitCode = -1;

    /// <summary>
    /// 如果 Agent 已经退出，取出退出码并记录日志。
    /// 返回 true 表示进程已结束。
    /// </summary>
    private bool CheckAgentExit()
    {
        if (_agentHandle == IntPtr.Zero) return false;

        if (WaitForSingleObject(_agentHandle, 0) != 0) return false;   // 仍在运行

        int exitCode = -1;
        try
        {
            if (GetExitCodeProcess(_agentHandle, out exitCode))
            {
                _lastExitCode = exitCode;
                _log($"Agent 已退出，退出码 = 0x{exitCode:X8} ({exitCode})");
            }
            else
            {
                _log("Agent 已退出（无法读取退出码）");
            }
        }
        catch { }

        // 运行超过 1 分钟说明不是崩溃，重启计数清零
        if (_startedAt.HasValue && (DateTime.UtcNow - _startedAt.Value).TotalMinutes >= 1)
            _restartCount = 0;

        CloseHandle(_agentHandle);
        _agentHandle = IntPtr.Zero;
        _agentPid = 0;
        return true;
    }

    /// <summary>停止 Agent。</summary>
    public void StopAgent()
    {
        lock (_lock)
        {
            if (_agentPid == 0) return;
            try
            {
                var p = Process.GetProcessById(_agentPid);
                p.Kill(entireProcessTree: true);
                _log("Agent 已停止");
            }
            catch { }
            _agentPid = 0;
        }
    }

    /// <summary>进程是否仍存在。</summary>
    private static bool IsProcessAlive(int pid)
    {
        try
        {
            var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            StopAgent();
        }
    }

    // ---------- Win32 互操作 ----------

    private const int ERROR_SUCCESS = 0;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    // 注意：WTSGetActiveConsoleSessionId 在 kernel32.dll，不在 wtsapi32.dll
    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, uint sessionId, int infoClass,
        out IntPtr buffer, ref int bytesReturned);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreateProcessAsUser(IntPtr token, string? applicationName, string? commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags,
        IntPtr environment, string? currentDirectory, ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr handle, out int exitCode);

    /// <summary>
    /// 注意签名：WTSEnumerateSessionsW(hServer, reserved, version, ppSessionInfo, pCount)
    /// version 必须为 1；count 是输出，不是 bytesReturned。
    /// </summary>
    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", ExactSpelling = true, SetLastError = true)]
    private static extern bool WTSEnumerateSessionsW(
        IntPtr server,
        uint reserved,
        uint version,
        out IntPtr sessionInfo,
        out uint count);

    /// <summary>释放 WTSEnumerateSessionsW 分配的内存（必须调用，否则每次都泄漏）。</summary>
    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(IntPtr memory);

    /// <summary>
    /// WTS_SESSION_INFO 的原生布局：
    ///   DWORD SessionId;        // 4
    ///   LPWSTR WinStationName;  // 8 (对齐到 8)
    ///   WTS_CONNECTSTATE_CLASS State; // 4 + 4 填充
    /// 总计 24 字节。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public uint SessionId;
        public IntPtr WinStationName;
        public uint State;
        public uint Padding;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
    /// <summary>CREATE_NO_WINDOW：不给子进程分配控制台（别在用户桌上弹黑框）。</summary>
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint DETACHED_PROCESS = 0x00000008;
    private const uint STARTF_USESHOWWINDOW = 0x00000001;

    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_ADJUST_DEFAULT = 0x0008;
    private const uint TOKEN_ADJUST_SESSIONID = 0x0010;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess,
        IntPtr tokenAttributes, int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        ref int tokenInformation, int tokenInformationLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    /// <summary>上次记录过的会话枚举明细（避免每 5 秒刷屏）。</summary>
    private static string _lastSessionDetail = "";

    /// <summary>会话明细变化时才写日志。</summary>
    private static void LogSessionDetail(string detail, Action<string>? log)
    {
        if (detail == _lastSessionDetail) return;
        _lastSessionDetail = detail;
        log?.Invoke(detail);
    }

    /// <summary>上次记录的"一次性提示"，用于避免每 5 秒刷屏。</summary>
    private string _lastNotice = "";

    /// <summary>内容没变就不重复写日志。</summary>
    private void LogOnce(string message)
    {
        if (_lastNotice == message) return;
        _lastNotice = message;
        _log(message);
    }

    /// <summary>
    /// 枚举所有可投屏的会话。
    ///
    /// 会话列表的来源只能是这里 —— 服务跑在 Session 0，是唯一能看到全部会话的进程。
    /// 平板端通过协议拿到这个列表，就能选择"投哪个会话"。
    /// </summary>
    public static List<SessionInfo> EnumerateSessions()
    {
        var result = new List<SessionInfo>();
        // 按窗口站名找物理控制台（稳定），避免 RDP 连入时 IsConsole 标错。
        uint console = TryGetRealConsoleSession(out uint realConsole) ? realConsole
                                                                  : WTSGetActiveConsoleSessionId();

        uint count = 0;
        IntPtr info = IntPtr.Zero;
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out info, out count) || count == 0 || info == IntPtr.Zero)
            return result;

        int size = Marshal.SizeOf<WTS_SESSION_INFO>();
        try
        {
            for (uint i = 0; i < count; i++)
            {
                var si = Marshal.PtrToStructure<WTS_SESSION_INFO>(info + (int)(i * size));
                if (si.SessionId == 0) continue;   // services 会话，跳过

                // 跳过监听器 / 初始化 / 已关闭的会话 —— 它们不是可用的桌面
                // WTSListen(6) 是 RDP 监听端口的伪会话；WTSDown(8)/WTSInit(9) 不可用
                if (si.State == 6 || si.State == 8 || si.State == 9) continue;

                result.Add(new SessionInfo
                {
                    Id = (int)si.SessionId,
                    UserName = GetSessionUserName(si.SessionId),
                    IsConsole = si.SessionId == console,
                });
            }
        }
        finally
        {
            // WTSEnumerateSessionsW 分配的内存必须由 WTSFreeMemory 释放
            if (info != IntPtr.Zero) WTSFreeMemory(info);
        }

        return result;
    }

    /// <summary>
    /// 该会话**现在还存在吗**。
    ///
    /// ⚠️ 这个判断非常关键（2026-12-02 的一次 0fps 就是栽在这里）：
    /// 物理控制台会话被销毁/重建时，会话号会变（实测 3 → 2）。
    /// 旧会话号从 WTS 的会话列表里消失，但**服务里的 `_currentSessionId` 还指着它**，
    /// 于是：
    ///   - `WTSQueryUserToken(旧会话)` 失败（没人登录）；
    ///   - 但 `TryCreateSessionSystemToken(旧会话)` **照样成功** ——
    ///     它只是复制令牌再改 SessionId，**根本不检查那个会话是否存在**；
    ///   - 于是 `CanLaunchIn()` 乐观地返回 true；
    ///   - 最后 `CreateProcessAsUser` 返回 **ACCESS_DENIED (5)**（会话不存在了）。
    ///
    /// 结果：服务每秒重试一次、永远失败，投屏再也起不来。
    /// </summary>
    public static bool SessionExists(int sessionId)
    {
        if (sessionId <= 0) return false;

        uint count = 0;
        IntPtr info = IntPtr.Zero;
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out info, out count) || count == 0 || info == IntPtr.Zero)
            return false;

        try
        {
            int size = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (uint i = 0; i < count; i++)
            {
                var si = Marshal.PtrToStructure<WTS_SESSION_INFO>(info + (int)(i * size));
                if (si.SessionId == (uint)sessionId) return true;
            }
            return false;
        }
        catch
        {
            return true;   // 查不到就当还在，别误杀
        }
        finally
        {
            if (info != IntPtr.Zero) WTSFreeMemory(info);
        }
    }

    /// <summary>
    /// 该会话能否拉起代理。
    ///
    /// 需要能拿到用户令牌（= 该会话确实登录了用户）。
    /// 平板端可能选到没人登录的控制台会话，这时要优雅地退回自动选择，
    /// 而不是卡在"永远投不出画面"。
    /// </summary>
    public static bool CanLaunchInSession(int sessionId)
    {
        if (sessionId <= 0) return false;

        // 会话都不存在了，谈不上"能不能拉起"
        if (!SessionExists(sessionId)) return false;

        if (!WTSQueryUserToken((uint)sessionId, out IntPtr tok) || tok == IntPtr.Zero)
            return false;

        CloseHandle(tok);
        return true;
    }

    /// <summary>
    /// 这个会话能不能拉起代理（比 CanLaunchInSession 宽松）。
    ///
    /// 控制台会话在远程场景下常常**没有登录用户**（控制台被注销/锁定），
    /// 但它依然绑定着物理显示器 —— 那正是我们要投的画面。
    /// 这种情况下只要能用 SYSTEM 令牌改 SessionId 启动，就算可以拉起。
    /// </summary>
    private bool CanLaunchIn(int sessionId)
    {
        if (sessionId <= 0) return false;

        // ⚠️ 会话已经不存在了 → 一定拉不起来（哪怕令牌能造出来）。
        // 不查这一条的话，服务会对着一个死会话反复 CreateProcessAsUser，
        // 每次都 ACCESS_DENIED(5)，永远起不来（实测 2026-12-02 的 0fps）。
        if (!SessionExists(sessionId)) return false;

        if (CanLaunchInSession(sessionId)) return true;

        // 没人登录 → 试试 SYSTEM 会话令牌
        if (TryCreateSessionSystemToken(sessionId, out IntPtr sys, out IntPtr sess))
        {
            if (sys != IntPtr.Zero) CloseHandle(sys);
            if (sess != IntPtr.Zero) CloseHandle(sess);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 物理控制台会话（TigerVNC / RealVNC 服务模式投的就是它）。
    ///
    /// WTSGetActiveConsoleSessionId 返回的是**物理控制台**那个会话，
    /// 远程（RDP）连入时它通常处于"已断开/已锁定"状态，
    /// 但它仍然是真实存在、并且绑定着物理显示器的会话。
    /// </summary>
    private static bool TryGetConsoleSession(out uint sessionId, out bool consoleSession,
        Action<string>? log)
    {
        sessionId = 0;
        consoleSession = true;

        // 按窗口站名找物理控制台（稳定）优先。
        if (TryGetRealConsoleSession(out uint realConsole, log))
        {
            sessionId = realConsole;
            consoleSession = true;
            return true;
        }

        // 找不到 "Console" 窗口站 → 退回旧逻辑。
        sessionId = WTSGetActiveConsoleSessionId();

        if (sessionId == 0 || sessionId == 0xFFFFFFFF)
        {
            log?.Invoke("没有物理控制台会话（WTSGetActiveConsoleSessionId 返回无效值）");
            sessionId = 0;
            return false;
        }

        log?.Invoke($"物理控制台会话 = {sessionId}");
        return true;
    }

    /// <summary>
    /// 查找要投放 Agent 的会话 —— 挑「**当前活动**、且有人登录」的会话。
    ///
    /// 规则（按优先级）：
    ///   1. **State == Active 且有用户令牌** —— 这就是用户**正在用的**那个会话
    ///      （托盘图标要放这儿：只有它有任务栏/通知区）；
    ///   2. 其它有用户令牌的会话（State == Connected，比如 RDP 连着但焦点在别处）；
    ///   3. 活动但还没拿到令牌的会话（用户刚登录）—— 兜底；
    ///   4. 物理控制台会话 —— 最后兜底。
    ///
    /// ⚠️ 这和「物理控制台会话」是**两回事**，别混：
    /// * **推屏**要投**物理控制台**（投的是物理显示器上的画面）→ TryGetConsoleSession；
    /// * **托盘图标**要给用户看见 → 用这里（活动会话）。
    ///
    /// 远程场景下这两个会话不是同一个：本机实测控制台会话 4 停在**登录界面**
    /// （没有 explorer → 没有通知区 → 图标显示不出来），
    /// 而用户人在 RDP 会话 1 里干活（那儿才有任务栏）。
    /// </summary>
    public static bool TryGetActiveSession(out uint sessionId, out bool consoleSession, Action<string>? log)
    {
        sessionId = 0;
        consoleSession = false;

        uint console = GetPhysicalConsoleSessionId();
        bool consoleValid = console != 0 && console != 0xFFFFFFFF;

        uint count = 0;
        IntPtr info = IntPtr.Zero;
        bool enumerated = WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out info, out count);

        if (enumerated && count > 0 && info != IntPtr.Zero)
        {
            int size = Marshal.SizeOf<WTS_SESSION_INFO>();
            uint fallback = 0;             // 活动但没令牌
            uint connectedWithToken = 0;   // Connected 且有令牌
            var detail = new System.Text.StringBuilder();

            for (uint i = 0; i < count; i++)
            {
                var si = Marshal.PtrToStructure<WTS_SESSION_INFO>(info + (int)(i * size));
                if (si.SessionId == 0) continue;   // services 会话，跳过

                bool hasToken = WTSQueryUserToken(si.SessionId, out IntPtr tok) && tok != IntPtr.Zero;
                if (hasToken) CloseHandle(tok);

                bool isActive = si.State == 0;   // 0 = WTSActive
                detail.Append($"  会话 {si.SessionId}: state={si.State} 有令牌={hasToken}");

                if (hasToken)
                {
                    if (isActive)
                    {
                        // ① 正在活动、且有人登录 —— 就是它
                        LogSessionDetail(detail.ToString(), log);
                        sessionId = si.SessionId;
                        consoleSession = si.SessionId == console;
                        return true;
                    }
                    if (connectedWithToken == 0 && si.State == 1)
                    {
                        connectedWithToken = si.SessionId;
                    }
                }

                // 记下第一个"活动但没令牌"的会话作为兜底
                if (fallback == 0 && isActive) fallback = si.SessionId;

                detail.AppendLine();
            }

            LogSessionDetail(detail.ToString().TrimEnd(), log);

            // ② 有令牌但不是 Active（Connected）—— 也能用（它的通知区还在）
            if (connectedWithToken != 0)
            {
                sessionId = connectedWithToken;
                consoleSession = connectedWithToken == console;
                return true;
            }

            // ③ 活动但还没拿到令牌
            if (fallback != 0)
            {
                sessionId = fallback;
                consoleSession = fallback == console;
                return true;
            }
        }

        // 退而求其次：控制台会话（可能用户刚登录还没拿到令牌）
        if (consoleValid)
        {
            sessionId = console;
            consoleSession = true;
            return true;
        }

        sessionId = 0;
        return false;
    }

    /// <summary>
    /// 上次记进日志的控制台会话号。
    ///
    /// 这个函数每秒被调一次（监督循环里），而控制台会话号**基本不变** ——
    /// 每次都记一条的话，一天能刷出几万行，日志文件直接膨胀到几十 MB。
    /// 所以只在**变了**的时候才记。
    /// </summary>
    private static uint _lastLoggedConsoleSession;

    /// <summary>
    /// 找出**真正的物理控制台会话**（窗口站名是 "Console" 的那个）。
    ///
    /// 为什么不能只用 WTSGetActiveConsoleSessionId()：
    /// 远程桌面连入时，这个 API 返回的会话号会**在多个会话之间来回跳**
    /// （实测 1→2→1→3→1→2→1→3，2.5 小时跳了 7 次）——
    /// 因为 RDP 会话连着的时候，"当前活动控制台"这个概念本身就是模糊的。
    ///
    /// 而窗口站名是**稳定的**：物理控制台恒为 "Console"，
    /// RDP 会话恒为 "rdp-tcp#N"。所以按名字找就稳得多。
    ///
    /// 找不到（比如没有真正的控制台）时返回 false，调用方回退到旧逻辑。
    /// </summary>
    private static bool TryGetRealConsoleSession(out uint sessionId, Action<string>? log = null)
    {
        sessionId = 0;

        uint count = 0;
        IntPtr info = IntPtr.Zero;
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out info, out count) || count == 0 || info == IntPtr.Zero)
            return false;

        try
        {
            int size = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (uint i = 0; i < count; i++)
            {
                var si = Marshal.PtrToStructure<WTS_SESSION_INFO>(info + (int)(i * size));
                if (si.SessionId == 0) continue;

                string winsta = si.WinStationName == IntPtr.Zero
                    ? "" : (Marshal.PtrToStringUni(si.WinStationName) ?? "");

                if (winsta.Equals("Console", StringComparison.OrdinalIgnoreCase))
                {
                    sessionId = si.SessionId;
                    // 只在变化时记 —— 这个函数每秒调一次
                    if (_lastLoggedConsoleSession != sessionId)
                    {
                        _lastLoggedConsoleSession = sessionId;
                        log?.Invoke($"物理控制台会话（按窗口站名识别）= {sessionId}");
                    }
                    return true;
                }
            }
        }
        finally
        {
            if (info != IntPtr.Zero) LocalFree(info);
        }

        return false;
    }

    /// <summary>
    /// 取当前的物理控制台会话号。
    ///
    /// 优先用窗口站名（稳定），拿不到才退回 WTSGetActiveConsoleSessionId()。
    /// </summary>
    private static uint GetPhysicalConsoleSessionId(Action<string>? log = null)
    {
        if (TryGetRealConsoleSession(out uint sid, log)) return sid;
        return WTSGetActiveConsoleSessionId();
    }

    private static string GetSessionUserName(uint sessionId)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            int bytes = 0;
            if (WTSQuerySessionInformation(IntPtr.Zero, sessionId, 5 /*WTSUserName*/, out buffer, ref bytes)
                && buffer != IntPtr.Zero)
                return Marshal.PtrToStringUni(buffer) ?? "unknown";
        }
        catch { }
        finally { if (buffer != IntPtr.Zero) LocalFree(buffer); }
        return "unknown";
    }

    /// <summary>
    /// 「平板发来的文件」该落在哪个目录。
    ///
    /// 规则：**有人登录的那个会话**的用户 → 他的 `Downloads\ScreenLink`。
    ///
    /// ⚠️ 为什么不用代理所在的会话：实测（本机 2026-12-10）物理控制台会话
    ///    停在登录界面、**没有登录用户**，而操作者人在 RDP 会话里。
    ///    按代理的会话去查用户 → "unknown" → 路径又退回 systemprofile，
    ///    用户还是找不到文件。托盘图标也是放在"有任务栏的那个会话"里的，
    ///    这里用同一个会话，规则一致。
    ///
    /// 找不到任何登录用户时返回空串 —— 代理会退回它自己的 UserProfile
    /// （systemprofile），至少不会写错地方。
    /// </summary>
    private static string ResolveReceiveDirectory()
    {
        // 优先用「有人登录的会话」（= 托盘图标所在的那个会话）
        if (TryGetActiveSession(out uint activeSid, out _, null))
        {
            string dir = ResolveUserProfileDir(activeSid);
            if (dir.Length > 0) return Path.Combine(dir, "Downloads", "ScreenLink");
        }

        // 退而求其次：代理所在的会话
        string agentDir = ResolveUserProfileDir(WTSGetActiveConsoleSessionId());
        if (agentDir.Length > 0) return Path.Combine(agentDir, "Downloads", "ScreenLink");

        return "";
    }

    /// <summary>
    /// 目标会话里**交互式用户**的配置文件目录（如 `C:\Users\Administrator`）。
    ///
    /// ⚠️ 为什么需要：代理是用 **SYSTEM 令牌**启动的（winlogon 的令牌，
    ///    TigerVNC 的做法），所以代理进程里的 `UserProfile` 是
    ///    `C:\Windows\System32\config\systemprofile` —— 不是用户的主目录。
    ///    "平板发来的文件"要是按那个路径落，用户根本找不到。
    ///
    /// 查法：先问 WTS 要会话的用户名，再去注册表的 ProfileList 里
    /// 按**目录名**匹配（不要按 SID —— 会话→SID 的映射要另外的接口）。
    /// 注册表里没有就按默认布局猜 `C:\Users\<用户名>`。
    /// </summary>
    private static string ResolveUserProfileDir(uint sessionId)
    {
        string user = GetSessionUserName(sessionId);
        int slash = user.LastIndexOf('\\');
        if (slash >= 0) user = user[(slash + 1)..];
        if (user.Length == 0 || user == "unknown") return "";

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            if (key is not null)
            {
                foreach (string sid in key.GetSubKeyNames())
                {
                    using var sub = key.OpenSubKey(sid);
                    string path = sub?.GetValue("ProfileImagePath") as string ?? "";
                    if (path.Length == 0) continue;

                    // 取路径最后一段（用户目录名）比对
                    string leaf = path.TrimEnd('\\');
                    int idx = leaf.LastIndexOf('\\');
                    if (idx >= 0) leaf = leaf[(idx + 1)..];

                    if (string.Equals(leaf, user, StringComparison.OrdinalIgnoreCase))
                        return path;
                }
            }
        }
        catch { /* 注册表读不到就按默认布局猜 */ }

        return Path.Combine(@"C:\Users", user);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    // ---------- winlogon 令牌（进控制台会话用，TigerVNC 的做法） ----------

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
}
