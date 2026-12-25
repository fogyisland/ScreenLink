using System.Diagnostics;
using System.Windows;
using ScreenLink.Windows.Core.Capture;
using ScreenLink.Windows.Core.Input;
using ScreenLink.Windows.Localization;

namespace ScreenLink.Windows;

/// <summary>应用程序入口。</summary>
public partial class App : System.Windows.Application
{
    /// <summary>
    /// 启动参数里带 <c>--tray</c> 时**只进托盘、不弹窗口**
    /// （代理自动拉起时用这个 —— 免得每次开机都闪一个窗口出来）。
    /// </summary>
    public static bool StartInTray { get; private set; }

    /// <summary>
    /// 提权子进程模式：装服务时用 UAC 拉起自己，装完就退出，不建窗口。
    /// </summary>
    private const string InstallWorkerArg = "--install-service-worker";

    /// <summary>
    /// 单实例：已经有一个实例在跑时，通知它把窗口显示出来，然后自己退出。
    ///
    /// 为什么要单实例：代理会自动拉起这个界面程序（--tray）。
    /// 用户要是已经手动开了一个，再拉一个就会有两个窗口、两个托盘图标，分不清谁是谁。
    /// </summary>
    private const string InstanceMutexName = @"Local\ScreenLink.Settings.Instance";
    private const string ShowEventName = @"Local\ScreenLink.Settings.Show";

    /// <summary>
    /// 「请打开文件传递窗口」的事件。
    ///
    /// 用途：用户把「文件传递」固定到任务栏 / 桌面快捷方式，命令行带
    /// <c>--file-transfer</c> 启动；已有实例时用这个事件叫它把窗口打开。
    /// </summary>
    private const string FileEventName = @"Local\ScreenLink.Settings.FileTransfer";

    /// <summary>本次启动是否要直接打开「文件传递」窗口。</summary>
    public static bool StartWithFileTransfer { get; private set; }

    /// <summary>启动时直接开「设置锁」窗口（--ui-lock）。</summary>
    public static bool StartWithUiLock { get; private set; }

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private EventWaitHandle? _fileEvent;

    protected override void OnStartup(StartupEventArgs e)
    {
        // ---- 多语言：必须在建窗口之前定好语言 ----
        // （StartupUri 是在 OnStartup 返回后才建 MainWindow 的，所以放这里正好）
        Loc.Initialize();

        // ---- 全局异常兜底：**必须最先挂上** ----
        // 以前整个界面没有任何 handler，任何一处异常都是"窗口直接消失、
        // 进程静默退出、日志一条都没有"。详见 CrashHandler 的说明。
        CrashHandler.Install(this);

        foreach (string arg in e.Args)
        {
            if (string.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase))
            {
                StartInTray = true;
            }
            else if (string.Equals(arg, "--file-transfer", StringComparison.OrdinalIgnoreCase))
            {
                // 「文件传递」快捷方式：直接开那个窗口，不进主界面
                StartWithFileTransfer = true;
                StartInTray = true;
            }
            else if (string.Equals(arg, "--ui-lock", StringComparison.OrdinalIgnoreCase))
            {
                // 直接开「设置锁」窗口（排障 / 批处理用）
                StartWithUiLock = true;
            }
        }

        // ---- 提权子进程（装服务）----
        // ⚠️ 必须在单实例检查**之前**：那个互斥量是给"设置窗口"用的，
        //    提权子进程要在没有界面的情况下跑完就退出，不能跟它抢锁。
        if (e.Args.Any(a => string.Equals(a, InstallWorkerArg, StringComparison.OrdinalIgnoreCase)))
        {
            Environment.Exit(ServiceInstaller.RunWorker(e.Args));
            return;
        }

        // 提权子进程（启动 / 停止服务）：
        // 托盘里点「停止服务」时界面往往**不是管理员**，
        // 直接 sc stop 会「拒绝访问」—— 看起来就是点了没反应。
        if (e.Args.Any(a => string.Equals(a, ServiceInstaller.ServiceControlWorkerArg,
                                          StringComparison.OrdinalIgnoreCase)))
        {
            Environment.Exit(ServiceInstaller.RunServiceControlWorker(e.Args));
            return;
        }

        // ---- 提权子进程（装 / 卸虚拟 HID 驱动）----
        // 和上面同一个理由：必须在单实例检查之前，跑完就退出，不建窗口。
        // 界面点「安装驱动」时未提权会拉起这个分支（见 VirtualHidDriverInstaller）。
        if (e.Args.Any(a => string.Equals(a, VirtualHidDriverInstaller.WorkerArg,
                                          StringComparison.OrdinalIgnoreCase)))
        {
            Environment.Exit(VirtualHidDriverInstaller.RunWorker(e.Args));
            return;
        }

        // ---- 提权子进程（安装虚拟显示器驱动 IddCx）----
        if (e.Args.Any(a => string.Equals(a, VirtualDisplayDriverInstaller.WorkerArg,
                                          StringComparison.OrdinalIgnoreCase)))
        {
            Environment.Exit(VirtualDisplayDriverInstaller.RunWorker(e.Args));
            return;
        }

        // ---- 提权子进程（彻底清配置）----
        // 卸载时用（MSI 的 REMOVECONFIG=1）：删掉 %ProgramData%\ScreenLink 整棵目录
        // —— 配置、设置锁、服务侧密钥、日志、会话目录、配对名单……全清。
        if (e.Args.Any(a => string.Equals(a, "--clean-config", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.Exit(ScreenLink.Windows.Core.Configuration.ConfigCleaner.RunWorker());
            return;
        }

        // ---- 「审计日志」窗口（--audit-log）----
        // 排障用：直接开审计日志窗口（谁连过、什么时候、连了多久、配对结果）。
        // 和 --ui-lock 一样**不走单实例**（它是独立的小窗）。
        if (e.Args.Any(a => string.Equals(a, "--audit-log", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var auditWindow = new AuditLogWindow();
                // ⚠️ 必须用模态：Show() 之后紧跟 Environment.Exit(0) 会把窗口一起带走
                //    （进程一退，窗口就没了 —— 踩过）。
                auditWindow.ShowDialog();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[App] 打开审计日志窗口失败: " + ex.Message);
            }
            Environment.Exit(0);
            return;
        }

        // ---- 「设置锁」窗口（--ui-lock）----
        // ⚠️ 它**不走单实例**：锁窗口是独立的小窗，跟主界面并存没关系；
        //    而且排障时经常需要在主界面已经开着的情况下单独打开它。
        if (StartWithUiLock)
        {
            try
            {
                var lockWindow = new UiLockWindow();
                lockWindow.ShowDialog();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[App] 打开设置锁窗口失败: " + ex.Message);
            }
            Environment.Exit(0);
            return;
        }

        // ---- 单实例 ----
        bool createdNew;
        _instanceMutex = new Mutex(false, InstanceMutexName, out createdNew);

        bool isOwner;
        if (createdNew)
        {
            // 互斥量是新建的 —— 但**还得真的拿到所有权**，
            // 否则第二个实例 WaitOne(0) 会成功，两个实例就都活下来了。
            try { isOwner = _instanceMutex.WaitOne(0, false); }
            catch (AbandonedMutexException) { isOwner = true; }
        }
        else
        {
            // 互斥量已经存在：试着立刻拿一下。
            // 拿不到 → 确实有另一个实例在跑；
            // 拿到了（上次是异常退出的，锁被"遗弃"）→ 我们就是主人。
            try { isOwner = _instanceMutex.WaitOne(0, false); }
            catch (AbandonedMutexException) { isOwner = true; }
        }

        // ---- 设置锁：启用后**必须先输入密码**才能打开界面 ----
        // ⚠️ 必须在建主窗口之前（StartupUri 是在 OnStartup 返回后才建 MainWindow 的）。
        //    密码不对 / 用户取消 → 直接退出，界面一点都不给看。
        //    解锁成功后进程里就有了配置密钥 → 主界面读配置是明文（内存里），
        //    盘上的 screenlink.json 仍然是加密的。
        //
        // ⚠️ **必须放在单实例判定之后**：双击图标时，如果托盘实例已经在跑，
        //    新起的这个进程会走"通知已有实例显示窗口"这条路然后退出。
        //    要是这里先弹密码框，用户就会看到**两个**密码框
        //    （新进程一个、托盘实例被通知后又弹一个）——
        //    而新进程那个输完也只是白输（它马上要退）。
        //    ⇒ 只有**持锁的那个进程**才弹密码框。
        //
        // ⚠️ **托盘实例（--tray）不在这里拦**：它是代理自动拉起的（开机自启），
        //    开机就弹密码框 = 每次登录都要输一次密码，太烦人。
        //    托盘实例保持"锁定"状态，等用户**真的要看界面**时再要密码
        //    （MainWindow.ShowFromTray 里拦）—— 双击打开照样要密码 ✓。
        if (isOwner && !StartInTray &&
            ScreenLink.Windows.Core.Configuration.UiLock.IsEnabled &&
            !ScreenLink.Windows.Core.Configuration.UiLock.IsUnlocked)
        {
            string? pwd = PasswordPromptWindow.Ask(null);
            if (pwd is null || !ScreenLink.Windows.Core.Configuration.UiLock.Unlock(pwd))
            {
                // 密码不对（或用户取消）→ 不进界面
                Environment.Exit(0);
                return;
            }

            // 解锁成功 → 立刻把配置密钥交接给服务（服务/代理是 SYSTEM，
            // 拿不到用户的密码；没有这把密钥它们读不懂加密后的配置）。
            ScreenLink.Windows.Core.Configuration.UiLock.PublishKeyToService();
        }

        if (!isOwner)
        {
            // 已经有一个实例 → 叫它把窗口显示出来，自己退出
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                ev.Set();
            }
            catch
            {
                // 通知不到就算了（那个实例可能正在退出）
            }

            // 带 --file-transfer 启动时，请已有实例开「文件传递」窗口而不是主窗口
            if (StartWithFileTransfer)
            {
                try
                {
                    using var fev = EventWaitHandle.OpenExisting(FileEventName);
                    fev.Set();
                }
                catch { }
            }

            // ⚠️ 这里必须用 Environment.Exit，**不能**用 Application.Shutdown()：
            //    此刻消息循环还没起来（base.OnStartup 都还没调），
            //    Shutdown() 会被忽略 → 这个"多余的"实例会继续活着，
            //    变成两个窗口、两个托盘图标。
            Environment.Exit(0);
            return;
        }

        // 第一个实例：建一个"请显示窗口"的事件，后台线程等它
        try
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _fileEvent = new EventWaitHandle(false, EventResetMode.AutoReset, FileEventName);
            var thread = new Thread(WaitForShowRequest)
            {
                IsBackground = true,
                Name = "ScreenLink 显示窗口请求",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("建立单实例通知机制失败: " + ex.Message);
        }

        base.OnStartup(e);
    }

    /// <summary>等"另一个实例让我显示窗口 / 打开文件传递窗口"的请求。</summary>
    private void WaitForShowRequest()
    {
        while (true)
        {
            try
            {
                var events = new[] { _showEvent, _fileEvent };
                if (events[0] is null || events[1] is null) return;

                // 两个事件一起等：哪个被 set 就干哪个
                int which = System.Threading.WaitHandle.WaitAny(events!);
                if (which == System.Threading.WaitHandle.WaitTimeout) continue;

                if (which == 1)
                {
                    // 「文件传递」请求 —— 不要拉出主窗口
                    Dispatcher.Invoke(() => (MainWindow as MainWindow)?.ShowFileTransferFromTray());
                    continue;
                }
            }
            catch
            {
                return;
            }

            try
            {
                Dispatcher.Invoke(() => (MainWindow as MainWindow)?.ShowFromTray());
            }
            catch (Exception ex)
            {
                Debug.WriteLine("显示窗口失败: " + ex.Message);
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _showEvent?.Dispose(); } catch { }
        try { _fileEvent?.Dispose(); } catch { }
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        try { _instanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }
}
