using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScreenLink.Windows.Core;
using ScreenLink.Windows.Core.Media;
using ScreenLink.Windows.Core.Capture;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;
using ScreenLink.Windows.Core.Input;
using ScreenLink.Windows.Localization;

namespace ScreenLink.Windows;

/// <summary>窗口列表项（带显示名与句柄）。</summary>
public sealed class WindowItem
{
    public required WindowInfo Info { get; init; }
    public string Display => $"{Info.Title}  —  {Info.ProcessName} ({Info.Width}×{Info.Height})";
    public override string ToString() => Display;
}

/// <summary>
/// 主窗口。
///
/// 职责：让用户选择采集源与画质，通过 ADB 隧道把画面推到安卓平板，
/// 并把平板上的触摸回注到 Windows。
/// </summary>
public partial class MainWindow : Window
{
    private readonly AdbTunnel? _adb;
    private LinkSessionRunner? _runner;
    private readonly List<string> _log = new();
    private TrayIcon? _tray;
    private bool _reallyExit;
    private bool _quitting;

    /// <summary>「文件传递」窗口（单例，关掉只是隐藏）。</summary>
    private FileTransferWindow? _fileWindow;

    /// <summary>
    /// 磁盘上原来的采集源值，以及用户有没有动过采集源那组单选框。
    /// 见 <see cref="SaveOptionsToDisk"/>：界面上没有选项的模式（<c>session0</c>）
    /// 不能因为"用户只是调了个画质"就被悄悄改写成 <c>screen</c>。
    /// </summary>
    private string _loadedSource = "";
    private bool _sourceTouched;
    private int _savedDisplayIndex = -1;
    private string _savedDisplayName = "";
    private bool _displayTouched;
    private string _savedWindowTitle = "";
    private ScreenLink.Windows.Core.Configuration.SessionCatalog.Health? _lastHealth;

    // ------------------------------------------------------------------
    // 快捷键命令
    //
    // ⚠️ 命令对象本身定义在 MainWindow.xaml 的 Window.Resources 里
    //    （RoutedUICommand），这里只提供 Executed / CanExecute 回调。
    //
    //    以前试过在窗口上挂 ICommand 属性 + `Command="RefreshDevicesCommand"`，
    //    **行不通**：XAML 会把那个字符串喂给 CommandConverter，而它只认
    //    ApplicationCommands / NavigationCommands 这类内置命令名，认不出来就抛
    //    NotSupportedException → BAML 解析失败 → 进程一启动就崩。
    // ------------------------------------------------------------------

    /// <summary>F5 = 重新扫描设备。</summary>
    private async void OnRefreshDevicesExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        // 枚举 adb 设备要起子进程，别让连续按 F5 叠一堆。
        if (_refreshingDevices) return;
        _refreshingDevices = true;
        try
        {
            await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            // async void 的异常没人接 → WPF 未处理异常 → 进程崩。这里兜住。
            AppendLog(Loc.Get("Main_Log_ScanFailed", ex.Message));
        }
        finally
        {
            _refreshingDevices = false;
        }
    }

    private bool _refreshingDevices;

    /// <summary>Ctrl+L = 展开 / 折叠日志区。</summary>
    private void OnToggleLogExecuted(object sender, ExecutedRoutedEventArgs e)
        => OnToggleLog(this, new RoutedEventArgs());

    /// <summary>快捷键命令永远可用（不注册 CanExecute 的话 WPF 会一直当它不可用）。</summary>
    private void OnCommandAlwaysCanExecute(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = true;

    public MainWindow()
    {
        InitializeComponent();

        // 编码器的诊断信息（如协商失败原因）直接显示到日志区
        H264Encoder.Diagnostic += AppendLog;

        try
        {
            _adb = new AdbTunnel();
            _adb.Log += AppendLog;
            AppendLog(Loc.Get("Main_Log_AdbFound", _adb.AdbPath));
        }
        catch (Exception ex)
        {
            _adb = null;
            AppendLog(Loc.Get("Main_Log_Error", ex.Message));
        }

        Loaded += OnLoaded;
        Closed += OnClosed;

        // 保存去抖：用户手停了 400ms 才真正写一次配置文件
        _saveDebounce.Tick += OnSaveDebounceTick;
    }

    // ------------------------------------------------------------------
    // 托盘图标
    // ------------------------------------------------------------------

    /// <summary>
    /// 建托盘图标：常驻任务栏，双击拉出「设置 + 日志」。
    ///
    /// 窗口关掉/最小化 = 缩到这个图标里（不退出），所以托盘图标**必须**一直有。
    /// </summary>
    private void SetupTray()
    {
        if (_tray is not null) return;

        _tray = new TrayIcon();
        _tray.ShowRequested += ShowFromTray;
        _tray.FileTransferRequested += ShowFileTransfer;
        _tray.OpenLogFolderRequested += OpenLogFolder;
        _tray.UiLockRequested += ShowUiLockWindow;
    // 审计日志（谁连过、什么时候、连了多久、配对成没成功）
    _tray.AuditLogRequested += () => ShowAuditLogWindow();
        _tray.ToggleServiceRequested += ToggleService;
        // 托盘右键「转换为辅助屏幕（USB-C）」/「连接到」—— 不用打开主窗口
        _tray.ExtendDisplayRequested += () => _ = OnTrayExtendDisplayAsync();
        _tray.ConnectRequested += target => _ = OnTrayConnectAsync(target);
        _tray.ConnectTargetsProvider = GetConnectTargetsAsync;
        // 托盘里点「安装服务…」→ 弹确认窗口（用户已经在菜单里主动点了，
        // 这里不该因为「以后不再询问」而跳过 —— 他就是想看清楚装什么）
        _tray.InstallServiceRequested += () =>
        {
            if (ShowServiceSetup())
            {
                AppendLog(Loc.Get("Main_Log_ServiceInstalled"));
                RefreshServiceDependentUi();
            }
        };
        _tray.ExitRequested += () =>
        {
            _reallyExit = true;
            _quitting = true;
            System.Windows.Application.Current.Shutdown();
        };

        _tray.SetServiceRunning(ServiceRunning());
        ApplyTrayStatus();

        AppendLog(Loc.Get("Main_Log_TrayStarted"));
    }

    /// <summary>托盘图标的悬停文字（跟随当前语言）。</summary>
    ///
    /// 掉线也要在托盘上看得见：用户平时不看主窗口，只把鼠标放到托盘图标上。
    /// 只写「服务运行中」的话，链路断了（平板退出 / 拔线）他完全察觉不到 ——
    /// 而这时他正纳闷"为什么平板黑屏"。
    private void ApplyTrayStatus()
    {
        if (_tray is null) return;

        if (!ServiceRunning())
        {
            _tray.SetStatus(Loc.Get("Main_Tray_NotStarted"));
            return;
        }

        if (_trayLinkState == TrayLinkState.Disconnected)
        {
            _tray.SetStatus(string.IsNullOrEmpty(_trayDisconnectReason)
                ? Loc.Get("Main_Tray_LinkLost")
                : Loc.Get("Main_Tray_LinkLostReason", _trayDisconnectReason));
            return;
        }

        _tray.SetStatus(Loc.Get("Main_Tray_ServiceRunning"));
    }

    /// <summary>托盘上显示的链路状态（由健康文件轮询更新）。</summary>
    private enum TrayLinkState { Unknown, Connected, Disconnected }

    private TrayLinkState _trayLinkState = TrayLinkState.Unknown;
    private string _trayDisconnectReason = "";

    /// <summary>从托盘拉出主窗口。</summary>
    public void ShowFromTray()
    {
        // ⚠️ 锁启用时，**打开界面前必须先输密码** ——
        //    双击图标走的就是这条路（单实例：第二个进程通知第一个把窗口显示出来）。
        //    密码不对 → 界面一点都不给看（这才是设置锁的意义所在）。
        if (!EnsureUnlockedForShow())
        {
            AppendLog(Loc.Get("Main_Log_LockCancelled", Loc.Get("Main_WindowTitle")));
            return;
        }

        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();

        // 每次打开都**重新读**磁盘上的数据 ——
        // 界面只是文件的一个视图，不是数据的第二份副本。
        // （别人改了配置、或代理更新了状态，这里看到的都是最新的）
        ReloadOptionsFromDisk();
        LoadServiceLogs();
        _ = RefreshDevicesAsync();
    }

    /// <summary>
    /// 打开界面前确认「已解锁」（锁启用时问密码）。
    /// </summary>
    /// <returns>true = 可以显示界面；false = 密码不对 / 用户取消。</returns>
    private bool EnsureUnlockedForShow()
    {
        if (!ScreenLink.Windows.Core.Configuration.UiLock.IsEnabled ||
            ScreenLink.Windows.Core.Configuration.UiLock.IsUnlocked) return true;

        string? pwd = PasswordPromptWindow.Ask(this, Loc.Get("Lock_Prompt_Message"));
        if (pwd is null) return false;

        if (ScreenLink.Windows.Core.Configuration.UiLock.Verify(pwd))
        {
            // 解锁成功 → 把密钥交接给服务（服务/代理是 SYSTEM，拿不到用户的密码）
            ScreenLink.Windows.Core.Configuration.UiLock.PublishKeyToService();
            return true;
        }

        AppendLog(Loc.Get("Main_Log_LockWrong"));
        System.Windows.MessageBox.Show(this, Loc.Get("Main_Msg_LockWrong"),
            Loc.Get("Lock_Window_Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    /// <summary>
    /// 打开「文件传递」窗口（托盘右键 → 文件传递）。
    ///
    /// 单例：窗口关掉只是隐藏，再点不会开第二个（否则会有两个轮询器抢着读状态文件）。
    /// </summary>
    public void ShowFileTransfer() => ShowFileTransferCore();

    /// <summary>供 <see cref="App"/> 的跨实例事件调用（--file-transfer 启动参数）。</summary>
    public void ShowFileTransferFromTray() => ShowFileTransferCore();

    private void ShowFileTransferCore()
    {
        if (_fileWindow is null)
        {
            // ⚠️ 故意**不设 Owner**：主窗口在托盘模式下是 Hide() 的，
            //    WPF 会把「有隐藏 Owner 的 Owned 窗口」一起藏起来 —— 一开就看不见。
            _fileWindow = new FileTransferWindow();
            _fileWindow.Closed += (_, _) => _fileWindow = null;
        }

        _fileWindow.Show();
        if (_fileWindow.WindowState == WindowState.Minimized)
            _fileWindow.WindowState = WindowState.Normal;
        _fileWindow.Activate();
        _fileWindow.Topmost = true;
        _fileWindow.Topmost = false;
        _fileWindow.Focus();
    }

    /// <summary>用资源管理器打开日志目录（界面按钮 + 托盘菜单都调它）。</summary>
    private void OpenLogFolder()
    {
        try
        {
            string dir = LogDirectory();
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + dir + "\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_OpenLogFolderFailed", ex.Message));
        }
    }

    /// <summary>界面上的「打开日志目录」按钮。</summary>
    private void OnOpenLogFolder(object sender, RoutedEventArgs e) => OpenLogFolder();

    /// <summary>
    /// 启动/停止 ScreenLink 服务（托盘菜单）。
    ///
    /// ⚠️ 旧实现直接把 sc 的返回码丢掉、无条件写「已启动」，
    ///    服务没装或者被拒绝访问时用户看到的还是"成功"。现在看返回码。
    /// ⚠️ 服务未安装时不能只报错 —— 应该引导去装（弹安装窗口）。
    /// ⚠️ 和启动流程保持同一套语义：勾过「以后不再询问」就自动装，
    ///    否则弹确认窗口（见 <see cref="AutoInstallServiceAsync"/>）。
    /// </summary>
    private async void ToggleService(bool start)
    {
        try
        {
            if (start)
            {
                if (!ServiceInstaller.IsInstalled())
                {
                    AppendLog(Loc.Get("Main_Log_ServiceNotInstalled"));
                    if (ServiceInstaller.SkipPrompt)
                        await AutoInstallServiceAsync();
                    else
                        ShowServiceSetup();
                    return;
                }

                var r = ServiceInstaller.StartService();
                if (r.Success)
                {
                    AppendLog(Loc.Get("Main_Log_ServiceStarted"));
                    _tray?.ShowBalloon(Loc.Get("Main_Log_ServiceStarted"));
                }
                else if (r.NeedElevation)
                {
                    // ⚠️ 界面不是管理员 → **提权再试一次**。
                    //    以前到这里就结束了（只在日志里留一行"需要管理员权限"），
                    //    什么都没做 → 用户看到的就是"点了没反应"。
                    AppendLog(Loc.Get("Main_Log_ServiceNeedAdmin", r.Message));
                    var er = await ServiceInstaller.StartServiceElevatedAsync();
                    ReportServiceControl(er, Loc.Get("Main_Log_ServiceStarted"));
                }
                else
                {
                    AppendLog(Loc.Get("Main_Log_ServiceStartFailed", r.Message));
                    _tray?.ShowBalloon(Loc.Get("Main_Log_ServiceStartFailed", r.Message), true);
                }
            }
            else
            {
                // ⚠️ 不在这里清「失败恢复」动作 —— 界面进程没有那个权限
                //    （普通用户改不了服务的失败恢复配置）。是**服务自己**在停止时清的
                //    （见 ScreenLinkWorker.StopAsync）。
                var (code, output) = RunScVerbose("stop " + ServiceInstaller.ServiceName);
                if (code == 0)
                {
                    AppendLog(Loc.Get("Main_Log_ServiceStopped"));
                    _tray?.ShowBalloon(Loc.Get("Main_Log_ServiceStopped"));
                }
                else if (code == 5)
                {
                    // ⚠️ 退出码 5 = "拒绝访问" = 界面进程不是管理员。
                    //    以前到这里就结束了：只在日志里留一行"停止失败"，
                    //    托盘那边一点反馈都没有 → 用户看到的就是"点了没反应"。
                    AppendLog(Loc.Get("Main_Log_ServiceNeedAdmin", output));
                    var er = await ServiceInstaller.StopServiceElevatedAsync();
                    ReportServiceControl(er, Loc.Get("Main_Log_ServiceStopped"));
                }
                else
                {
                    AppendLog(Loc.Get("Main_Log_ServiceStopFailed", code, output));
                    _tray?.ShowBalloon(Loc.Get("Main_Log_ServiceStopFailed", code, output), true);
                }
            }

            ServiceRunningFresh();
            _tray?.SetServiceRunning(ServiceRunning());
            RefreshServiceDependentUi();
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_ServiceOpFailed", ex.Message));
            _tray?.ShowBalloon(Loc.Get("Main_Log_ServiceOpFailed", ex.Message), true);
        }
    }

    /// <summary>
    /// 提权子进程（启动 / 停止服务）的结果 → 日志 + **托盘气泡**。
    ///
    /// ⚠️ 气泡是必须的：托盘模式下主窗口是隐藏的，用户看不到日志区 ——
    ///    没有气泡的话，他点完菜单只能"猜有没有生效"。
    /// </summary>
    private void ReportServiceControl(ServiceInstaller.InstallResult result, string okText)
    {
        if (result.Success)
        {
            AppendLog(okText);
            _tray?.ShowBalloon(okText);
        }
        else
        {
            string msg = result.Message.Length > 0 ? result.Message : Loc.Get("Svc_Err_Failed");
            AppendLog(msg);
            _tray?.ShowBalloon(msg, true);
        }
    }

    private static void RunSc(string args) => RunScVerbose(args);

    /// <summary>执行 sc 命令并返回退出码 + 输出（用于判断成功/失败）。</summary>
    private static (int ExitCode, string Output) RunScVerbose(string args)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p is null) return (-1, Loc.Get("Main_Log_ScStartFailed"));

            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            return (p.ExitCode, (stdout + " " + stderr).Trim());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    /// <summary>ScreenLink 服务是否在跑。</summary>
    private static bool ServiceRunning() => ServiceInstaller.IsRunning();

    /// <summary>
    /// <see cref="ServiceRunning"/> 的缓存版本。
    ///
    /// ⚠️ 必须缓存：<see cref="ServiceInstaller.IsRunning"/> 内部是**启动一个
    ///    `sc query` 子进程**再读输出。原来只在"服务状态变了"时调，无所谓；
    ///    现在 2 秒一轮的状态刷新也要问它 —— 每 2 秒起一个进程是纯粹的浪费
    ///    （而且 `sc` 在低配机器上要 20~30 ms）。缓存 10 秒足够：服务起停
    ///    是用户手动操作，晚 10 秒反映到这一行上没人会察觉。
    /// </summary>
    private static bool ServiceRunningCached()
    {
        var now = DateTime.UtcNow;
        if (now - _serviceRunningAt < TimeSpan.FromSeconds(10)) return _serviceRunningValue;
        _serviceRunningAt = now;
        _serviceRunningValue = ServiceRunning();
        return _serviceRunningValue;
    }

    /// <summary>强制重新问一次服务状态，并把缓存刷新到最新。</summary>
    private static bool ServiceRunningFresh()
    {
        _serviceRunningAt = DateTime.UtcNow;
        _serviceRunningValue = ServiceRunning();
        return _serviceRunningValue;
    }

    private static DateTime _serviceRunningAt = DateTime.MinValue;
    private static bool _serviceRunningValue;

    /// <summary>界面当前反映的服务运行状态（用来发现"服务被别人启动/停止了"）。</summary>
    private bool _serviceRunningShown = true;

    /// <summary>
    /// 日志目录（与服务端一致）。
    ///
    /// 直接读配置文件，不走 ServiceOptions（那边在这个工程里同名有二义）。
    /// ⚠️ 实际解析已挪到 Core 的 <see cref="Core.Diagnostics.LogPaths"/> ——
    ///    以前服务 / 代理 / 界面各有一份实现，「打开日志目录」按钮可能打开
    ///    另一个地方（用户会以为日志没写）。
    /// </summary>
    private static string LogDirectory() => Core.Diagnostics.LogPaths.Directory;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 窗口图标也用 android.png（和任务栏托盘图标同一张图）
        TryApplyIconFromPng();

        // 开机自启（--tray）：只留托盘图标，窗口不弹出来
        if (App.StartInTray)
        {
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
        }
    }

    /// <summary>
    /// 设置窗口图标 + 顶栏的小图标。
    ///
    /// 图标来自 <c>ScreenLink.Windows.Core</c> 里嵌入的 <c>screenlink.png</c>，
    /// 不再依赖"在磁盘上找 android.png"—— 换发布目录就找不到的问题已经没有了。
    /// </summary>
    private void TryApplyIconFromPng()
    {
        try
        {
            var img = WindowIconSource.Load();
            if (img is null) return;

            Icon = img;

            if (AppIcon is not null) AppIcon.Source = img;
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_IconFailed", ex.Message));
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  界面语言（顶栏下拉框）
    // ══════════════════════════════════════════════════════════════

    /// <summary>下拉框已经填好了 —— 填的时候触发的 SelectionChanged 不算用户操作。</summary>
    private bool _langComboReady;

    private void InitLanguageCombo()
    {
        try
        {
            _langComboReady = false;
            LanguageCombo.ItemsSource = Loc.AvailableLanguages;
            LanguageCombo.DisplayMemberPath = nameof(LanguageOption.DisplayName);
            SelectLanguageItem(Loc.Preference);
        }
        finally
        {
            _langComboReady = true;
        }

        // 「跟随系统」这一项的文案本身也要跟着语言变 → 切换后重建一次列表
        Loc.LanguageChanged += OnLocLanguageChanged;
    }

    private void OnLocLanguageChanged(object? sender, EventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            _langComboReady = false;
            try
            {
                // 先清空再填：DisplayName 不是通知属性，重建 ItemsSource 才会重新取值
                LanguageCombo.ItemsSource = null;
                LanguageCombo.ItemsSource = Loc.AvailableLanguages;
                LanguageCombo.DisplayMemberPath = nameof(LanguageOption.DisplayName);
                SelectLanguageItem(Loc.Preference);
            }
            finally
            {
                _langComboReady = true;
            }
        });
    }

    private void SelectLanguageItem(string code)
    {
        foreach (var item in Loc.AvailableLanguages)
        {
            if (string.Equals(item.Code, code, StringComparison.OrdinalIgnoreCase))
            {
                LanguageCombo.SelectedItem = item;
                return;
            }
        }
        LanguageCombo.SelectedIndex = 0;
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_langComboReady) return;
        if (LanguageCombo.SelectedItem is not LanguageOption opt) return;
        if (string.Equals(opt.Code, Loc.Preference, StringComparison.OrdinalIgnoreCase)) return;

        // 立即生效（Loc 的索引器绑定会自动刷新所有 {loc:Loc Key=...}）+ 写进用户配置
        Loc.SetLanguage(opt.Code);
    }

    // ══════════════════════════════════════════════════════════════
    //  语言切换：重建动态列表 + 重新上屏"按 key 存着的"文案
    //
    //  ⚠️ 这里**只管主窗口自己的东西**，语言下拉框由 OnLocLanguageChanged 负责。
    //
    //  两类文案要处理：
    //    1) 不是绑定的**动态列表**（下拉框项、页签按钮）→ 必须重建；
    //    2) 代码里按 key 拼出来的**状态文案**（状态胶囊、主按钮、设备行…）
    //       → 记下 key，切换时按新语言重新上屏。
    // ══════════════════════════════════════════════════════════════

    /// <summary>Loc.LanguageChanged 只订阅一次（Loaded 可能触发多次）。</summary>
    private bool _locHooked;

    private void OnMainLanguageChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded) return;

        Dispatcher.Invoke(() =>
        {
            // 重建期间不能让 SelectionChanged 触发保存 / 套用
            bool prev = _uiReady;
            _uiReady = false;
            try
            {
                RebuildPresetCombo();
                RebuildMaxResCombo();
                RebuildSecondaryResolutionItems();
                RebuildComboItems(EncoderCombo, EncoderOptions);
                RebuildComboItems(RateControlCombo, RateControlOptions);
                RebuildComboItems(LinkModeCombo, LinkModeOptions);
                InitDisplayCombo((DisplayCombo?.SelectedItem as DisplayChoice)?.Index);
                RebuildDisplayModeItems();
                BuildBookTabs();
            }
            finally
            {
                _uiReady = prev;
            }

            // 文案（不是列表）—— 有几个方法要求 _uiReady 为 true，所以放在恢复之后
            UpdatePresetHint();
            UpdateMaxResHint();
            UpdateEncoderHint();
            UpdateLinkModeUi();
            UpdateSourceHint();
            // 虚拟 HID 卡片的文案 / 按钮是从 Loc 拿的字符串（不是绑定）→
            // 必须清掉那次"文案没变就不重写"的缓存，否则切语言后按钮还是旧语言。
            _hidButtonKey = "";
            UpdateVirtualHidUi();
            UpdateExtendDisplayUi(_lastHealth);
            ApplyStatusPill();
            ApplyStatusText();
            ApplyToggleTexts();
            ApplyDeviceTexts();
            ApplyDisplayModeHint();
            ApplyWifiHint();
            // 共享目录的行是代码建出来的（每行一个「移除」按钮），不是绑定 → 要重画
            RefreshShareListUi();
            // 配对码的说明文字也是代码里按 key 取出来的 → 重上一次屏
            RefreshPairingUi();
            ApplyLogCollapsed();
            UpdateLogLastLine();
            UpdateBookTabHighlight();
            UpdateOverviewUi();
            // 「运行状态」里那些 2 秒轮询出来的行（链路/分辨率/编码器/会话/帧率…）
            // 也顺手刷一次，不然要等下一轮轮询才换语言
            RefreshRemoteStatus();
            ApplyTrayStatus();
            ApplyCommandTexts();
        });
    }

    /// <summary>
    /// 快捷键命令的显示文字。
    ///
    /// ⚠️ <see cref="RoutedUICommand.Text"/> 是普通 CLR 属性（不是 DependencyProperty），
    ///    XAML 里写 <c>{loc:Loc Key=...}</c> 会在运行时抛 XamlParseException ——
    ///    所以只能在这里手工刷（切换语言时也要再刷一次）。
    /// </summary>
    private void ApplyCommandTexts()
    {
        if (Resources["RefreshDevicesCommand"] is System.Windows.Input.RoutedUICommand refresh)
            refresh.Text = Loc.Get("Main_Cmd_RefreshDevices");
        if (Resources["ToggleLogCommand"] is System.Windows.Input.RoutedUICommand toggleLog)
            toggleLog.Text = Loc.Get("Main_Cmd_ToggleLog");
    }

    // ---------- 按 key 存着的状态文案 ----------

    /// <summary>「运行状态 → 连接」那一行的文案 key。</summary>
    private string _statusTextKey = "Main_Status_NotConnected";

    private void SetStatusText(string key)
    {
        _statusTextKey = key;
        ApplyStatusText();
    }

    /// <summary>
    /// 按 <see cref="_statusTextKey"/> 上屏「连接」那一行。
    ///
    /// ⚠️ 断开原因**不进这一行**：那是个 60px 左右的窄列，写
    ///    「未连接 · 平板断开了连接（退出 App 或网络中断）」会被撑成 4 行、
    ///    整张卡顶高、右列直接出滚动条（实测两次）。原因放在下面的提示框里。
    /// </summary>
    private void ApplyStatusText() => SetText(StatusText, Loc.Get(_statusTextKey));

    /// <summary>主按钮的文案 key + 悬停提示 key（null = 没有提示）。</summary>
    private string _toggleContentKey = "Main_Btn_StartAuto";
    private string? _toggleTipKey;

    private void SetToggleTexts(string contentKey, string? tipKey)
    {
        _toggleContentKey = contentKey;
        _toggleTipKey = tipKey;
        ApplyToggleTexts();
    }

    /// <summary>
    /// 主按钮能不能点。
    ///
    /// ⚠️ 以前这个按钮**永远点不了**：六处状态分支全都写 <c>IsEnabled = false</c>，
    ///    全仓库从来没有一处写成 true（<c>git log -S "ToggleButton.IsEnabled = true"</c>
    ///    一条记录都没有）。于是 <see cref="OnToggle"/> 里那三段
    ///    「未安装→装 / 装了没跑→起 / 跑了→提示交给服务」的逻辑成了彻头彻尾的死代码，
    ///    用户看到一个蓝色大按钮，点它什么都不会发生。
    ///
    /// 现在按状态决定：
    ///   * 服务**未安装** → 可点（点它进安装流程）—— 这是用户唯一能自救的入口
    ///   * 服务**装了但没跑** → 可点（点它启动服务）
    ///   * 服务**正在跑（已接管）** → 不可点（界面自己推流会和 Agent 抢设备/
    ///     抢 5000 端口，必须由服务独占），但**换成中性样式 + 说明原因**，
    ///     别让人对着一个看起来能点的蓝按钮乱猜
    /// </summary>
    private void SetToggleState(bool enabled)
    {
        if (ToggleButton is null) return;
        ToggleButton.IsEnabled = enabled;
        ToggleButton.Style = (Style)FindResource(enabled ? "PrimaryButton" : "NeutralButton");
    }

    private void ApplyToggleTexts()
    {
        if (ToggleButton is null) return;
        ToggleButton.Content = Loc.Get(_toggleContentKey);
        ToggleButton.ToolTip = _toggleTipKey is null ? null : Loc.Get(_toggleTipKey);
    }

    /// <summary>
    /// 「设备」卡的两行：key 为 null 表示那是**设备数据**（名字 / 序列号 / 异常文本），
    /// 不翻译，原样上屏。
    /// </summary>
    private string? _deviceTextKey = "Main_Device_Detecting";
    private string? _deviceTextLiteral;
    private string? _adbTextKey;
    private string? _adbTextLiteral;
    private int _adbTextArg;

    /// <summary>
    /// 副标题是「型号 · 序列号」—— 序列号前面那个词要翻译，所以记住设备本身，
    /// 切换语言时在 <see cref="ApplyDeviceTexts"/> 里重算（否则会留着旧语言的词）。
    /// </summary>
    private AdbTunnel.AdbDeviceInfo? _deviceForDetail;

    private void SetDeviceTexts(string? deviceKey, string? deviceLiteral, string? adbKey, string? adbLiteral, int adbArg = 0)
    {
        _deviceForDetail = null;
        _deviceTextKey = deviceKey;
        _deviceTextLiteral = deviceLiteral;
        _adbTextKey = adbKey;
        _adbTextLiteral = adbLiteral;
        _adbTextArg = adbArg;
        ApplyDeviceTexts();
    }

    private void SetDeviceTexts(string deviceKey, string adbKey)
        => SetDeviceTexts(deviceKey, null, adbKey, null, 0);

    private void SetDeviceTextLiteral(string name)
    {
        _deviceForDetail = null;
        _deviceTextKey = null;
        _deviceTextLiteral = name;
        ApplyDeviceTexts();
    }

    /// <summary>「设备」卡：标题 = 设备名，副标题 = 型号 · 序列号（都会随语言刷新）。</summary>
    private void SetDeviceTexts(AdbTunnel.AdbDeviceInfo device)
    {
        _deviceForDetail = device;
        _deviceTextKey = null;
        _deviceTextLiteral = device.DisplayName;
        _adbTextKey = null;
        _adbTextLiteral = null;
        _adbTextArg = 0;
        ApplyDeviceTexts();
    }

    /// <summary>
    /// 副标题：型号 · 序列号。
    ///
    /// ⚠️ 不用 <c>AdbDeviceInfo.Detail</c> —— 那个把「序列号」三个字**写死成中文**了
    ///    （Core 是服务 / 代理 / 界面共用的，没有多语言），英文界面下会露出中文。
    /// </summary>
    private static string BuildDeviceDetail(AdbTunnel.AdbDeviceInfo d)
    {
        var parts = new List<string>();
        if (d.Model.Length > 0 && d.Model != d.DisplayName) parts.Add(d.Model);
        if (d.Serial.Length > 0) parts.Add(Loc.Get("Main_Device_Serial", d.Serial));
        return string.Join(" · ", parts);
    }

    private void ApplyDeviceTexts()
    {
        // 语言可能变了 → 副标题按当前语言重算
        if (_deviceForDetail is not null && _adbTextKey is null)
            _adbTextLiteral = BuildDeviceDetail(_deviceForDetail);

        SetText(DeviceText, _deviceTextKey is null ? _deviceTextLiteral ?? "" : Loc.Get(_deviceTextKey));
        SetText(AdbText, _adbTextKey is null ? _adbTextLiteral ?? "" : Loc.Get(_adbTextKey, _adbTextArg));
    }

    /// <summary>「物理屏」下面的说明（key + 参数，切换语言时重新上屏）。</summary>
    private string _displayModeHintKey = "";
    private object?[] _displayModeHintArgs = Array.Empty<object?>();

    private void SetDisplayModeHint(string key, params object?[] args)
    {
        _displayModeHintKey = key;
        _displayModeHintArgs = args;
        ApplyDisplayModeHint();
    }

    private void ApplyDisplayModeHint()
    {
        if (DisplayModeHint is null) return;
        SetText(DisplayModeHint, _displayModeHintKey.Length == 0
            ? ""
            : Loc.Get(_displayModeHintKey, _displayModeHintArgs));
    }

    /// <summary>WiFi 地址下面的提示（key + 参数，切换语言时重新上屏）。</summary>
    private string _wifiHintKey = "";
    private object?[] _wifiHintArgs = Array.Empty<object?>();

    private void SetWifiHint(string key, params object?[] args)
    {
        _wifiHintKey = key;
        _wifiHintArgs = args;
        ApplyWifiHint();
    }

    private void ApplyWifiHint()
    {
        if (WifiHint is null) return;
        SetText(WifiHint, _wifiHintKey.Length == 0 ? "" : Loc.Get(_wifiHintKey, _wifiHintArgs));
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _uiReady = true;

        // 语言下拉框（放最前面：切换语言后后面那些靠绑定刷新的文案会一起变）
        InitLanguageCombo();

        // 下拉框项 / 页签按钮不是绑定 → 切换语言时要自己重建（只订阅一次）
        if (!_locHooked)
        {
            _locHooked = true;
            Loc.LanguageChanged += OnMainLanguageChanged;
        }

        ApplyCommandTexts();
        SetupTray();

        // 分辨率上限下拉框（要在 _uiReady 之后填，否则会误触发一次 OnMaxResChanged）
        _uiReady = false;
        InitMaxResCombo();
        InitEncoderCombos();
        InitLinkModeCombo();
        // 显示器下拉框（主屏 / 副屏）—— 必须在 ReloadOptionsFromDisk() **之前**填好，
        // 否则 ApplyOptionsToUi 找不到对应项，已保存的副屏选择会被覆盖成主屏。
        InitDisplayCombo();
        _uiReady = true;

        // 设置以**磁盘上的配置文件**为准（服务和代理读的是同一个文件）
        ReloadOptionsFromDisk();

        _ = RefreshDevicesAsync();
        _ = RefreshWindowsAsync();
        UpdateFpsText();
        UpdateBitrateText();
        UpdateSourceHint();

        // 画质预设下拉框（要放在滑块套用完之后，否则会被初始值覆盖）
        InitPresetCombo();
        UpdatePresetSelection();

        // 副屏分辨率下拉框（清晰度的上限）
        _uiReady = false;
        RebuildSecondaryResolutionItems();
        _uiReady = true;
        UpdateSecondaryResolutionHint();

        // 日志区默认折叠（标题栏上显示最后一条日志）
        ApplyLogCollapsed();

        // 书：页签 + 每页的旋转；默认停在第 1 页（当前配置总览）
        InitBook();
        ShowBookPageImmediate(0);

        // 虚拟 HID 驱动与扩展副屏状态
        UpdateVirtualHidUi();
        UpdateExtendDisplayUi(_lastHealth);

        // ─────────────────────────────────────────────────────────────
        // 服务判定 —— 这是整个程序的启动主流程
        //
        // 服务是**必需**的：只有它在 Session 0 常驻，才能在用户登录后
        // 自动把 Agent 拉到交互式会话里推流、并支持开机自启。
        // 没有服务时界面自己推流只是「救急」，关掉窗口就断，不能当正常用法。
        //
        // 所以：
        //   未安装 → 弹安装确认窗口（列出服务名/路径/日志目录），装完再继续
        //   已安装未运行 → 提示并引导启动
        //   运行中 → 本窗口只当控制面板
        // ─────────────────────────────────────────────────────────────
        if (!ServiceInstaller.IsInstalled())
        {
            AppendLog(Loc.Get("Main_Log_ServiceMissing"));
            SetStatusPill("Main_Pill_NeedInstall", StatusKind.Busy);
            SetToggleTexts("Main_Btn_InstallServiceFirst", null);
            // 未安装时按钮**可点**：点了就走下面的安装流程（这是用户唯一能自救的入口）
            SetToggleState(true);

            // ─────────────────────────────────────────────────────
            // 「以后不再询问」：用户勾过之后就别再弹确认窗口，
            // 直接装（仍然会弹 UAC —— 那是系统级的，跳不过）。
            //
            // ⚠️ 以前这个标记**只写不读**：安装窗口的勾选框会把它存进注册表，
            //    但启动流程从来不查 —— 用户勾了「以后不再询问（自动安装）」，
            //    下次启动照样弹一个确认窗口，等于这个勾选框完全没有作用。
            //
            // ⚠️ 自动装失败要**恢复成每次询问**：否则用户每次启动都静默失败一次、
            //    连安装窗口都看不到，只剩一行日志 —— 那是更难查的状态。
            // ─────────────────────────────────────────────────────
            if (ServiceInstaller.SkipPrompt)
            {
                bool installed = await AutoInstallServiceAsync();
                if (!installed)
                {
                    if (App.StartInTray) Hide();
                    StartStatusPolling();
                    return;
                }
            }
            else
            {
                // 装完之后重新跑一遍启动流程（装好了就别再问）
                bool installed = ShowServiceSetup();
                if (!installed)
                {
                    AppendLog(Loc.Get("Main_Log_ServiceNotInstalledRetry"));
                    if (App.StartInTray) Hide();
                    StartStatusPolling();
                    return;
                }
            }
        }

        if (ServiceRunning())
        {
            AppendLog(Loc.Get("Main_Log_ServiceRunningPanel"));
            SetStatusText("Main_Status_ServiceRunning");
            SetToggleTexts("Main_Btn_ServiceTakesOver", "Main_Tip_ServicePanel");

            // 服务正在跑 → 推流由它独占，界面**不该**再点出一个第二条推流链路
            // （会和 Agent 抢同一个 USB 隧道 / 监听的 5000 端口）。
            // 但必须换成中性样式：禁用的蓝色按钮看着仍然像能点（这里是唯一
            // 真该禁用的状态，另外两种状态都可点，见 SetToggleState 的注释）。
            SetToggleState(false);

            // 顶栏状态胶囊也要跟着变（不然胶囊写着"未连接"、下面写着"服务运行中"）
            SetStatusPill("Main_Pill_ServiceControl", StatusKind.Service);

            // 把代理/服务的日志读进来 —— 双击托盘图标进来就是为了看这个
            LoadServiceLogs();
        }
        else
        {
            // 服务装了但没跑（被手动停了 / 启动失败）→ 引导用户启动，
            // ⚠️ 不能让界面自己抢着推流：那会出现两个推流进程抢同一台设备。
            AppendLog(Loc.Get("Main_Log_ServiceStoppedHint"));
            SetStatusText("Main_Status_ServiceNotRunning");
            SetToggleTexts("Main_Btn_StartService", "Main_Tip_StartService");
            // 按钮**可点**：点了就真的去启动服务（见 OnToggle）。
            // 文案已经写成「请启动服务」，如果这里还禁用，那这句话就是纯摆设。
            SetToggleState(true);
            SetStatusPill("Main_Pill_ServiceNotRunning", StatusKind.Busy);
        }

        if (App.StartInTray) Hide();

        // --file-transfer 启动（快捷方式）：主窗口照旧留在托盘，直接把文件传递窗口开出来
        if (App.StartWithFileTransfer) ShowFileTransferCore();

        StartStatusPolling();
    }

    /// <summary>当前打开的「安装服务」确认窗口（null = 没开）。用来防止叠出第二个。</summary>
    private ServiceSetupWindow? _setupWindow;

    // ---------- 虚拟 HID 驱动按钮的状态缓存 ----------
    //
    // ⚠️ 必须缓存：UpdateVirtualHidUi 每 2 秒跑一次（见 hidTimer），
    //    每次都写 Content / Style 会让按钮闪、也会打断用户正在点的动作。
    //    只在这两个值真的变了的时候才改控件（和 SetText 是同一套思路）。

    /// <summary>上一次写进「安装驱动」按钮的资源 key（"" = 强制下次重算）。</summary>
    private string _hidButtonKey = "";

    /// <summary>上一次给「安装驱动」按钮用的样式 key（PrimaryButton / NeutralButton）。
    /// 和 <see cref="_hidButtonKey"/> 分开记：安装完成的路径里 IsEnabled 已经是 false，
    /// 拿 IsEnabled 判断"样式要不要换"会跳过刷新（"已安装"显示成蓝色可点 = 踩过）。</summary>
    private string _hidButtonStyle = "";

    /// <summary>上一次「卸载」按钮的可见状态。</summary>
    private bool _hidRemoveVisible;

    /// <summary>
    /// 弹出「安装服务」确认窗口，返回是否装好了。
    ///
    /// 为什么弹窗口而不是直接装：装服务要写系统、要管理员权限，
    /// 用户有权先看清楚装的是什么（服务名、装到哪、日志写哪）。
    /// </summary>
    private bool ShowServiceSetup()
    {
        // ⚠️ 已经在弹一个了就别再弹第二个：
        //    启动流程会弹一次，用户再点主按钮又会弹一次 ——
        //    结果是两个一模一样的模态窗口叠着（实测踩到）。
        if (_setupWindow is not null)
        {
            _setupWindow.Activate();
            return false;
        }

        var win = new ServiceSetupWindow { Owner = App.StartInTray ? null : this };
        _setupWindow = win;
        bool ok;
        try
        {
            ok = win.ShowDialog() == true;
        }
        finally
        {
            _setupWindow = null;
        }

        if (ok)
        {
            AppendLog(Loc.Get("Main_Log_ServiceInstalled"));
            RefreshServiceDependentUi();
        }
        return ok;
    }

    /// <summary>
    /// 用户勾过「以后不再询问」时的自动安装：**不弹确认窗口**，直接装。
    ///
    /// 仍然会弹 UAC —— 装服务必须提权，那是系统行为，跳不过
    /// （<see cref="ServiceInstaller.InstallAsync"/> 里没提权就拉起 runas 子进程）。
    ///
    /// 失败时必须**清掉那个标记**：否则用户每次启动都静默失败一次、
    /// 连安装窗口都看不到（只剩一行日志），比"每次问一次"更糟。
    /// </summary>
    private async Task<bool> AutoInstallServiceAsync()
    {
        // 程序目录不完整时根本没得装 —— 直接恢复成"每次询问"，
        // 让用户下次能看到安装窗口里的具体缺什么。
        string serviceExe = Path.Combine(AppContext.BaseDirectory.TrimEnd('\\'), "ScreenLink.Service.exe");
        if (!File.Exists(serviceExe))
        {
            AppendLog(Loc.Get("Main_Log_AutoInstallNoExe"));
            ServiceInstaller.SkipPrompt = false;
            return false;
        }

        AppendLog(Loc.Get("Main_Log_AutoInstallStart"));
        try
        {
            // ⚠️ 不能用 .GetAwaiter().GetResult()：安装要几十秒（UAC + sc 几次），
            //    同步等待会把 UI 线程卡死 —— 窗口白掉、进度一行都刷不出来。
            var progress = new Progress<string>(AppendLog);
            var result = await ServiceInstaller.InstallAsync(progress);

            // ⚠️ 装好了还得**真的在跑**才算成功：sc create 成功、start 失败的话
            //    IsInstalled() 也是 true，但用户什么都投不了。
            if (result.Success && ServiceInstaller.IsInstalled())
            {
                AppendLog(Loc.Get("Main_Log_ServiceInstalled"));
                RefreshServiceDependentUi();
                return true;
            }

            AppendLog(Loc.Get("Main_Log_AutoInstallFailed", result.Message));
            ServiceInstaller.SkipPrompt = false;
            return false;
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_AutoInstallFailed", ex.Message));
            ServiceInstaller.SkipPrompt = false;
            return false;
        }
    }

    /// <summary>服务状态变了之后，把主按钮/胶囊/托盘同步一遍。</summary>
    private void RefreshServiceDependentUi()
    {
        bool running = ServiceRunning();
        _serviceRunningShown = running;
        _tray?.SetServiceRunning(running);
        ApplyTrayStatus();

        if (!ServiceInstaller.IsInstalled())
        {
            SetToggleTexts("Main_Btn_InstallServiceFirst", null);
            SetToggleState(true);
            SetStatusPill("Main_Pill_NeedInstall", StatusKind.Busy);
            return;
        }

        if (running)
        {
            SetToggleTexts("Main_Btn_ServiceTakesOver", "Main_Tip_ServicePanel");
            SetToggleState(false);
            SetStatusText("Main_Status_ServiceRunning");
            SetStatusPill("Main_Pill_ServiceControl", StatusKind.Service);
        }
        else
        {
            SetToggleTexts("Main_Btn_StartService", "Main_Tip_StartService");
            SetToggleState(true);
            SetStatusText("Main_Status_ServiceNotRunning");
            SetStatusPill("Main_Pill_ServiceNotRunning", StatusKind.Busy);
        }
    }

    /// <summary>
    /// 定时刷新"运行状态"里的实时数据。
    ///
    /// 为什么要轮询：推流通常是**代理**（服务拉起的那个进程）在做，
    /// 本窗口自己的 runner 是空的 —— 不轮询的话右边一排都是"—"，
    /// 用户根本看不出投屏有没有在跑。
    ///
    /// 代理每 10 秒把统计写进 health 文件（SessionCatalog.WriteHealth），
    /// 这里每 2 秒读一次（比代理的写入频率高，读到旧值也无所谓）。
    /// </summary>
    /// <summary>
    /// 「扩展副屏 / 转成主屏」按钮的**待办状态**。
    ///
    /// * null      —— 没有待办，按钮按当前状态显示对应功能；
    /// * "extend"  —— 正在切到扩展副屏；
    /// * "primary" —— 正在收回扩展（转成主屏）。
    ///
    /// ⚠️ 待办期间按钮**保持禁用**：切换要几秒（可能要重启虚拟屏设备节点），
    /// 这期间再点一下就会和上一次操作打架（flag 互相覆盖、状态错乱）。
    /// 等健康文件确认了新状态，才重新启用、并把按钮换成**另一个功能**。
    /// </summary>
    private string? _pendingExtendAction;

    /// <summary>挂上待办的时刻（超时了就放弃待办，别让按钮永远灰着）。</summary>
    private DateTime _pendingExtendActionAt = DateTime.MinValue;

    /// <summary>待办最多等这么久（秒）—— 超过就认为切换没成功，恢复按钮。</summary>
    private const int ExtendActionTimeoutSeconds = 45;

    /// <summary>上次从健康文件看到的显示器列表（用来判断要不要刷新下拉）。</summary>
    private string _lastHealthDisplaysKey = "";

    /// <summary>
    /// 代理会话的显示器几何信息（`agent-health.txt` 的 `Displays`）。
    ///
    /// ⚠️ `BuildTarget()` 建采集目标时**必须用这份**，不能用
    ///    `ScreenCapture.ListDisplays()` —— 后者列的是**界面进程所在会话**
    ///    的显示器，而采集发生在代理会话（常常不是同一个会话）。
    /// </summary>
    private List<ScreenLink.Windows.Core.Configuration.SessionCatalog.HealthDisplay> _healthDisplays = new();

    private void StartStatusPolling()
    {
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        timer.Tick += (_, _) =>
        {
            RefreshRemoteStatus();
            // ⚠️ 别的进程（代理 / 服务 / cfgtool）改了配置 → 界面刷新控件。
            //    否则界面会拿着旧值把用户的设置写回去（2026-12-25 实测踩过）。
            try { ReloadIfConfigChangedOnDisk(); } catch { }
        };
        timer.Start();

        // 虚拟 HID 的状态单独慢一点刷新 —— 探测一次要枚举 HID 设备，
        // 2 秒一次太频繁了。驱动装上后 10 秒内就能看到状态变化。
        var hidTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(10),
        };
        hidTimer.Tick += (_, _) => UpdateVirtualHidUi();
        hidTimer.Start();
    }

    /// <summary>从代理写的 health 文件里取实时状态。</summary>
    private void RefreshRemoteStatus()
    {
        // ⚠️ 服务是**别的进程/别的入口**拉起来的（托盘菜单、services.msc、
        //    安装器、或者本窗口启动之后才 Start-Service）—— 而
        //    `RefreshServiceDependentUi` 只在窗口创建 / 链路状态变化时调。
        //    结果就是：服务已经在跑了，主窗口还写着「服务未运行」、
        //    按钮还是置灰的「请启动服务」，用户以为程序坏了（实测踩到）。
        //    所以 2 秒轮询里顺带比对一次服务状态，变了才重刷。
        //
        // ⚠️ 用**缓存版**：真问一次要起 `sc query` 子进程，每 2 秒一次太浪费。
        //    缓存 10 秒 → 服务起停最多 10 秒反映到界面上，够用。
        if (ServiceRunningCached() != _serviceRunningShown)
        {
            RefreshServiceDependentUi();
        }

        // 本窗口自己也在推流 → 用自己的数据（更准）。
        // 但「链路」这一行得自己填 —— 否则用户在本窗口推流时永远看不到走的是 USB 还是 WiFi。
        if (_runner is not null)
        {
            if (TransportText is not null)
            {
                SetText(TransportText, _runner.ActiveTransport switch
                {
                    "usb" => Loc.Get("Main_Transport_Usb"),
                    "wifi" => Loc.Get("Main_Transport_Wifi"),
                    _ => "—",
                });
            }
            SetText(TouchReturnText, _runner.TouchReturn ? Loc.Get("Main_On") : Loc.Get("Main_Off"));

            // 本窗口自己推流时也要显示断开原因（以前只看代理写的健康文件）
            ShowDisconnectReason(_runner.IsLinkConnected,
                _runner.LastDisconnectKind.ToString(), _runner.LastDisconnectReason);
            return;
        }

        // 本窗口没在推流（服务在推）时，触摸回传开关的状态要从**配置**里读 ——
        // 否则这一栏永远是"—"，用户以为功能没开。
        try
        {
            var cfg = ScreenLink.Windows.Core.Configuration.OptionsStore.Load();
            SetText(TouchReturnText, cfg.TouchReturn ? Loc.Get("Main_On") : Loc.Get("Main_Off"));
        }
        catch { /* 读配置失败就算了，状态栏不是关键路径 */ }

        try
        {
            var health = ScreenLink.Windows.Core.Configuration.SessionCatalog.ReadHealth(15_000);
            _lastHealth = health;
            if (health is null)
            {
                if (!healthStale)
                {
                    healthStale = true;
                    UpdateExtendDisplayUi(null);
                    // 代理都不在了 → 没有"断开原因"可显示（它写不出来了）。
                    // 提示框必须收起来，否则会一直挂着一条早就不成立的故障说明。
                    if (DisconnectWarnBox is not null)
                        DisconnectWarnBox.Visibility = Visibility.Collapsed;
                    if (_trayLinkState != TrayLinkState.Unknown)
                    {
                        _trayLinkState = TrayLinkState.Unknown;
                        _trayDisconnectReason = "";
                        ApplyTrayStatus();
                    }
                    SetText(ResolutionText, "—");
                    SetText(EncoderText, "—");
                    SetText(SessionText, "—");
                    SetText(PeerText, "—");
                    SetText(PeerNameText, "—");
                    SetText(TransportText, "—");
                    SetText(TouchReturnText, "—");
                    if (DisplayModeText is not null) SetText(DisplayModeText, "—");

                    // 代理没了 → 「已连接」也不再成立，退回「等待设备…」
                    // （服务没跑时 RefreshServiceDependentUi 写的文案不能被覆盖）
                    if (ServiceRunningCached() && _statusTextKey == "Main_Status_Connected")
                        SetStatusText("Main_Status_WaitingDevice");
                    else
                        ApplyStatusText();
                }
                return;
            }

            healthStale = false;

            RefreshDisplayModeUi(health);

            // ⚠️ 显示器列表变化时**刷新下拉框** ——
            //    代理会话里插拔了显示器 / 用户点了「扫描」/ 切了扩展模式之后，
            //    新的列表会写进健康文件；这里检测到就重建下拉，
            //    否则用户看到的还是旧列表（P1 的另一半）。
            string displaysKey = string.Join("|", health.Displays.Select(d =>
                $"{d.Index}:{d.Width}x{d.Height}:{d.IsPrimary}:{d.DeviceString}"));
            if (displaysKey != _lastHealthDisplaysKey)
            {
                _lastHealthDisplaysKey = displaysKey;
                if (health.Displays.Count > 0 && DisplayCombo is not null)
                {
                    // 若用户还没手工改过下拉框，优先恢复配置文件里保存的副屏选择
                    int? preserve = _displayTouched
                        ? (DisplayCombo.SelectedItem as DisplayChoice)?.Index
                        : (_savedDisplayIndex >= 0 ? _savedDisplayIndex : (DisplayCombo.SelectedItem as DisplayChoice)?.Index);

                    bool prevReady = _uiReady;
                    _uiReady = false;
                    try { InitDisplayCombo(preserve, _displayTouched ? null : _savedDisplayName); }
                    finally { _uiReady = prevReady; }
                }
            }

            UpdateExtendDisplayUi(health);

            // ─────────────────────────────────────────────────────────────
            // 「停在登录界面，点不动」警告
            //
            // ⚠️ 判断依据必须是**实测注入结果**，不能只看"是不是安全桌面"：
            //    旧实现是 `OnSecureDesktop && !HidAvailable`，
            //    但 2026-12-06 实测这台机器在登录界面上 SendInput 照样生效
            //    （光标跟到请求位置，偏差 1px；回车键也注进去了），
            //    旧逻辑会把"其实能点"误报成"点不动"，把用户带偏去装驱动。
            //
            // 现在分三种情况：
            //   注入实测生效 → 不警告（不管是不是安全桌面）
            //   试过但注不进去 → 警告（这才是真的点不动）
            //   一次都没试过 → 不警告（没数据就别下结论）
            // ─────────────────────────────────────────────────────────────
            if (SecureWarnBox is not null)
            {
                bool warn = health.OnSecureDesktop
                            && !health.HidAvailable
                            && health.InjectionTried
                            && !health.InjectionWorks;

                SecureWarnBox.Visibility = warn ? Visibility.Visible : Visibility.Collapsed;
                if (warn && SecureWarnText is not null)
                {
                    SecureWarnText.Text = Loc.Get("Main_SecureWarn_Body");
                }
            }

            if (health.Width > 0)
                SetText(ResolutionText, $"{health.Width} × {health.Height}");
            if (!string.IsNullOrEmpty(health.Encoder))
                SetText(EncoderText, FormatEncoderName(health.Encoder, health.EncoderHardware));

            // 编码器提示要跟着"实际用的编码器"走（选了硬件却退回软件时要提示）
            UpdateEncoderHint();

            // 选了硬件编码、实际却用软件 → 在「运行状态」卡里明说
            if (EncoderWarnBox is not null && EncoderWarnText is not null)
            {
                bool wantHardware = (EncoderCombo.SelectedItem as ComboItem)?.Value == "hardware";
                bool fallback = wantHardware && !health.EncoderHardware
                               && !string.IsNullOrEmpty(health.Encoder);
                EncoderWarnBox.Visibility = fallback ? Visibility.Visible : Visibility.Collapsed;
                if (fallback)
                {
                    EncoderWarnText.Text = Loc.Get("Main_EncoderWarn_Fallback", health.Encoder);
                }
            }
            SetText(SessionText, health.SessionId > 0 ? $"#{health.SessionId}" : "—");
            SetText(PeerText, health.Fps > 0 ? $"{health.Fps:F0} fps" : "—");

            if (TransportText is not null)
            {
                SetText(TransportText, health.Transport switch
                {
                    "usb" => Loc.Get("Main_Transport_Usb"),
                    "wifi" => Loc.Get("Main_Transport_Wifi"),
                    _ => "—",
                });
            }

            // ---- 掉线可见性 ----
            //
            // 「连接」这一行以前只有「已连接 / 等待设备…」，断了就只有「等待设备…」——
            // 用户看不出**为什么**断的（平板退出？拔线？协议错？）。
            // 现在把代理报上来的根因直接写在状态行里，并在顶栏胶囊旁边给一条提示。
            ApplyDisconnectReason(health);
            // 平板名字单独一行（"小米平板 6S Pro"），别和帧率混在一起
            if (!string.IsNullOrEmpty(health.DeviceName))
            {
                SetText(PeerNameText, health.DeviceName);
                if (!health.DeviceName.Equals(DeviceText.Text, StringComparison.Ordinal))
                {
                    SetDeviceTextLiteral(health.DeviceName);
                }
            }
        }
        catch { /* 忽略：状态刷新失败不影响别的功能 */ }
    }

    private bool healthStale;

    /// <summary>
    /// 把「最近一次断开的原因」显示出来。
    ///
    /// 为什么要单独做：
    ///   状态行写「等待设备…」时，用户分不清是"没连过"还是"刚断了"；
    ///   日志又是折叠的（默认只显示最后一行，早就被后续心跳刷掉了）。
    ///   所以断开原因要**常驻**在状态卡里，直到重新连上为止。
    /// </summary>
    private void ApplyDisconnectReason(ScreenLink.Windows.Core.Configuration.SessionCatalog.Health health)
        => ShowDisconnectReason(health.LinkConnected, health.DisconnectKind, health.DisconnectReason);

    /// <summary>两个来源（本窗口的 runner / 代理写的健康文件）共用同一套上屏逻辑。</summary>
    private void ShowDisconnectReason(bool connected, string kind, string detail)
    {
        // 断线类别 → 本地化文案（Core 只给类别，翻译在这里做：
        // Core 是多端共用的、没有多语言，写死中文会在英文界面里露出来）
        string reason = connected ? "" : DisconnectReasonText(kind, detail);

        // 托盘悬停文字也跟着链路状态走（用户平时不看窗口，只看托盘）
        var state = connected ? TrayLinkState.Connected
                  : reason.Length == 0 ? TrayLinkState.Unknown
                  : TrayLinkState.Disconnected;
        if (state != _trayLinkState
            || !string.Equals(_trayDisconnectReason, reason, StringComparison.Ordinal))
        {
            _trayLinkState = state;
            _trayDisconnectReason = reason;
            ApplyTrayStatus();
        }

        // 代理在推流时，「连接」这一行以前**从来不更新**（只有本窗口推流才由
        // OnStateChanged 改）→ 实际已连上/已断线，这一行却一直写着「服务运行中」。
        // 现在按健康文件里的真实链路状态填。
        //
        // ⚠️ 只在**服务在跑**（代理在推流）时接管这一行：服务没跑时
        //    RefreshServiceDependentUi 写的「服务未运行」/「需要安装服务」
        //    才是用户该看到的，不能被这里覆盖成「等待设备…」。
        if (ServiceRunningCached())
        {
            SetStatusText(connected
                ? "Main_Status_Connected"
                : reason.Length > 0 ? "Main_Status_LinkLost" : "Main_Status_WaitingDevice");
        }

        // 已连接时这条提示没有意义（那说明已经恢复了）
        bool show = !connected && reason.Length > 0;

        if (DisconnectWarnBox is not null && DisconnectWarnText is not null)
        {
            DisconnectWarnBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
            {
                DisconnectWarnText.Text = Loc.Get("Main_DisconnectWarn_Body", reason);
            }
        }
    }

    /// <summary>
    /// 断线类别 + 细节 → 一句人能看懂的话。
    ///
    /// ⚠️ 细节（.NET 的异常消息）**只在"没分类成功"时才拼进去**：
    ///    分类成功时它已经没信息量了（"远程主机强迫关闭了一个现有的连接"
    ///    对所有 PeerClosed 都一样），拼进去只会让文案变长变难读。
    ///    真要看原文，日志里有。
    /// </summary>
    private static string DisconnectReasonText(string kind, string detail)
    {
        string key = kind switch
        {
            "PeerBye" => "Main_Disconnect_PeerBye",
            "PeerClosed" => "Main_Disconnect_PeerClosed",
            "NetworkError" => "Main_Disconnect_Network",
            "ProtocolError" => "Main_Disconnect_Protocol",
            "LocalShutdown" => "Main_Disconnect_Local",
            // ⚠️ 平板端「用户手动退出投屏」→ 代理不会再自动拉起它，
            //    不说清楚的话用户只看到"连不上"，完全不知道要做什么。
            "TabletQuit" => "Main_Disconnect_TabletQuit",
            _ => "",
        };

        if (key.Length == 0)
        {
            // 没分类（老版本代理只会写 DisconnectReason，没有 DisconnectKind）
            // → 至少给一句通用的话，别让用户看到空串
            return detail.Length > 0 ? Loc.Get("Main_Disconnect_Generic", detail) : "";
        }
        return Loc.Get(key);
    }

    /// <summary>
    /// 只在**值真的变了**的时候才写 TextBlock。
    ///
    /// 给 TextBlock 赋同一个字符串也会触发一次文本格式化和一次布局，
    /// 状态面板一次要刷 8 个控件，2 秒一轮，攒下来就是白白的 CPU 和卡顿。
    /// </summary>
    private static void SetText(System.Windows.Controls.TextBlock? tb, string value)
    {
        if (tb is null) return;
        if (!string.Equals(tb.Text, value, StringComparison.Ordinal)) tb.Text = value;
    }

    // ---------- 显示分辨率（物理屏模式） ----------

    /// <summary>上次填进下拉框的模式列表签名（避免每次刷新都把用户刚选好的项刷掉）。</summary>
    private string _displayModesKey = "";

    /// <summary>代理上报的可用模式（缓存下来，切语言时要靠它重建下拉框）。</summary>
    private readonly List<string> _displayModes = new();

    /// <summary>
    /// 物理屏模式下拉框里的一项。
    ///
    /// ⚠️ 以前这一项是**裸字符串**，「不接管」那条既是显示文案又是哨兵值
    ///    （<c>sel == NoDisplayModeLabel</c>）。翻译之后文案变了，逻辑就全错。
    ///    所以现在把**模式值**（<see cref="Mode"/>，空串 = 不接管）和
    ///    **显示文案**（<see cref="ToString"/>）分开 —— 逻辑只认 <see cref="Mode"/>。
    /// </summary>
    private sealed class DisplayModeItem
    {
        public DisplayModeItem(string mode) => Mode = mode;

        /// <summary>写回配置的模式字符串；空串 = 不接管（保持系统当前）。</summary>
        public string Mode { get; }

        /// <summary>⚠️ 只用于上屏，**绝不能**拿它做逻辑判断。</summary>
        public override string ToString()
            => Mode.Length == 0 ? Loc.Get("Main_DisplayMode_NoTakeover") : Mode;
    }

    /// <summary>当前选中的模式值（空串 = 不接管 / 什么都没选）。</summary>
    private string SelectedDisplayMode()
        => (DisplayModeCombo?.SelectedItem as DisplayModeItem)?.Mode ?? "";

    /// <summary>用 <see cref="_displayModes"/> 重建下拉框，并保住当前选中的模式。</summary>
    private void RebuildDisplayModeItems()
    {
        if (DisplayModeCombo is null) return;

        string previous = SelectedDisplayMode();

        DisplayModeCombo.Items.Clear();
        DisplayModeCombo.Items.Add(new DisplayModeItem(""));
        foreach (var m in _displayModes) DisplayModeCombo.Items.Add(new DisplayModeItem(m));

        int idx = 0;
        if (previous.Length > 0)
        {
            for (int i = 0; i < DisplayModeCombo.Items.Count; i++)
            {
                if ((DisplayModeCombo.Items[i] as DisplayModeItem)?.Mode == previous) { idx = i; break; }
            }
        }
        DisplayModeCombo.SelectedIndex = idx;

        bool usable = _displayModes.Count > 0;
        DisplayModeCombo.IsEnabled = usable;
        if (DisplayModeApply is not null) DisplayModeApply.IsEnabled = usable;
    }

    /// <summary>
    /// 用代理上报的「物理屏当前模式 + 可用模式列表」刷新界面。
    ///
    /// ⚠️ 列表必须由**控制台会话里的代理**枚举：本窗口如果跑在 RDP 会话里，
    ///    自己枚举到的是远程显示适配器，跟物理屏无关。
    /// </summary>
    private void RefreshDisplayModeUi(ScreenLink.Windows.Core.Configuration.SessionCatalog.Health health)
    {
        if (DisplayModeText is null || DisplayModeCombo is null) return;

        DisplayModeText.Text = string.IsNullOrEmpty(health.DisplayMode) ? "—" : health.DisplayMode;

        var modes = health.DisplayModes ?? new List<string>();
        string key = string.Join("|", modes);
        if (key == _displayModesKey) return;      // 列表没变，别重建（会丢选择）
        _displayModesKey = key;
        _displayModes.Clear();
        _displayModes.AddRange(modes);

        RebuildDisplayModeItems();

        bool usable = _displayModes.Count > 0;
        SetDisplayModeHint(usable ? "Main_DisplayMode_HintUsable" : "Main_DisplayMode_HintNone");

        UpdateOverviewUi();
    }

    /// <summary>把选中的模式写回配置文件 —— 代理每 10 秒读一次并执行。</summary>
    private void OnApplyDisplayMode(object sender, RoutedEventArgs e)
    {
        try
        {
            string mode = SelectedDisplayMode();

            var o = ScreenLink.Windows.Core.Configuration.OptionsStore.Load();
            o.DisplayMode = mode;
            ScreenLink.Windows.Core.Configuration.OptionsStore.TrySave(o);

            // 配置已保存 → 再把密钥交接给服务（服务可能刚重启过，
            // 它自己存的密钥副本要重新拿到，否则读不懂加密配置）。
            ScreenLink.Windows.Core.Configuration.UiLock.PublishKeyToService();

            AppendLog(string.IsNullOrEmpty(mode)
                ? Loc.Get("Main_Log_DisplayModeNone")
                : Loc.Get("Main_Log_DisplayModeSwitch", mode));

            if (string.IsNullOrEmpty(mode))
                SetDisplayModeHint("Main_DisplayMode_AppliedNone");
            else
                SetDisplayModeHint("Main_DisplayMode_Applied", mode);
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_SaveDisplayModeFailed", ex.Message));
        }
    }

    /// <summary>
    /// 窗口真的关了（不是缩到托盘）→ 清理资源。
    ///
    /// ⚠️ 这里**不能**在 UI 线程上 <c>.Wait(2000)</c> 那个 <c>DisposeAsync</c>：
    ///    <c>DisposeAsync</c> 内部 <c>await StopAsync()</c> 会捕获当前 SynchronizationContext
    ///    （也就是 WPF 的 Dispatcher），而 <c>.Wait()</c> 正在把 UI 线程堵死 → Dispatcher
    ///    没法泵消息 → await 的续体永远等不到执行 → **每次关窗口必卡 2 秒，而且清理永远跑不完**。
    ///    以前这段还被 <c>catch { }</c> 吞掉，表现为"偶尔关不掉、残留进程"。
    ///
    ///    现在的做法：清理丢到后台线程去跑，UI 线程不阻塞；再用 <c>Task.Run</c> 保证
    ///    续体不在 UI 线程上排队。
    /// </summary>
    private void OnClosed(object? sender, EventArgs e)
    {
        var runner = _runner;
        _runner = null;
        _tray?.Dispose();
        _tray = null;

        if (runner is null) return;

        // 后台线程里同步等：ConfigureAwait(false) + Task.Run 保证不会回到 Dispatcher。
        _ = Task.Run(async () =>
        {
            try { await runner.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                // 这里已经没有窗口可以写了，只能落盘到调试输出
                System.Diagnostics.Debug.WriteLine("[ScreenLink] 退出清理失败: " + ex.Message);
            }
        });
    }

    /// <summary>
    /// 关窗口 / 最小化 = **缩到通知区（托盘）**，不是退出。
    ///
    /// ⚠️ 必须拦在 <see cref="Window.Closing"/> 上，不能用 Closed：
    ///    Closed 触发时窗口已经被销毁，StartupUri 模式下整个进程会跟着退出，
    ///    这时候再 Hide() 已经没有意义了（之前就是这么写的 —— 一点 X 程序就没了）。
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_reallyExit && !_quitting)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    /// <summary>最小化 = 缩到通知区（托盘），不是缩到任务栏。</summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized && !_reallyExit && !_quitting)
        {
            // 缩到托盘：先恢复成正常大小再隐藏，否则下次从托盘拉出来会是个小窗口
            WindowState = WindowState.Normal;
            Hide();
        }
    }

    /// <summary>
    /// 把主窗口叫回前台（托盘图标双击 / 任务栏图标共用）。
    ///
    /// ⚠️ 这里**没有**快捷键：窗口 Hide() 之后进程没有键盘焦点，
    ///    按什么键都到不了它，绑了也是白绑。
    /// </summary>
    private void ShowMainWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    // ---------- 配置文件（唯一数据源） ----------
    //
    // 原则：**所有数据都在目录里的文件里，界面只是它的一个视图**。
    //
    //   %ProgramData%\ScreenLink\screenlink.json   ← 设置（服务/代理/界面共用）
    //   %ProgramData%\ScreenLink\agent-health.txt  ← 代理的实时状态
    //   %ProgramData%\ScreenLink\logs\*.log        ← 日志
    //
    // 所以：
    //   * 界面每次打开都**重新读**一遍文件 → 显示的一定是磁盘上的最新状态；
    //   * 界面上改了就**写回**同一个文件 → 服务/代理下次读到的就是新值；
    //   * 不在界面里保存第二份副本（那样迟早会和文件对不上）。

    /// <summary>从磁盘读设置并刷新界面。</summary>
    /// <summary>
    /// 上次读盘时配置文件的"版本"（写入时间 + 长度）。
    ///
    /// 用来发现"别的进程改过配置"—— 界面必须知道，否则它会拿着旧值写回去
    /// （2026-12-25 实测：用户的 Fps / 分辨率上限被界面改回旧值）。
    /// </summary>
    private string _configStampSeen = "";

    /// <summary>
    /// 界面上次从磁盘读到的配置（"基线"）。
    ///
    /// 用途：**判断用户到底改没改过某个字段** ——
    /// 没改过就不能拿控件值覆盖磁盘（那个值可能是别的进程刚写进去的）。
    /// 见 <see cref="SaveOptionsToDisk"/> 里的基线比对。
    /// </summary>
    private ScreenLink.Windows.Core.Configuration.ServiceOptions? _baseline;

    /// <summary>两组共享目录是否一样（顺序也要一样）。</summary>
    private static bool SharedFoldersEqual(List<string>? a, List<string>? b)
    {
        var x = a ?? new List<string>();
        var y = b ?? new List<string>();
        if (x.Count != y.Count) return false;
        for (int i = 0; i < x.Count; i++)
            if (!string.Equals(x[i], y[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>取配置文件的"版本"标识（写入时间 + 长度）。</summary>
    private static string ConfigStamp()
    {
        try
        {
            var fi = new System.IO.FileInfo(
                ScreenLink.Windows.Core.Configuration.OptionsStore.ConfigPath);
            if (!fi.Exists) return "";
            return fi.LastWriteTimeUtc.Ticks.ToString() + ":" + fi.Length.ToString();
        }
        catch { return ""; }
    }

    /// <summary>
    /// 配置文件被**别的进程**改过吗？
    ///
    /// 变了 → 界面刷新控件（顺带把待保存的编辑丢掉：那些编辑本来也会被覆盖）。
    /// </summary>
    private void ReloadIfConfigChangedOnDisk()
    {
        string stamp = ConfigStamp();
        if (stamp.Length == 0 || stamp == _configStampSeen) return;

        // ⚠️ **必须丢弃待保存的编辑**（2026-12-25 修）
        //
        // 以前这里是「有待保存就先让它存完」→ 那个待保存里装的是**界面启动时的旧控件值**
        // （比如 Fps=60 / MaxWidth=2560），一存就把用户刚改的设置盖回去
        // （实测：用户设成 Fps=20 / 2880×1800，7 秒后被界面写回 60 / 2560×1440）。
        //
        // 现在：**磁盘为准** —— 磁盘变了就丢弃待保存并刷新控件。
        // 用户正在改的东西最多丢 500 ms 的编辑窗口（可接受），
        // 换来的是"界面永远不会拿旧值覆盖磁盘上的新值" ✓。
        if (_pendingSaveWhat.Length > 0)
        {
            _pendingSaveWhat = "";
            _saveDebounce.Stop();
        }

        _configStampSeen = stamp;
        ReloadOptionsFromDisk();
        AppendLog(Loc.Get("Main_Log_ConfigReloaded"));
    }

    private void ReloadOptionsFromDisk()
    {
        try
        {
            var o = ScreenLink.Windows.Core.Configuration.OptionsStore.Load();
            ApplyOptionsToUi(o);
            _configStampSeen = ConfigStamp();
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_ReadConfigFailed", ex.Message));
        }
    }

    /// <summary>把配置文件里的设置套到界面控件上。</summary>
    private void ApplyOptionsToUi(ScreenLink.Windows.Core.Configuration.ServiceOptions o)
    {
        // 套用时先关掉事件，免得一边套一边触发保存（把刚读出来的值又写回去）
        bool prev = _uiReady;
        _uiReady = false;
        try
        {
            FpsSlider.Value = Math.Clamp(o.Fps, (int)FpsSlider.Minimum, (int)FpsSlider.Maximum);
            BitrateSlider.Value = Math.Clamp(o.Bitrate / 1_000_000, (int)BitrateSlider.Minimum, (int)BitrateSlider.Maximum);
            TouchCheck.IsChecked = o.TouchReturn;

            // 分辨率上限：先按已知档位匹配，匹配不上就临时加一条"自定义"
            int comboIndex = -1;
            for (int i = 0; i < _maxResItems.Count; i++)
            {
                if (_maxResItems[i].W == o.MaxWidth && _maxResItems[i].H == o.MaxHeight)
                {
                    comboIndex = i;
                    break;
                }
            }
            if (comboIndex < 0)
            {
                // 加一条自定义项（注意：_maxResItems 和下拉框必须同步，否则取值会错位）
                var custom = new MaxResItem("", o.MaxWidth, o.MaxHeight, isCustom: true);
                MaxResCombo.Items.Add(custom.Label);
                _maxResItems.Add(custom);
                comboIndex = _maxResItems.Count - 1;
            }
            MaxResCombo.SelectedIndex = comboIndex;

            // 采集源
            string src = (o.Source ?? "screen").ToLowerInvariant();

            // ⚠️ 记下"磁盘上原来的值"和"用户有没有动过单选框"。
            //    `session0` 这种模式界面上没有对应选项（它落到"整个桌面"那一档），
            //    以前一保存就被改写成 `screen` —— 用户只是调了个画质，
            //    运行形态就从"服务抓 Session 0"悄悄变成"代理抓交互式桌面"了。
            _loadedSource = o.Source ?? "screen";
            _sourceTouched = false;
            _savedDisplayIndex = o.DisplayIndex;
            _savedDisplayName = o.DisplayName ?? "";
            _displayTouched = false;
            _savedWindowTitle = o.WindowTitle ?? "";

            if (src == "window")
            {
                RbWindow.IsChecked = true;
                SelectSavedWindowInCombo();
            }
            else if (src == "region")
            {
                RbRegion.IsChecked = true;
                RegionX.Text = o.Region.X.ToString();
                RegionY.Text = o.Region.Y.ToString();
                RegionW.Text = o.Region.Width.ToString();
                RegionH.Text = o.Region.Height.ToString();
            }
            else if (src == "display")
            {
                RbDisplay.IsChecked = true;
                // 选中配置里记的那块显示器（按序号优先，其次按设备名）
                int pick = -1;
                if (o.DisplayIndex >= 0)
                    pick = _displayItems.FindIndex(d => d.Index == o.DisplayIndex);
                if (pick < 0 && !string.IsNullOrEmpty(o.DisplayName))
                    pick = _displayItems.FindIndex(d =>
                        d.DeviceName.Contains(o.DisplayName, StringComparison.OrdinalIgnoreCase));
                // ⚠️ 配置里没有名字/序号、但有 DeviceId → 这是「自动副屏」。
                //    以前这种情况会落到下拉框默认项（第一块屏 = 主屏），
                //    界面一保存就把主屏的名字写回配置 —— 用户要的副屏就被"吃"掉了。
                if (pick < 0 && o.DisplayIndex < 0 && string.IsNullOrEmpty(o.DisplayName)
                             && !string.IsNullOrEmpty(o.DisplayId))
                    pick = _displayItems.FindIndex(d => d.Index == -2);
                if (pick >= 0 && DisplayCombo is not null) DisplayCombo.SelectedIndex = pick;
            }
            else RbWholeScreen.IsChecked = true;

            // 编码器
            var encItem = EncoderOptions.FirstOrDefault(
                i => i.Value.Equals(o.Encoder ?? "", StringComparison.OrdinalIgnoreCase));
            EncoderCombo.SelectedItem = encItem ?? EncoderOptions[0];

            var rcItem = RateControlOptions.FirstOrDefault(
                i => i.Value.Equals(o.RateControl ?? "", StringComparison.OrdinalIgnoreCase));
            RateControlCombo.SelectedItem = rcItem ?? RateControlOptions[0];

            UpdateFpsText();
            UpdateBitrateText();
            UpdateMaxResHint();
            UpdateEncoderHint();      // ← 少了这行，提示文字会跟下拉框对不上
            UpdateSourceHint();

            // 链路模式（USB / WiFi / 自动）
            var linkItem = LinkModeOptions.FirstOrDefault(
                i => i.Value.Equals(o.LinkMode ?? "", StringComparison.OrdinalIgnoreCase));
            LinkModeCombo.SelectedItem = linkItem ?? LinkModeOptions[0];
            WifiHostBox.Text = o.WifiHost ?? "";
            PortBox.Text = (o.Port > 0 ? o.Port : 50000).ToString();
            UpdatePortHint();

            // 广播（WiFi 模式下才有意义）
            if (BroadcastCheck is not null) BroadcastCheck.IsChecked = o.BroadcastMode;

            // 共享目录（平板浏览电脑文件）
            _shareFolders.Clear();
            foreach (string f in o.SharedFolders ?? new List<string>())
                if (!string.IsNullOrWhiteSpace(f)) _shareFolders.Add(f);
            RefreshShareListUi();

            // 配对码（只读显示；生成由 OptionsStore 负责）
            RefreshPairingUi(o.PairingCode);

            UpdateLinkModeUi();
        }
        finally
        {
            _uiReady = prev;
        }

        // ⚠️ **基线 = 界面刚读到的这份配置**（2026-12-30 修）。
        //    保存时拿它比对：控件值 == 基线 → 用户没动过 → 别用控件值覆盖磁盘。
        _baseline = o;

        UpdateOverviewUi();
    }

    /// <summary>
    /// 把界面上的设置写回配置文件（服务/代理共用同一个文件）。
    ///
    /// ⚠️ 这一步是**读 + 写**磁盘。滑块每动一格就会触发一次 ValueChanged ——
    ///    拖一次滑块就是几十次磁盘读写，配置文件还是和代理抢的那个。
    ///    所以界面上的连续操作一律走 <see cref="ScheduleSave"/>（去抖），
    ///    这里只留给"明确的一次性操作"。
    /// </summary>
    /// <summary>
    /// 保存设置前的"锁"检查：配置被锁住时，先要密码。
    /// </summary>
    /// <returns>true = 可以继续保存。</returns>
    private bool EnsureUnlockedForWrite(string what)
    {
        if (!ScreenLink.Windows.Core.Configuration.UiLock.IsLockedOut) return true;

        string? pwd = PasswordPromptWindow.Ask(this);
        if (pwd is null)
        {
            AppendLog(Loc.Get("Main_Log_LockCancelled", what));
            return false;
        }

        if (ScreenLink.Windows.Core.Configuration.UiLock.Verify(pwd))
        {
            AppendLog(Loc.Get("Main_Log_LockUnlocked"));
            return true;
        }

        AppendLog(Loc.Get("Main_Log_LockWrong"));
        System.Windows.MessageBox.Show(this, Loc.Get("Main_Msg_LockWrong"), Loc.Get("Lock_Window_Title"),
            MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    /// <summary>打开「设置锁」窗口（托盘菜单）。</summary>
    private void ShowUiLockWindow()
    {
        try
        {
            var dlg = new UiLockWindow();
            if (IsLoaded && IsVisible) dlg.Owner = this;
            dlg.ShowDialog();
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_LockWindowFailed", ex.Message));
        }
    }

    /// <summary>打开「审计日志」窗口（只读）。</summary>
    private void ShowAuditLogWindow()
    {
        try
        {
            var win = new AuditLogWindow();
            if (IsLoaded && IsVisible) win.Owner = this;
            win.Show();
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_AuditWindowFailed", ex.Message));
        }
    }

    private void SaveOptionsToDisk(string what, bool announce = true)
    {
        // ⚠️ 设置锁：没解锁就不许改配置。
        //    （别人双击本程序也能开界面 —— 光靠"界面藏起来"没用，这里才是真正的关口：
        //      改不动就写不进配置，服务端读到的还是拥有者那份。）
        if (!EnsureUnlockedForWrite(what)) return;

        try
        {
            var o = ScreenLink.Windows.Core.Configuration.OptionsStore.Load();
            var b = _baseline;

            // ⚠️⚠️ **只写用户真的改过的字段**（2026-12-30 修，4.18 的方案②）
            //
            // 以前这里是「把十几个字段**无条件**用控件值盖掉」——
            // 而控件值可能是**界面启动时**读到的旧值（这期间别的进程改了配置它不知道）。
            // ⇒ 用户刚设的 Fps=20 / 2880×1800 会被盖回 60 / 2560×1440（实测，审计日志可查）。
            //
            // 现在用**基线比对**：`b` = 界面上次从磁盘读到的值。
            //   * 控件值 == 基线  → 用户**没动过** → 保留**磁盘上现在的值**（可能是别人刚写的）；
            //   * 控件值 != 基线  → 用户**真改了** → 才写控件值。
            //
            // ⚠️ 基线在每次从磁盘刷新控件时更新（ApplyOptionsToUi 末尾）。

            int fps = (int)Math.Round(FpsSlider.Value);
            if (b != null && b.Fps != fps) o.Fps = fps;

            int bitrate = (int)Math.Round(BitrateSlider.Value) * 1_000_000;
            if (b != null && b.Bitrate != bitrate) o.Bitrate = bitrate;

            bool touch = TouchCheck.IsChecked == true;
            if (b != null && b.TouchReturn != touch) o.TouchReturn = touch;

            int maxW = SelectedMaxWidth();
            int maxH = SelectedMaxHeight();
            if (b != null && b.MaxWidth != maxW) o.MaxWidth = maxW;
            if (b != null && b.MaxHeight != maxH) o.MaxHeight = maxH;

            // 编码器
            string encoder = (EncoderCombo.SelectedItem as ComboItem)?.Value ?? "software";
            if (b != null && !string.Equals(b.Encoder ?? "", encoder, StringComparison.Ordinal))
                o.Encoder = encoder;

            string rateControl = (RateControlCombo.SelectedItem as ComboItem)?.Value ?? "icq";
            if (b != null && !string.Equals(b.RateControl ?? "", rateControl, StringComparison.Ordinal))
                o.RateControl = rateControl;

            // 链路模式（USB / WiFi / 自动）
            string linkMode = (LinkModeCombo.SelectedItem as ComboItem)?.Value ?? "auto";
            if (b != null && !string.Equals(b.LinkMode ?? "", linkMode, StringComparison.Ordinal))
                o.LinkMode = linkMode;

            string wifiHost = (WifiHostBox.Text ?? "").Trim();
            if (b != null && !string.Equals(b.WifiHost ?? "", wifiHost, StringComparison.Ordinal))
                o.WifiHost = wifiHost;

            // 协议端口（平板 listen / 电脑 listen / 电脑拨号 共用）
            int port = ParsePortBox(PortBox?.Text, o.Port);
            if (b != null && b.Port != port) o.Port = port;

            // 广播（只对 WiFi 有意义 —— USB 模式下界面已经把开关藏了）
            bool broadcast = BroadcastCheck?.IsChecked == true;
            if (b != null && b.BroadcastMode != broadcast) o.BroadcastMode = broadcast;

            // 共享目录（平板浏览电脑文件）
            if (b != null && !SharedFoldersEqual(b.SharedFolders, _shareFolders))
                o.SharedFolders = _shareFolders.ToList();

            if (RbWindow.IsChecked == true)
            {
                o.Source = "window";
                var wi = WindowList.SelectedItem as WindowItem;
                o.WindowTitle = wi?.Info.Title ?? _savedWindowTitle;
            }
            else if (RbRegion.IsChecked == true)
            {
                o.Source = "region";
                o.Region = new ScreenLink.Windows.Core.Configuration.RegionOptions
                {
                    X = int.TryParse(RegionX.Text, out int rx) ? rx : 0,
                    Y = int.TryParse(RegionY.Text, out int ry) ? ry : 0,
                    Width = int.TryParse(RegionW.Text, out int rw) ? rw : 1280,
                    Height = int.TryParse(RegionH.Text, out int rh) ? rh : 720,
                };
            }
            else if (RbDisplay.IsChecked == true)
            {
                // 某块显示器（主屏 / 副屏 / 自动副屏）
                var sel = DisplayCombo?.SelectedItem as DisplayChoice;
                int idx = sel?.Index == -2 ? -1 : (sel?.Index ?? -1);
                string name = sel?.Index == -2 ? "" : (sel?.DeviceName ?? "");

                // ⚠️ 同样走基线比对：控件里的选择和基线一样 = 用户没动过
                //    → 保留磁盘上的值（「刷新显示器列表」那条自动路径就会在这里
                //    把启动时的旧选择写回去 —— 4.18 抓到的真凶）。
                bool displayTouched = b == null
                    || b.DisplayIndex != idx
                    || !string.Equals(b.DisplayName ?? "", name, StringComparison.Ordinal);

                if (b == null || b.Source != "display") o.Source = "display";
                if (displayTouched)
                {
                    o.DisplayIndex = idx;
                    o.DisplayName = name;
                }
            }
            else if (!_sourceTouched && _loadedSource.Length > 0)
            {
                // 用户没动过采集源 → 原样写回，别把界面上没有选项的模式（session0）改掉
                o.Source = _loadedSource;
            }
            else o.Source = "screen";

            ScreenLink.Windows.Core.Configuration.OptionsStore.TrySave(o);

            // 配置已保存 → 再把密钥交接给服务（服务可能刚重启过，
            // 它自己存的密钥副本要重新拿到，否则读不懂加密配置）。
            ScreenLink.Windows.Core.Configuration.UiLock.PublishKeyToService();
            if (announce)
            {
                AppendLog(Loc.Get("Main_Log_Saved",
                    ScreenLink.Windows.Core.Configuration.OptionsStore.ConfigPath, what));
            }

            // 总览页显示的就是当前配置 → 存完顺手刷新一下
            UpdateOverviewUi();
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_SaveFailed", ex.Message));
        }
    }

    // ------------------------------------------------------------------
    // 保存去抖
    // ------------------------------------------------------------------
    //
    // 拖动滑块 / 连续改输入框时，ValueChanged 会连着触发几十次。
    // 每次都读+写一遍配置文件（还要和代理抢同一个文件）纯属浪费，
    // 而且每次都会往日志区刷一条，日志区跟着疯狂重排。
    //
    // 做法：记下"要保存"，等用户手停了 400ms 再真正写一次。
    //
    private readonly System.Windows.Threading.DispatcherTimer _saveDebounce = new()
    {
        Interval = TimeSpan.FromMilliseconds(400),
    };

    private string _pendingSaveWhat = "";

    private void ScheduleSave(string what)
    {
        _pendingSaveWhat = what;
        if (!_saveDebounce.IsEnabled) _saveDebounce.Start();
    }

    private void OnSaveDebounceTick(object? sender, EventArgs e)
    {
        _saveDebounce.Stop();
        if (_pendingSaveWhat.Length == 0) return;
        string what = _pendingSaveWhat;
        _pendingSaveWhat = "";
        SaveOptionsToDisk(what, announce: false);
    }

    // ---------- 设备 ----------

    private async void OnRefreshDevices(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

    private async Task RefreshDevicesAsync()
    {
        if (_adb is null)
        {
            SetDeviceTexts("Main_Device_NoAdb", "Main_Device_NoAdbHint");
            return;
        }

        try
        {
            List<AdbTunnel.AdbDeviceInfo> devices = await _adb.ListDevicesWithNamesAsync();
            if (devices.Count == 0)
            {
                SetDeviceTexts("Main_Device_NoTablet", "Main_Device_NoTabletHint");
                DeviceCombo.Items.Clear();
                return;
            }

            // 设备下拉框：多台平板时能选是哪一台；只有一台时不用显示（名字已经在上面了）
            DeviceCombo.Items.Clear();
            foreach (var d in devices) DeviceCombo.Items.Add(d);
            if (DeviceCombo.Items.Count > 0) DeviceCombo.SelectedIndex = 0;
            DeviceCombo.Visibility = devices.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

            // 标题用**名字**（"小米平板 6S Pro"），序列号放副标题里备查。
            // 只显示 "30481af8" 的话，多台设备时根本分不清是哪台。
            var first = devices[0];
            if (devices.Count == 1)
                SetDeviceTexts(first);
            else
                SetDeviceTexts(null, first.DisplayName, "Main_Device_Multi", "", devices.Count);

            AppendLog(Loc.Get("Main_Log_DevicesFound",
                string.Join(", ", devices.Select(d => d.DisplayName))));
        }
        catch (Exception ex)
        {
            SetDeviceTexts("Main_Device_DetectFailed", null, null, ex.Message);
        }
    }

    /// <summary>当前选中的平板（没有就取第一台）。</summary>
    private AdbTunnel.AdbDeviceInfo? SelectedDevice =>
        DeviceCombo.SelectedItem as AdbTunnel.AdbDeviceInfo
        ?? DeviceCombo.Items.OfType<AdbTunnel.AdbDeviceInfo>().FirstOrDefault();

    // ---------- 窗口列表 ----------

    private void OnWindowSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        if (WindowList.SelectedItem is not WindowItem item) return;

        _savedWindowTitle = item.Info.Title;
        RegionX.Text = item.Info.Left.ToString();
        RegionY.Text = item.Info.Top.ToString();
        RegionW.Text = item.Info.Width.ToString();
        RegionH.Text = item.Info.Height.ToString();

        UpdateOverviewUi();
        ApplyTargetToRunner();
        ScheduleSave(Loc.Get("Main_What_Window"));
    }

    private void SelectSavedWindowInCombo()
    {
        if (WindowList?.ItemsSource is not IEnumerable<WindowItem> items) return;
        if (string.IsNullOrWhiteSpace(_savedWindowTitle)) return;
        var match = items.FirstOrDefault(w =>
            w.Info.Title.Contains(_savedWindowTitle, StringComparison.OrdinalIgnoreCase));
        if (match is not null) WindowList.SelectedItem = match;
    }

    private void OnRegionChanged(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        UpdateOverviewUi();
        ApplyTargetToRunner();
        ScheduleSave(Loc.Get("Main_What_Region"));
    }

    /// <summary>
    /// 刷新"投哪个窗口"的下拉列表。
    ///
    /// ⚠️ <see cref="ScreenCapture.ListWindows"/> 要枚举所有顶层窗口
    ///    （EnumWindows + 逐个取标题），**几百个窗口就是几百次跨进程调用**，
    ///    在 UI 线程上做会让窗口一打开就卡住。
    ///    所以放到后台线程去，拿到结果再回 UI 线程赋值。
    /// </summary>
    /// <summary>
    /// 重新枚举窗口列表。
    ///
    /// ⚠️ 这是**被 <c>OnLoaded</c> 调用的普通方法**，不是事件处理器，
    ///    所以不能是 <c>async void</c> —— <c>async void</c> 的异常没法被调用方 await 捕获，
    ///    会变成 WPF 未处理异常（进程直接崩）。这里改成返回 <see cref="Task"/>，
    ///    由调用方决定怎么等。
    /// </summary>
    private async Task RefreshWindowsAsync()
    {
        try
        {
            var items = await Task.Run(() =>
                ScreenCapture.ListWindows()
                    .OrderBy(w => w.ProcessName)
                    .ThenBy(w => w.Title)
                    .Select(w => new WindowItem { Info = w })
                    .ToList());

            if (!IsLoaded) return;

            bool prevReady = _uiReady;
            _uiReady = false;
            try
            {
                WindowList.ItemsSource = items;
                if (items.Count > 0) WindowList.SelectedIndex = 0;
                SelectSavedWindowInCombo();
            }
            finally { _uiReady = prevReady; }
            UpdateOverviewUi();
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_EnumWindowsFailed", ex.Message));
        }
    }

    // ---------- 虚拟 HID 状态 ----------

    /// <summary>
    /// 刷新"虚拟 HID"那一行 + 装驱动按钮的三态。
    ///
    /// 驱动没装时用 SendInput 注入 —— 普通桌面完全够用，
    /// 只有 Windows 登录界面 / UAC 弹窗才需要虚拟 HID。
    /// 界面上把这件事说清楚，用户就不会以为程序坏了。
    /// </summary>
    private void UpdateVirtualHidUi()
    {
        if (VirtualHidText is null) return;

        bool running = false;
        bool present = false;
        try
        {
            // ⚠️ 别再用 `new VirtualHidInjector().IsAvailable` 判"装没装"：
            //    那个属性会真的去**打开设备接口**再 GetAttributes，
            //    一个周期刷一次（2 秒）等于每 2 秒开关一次设备句柄。
            //    现在拆成两个更准的查询：
            //      IsDevicePresent  —— 设备节点在不在（SetupAPI，不打开设备）
            //      IsDriverRunning  —— 驱动加载了没（CM_Get_DevNode_Status，看黄叹号）
            present = VirtualHidDriverInstaller.IsDevicePresent();
            running = VirtualHidDriverInstaller.IsDriverRunning();
        }
        catch
        {
            present = false;
            running = false;
        }

        bool available = running;

        SetText(VirtualHidText, available ? Loc.Get("Main_Hid_Enabled") : Loc.Get("Main_Hid_NotInstalled"));
        SetText(VirtualHidHint, available
            ? Loc.Get("Main_Hid_HintAvailable")
            // ⚠️ 别把「需要虚拟 HID」说死：实测（2026-12-06）SendInput 在这台机器的
            //    登录界面上照样生效（光标跟到请求位置，偏差 1px）。
            //    所以写成条件式 —— 真点不动了才需要驱动。
            : Loc.Get("Main_Hid_HintMissing"));

        // 设备节点在、但驱动没加载 = 典型的"装了但没装好"（黄叹号 / 需要重启）
        if (present && !running)
            SetText(VirtualHidHint, Loc.Get("Main_Hid_HintBroken"));

        SetHidButtonState(running);
    }

    /// <summary>
    /// 装驱动按钮的三态（和主按钮 <c>SetToggleState</c> 是同一套思路）。
    ///
    /// <list type="bullet">
    /// <item><description>驱动包不在（这个版本没带 vhf 目录）→ 按钮不可点</description></item>
    /// <item><description>包在、没装 → 「安装驱动」可点；不显示「卸载」</description></item>
    /// <item><description>装了在跑 → 「安装驱动」变「已安装」不可点；显示「卸载」</description></item>
    /// </list>
    ///
    /// ⚠️ 只在**状态真的变了**的时候写 Content / 样式，否则 2 秒一轮的刷新
    ///    会把用户正在按的按钮刷得闪一下（见 <see cref="SetText"/> 的注释）。
    /// </summary>
    private void SetHidButtonState(bool running)
    {
        if (BtnInstallHid is null) return;

        bool package = false;
        try { package = VirtualHidDriverInstaller.IsPackagePresent(); }
        catch { package = false; }

        string key = running ? "Main_Hid_Btn_Installed"
                   : package ? "Main_Hid_Btn_Install"
                             : "Main_Hid_Btn_NoPackage";

        bool enabled = !running && package;

        // 文案只在 key 变了才重写（切语言时由 OnMainLanguageChanged 清缓存）
        if (!string.Equals(_hidButtonKey, key, StringComparison.Ordinal))
        {
            _hidButtonKey = key;
            BtnInstallHid.Content = Loc.Get(key);
        }

        // ⚠️ 不能只设 IsEnabled=false 就完事：默认模板的禁用态只是 Opacity 0.45，
        //    在深色背景上仍然是蓝的，看起来还是"能点的主按钮"。
        //    所以同时换样式（PrimaryButton 蓝 / NeutralButton 灰）。
        //
        //    ⚠️ 判断"样式要不要换"不能看 IsEnabled —— 安装完成的路径里
        //    IsEnabled 已经被 OnInstallHidDriver 置成 false 了，
        //    拿它比较会跳过样式刷新 → "已安装"显示成蓝色可点的主按钮。
        //    单独记一份当前样式名。
        string styleKey = enabled ? "PrimaryButton" : "NeutralButton";
        if (!string.Equals(_hidButtonStyle, styleKey, StringComparison.Ordinal))
        {
            _hidButtonStyle = styleKey;
            BtnInstallHid.IsEnabled = enabled;
            BtnInstallHid.Style = (Style)FindResource(styleKey);
        }

        if (BtnRemoveHid is not null && _hidRemoveVisible != running)
        {
            _hidRemoveVisible = running;
            BtnRemoveHid.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ---------- 虚拟 HID 驱动的安装 / 卸载 ----------

    /// <summary>
    /// 「安装驱动」按钮。
    ///
    /// 以前这个按钮不存在 —— 界面上只有一句"再装虚拟 HID 驱动"的说明，
    /// 而**整个程序里没有任何地方能装它**：安装器只把文件拷到 <c>{app}\vhf</c>
    /// （设备节点都没建），绿色版连拷都不拷。这就是"选了虚拟 HID 但装不上"的根因。
    ///
    /// 现在走 <see cref="VirtualHidDriverInstaller.InstallAsync"/>：
    /// 未提权 → 弹 UAC 拉起自己的子进程（<c>--install-hid-worker</c>）；
    /// 已提权 → 就地装。结果回写到日志区，用户能看到每一步。
    /// </summary>
    private async void OnInstallHidDriver(object sender, RoutedEventArgs e)
    {
        if (BtnInstallHid.IsEnabled == false) return;

        BtnInstallHid.IsEnabled = false;
        BtnInstallHid.Content = Loc.Get("Main_Hid_Btn_Working");
        _hidButtonKey = "Main_Hid_Btn_Working";
        AppendLog(Loc.Get("Main_Log_HidInstalling"));

        var progress = new Progress<string>(line => AppendLog("  " + line));

        DriverInstallResult result;
        try
        {
            result = await VirtualHidDriverInstaller.InstallAsync(progress);
        }
        catch (Exception ex)
        {
            result = new DriverInstallResult(false, DriverInstallError.Unknown, ex.Message);
        }

        if (result.Success)
        {
            AppendLog(Loc.Get("Main_Log_HidInstallOk"));
            if (result.RebootRequired) AppendLog(Loc.Get("Main_Log_HidReboot"));
        }
        else
        {
            string reason = Loc.Get("Main_Hid_Err_" + result.Error);
            AppendLog(Loc.Get("Main_Log_HidInstallFail", reason));

            // 详细原因（err=xx 之类）单独一行 —— 用户报问题时直接抄这一行
            if (result.Detail.Length > 0) AppendLog("  " + result.Detail);
        }

        // 状态重新探测（别只看 result.Success：设备起来有延迟，统一走查询）
        _hidButtonKey = "";          // 强制重算文案
        _hidButtonStyle = "";        // 强制重算样式（含 IsEnabled）
        UpdateVirtualHidUi();
    }

    /// <summary>
    /// 「卸载驱动」按钮（只在装好的时候出现）。
    ///
    /// 真删设备节点 + 从 DriverStore 删包。用户装错了、或者想换回 SendInput，
    /// 不用再自己去设备管理器里找。
    /// </summary>
    private async void OnRemoveHidDriver(object sender, RoutedEventArgs e)
    {
        if (BtnRemoveHid is null) return;
        BtnRemoveHid.IsEnabled = false;

        var confirm = System.Windows.MessageBox.Show(
            Loc.Get("Main_Hid_ConfirmRemove"),
            Loc.Get("Main_Hid_ConfirmRemoveTitle"),
            MessageBoxButton.OKCancel, MessageBoxImage.Question);

        if (confirm != MessageBoxResult.OK)
        {
            BtnRemoveHid.IsEnabled = true;
            return;
        }

        AppendLog(Loc.Get("Main_Log_HidRemoving"));
        var progress = new Progress<string>(line => AppendLog("  " + line));

        DriverInstallResult result;
        try
        {
            // 卸载也要管理员（SetupAPI / pnputil 都拒绝普通用户）
            result = await VirtualHidDriverInstaller.RemoveAsync(progress);
        }
        catch (Exception ex)
        {
            result = new DriverInstallResult(false, DriverInstallError.Unknown, ex.Message);
        }

        if (result.Success) AppendLog(Loc.Get("Main_Log_HidRemoveOk"));
        else AppendLog(Loc.Get("Main_Log_HidInstallFail", Loc.Get("Main_Hid_Err_" + result.Error)));

        BtnRemoveHid.IsEnabled = true;
        _hidButtonKey = "";
        _hidButtonStyle = "";        // 强制重算样式（含 IsEnabled）
        UpdateVirtualHidUi();
    }

// ---------- 显示器（主屏 / 副屏） ----------

    /// <summary>下拉框里的一项：整个虚拟桌面，或某一块显示器。</summary>
    private sealed class DisplayChoice
    {
        /// <summary>显示器序号：-1 = 整个桌面；-2 = 自动副屏（按 DeviceId 找虚拟显示器）；≥0 = 具体某块</summary>
        public int Index { get; init; } = -1;

        /// <summary>设备名（写回配置用）。</summary>
        public string DeviceName { get; init; } = "";

        /// <summary>下拉框显示的文字。</summary>
        public string Display { get; init; } = "";

        /// <summary>副说明（分辨率）。</summary>
        public string Detail { get; init; } = "";

        /// <summary>
        /// 下拉框里显示什么。
        ///
        /// ⚠️ 用 ToString() 而不是 DisplayMemberPath ——
        ///    DisplayMemberPath 对**私有嵌套类**不生效（会显示成
        ///    "ScreenLink.Windows.MainWindow+DisplayChoice"）。
        ///
        /// ⚠️ 翻译之后这个字符串**只能上屏**：逻辑判断一律走 <see cref="Index"/> /
        ///    <see cref="DeviceName"/>（见 <see cref="InitDisplayCombo"/> / <see cref="UpdateDisplayHint"/>）。
        /// </summary>
        public override string ToString() => Display;
    }

    private readonly List<DisplayChoice> _displayItems = new();

    /// <summary>
    /// 填显示器的下拉框。
    ///
    /// ⚠️ **优先用代理会话的列表**（agent-health.txt 里的 Displays）——
    ///    采集发生在代理进程里，而它通常跑在与界面不同的会话
    ///    （服务用 SYSTEM 令牌拉进控制台会话，界面可能在 RDP 会话）。
    ///    界面自己 ScreenCapture.ListDisplays() 列出来的是**本会话**的屏，
    ///    选了以后代理找不到那块屏 → 不生效（P1）。
    ///
    ///    只有当健康文件还没数据（服务没跑 / 本窗口自己在推流）时才退回本地枚举。
    ///
    /// 只有**真的连着**的显示器才算数 —— 没插显示器的输出口
    /// 分辨率是 0×0，选了也是黑屏。
    ///
    /// ⚠️ 切换语言时要重跑一遍（<see cref="OnMainLanguageChanged"/>），
    ///    所以这里用 <paramref name="preserveIndex"/> 保住当前选中的那块屏。
    /// </summary>
    private void InitDisplayCombo(int? preserveIndex = null, string? preserveDeviceName = null)
    {
        if (DisplayCombo is null) return;

        var items = new List<DisplayChoice>
        {
            new() { Index = -1, Display = Loc.Get("Main_Display_All"), Detail = "" },
            // 「自动副屏」= 不写死名字/序号，让代理按稳定的 DeviceId 去找虚拟显示器。
            // 设备节点重启后 \\.\DISPLAYxx 会变，名字并不可靠（见 AGENTS.md 第十节）。
            new() { Index = -2, Display = Loc.Get("Main_Display_AutoSecondary"), Detail = "" },
        };

        // ① 首选：代理写进健康文件的列表（= 真正能采集的屏）
        var healthDisplays = new List<ScreenLink.Windows.Core.Configuration.SessionCatalog.HealthDisplay>();
        try
        {
            var health = ScreenLink.Windows.Core.Configuration.SessionCatalog.ReadHealth(15_000);
            if (health is not null) healthDisplays.AddRange(health.Displays);
        }
        catch { /* 健康文件读不到就退回本地 */ }

        // 记下来：BuildTarget() 里要用它的 Left/Top/Width/Height 建采集目标
        _healthDisplays = healthDisplays;

        if (healthDisplays.Count > 0)
        {
            foreach (var d in healthDisplays.Where(d => d.Width > 0 && d.Height > 0)
                                            .OrderByDescending(d => d.IsPrimary))
            {
                string kind = d.IsPrimary ? Loc.Get("Main_Display_Primary") : Loc.Get("Main_Display_Secondary");
                items.Add(new DisplayChoice
                {
                    Index = d.Index,
                    DeviceName = d.DeviceName,
                    Display = $"{kind} · {d.DeviceString}",
                    Detail = $"{d.Width}×{d.Height}",
                });
            }
        }
        else
        {
            // ② 退回：本地枚举（服务没跑 / 本窗口自己推流时）
            try
            {
                foreach (var d in ScreenCapture.ListDisplays()
                             .Where(d => d.IsAttached && d.Width > 0 && d.Height > 0)
                             .OrderByDescending(d => d.IsPrimary))
                {
                    string kind = d.IsPrimary ? Loc.Get("Main_Display_Primary") : Loc.Get("Main_Display_Secondary");
                    items.Add(new DisplayChoice
                    {
                        Index = d.Index,
                        DeviceName = d.DeviceName,
                        Display = $"{kind} · {d.DeviceString}",
                        Detail = $"{d.Width}×{d.Height}",
                    });
                }
            }
            catch (Exception ex)
            {
                AppendLog(Loc.Get("Main_Log_EnumDisplaysFailed", ex.Message));
            }
        }

        _displayItems.Clear();
        _displayItems.AddRange(items);

        DisplayCombo.ItemsSource = items;
        // 显示文字走 DisplayChoice.ToString()（见那里的注释）

        // 默认选第一块已连接的显示器（没有就整个桌面）；
        // 重建时按序号或设备名保住用户原来选的那块屏
        int firstReal = items.Count > 2 ? 2 : 0;
        int defaultIdx = firstReal;
        if (preserveIndex is int want)
        {
            int found = items.FindIndex(i => i.Index == want);
            if (found >= 0) defaultIdx = found;
        }
        if (defaultIdx == firstReal && !string.IsNullOrWhiteSpace(preserveDeviceName))
        {
            int byName = items.FindIndex(i =>
                i.DeviceName.Contains(preserveDeviceName, StringComparison.OrdinalIgnoreCase));
            if (byName >= 0) defaultIdx = byName;
        }
        DisplayCombo.SelectedIndex = defaultIdx;
        UpdateDisplayHint();
    }

    /// <summary>在显示器的下拉框旁边说明当前选的是哪块屏。</summary>
    private void UpdateDisplayHint()
    {
        if (DisplayHint is null || DisplayCombo is null) return;
        var sel = DisplayCombo.SelectedItem as DisplayChoice;
        if (sel is null) { SetText(DisplayHint, ""); return; }

        if (sel.Index == -2)
        {
            SetText(DisplayHint, Loc.Get("Main_DisplayHint_AutoSecondary"));
            return;
        }
        if (sel.Index < 0)
        {
            SetText(DisplayHint, Loc.Get("Main_DisplayHint_All"));
            return;
        }

        // 下拉框里前两项是「整个桌面」「自动副屏」，其余才是具体的屏
        bool hasSecondary = _displayItems.Count(d => d.Index >= 0) > 1;   // 整个桌面 + 主屏 + 至少一块副屏
        SetText(DisplayHint, hasSecondary
            ? Loc.Get("Main_DisplayHint_Secondary", sel.Detail)
            : Loc.Get("Main_DisplayHint_Single", sel.Detail));
    }

    private void OnDisplaySelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || DisplayCombo is null) return;
        _displayTouched = true;
        var sel = DisplayCombo.SelectedItem as DisplayChoice;
        _savedDisplayIndex = sel?.Index ?? -1;
        _savedDisplayName = sel?.DeviceName ?? "";
        UpdateDisplayHint();
        ApplyTargetToRunner();
        SaveOptionsToDisk(Loc.Get("Main_What_Display"), announce: false);
    }

    // ---------- 扩展副屏模式（第二块独立屏幕 / 虚拟显示器） ----------

    private void UpdateExtendDisplayUi(ScreenLink.Windows.Core.Configuration.SessionCatalog.Health? health)
    {
        if (ExtendStatusText is null || ExtendHintText is null) return;

        string topoName;
        bool hasVirtual;
        string virtualName;
        bool hasInactive;
        string secondaryDetail = "";

        if (health is not null && !string.IsNullOrEmpty(health.DisplayTopology))
        {
            topoName = health.DisplayTopology;
            hasVirtual = health.HasVirtualDisplay;
            virtualName = health.VirtualDisplayName ?? "";
            hasInactive = health.HasInactiveDisplay;
            var sec = health.Displays.FirstOrDefault(d => !d.IsPrimary && d.Width > 0 && d.Height > 0);
            if (sec is not null) secondaryDetail = $"{sec.Width}×{sec.Height}";
        }
        else
        {
            var local = DisplayTopologyManager.GetStatus();
            topoName = local.Mode.ToString();
            hasVirtual = local.HasVirtualDisplayDriver;
            virtualName = local.VirtualDisplayName;
            hasInactive = local.HasInactiveDisplay;
            if (local.SecondaryDisplay is { } sec) secondaryDetail = $"{sec.Width}×{sec.Height}";
        }

        string statusText = topoName switch
        {
            nameof(DisplayTopologyMode.Extend) => secondaryDetail.Length > 0
                ? Loc.Get("Main_Extend_Status_Extend", secondaryDetail)
                : Loc.Get("Main_Extend_Status_ExtendGeneric"),
            nameof(DisplayTopologyMode.Clone) => Loc.Get("Main_Extend_Status_Clone"),
            nameof(DisplayTopologyMode.InternalOnly) => Loc.Get("Main_Extend_Status_InternalOnly"),
            _ => Loc.Get("Main_Extend_Status_Single"),
        };

        bool hasBundledVdd = VirtualDisplayDriverInstaller.IsBundledPackagePresent();
        string hintText = topoName switch
        {
            nameof(DisplayTopologyMode.Extend) => Loc.Get("Main_Extend_Hint_Extend"),
            nameof(DisplayTopologyMode.Clone) or nameof(DisplayTopologyMode.InternalOnly) =>
                Loc.Get("Main_Extend_Hint_CanSwitch"),
            _ when hasVirtual => Loc.Get("Main_Extend_Hint_HasVdd",
                string.IsNullOrEmpty(virtualName) ? "IddCx" : virtualName),
            _ when hasInactive => Loc.Get("Main_Extend_Hint_CanSwitch"),
            _ when hasBundledVdd => Loc.Get("Main_Extend_Hint_BundledVdd"),
            _ => Loc.Get("Main_Extend_Hint_NeedVdd"),
        };

        SetText(ExtendStatusText, statusText);
        ExtendStatusText.Foreground = topoName == nameof(DisplayTopologyMode.Extend)
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x7F, 0xD1, 0xA0))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF0, 0xB2, 0x7A));
        SetText(ExtendHintText, hintText);

        // ⚠️ 驱动装了就**不再显示**「一键安装」—— 装没装是**状态**，不是待办的事。
        //    一直摆着一个"安装"按钮，用户会以为驱动没装上（实测装完它还在显示）。
        if (BtnInstallVdd is not null)
        {
            BtnInstallVdd.Visibility = hasVirtual ? Visibility.Collapsed : Visibility.Visible;
            BtnInstallVdd.Content = hasBundledVdd
                ? Loc.Get("Main_Extend_Btn_InstallVddBundled")
                : Loc.Get("Main_Extend_Btn_InstallVdd");
        }

        // 「扩展副屏 ⇄ 转成主屏」：**同一个按钮，两个功能互相转换**。
        //
        //   已是扩展副屏 → 显示「转成主屏（只用主屏）」→ 点它收回扩展；
        //   还没扩展     → 显示「一键切换为扩展副屏」→ 点它扩出副屏。
        //
        // ⚠️ 切换要几秒（可能要重启虚拟屏设备节点），这段时间按钮**保持禁用**：
        //    再点一下就会和上一次操作打架（flag 互相覆盖、状态错乱）。
        //    等健康文件确认了新状态，才重新启用并换成**另一个功能**。
        if (BtnEnableExtend is not null)
        {
            bool isExtend = topoName == nameof(DisplayTopologyMode.Extend);
            string backLabel = Loc.Get("Main_Extend_Btn_BackToPrimary");
            string extendLabel = Loc.Get("Main_Extend_Btn_Enable");

            if (_pendingExtendAction is not null)
            {
                // 目标状态到了没有？
                bool reached = _pendingExtendAction == "extend" ? isExtend : !isExtend;
                bool timedOut = (DateTime.Now - _pendingExtendActionAt).TotalSeconds
                                > ExtendActionTimeoutSeconds;

                if (reached)
                {
                    _pendingExtendAction = null;
                    BtnEnableExtend.IsEnabled = true;
                    BtnEnableExtend.Content = isExtend ? backLabel : extendLabel;
                }
                else if (timedOut)
                {
                    // 切换没成功（或健康文件没更新）→ 放弃待办，把按钮放回去，
                    // 别让它永远灰着。
                    AppendLog(Loc.Get("Main_Log_ExtendActionTimeout"));
                    _pendingExtendAction = null;
                    BtnEnableExtend.IsEnabled = true;
                    BtnEnableExtend.Content = isExtend ? backLabel : extendLabel;
                }
                else
                {
                    BtnEnableExtend.IsEnabled = false;
                    BtnEnableExtend.Content = Loc.Get("Main_Extend_Btn_Working");
                }
            }
            else
            {
                BtnEnableExtend.IsEnabled = true;
                BtnEnableExtend.Content = isExtend ? backLabel : extendLabel;
            }
        }

        // 副屏分辨率的提示（跟着健康文件里的实时分辨率走）
        UpdateSecondaryResolutionHint();
    }

    private async void OnEnableExtendDisplay(object sender, RoutedEventArgs e)
    {
        if (BtnEnableExtend is null) return;

        // ⚠️ 上一次切换还没落地 → 忽略这次点击。
        //    （按钮那会儿是禁用的，这里是双保险：状态别被点乱。）
        if (_pendingExtendAction is not null) return;

        // 单屏且未装虚拟显示器驱动时：若程序包已内置驱动，直接引导一键自动安装，避免点完"看似没反应"
        var curTopo = _lastHealth?.DisplayTopology;
        bool hasVdd = _lastHealth is not null
            ? (_lastHealth.HasVirtualDisplay || _lastHealth.HasInactiveDisplay)
            : (DisplayTopologyManager.GetStatus() is { } st && (st.HasVirtualDisplayDriver || st.HasInactiveDisplay || st.HasSecondary));
        bool isSingle = string.IsNullOrEmpty(curTopo)
            ? DisplayTopologyManager.GetStatus().Mode == DisplayTopologyMode.Single
            : curTopo == nameof(DisplayTopologyMode.Single);

        // 按钮是**双态**的：当前已经是扩展副屏 → 这个按钮现在是「转成主屏」，
        // 点它 = 收回扩展，只用主屏（反向操作）。
        //
        // ⚠️ 状态必须取**代理会话**的（健康文件里的 DisplayTopology）——
        //    界面进程枚举的是自己会话（RDP）的显示器，看到的不是那块副屏。
        bool isExtend = string.IsNullOrEmpty(curTopo)
            ? DisplayTopologyManager.GetStatus().Mode == DisplayTopologyMode.Extend
            : curTopo == nameof(DisplayTopologyMode.Extend);
        if (isExtend)
        {
            await SwitchBackToPrimaryAsync();
            return;
        }

        if (isSingle && !hasVdd)
        {
            if (VirtualDisplayDriverInstaller.IsBundledPackagePresent())
            {
                var confirm = System.Windows.MessageBox.Show(
                    this,
                    Loc.Get("Main_Extend_AutoInstallPrompt"),
                    Loc.Get("Main_Extend_Title"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm == MessageBoxResult.Yes)
                {
                    OnInstallVirtualDisplay(this, new RoutedEventArgs());
                }
                return;
            }
            else
            {
                System.Windows.MessageBox.Show(
                    this,
                    Loc.Get("Main_Extend_Hint_NeedVdd"),
                    Loc.Get("Main_Extend_Title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }
        }

        // 挂上待办：按钮保持禁用，直到健康文件确认拓扑真的变了。
        _pendingExtendAction = "extend";
        _pendingExtendActionAt = DateTime.Now;
        BtnEnableExtend.IsEnabled = false;
        BtnEnableExtend.Content = Loc.Get("Main_Extend_Btn_Working");

        try
        {
            if (ServiceRunningCached())
            {
                // 服务模式：写 flag 交给跑在控制台/交互式会话里的 Agent 执行 SetDisplayConfig
                string flag = Path.Combine(
                    ScreenLink.Windows.Core.Configuration.OptionsStore.ConfigDirectory,
                    "extend-display.flag");
                Directory.CreateDirectory(Path.GetDirectoryName(flag)!);
                File.WriteAllText(flag, "1");
                AppendLog(Loc.Get("Main_Log_ExtendRequested"));

                // 等待 Agent 切换并回写配置与健康文件（约 1~3 秒）
                await Task.Delay(2500);
                ReloadOptionsFromDisk();
                RefreshRemoteStatus();
            }
            else
            {
                // 本地模式：直接调用 CCD API 切换扩展显示并选中副屏
                var result = await Task.Run(() =>
                {
                    bool ok = DisplayTopologyManager.EnsureExtendedSecondaryDisplay(out var sec, out string detail);
                    return (ok, sec, detail);
                });

                if (result.ok && result.sec is not null)
                {
                    AppendLog(Loc.Get("Main_Log_ExtendSuccess", result.detail));
                    bool prev = _uiReady;
                    _uiReady = false;
                    try
                    {
                        InitDisplayCombo(result.sec.Index, result.sec.DeviceName);
                        RbDisplay.IsChecked = true;
                        _sourceTouched = true;
                        _displayTouched = true;
                        _savedDisplayIndex = result.sec.Index;
                        _savedDisplayName = result.sec.DeviceName;
                    }
                    finally { _uiReady = prev; }
                    UpdateSourceHint();
                    ApplyTargetToRunner();
                    SaveOptionsToDisk(Loc.Get("Main_What_Display"), announce: false);
                }
                else
                {
                    AppendLog(Loc.Get("Main_Log_ExtendFailed", result.detail));
                    System.Windows.MessageBox.Show(
                        this,
                        result.detail,
                        Loc.Get("Main_Extend_Title"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                UpdateExtendDisplayUi(_lastHealth);
            }
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_ExtendFailed", ex.Message));
        }
        finally
        {
            // ⚠️ **不在这里把按钮重新启用**：状态还没确认落地。
            //    由 UpdateExtendDisplayUi 在健康文件确认后解除待办，
            //    并把按钮换成**另一个功能**（扩展副屏 ⇄ 转成主屏）。
            UpdateExtendDisplayUi(_lastHealth);
        }
    }

    /// <summary>
    /// 「转成主屏」：收回扩展副屏，只用主屏。
    ///
    /// 这是「一键切换为扩展副屏」的**反向**操作 —— 已经在副屏模式时，
    /// 界面上的那个按钮会变成「转成主屏」。
    ///
    /// ⚠️ 服务模式下必须写 flag 请**代理**执行：
    ///    <c>SetDisplayConfig</c> 要在交互式会话（代理所在的那个）里跑，
    ///    界面进程自己跑会作用在错误的会话上。
    /// </summary>
    private async Task SwitchBackToPrimaryAsync()
    {
        if (BtnEnableExtend is null) return;

        // 挂上待办：按钮保持禁用，直到健康文件确认扩展真的收回了。
        // ⚠️ 这一步很关键 —— 收回扩展要几秒（可能要重启虚拟屏设备节点），
        //    这期间再点一下就会和上一次操作打架。
        _pendingExtendAction = "primary";
        _pendingExtendActionAt = DateTime.Now;
        BtnEnableExtend.IsEnabled = false;
        BtnEnableExtend.Content = Loc.Get("Main_Extend_Btn_Working");

        try
        {
            if (ServiceRunningCached())
            {
                string flag = Path.Combine(
                    ScreenLink.Windows.Core.Configuration.OptionsStore.ConfigDirectory,
                    "internal-display.flag");
                Directory.CreateDirectory(Path.GetDirectoryName(flag)!);
                File.WriteAllText(flag, "1");
                AppendLog(Loc.Get("Main_Log_ExtendBackRequested"));

                // 等代理切换并回写配置与健康文件（约 1~3 秒）
                await Task.Delay(2500);
                ReloadOptionsFromDisk();
                RefreshRemoteStatus();
            }
            else
            {
                var (ok, detail) = await Task.Run(() =>
                {
                    bool done = DisplayTopologyManager.SwitchToInternal(out string why);
                    return (done, why);
                });

                AppendLog(Loc.Get(ok ? "Main_Log_ExtendBackOk" : "Main_Log_ExtendBackFail", detail));

                if (ok)
                {
                    // 采集源回到"整个桌面"（现在唯一还亮着的那块屏 = 主屏）
                    bool prev = _uiReady;
                    _uiReady = false;
                    try
                    {
                        RbWholeScreen.IsChecked = true;
                        _sourceTouched = true;
                        _displayTouched = false;
                    }
                    finally { _uiReady = prev; }

                    UpdateSourceHint();
                    ApplyTargetToRunner();
                    SaveOptionsToDisk(Loc.Get("Main_What_Display"), announce: false);
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_ExtendBackFail", ex.Message));
        }
        finally
        {
            // ⚠️ **不在这里把按钮重新启用**：收回扩展还没确认落地。
            //    由 UpdateExtendDisplayUi 在健康文件确认后解除待办，
            //    并把按钮换成**另一个功能**（扩展副屏 ⇄ 转成主屏）。
            UpdateExtendDisplayUi(_lastHealth);
        }
    }

    private async void OnInstallVirtualDisplay(object sender, RoutedEventArgs e)
    {
        if (BtnInstallVdd is null) return;

        // 优先使用程序包内置的 vdd\ 驱动（全自动，不弹文件选择框）；仅在未内置时才弹文件选择框
        string? pkg = VirtualDisplayDriverInstaller.FindBundledInf();
        if (pkg is null)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = Loc.Get("Main_Extend_PickVddTitle"),
                Filter = "Virtual Display Driver (*.inf;*.msi;*.exe)|*.inf;*.msi;*.exe|All files (*.*)|*.*",
            };
            if (dlg.ShowDialog(this) != true) return;
            pkg = dlg.FileName;
        }

        BtnInstallVdd.IsEnabled = false;
        BtnInstallVdd.Content = Loc.Get("Main_Hid_Btn_Working");
        AppendLog(Loc.Get("Main_Log_VddInstalling", pkg));

        try
        {
            var progress = new Progress<string>(line => AppendLog("  " + line));
            var result = await VirtualDisplayDriverInstaller.InstallAsync(pkg, progress);
            if (result.Success)
            {
                AppendLog(Loc.Get("Main_Log_VddInstallOk"));
                if (result.RebootRequired) AppendLog(Loc.Get("Main_Log_VddReboot"));

                // 给 Windows PnP 一点时间初始化虚拟显示器，再自动切到扩展副屏并扫描
                await Task.Delay(1800);
                RefreshRemoteStatus();
                UpdateExtendDisplayUi(_lastHealth);

                // 恢复按钮后直接触发扩展副屏切换（跳过单屏确认弹窗）
                if (ServiceRunningCached())
                {
                    string flag = Path.Combine(
                        ScreenLink.Windows.Core.Configuration.OptionsStore.ConfigDirectory,
                        "extend-display.flag");
                    Directory.CreateDirectory(Path.GetDirectoryName(flag)!);
                    File.WriteAllText(flag, "1");
                    await Task.Delay(2500);
                    ReloadOptionsFromDisk();
                    RefreshRemoteStatus();
                }
                else
                {
                    var ext = await Task.Run(() =>
                    {
                        bool ok = DisplayTopologyManager.EnsureExtendedSecondaryDisplay(out var sec, out string detail);
                        return (ok, sec, detail);
                    });
                    if (ext.ok && ext.sec is not null)
                    {
                        bool prev = _uiReady;
                        _uiReady = false;
                        try
                        {
                            InitDisplayCombo(ext.sec.Index, ext.sec.DeviceName);
                            RbDisplay.IsChecked = true;
                            _sourceTouched = true;
                            _displayTouched = true;
                            _savedDisplayIndex = ext.sec.Index;
                            _savedDisplayName = ext.sec.DeviceName;
                        }
                        finally { _uiReady = prev; }
                        UpdateSourceHint();
                        ApplyTargetToRunner();
                        SaveOptionsToDisk(Loc.Get("Main_What_Display"), announce: false);
                    }
                }
                UpdateExtendDisplayUi(_lastHealth);

                System.Windows.MessageBox.Show(
                    this,
                    result.RebootRequired
                        ? Loc.Get("Main_Log_VddReboot")
                        : Loc.Get("Main_Log_VddInstallOk"),
                    Loc.Get("Main_Extend_Title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else
            {
                AppendLog(Loc.Get("Main_Log_VddInstallFail", result.Message));
                System.Windows.MessageBox.Show(
                    this,
                    Loc.Get("Main_Log_VddInstallFail", result.Message),
                    Loc.Get("Main_Extend_Title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_VddInstallFail", ex.Message));
        }
        finally
        {
            BtnInstallVdd.IsEnabled = true;
            UpdateExtendDisplayUi(_lastHealth);
        }
    }

    /// <summary>
    /// 用户点「扫描」：界面自己枚举不到代理会话的屏，
    /// 写一个 flag 请 Agent 重新枚举并把结果写回健康文件。
    /// Agent 下一轮（10 秒内）就会处理，之后这里轮询到新列表会自动刷新下拉。
    /// </summary>
    private void OnScanDisplays(object sender, RoutedEventArgs e)
    {
        try
        {
            string flag = Path.Combine(
                ScreenLink.Windows.Core.Configuration.OptionsStore.ConfigDirectory,
                "rescan-displays.flag");
            Directory.CreateDirectory(Path.GetDirectoryName(flag)!);
            File.WriteAllText(flag, "1");
            AppendLog(Loc.Get("Main_Log_DisplayScanRequested"));
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_DisplayScanFailed", ex.Message));
        }
    }

// ---------- 画质预设 ----------

    /// <summary>
    /// 画质预设：一键把帧率 + 码率 + 分辨率上限设好。
    ///
    /// 大多数人不想调三个滑块 —— 给三档就够用了：
    /// 省电（省 CPU/带宽）、均衡（默认）、高清（画面优先）。
    /// 预设只是**批量设值**，三个滑块依然可以单独微调（微调后预设显示为"自定义"）。
    ///
    /// ⚠️ 只存**文案 key**，显示时才 <c>Loc.Get</c> —— 切换语言时下拉框要重建。
    /// ⚠️ 下标必须稳定：<see cref="UpdatePresetSelection"/> / <see cref="OnPresetChanged"/>
    ///    都是按**下标**匹配的（最后一项永远是「自定义」）。
    /// </summary>
    private sealed record QualityPreset(string LabelKey, string HintKey, int Fps, int Mbps, int MaxW, int MaxH);

    private static readonly QualityPreset[] QualityPresets =
    {
        new("Main_Preset_PowerSave_Name", "Main_Preset_PowerSave_Hint", 15, 4, 1280, 720),
        new("Main_Preset_Balanced_Name", "Main_Preset_Balanced_Hint", 60, 16, 2560, 1440),
        new("Main_Preset_High_Name", "Main_Preset_High_Hint", 60, 30, 3840, 2160),
        new("Main_Preset_Custom_Name", "Main_Preset_Custom_Hint", 0, 0, 0, 0),
    };

    private void InitPresetCombo()
    {
        PresetCombo.ItemsSource = QualityPresets.Select(p => Loc.Get(p.LabelKey)).ToList();
        PresetCombo.SelectedIndex = 1;   // 默认"均衡"
        UpdatePresetHint();
    }

    /// <summary>切换语言后重建预设下拉框（保住当前下标）。</summary>
    private void RebuildPresetCombo()
    {
        if (PresetCombo is null) return;
        int idx = PresetCombo.SelectedIndex;
        PresetCombo.ItemsSource = null;
        PresetCombo.ItemsSource = QualityPresets.Select(p => Loc.Get(p.LabelKey)).ToList();
        PresetCombo.SelectedIndex = (idx >= 0 && idx < QualityPresets.Length) ? idx : QualityPresets.Length - 1;
    }

    /// <summary>根据当前滑块值判断落在哪个预设上（匹配不上就是"自定义"）。</summary>
    private void UpdatePresetSelection()
    {
        if (!_uiReady || PresetCombo is null) return;

        int fps = (int)Math.Round(FpsSlider.Value);
        int mbps = (int)Math.Round(BitrateSlider.Value);
        int w = SelectedMaxWidth(), h = SelectedMaxHeight();

        int idx = QualityPresets.Length - 1;   // 自定义
        for (int i = 0; i < QualityPresets.Length - 1; i++)
        {
            var p = QualityPresets[i];
            if (p.Fps == fps && p.Mbps == mbps && p.MaxW == w && p.MaxH == h) { idx = i; break; }
        }

        if (PresetCombo.SelectedIndex != idx) PresetCombo.SelectedIndex = idx;
        UpdatePresetHint();
        UpdateOverviewUi();
    }

    private void UpdatePresetHint()
    {
        if (PresetHint is null || PresetCombo is null) return;
        int i = PresetCombo.SelectedIndex;
        if (i >= 0 && i < QualityPresets.Length)
        {
            SetText(PresetHint, Loc.Get(QualityPresets[i].HintKey));
        }
    }

    private void OnPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || PresetCombo is null) return;

        int i = PresetCombo.SelectedIndex;
        if (i < 0 || i >= QualityPresets.Length) return;

        var p = QualityPresets[i];
        if (p.Fps == 0) { UpdatePresetSelection(); return; }   // "自定义"不做任何事

        bool prev = _uiReady;
        _uiReady = false;                     // 套用期间别触发保存
        try
        {
            FpsSlider.Value = p.Fps;
            BitrateSlider.Value = p.Mbps;
            SelectMaxRes(p.MaxW, p.MaxH);

            UpdateFpsText();
            UpdateBitrateText();
            UpdateMaxResHint();
        }
        finally
        {
            _uiReady = prev;
        }

        // 手动改了参数，预设就变成"自定义"了
        UpdatePresetSelection();
        ScheduleSave(Loc.Get("Main_What_Preset"));
        AppendLog(Loc.Get("Main_Log_PresetApplied", Loc.Get(p.LabelKey), p.Fps, p.Mbps));
    }
    /// <summary>把分辨率上限下拉框切到指定档位（找不到就加一条自定义项）。</summary>
    private void SelectMaxRes(int w, int h)
    {
        for (int i = 0; i < _maxResItems.Count; i++)
        {
            if (_maxResItems[i].W == w && _maxResItems[i].H == h)
            {
                MaxResCombo.SelectedIndex = i;
                return;
            }
        }
        var custom = new MaxResItem("", w, h, isCustom: true);
        MaxResCombo.Items.Add(custom.Label);
        _maxResItems.Add(custom);
        MaxResCombo.SelectedIndex = _maxResItems.Count - 1;
    }

    // ---------- 选项 ----------

    /// <summary>
    /// 标记界面控件是否已初始化完成。
    /// XAML 加载过程中会触发 RadioButton 的 Checked 事件，此时控件字段尚未赋值，
    /// 访问它们会抛 NullReferenceException。
    /// </summary>
    private bool _uiReady;

    private void OnSourceChanged(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;

        // 用户亲手动过采集源 → 之后保存就按单选框算，不再"原样写回"
        _sourceTouched = true;
        UpdateSourceHint();
        ApplyTargetToRunner();
        SaveOptionsToDisk(Loc.Get("Main_What_Source"), announce: false);
    }

    /// <summary>把界面上的采集源设置同步到正在运行的会话。</summary>
    private void ApplyTargetToRunner()
    {
        if (_runner is null) return;

        CaptureTarget? target = BuildTarget();
        if (target is null) return;

        _runner.Target = target;
        AppendLog(Loc.Get("Main_Log_SourceSwitched", target.Title));
    }

    private void UpdateSourceHint()
    {
        if (!_uiReady) return;

        // 只显示当前用得上的控件 —— 一屏三个选项 + 两组输入框，
        // 用户根本不知道该填哪一组。
        bool isWindow = RbWindow.IsChecked == true;
        bool isRegion = RbRegion.IsChecked == true;
        bool isDisplay = RbDisplay.IsChecked == true;

        WindowList.Visibility = isWindow ? Visibility.Visible : Visibility.Collapsed;
        RegionBox.Visibility = isRegion ? Visibility.Visible : Visibility.Collapsed;
        // ⚠️ 必须整行隐藏 DisplayPickRow，而不仅是 DisplayCombo —— 否则「扫描」按钮会悬空露在界面上
        if (DisplayPickRow is not null)
            DisplayPickRow.Visibility = isDisplay ? Visibility.Visible : Visibility.Collapsed;
        DisplayHint.Visibility = isDisplay ? Visibility.Visible : Visibility.Collapsed;

        RegionX.IsEnabled = isRegion;
        RegionY.IsEnabled = isRegion;
        RegionW.IsEnabled = isRegion;
        RegionH.IsEnabled = isRegion;

        if (isDisplay) UpdateDisplayHint();

        UpdateOverviewUi();
    }

    /// <summary>选了另一台平板 → 告诉正在跑的会话换设备。</summary>
    private void OnDeviceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;

        var device = SelectedDevice;
        if (device is null) return;

        SetDeviceTexts(device);

        if (_runner is not null)
        {
            _runner.Serial = device.Serial;
            AppendLog(Loc.Get("Main_Log_DeviceSwitched", device.DisplayName, device.Serial));
        }
    }

    private void OnFpsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (FpsText is not null) UpdateFpsText();
        if (_uiReady) { UpdatePresetSelection(); ScheduleSave(Loc.Get("Main_What_Fps")); }
    }

    private void UpdateFpsText()
    {
        if (!_uiReady) return;

        int fps = (int)Math.Round(FpsSlider.Value);
        FpsText.Text = $"{fps} fps";
        if (_runner is not null) _runner.Fps = fps;

        UpdateOverviewUi();
    }

    private void OnBitrateChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BitrateText is not null) UpdateBitrateText();
        if (_uiReady) { UpdatePresetSelection(); ScheduleSave(Loc.Get("Main_What_Bitrate")); }
    }

    private void UpdateBitrateText()
    {
        if (!_uiReady) return;

        int mbps = (int)Math.Round(BitrateSlider.Value);
        BitrateText.Text = $"{mbps} Mbps";
        if (_runner is not null) _runner.Bitrate = mbps * 1_000_000;

        UpdateOverviewUi();
    }

    private void OnTouchChanged(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        if (_runner is not null) _runner.TouchReturn = TouchCheck.IsChecked == true;
        UpdateOverviewUi();
        SaveOptionsToDisk(Loc.Get("Main_What_Touch"), announce: false);
    }

    // ---------- 分辨率上限 ----------

    /// <summary>
    /// 分辨率上限的候选值（宽 × 高）。
    ///
    /// ⚠️ 这只是**上限**。实际推多少像素取决于**源桌面本身的分辨率** ——
    ///    采集端不做放大（放大不会多出细节，只会白费码率和 CPU）。
    ///    所以 1080p 的源设成 2560 也还是 1080p 的内容。
    ///    想让 1080p 在平板上不糊，用平板端的「1:1」显示（1 像素对 1 像素）。
    /// </summary>
    private static readonly (string LabelKey, int W, int H)[] MaxResOptions =
    {
        ("Main_MaxRes_720p", 1280, 720),
        ("Main_MaxRes_1080p", 1920, 1080),
        ("Main_MaxRes_1440p", 2560, 1440),
        ("Main_MaxRes_4K", 3840, 2160),
        ("Main_MaxRes_Unlimited", 0, 0),
    };

    /// <summary>
    /// 分辨率上限下拉框里的每一项。
    ///
    /// ⚠️ <see cref="MaxResCombo"/> 的项和 <see cref="_maxResItems"/> **按下标并行** ——
    ///    取值一律走 <see cref="SelectedMaxWidth"/> / <see cref="SelectedMaxHeight"/>，
    ///    增删必须两边同步。
    /// ⚠️ 只存 key（自定义项存宽高），<see cref="Label"/> 每次按当前语言现算 ——
    ///    这样切换语言时只要重建下拉框就行。
    /// </summary>
    private sealed class MaxResItem
    {
        public MaxResItem(string labelKey, int w, int h, bool isCustom = false)
        {
            LabelKey = labelKey;
            W = w;
            H = h;
            IsCustom = isCustom;
        }

        public string LabelKey { get; }
        public int W { get; }
        public int H { get; }
        public bool IsCustom { get; }

        /// <summary>⚠️ 只用于上屏，逻辑判断一律用 <see cref="W"/> / <see cref="H"/>。</summary>
        public string Label => IsCustom
            ? (W <= 0 ? Loc.Get("Main_MaxRes_Unlimited") : Loc.Get("Main_MaxRes_Custom", W, H))
            : Loc.Get(LabelKey);
    }

    /// <summary>分辨率上限下拉框里的每一项（和 <see cref="MaxResOptions"/> 一一对应）。</summary>
    private readonly List<MaxResItem> _maxResItems = new();

    /// <summary>填充分辨率上限下拉框。</summary>
    private void InitMaxResCombo()
    {
        if (MaxResCombo is null) return;

        int curW = 2560, curH = 1440;
        try
        {
            // ⚠️ 配置可能是**加密**的（设置锁启用后）——
            //    直接当 JSON 解析会炸。用 OptionsStore 的只读接口（它认得加密格式）。
            if (ScreenLink.Windows.Core.Configuration.OptionsStore.TryReadConfigJson(out string text))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("MaxWidth", out var w) && w.TryGetInt32(out int mw)) curW = mw;
                if (doc.RootElement.TryGetProperty("MaxHeight", out var h) && h.TryGetInt32(out int mh)) curH = mh;
            }
        }
        catch { }

        int index = 1;
        for (int i = 0; i < MaxResOptions.Length; i++)
        {
            var opt = MaxResOptions[i];
            var item = new MaxResItem(opt.LabelKey, opt.W, opt.H);
            MaxResCombo.Items.Add(item.Label);
            _maxResItems.Add(item);
            if (opt.W == curW && opt.H == curH) index = i;
        }
        MaxResCombo.SelectedIndex = index;
        UpdateMaxResHint();
    }

    /// <summary>切换语言后重建分辨率上限下拉框（保住当前下标 —— 下标必须和 _maxResItems 对齐）。</summary>
    private void RebuildMaxResCombo()
    {
        if (MaxResCombo is null) return;
        int idx = MaxResCombo.SelectedIndex;
        MaxResCombo.Items.Clear();
        foreach (var item in _maxResItems) MaxResCombo.Items.Add(item.Label);
        MaxResCombo.SelectedIndex = (idx >= 0 && idx < _maxResItems.Count) ? idx : 0;
    }

    /// <summary>分辨率上限变了 → 更新运行中的会话。</summary>
    private void OnMaxResChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || MaxResCombo is null) return;
        if (MaxResCombo.SelectedIndex < 0) return;

        var opt = MaxResCombo.SelectedIndex < _maxResItems.Count
            ? _maxResItems[MaxResCombo.SelectedIndex]
            : new MaxResItem("Main_MaxRes_1440p", 2560, 1440);
        if (_runner is not null)
        {
            _runner.MaxWidth = opt.W;
            _runner.MaxHeight = opt.H;
        }
        UpdateMaxResHint();
        AppendLog(opt.W == 0
            ? Loc.Get("Main_Log_MaxResUnlimited")
            : Loc.Get("Main_Log_MaxRes", opt.W, opt.H));
        ScheduleSave(Loc.Get("Main_What_MaxRes"));
    }

    /// <summary>在控件旁边说明这个上限到底意味着什么（免得误解成"能变清晰"）。</summary>
    private void UpdateMaxResHint()
    {
        if (MaxResHint is null || MaxResCombo is null) return;
        if (MaxResCombo.SelectedIndex < 0 || MaxResCombo.SelectedIndex >= _maxResItems.Count) return;

        var opt = _maxResItems[MaxResCombo.SelectedIndex];
        MaxResHint.Text = opt.W == 0
            ? Loc.Get("Main_MaxResHint_Unlimited")
            : Loc.Get("Main_MaxResHint_Limited");
    }

    /// <summary>当前选中的分辨率上限宽度（0 = 不限）。</summary>
    private int SelectedMaxWidth() =>
        MaxResCombo is not null && MaxResCombo.SelectedIndex >= 0
            && MaxResCombo.SelectedIndex < _maxResItems.Count
            ? _maxResItems[MaxResCombo.SelectedIndex].W
            : 2560;

    /// <summary>当前选中的分辨率上限高度（0 = 不限）。</summary>
    private int SelectedMaxHeight() =>
        MaxResCombo is not null && MaxResCombo.SelectedIndex >= 0
            && MaxResCombo.SelectedIndex < _maxResItems.Count
            ? _maxResItems[MaxResCombo.SelectedIndex].H
            : 1440;

    // ---------- 编码器 ----------

    /// <summary>
    /// 下拉框里的一项（标签 + 存到配置里的值）。
    ///
    /// ⚠️ 用**对象**而不是靠下标去数组里取值：
    ///    下拉框一旦被重复填充（Add 两次），下标就和数组错位了，
    ///    存进配置的就是错的值（实测存进去过 "hardware"）。
    ///    直接取 SelectedItem 就不会错。
    ///
    /// ⚠️ 只存**文案 key** —— <see cref="ToString"/> 每次按当前语言现算。
    ///    逻辑判断一律走 <see cref="Value"/>，绝不能拿显示文字去比对。
    /// </summary>
    private sealed class ComboItem
    {
        public ComboItem(string labelKey, string value) { LabelKey = labelKey; Value = value; }
        public string LabelKey { get; }
        public string Value { get; }
        public override string ToString() => Loc.Get(LabelKey);
    }

    /// <summary>编码器选项。</summary>
    private static readonly ComboItem[] EncoderOptions =
    {
        new("Main_Encoder_Software", "software"),
        new("Main_Encoder_Hardware", "hardware"),
    };

    /// <summary>码率控制方式选项。</summary>
    private static readonly ComboItem[] RateControlOptions =
    {
        new("Main_RateControl_Icq", "icq"),
        new("Main_RateControl_Cbr", "cbr"),
        new("Main_RateControl_Vbr", "vbr"),
    };

    /// <summary>链路模式选项。</summary>
    private static readonly ComboItem[] LinkModeOptions =
    {
        new("Main_Link_Auto", "auto"),
        new("Main_Link_Usb", "usb"),
        new("Main_Link_Wifi", "wifi"),
    };

    /// <summary>
    /// 用 <paramref name="options"/> 重建下拉框，并按 <see cref="ComboItem.Value"/> 保住选中项。
    /// （切换语言时用 —— 标签不是绑定，不会自己刷新。）
    /// </summary>
    private static void RebuildComboItems(System.Windows.Controls.ComboBox? combo, ComboItem[] options)
    {
        if (combo is null) return;

        string value = (combo.SelectedItem as ComboItem)?.Value ?? "";
        combo.Items.Clear();
        foreach (var item in options) combo.Items.Add(item);

        int idx = 0;
        if (value.Length > 0)
        {
            for (int i = 0; i < options.Length; i++)
            {
                if (options[i].Value == value) { idx = i; break; }
            }
        }
        combo.SelectedIndex = idx;
    }

    /// <summary>填链路模式下拉框。</summary>
    private void InitLinkModeCombo()
    {
        if (LinkModeCombo is null) return;

        LinkModeCombo.Items.Clear();
        foreach (var item in LinkModeOptions) LinkModeCombo.Items.Add(item);
        LinkModeCombo.SelectedIndex = 0;
        UpdateLinkModeUi();
    }

    /// <summary>按当前选择显示/隐藏 WiFi 地址那一行，并更新说明。</summary>
    private void UpdateLinkModeUi()
    {
        if (LinkModeCombo is null || WifiBox is null) return;

        string mode = (LinkModeCombo.SelectedItem as ComboItem)?.Value ?? "auto";
        bool wifiUsed = mode is "auto" or "wifi";

        // 只有 WiFi 可能用到地址；纯 USB 模式把这一块收起来，
        // 免得用户以为"这里要填什么"。
        WifiBox.Visibility = wifiUsed ? Visibility.Visible : Visibility.Collapsed;

        // 广播只在 WiFi 模式有意义（USB 一根线只能接一台平板）——
        // USB 模式下把这个开关藏起来并**强制关掉**，
        // 否则用户勾上了却什么都没发生（因为代理会忽略它）。
        if (BroadcastBox is not null)
        {
            bool broadcastUsable = wifiUsed;
            BroadcastBox.Visibility = broadcastUsable ? Visibility.Visible : Visibility.Collapsed;
            if (!broadcastUsable && BroadcastCheck is not null && BroadcastCheck.IsChecked == true)
            {
                BroadcastCheck.IsChecked = false;   // 会触发 OnBroadcastChanged
            }
        }
        UpdateBroadcastHint();

        UpdateLocalIpHint();

        // 配对码只在网络链路（WiFi / auto 的 WiFi 分支）用得上 —— 说明文字跟着变
        UpdatePairingModeHint();

        if (LinkModeHint is null) return;

        LinkModeHint.Text = mode switch
        {
            "usb" => Loc.Get("Main_LinkHint_Usb"),
            "wifi" => Loc.Get("Main_LinkHint_Wifi"),
            _ => Loc.Get("Main_LinkHint_Auto"),
        };

        UpdateOverviewUi();
    }

    /// <summary>广播开关的说明文字。</summary>
    private void UpdateBroadcastHint()
    {
        if (BroadcastHint is null) return;
        BroadcastHint.Text = BroadcastCheck?.IsChecked == true
            ? Loc.Get("Main_Broadcast_Hint_On")
            : Loc.Get("Main_Broadcast_Hint_Off");
    }

    /// <summary>勾选/取消「广播到所有平板」。</summary>
    private void OnBroadcastChanged(object sender, RoutedEventArgs e)
    {
        UpdateBroadcastHint();
        if (!_uiReady) return;
        ScheduleSave(Loc.Get("Main_Broadcast_Check"));
    }

    // ------------------------------------------------------------------
    // 配对码（WiFi / 局域网连接的身份认证，协议 v2）
    // ------------------------------------------------------------------
    //
    // 语义（见 docs/PAIRING-PLAN.md）：
    //   * USB（adb forward）**不需要**配对码 —— 那条路只走 127.0.0.1；
    //   * WiFi 连接第一次要平板输一次，之后平板自己存派生出来的密钥；
    //   * 点「重新生成」= 换一个新的 6 位码，**所有平板都要重新输一次**。

    /// <summary>界面上正在显示的配对码（来自配置文件，未格式化）。</summary>
    private string _pairingCode = "";

    /// <summary>
    /// 重画配对码区域。
    ///
    /// ⚠️ 这里**只读不写**：配对码由 <c>OptionsStore.Load()</c> 保证非空，
    ///    界面不能自己生成 —— 否则三个进程（服务/代理/界面）各算一个，
    ///    用户按界面上的码输入永远对不上，而且没有任何报错能指出这件事。
    /// </summary>
    private void RefreshPairingUi(string? code = null)
    {
        if (code is not null) _pairingCode = code;

        if (PairingCodeText is not null)
        {
            PairingCodeText.Text = string.IsNullOrEmpty(_pairingCode)
                ? "— —"
                : ScreenLink.Windows.Core.Protocol.LinkAuth.FormatCode(_pairingCode);
        }

        if (PairingUsbHint is not null)
        {
            // 说明什么时候需要它 —— 用户最常见的困惑是"我插着 USB 为什么还要码"
            PairingUsbHint.Text = Loc.Get("Main_Pair_UsbHint");
        }

        if (PairingCopyButton is not null)
            PairingCopyButton.IsEnabled = ScreenLink.Windows.Core.Protocol.LinkAuth
                .IsValidCode(_pairingCode);

        UpdatePairingModeHint();
    }

    /// <summary>
    /// 按当前连接方式提示"要不要用配对码"。
    ///
    /// 纯 USB 模式下配对码完全用不上 —— 明说一句，免得用户以为要输。
    /// </summary>
    private void UpdatePairingModeHint()
    {
        if (PairingStatusText is null) return;

        string mode = (LinkModeCombo?.SelectedItem as ComboItem)?.Value ?? "auto";
        string key = mode switch
        {
            "usb" => "Main_Pair_ModeUsb",
            "wifi" => "Main_Pair_ModeWifi",
            _ => "Main_Pair_ModeAuto",
        };

        PairingStatusText.Text = Loc.Get(key);
        PairingStatusText.Visibility = Visibility.Visible;
    }

    /// <summary>点「复制」：把 `123 456` 放进剪贴板（平板端输码时要对着看）。</summary>
    private void OnCopyPairingCode(object sender, RoutedEventArgs e)
    {
        if (!ScreenLink.Windows.Core.Protocol.LinkAuth.IsValidCode(_pairingCode)) return;

        try
        {
            // ⚠️ 剪贴板可能被别的进程占着（RDP / 输入法都会抢），SetText 会抛。
            //    失败时退化成"告诉用户手动抄"，而不是弹一个崩溃。
            System.Windows.Clipboard.SetText(
                ScreenLink.Windows.Core.Protocol.LinkAuth.FormatCode(_pairingCode));
            AppendLog(Loc.Get("Main_Log_PairingCopied"));
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, Loc.Get("Main_Pair_CopyFailed", ex.Message),
                Loc.Get("Main_Pair_Title"),
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// 点「重新生成」：换一个新的配对码。
    ///
    /// ⚠️ 必须先确认：这会**废掉所有已配对的平板**（它们手里的密钥是用旧码派生的），
    ///    用户下次连的时候要在平板上重新输码。这个后果不解释清楚，
    ///    用户会以为"点一下就好"，然后发现平板连不上了。
    /// </summary>
    private void OnRegeneratePairingCode(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(
            this,
            Loc.Get("Main_Pair_RegenerateConfirm"),
            Loc.Get("Main_Pair_Title"),
            System.Windows.MessageBoxButton.OKCancel,
            System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.Cancel);

        if (answer != System.Windows.MessageBoxResult.OK) return;

        try
        {
            var o = ScreenLink.Windows.Core.Configuration.OptionsStore.Load();

            // deviceId **不动** —— 它是平板"已配对电脑"的键，换了等于让平板
            // 把所有电脑的记录都丢掉（不只是这一台）。换配对码就够作废旧密钥了。
            o.PairingCode = ScreenLink.Windows.Core.Protocol.LinkAuth.NewPairingCode();
            ScreenLink.Windows.Core.Configuration.OptionsStore.TrySave(o);

            // 配置已保存 → 再把密钥交接给服务（服务可能刚重启过，
            // 它自己存的密钥副本要重新拿到，否则读不懂加密配置）。
            ScreenLink.Windows.Core.Configuration.UiLock.PublishKeyToService();

            // 代理那侧的退避表是按旧码的失败次数记的 —— 不清的话用户输对新码
            // 也可能先等 30 秒（"我明明输对了却连不上"）。
            // （代理自己也会在读到配置变化时清，这里清的是**本进程**那份，
            //   仅影响界面里看到的日志，但保持两边语义一致更不容易出错。）

            RefreshPairingUi(o.PairingCode);
            AppendLog(Loc.Get("Main_Log_PairingRegenerated",
                ScreenLink.Windows.Core.Protocol.LinkAuth.FormatCode(o.PairingCode)));
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_SaveFailed", ex.Message));
        }
    }

    // ------------------------------------------------------------------
    // 共享目录（平板浏览电脑文件）
    // ------------------------------------------------------------------

    /// <summary>界面上当前这组共享目录（按添加顺序，写回时就是这个顺序）。</summary>
    private readonly List<string> _shareFolders = new();

    /// <summary>
    /// 重画共享目录列表。
    ///
    /// 每行 = 一个路径 + 「移除」按钮。**行用 Button 不行**（这里不是可点行，
    /// 是要选目录），所以就用普通面板 + 按钮。
    /// </summary>
    private void RefreshShareListUi()
    {
        if (ShareListPanel is null) return;
        ShareListPanel.Children.Clear();

        foreach (string folder in _shareFolders.ToList())
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var tb = new TextBlock
            {
                Text = folder,
                Foreground = new SolidColorBrush(global::System.Windows.Media.Color.FromRgb(0xDC, 0xE0, 0xE8)),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = folder,
                Margin = new Thickness(0, 0, 8, 0),
            };
            Grid.SetColumn(tb, 0);
            row.Children.Add(tb);

            string captured = folder;
            var del = new global::System.Windows.Controls.Button
            {
                Content = Loc.Get("Main_Share_Remove"),
                Height = 26,
                Padding = new Thickness(10, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            del.Click += (_, _) =>
            {
                _shareFolders.Remove(captured);
                RefreshShareListUi();
                if (_uiReady) ScheduleSave(Loc.Get("Main_Share_Title"));
            };
            Grid.SetColumn(del, 1);
            row.Children.Add(del);

            ShareListPanel.Children.Add(row);
        }

        if (ShareEmptyHint is not null)
        {
            ShareEmptyHint.Text = Loc.Get("Main_Share_Empty");
            ShareEmptyHint.Visibility = _shareFolders.Count == 0
                ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>点「添加文件夹…」：选一个目录，加进共享列表。</summary>
    private void OnAddShareFolder(object sender, RoutedEventArgs e)
    {
        // ⚠️ UseWindowsForms=true → 这里有两个 OpenFileDialog（WinForms 和 WPF）。
        //    用 WPF 的 OpenFolderDialog 需要 .NET 8 + Windows SDK 版本号（本工程故意没有）。
        //    所以走 WinForms 的 FolderBrowserDialog，必须写全名。
        using var dlg = new global::System.Windows.Forms.FolderBrowserDialog
        {
            Description = Loc.Get("Main_Share_Pick"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        if (dlg.ShowDialog() != global::System.Windows.Forms.DialogResult.OK) return;

        string picked = (dlg.SelectedPath ?? "").Trim();
        if (picked.Length == 0) return;

        // 去重（大小写不敏感，Windows 路径就是这样）
        if (_shareFolders.Any(p => string.Equals(p, picked, StringComparison.OrdinalIgnoreCase)))
            return;

        // 别共享"整盘"和"整盘根"：那不是共享一个文件夹，是把整块盘摊开
        // （用户真想要这个效果，就多选几个子目录，语义还更明确）。
        string? root = Path.GetPathRoot(picked);
        if (root is not null &&
            string.Equals(picked.TrimEnd(Path.DirectorySeparatorChar),
                          root.TrimEnd(Path.DirectorySeparatorChar),
                          StringComparison.OrdinalIgnoreCase))
        {
            System.Windows.MessageBox.Show(this, Loc.Get("Main_Share_RootWarn"), Loc.Get("Main_Share_Title"),
                            System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        _shareFolders.Add(picked);
        RefreshShareListUi();
        if (_uiReady) ScheduleSave(Loc.Get("Main_Share_Title"));
    }

    /// <summary>
    /// 显示本机局域网 IP —— 平板端「手动连接」要填的就是它。
    ///
    /// 只列私网地址、排除虚拟网卡（VPN/WSL/蓝牙），
    /// 否则用户会拿着 169.254.x.x 或 WSL 的 172.x 去填，白试半天。
    /// </summary>
    private void UpdateLocalIpHint()
    {
        if (LocalIpHint is null) return;

        try
        {
            var ips = ScreenLink.Windows.Core.Transport.LanDiscovery.LocalAddresses();
            int port = ScreenLink.Windows.Core.Configuration.OptionsStore.Load().Port;
            if (port <= 0) port = 50000;

            LocalIpHint.Text = ips.Count == 0
                ? Loc.Get("Main_LocalIp_None")
                : Loc.Get("Main_LocalIp_Hint",
                    string.Join(Loc.Get("Main_LocalIp_Or"), ips), port);
        }
        catch
        {
            LocalIpHint.Text = "";
        }
    }

    private void OnLinkModeChanged(object sender, SelectionChangedEventArgs e)    {
        if (!_uiReady) { UpdateLinkModeUi(); return; }
        UpdateLinkModeUi();
        ScheduleSave(Loc.Get("Main_What_LinkMode"));
    }

    private void OnWifiHostChanged(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        ScheduleSave(Loc.Get("Main_What_WifiHost"));
        _ = VerifyWifiHostAsync();
    }

    /// <summary>
    /// 「端口」输入框失焦：解析并保存。
    ///
    /// ⚠️ 端口是**协议级**的（平板 listen / 电脑 listen / 电脑拨号 / adb 隧道目标
    ///    都用它），所以填错的后果是"完全连不上" —— 必须当场校验，
    ///    非法值直接退回原来的（并在框里标红），而不是默默写一个坏值下去。
    /// </summary>
    private void OnPortChanged(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        if (PortBox is null) return;

        string text = (PortBox.Text ?? "").Trim();
        if (int.TryParse(text, out int port) && port is > 0 and <= 65535)
        {
            UpdatePortHint();
            ScheduleSave(Loc.Get("Main_What_Port"));
            return;
        }

        // 非法 → 还原成配置里的值
        var options = ScreenLink.Windows.Core.Configuration.OptionsStore.Load();
        PortBox.Text = (options.Port > 0 ? options.Port : 50000).ToString();
        UpdatePortHint();
    }

    /// <summary>
    /// 解析端口输入框；非法就退回 <paramref name="fallback"/>。
    /// </summary>
    private static int ParsePortBox(string? text, int fallback)
    {
        if (int.TryParse((text ?? "").Trim(), out int port) && port is > 0 and <= 65535) return port;
        return fallback > 0 ? fallback : 50000;
    }

    /// <summary>端口框旁边的说明（跟着当前值走）。</summary>
    private void UpdatePortHint()
    {
        if (PortHint is null) return;
        int port = 50000;
        if (int.TryParse((PortBox?.Text ?? "").Trim(), out int p) && p is > 0 and <= 65535) port = p;
        PortHint.Text = Loc.Get("Main_Link_PortHint2", port);
    }

    /// <summary>点「自动发现」：广播扫一遍局域网，把找到的平板填进地址框。</summary>
    private async void OnDetectTablet(object sender, RoutedEventArgs e)
    {
        if (WifiDetectButton is null) return;

        WifiDetectButton.IsEnabled = false;
        WifiDetectButton.Content = Loc.Get("Main_Btn_Searching");
        SetWifiHint("Main_Wifi_Discovering");

        try
        {
            var options = ScreenLink.Windows.Core.Configuration.OptionsStore.Load();
            var found = await ScreenLink.Windows.Core.Transport.LanDiscovery.DiscoverAsync(
                options.DiscoveryPort > 0 ? options.DiscoveryPort : 50001,
                options.DiscoveryTimeoutMs > 0 ? options.DiscoveryTimeoutMs : 3000,
                null);

            if (found is null)
            {
                SetWifiHint("Main_Wifi_NotFound");
            }
            else
            {
                // 发现的应答里带了对端监听端口 —— 把它一起填进去。
                // 只填 IP 的话，对端要是没在 5000 上监听（改过端口 / 端口转发），
                // 用户看到的地址是对的却连不上。
                int foundPort = found.Port > 0 ? found.Port : 50000;
                int defaultPort = options.Port > 0 ? options.Port : 50000;
                if (WifiHostBox is not null)
                    WifiHostBox.Text = ScreenLink.Windows.Core.Transport.HostPort
                        .Format(found.Address, foundPort, defaultPort);
                SetWifiHint("Main_Wifi_Found", found.Name, found.Address);
                AppendLog(Loc.Get("Main_Log_WifiFound", found.Name, found.Address, foundPort));
                ScheduleSave(Loc.Get("Main_What_WifiHost"));
            }
        }
        catch (Exception ex)
        {
            SetWifiHint("Main_Wifi_DiscoverFailed", ex.Message);
        }
        finally
        {
            WifiDetectButton.IsEnabled = true;
            WifiDetectButton.Content = Loc.Get("Main_Btn_AutoDiscover");
        }
    }

    /// <summary>手填了地址后，顺手探一下端口通不通，给个立刻的反馈。</summary>
    private async Task VerifyWifiHostAsync()
    {
        if (WifiHostBox is null || WifiHint is null) return;

        string host = (WifiHostBox.Text ?? "").Trim();
        if (host.Length == 0)
        {
            SetWifiHint("Main_Wifi_EmptyHint");
            return;
        }

        var options = ScreenLink.Windows.Core.Configuration.OptionsStore.Load();
        int port = options.Port > 0 ? options.Port : 50000;

        // 地址可能带端口（跨网段做端口转发时）—— 探的必须是**真正要连的那个**
        // 端口，否则用户看到"能连通"却连不上，比不给反馈还糟。
        if (ScreenLink.Windows.Core.Transport.HostPort.Parse(host, port) is { } hp)
        {
            host = hp.Host;
            port = hp.Port;
        }

        SetWifiHint("Main_Wifi_Testing", host, port);
        bool ok = await ScreenLink.Windows.Core.Transport.LanDiscovery.ProbeTcpAsync(host, port, 1500);

        SetWifiHint(ok ? "Main_Wifi_Reachable" : "Main_Wifi_Unreachable", host, port, port);
    }

    /// <summary>填编码器相关的下拉框。</summary>
    private void InitEncoderCombos()
    {
        if (EncoderCombo is null) return;

        EncoderCombo.Items.Clear();
        foreach (var item in EncoderOptions) EncoderCombo.Items.Add(item);
        EncoderCombo.SelectedIndex = 0;

        RateControlCombo.Items.Clear();
        foreach (var item in RateControlOptions) RateControlCombo.Items.Add(item);
        RateControlCombo.SelectedIndex = 0;

        UpdateEncoderHint();
    }

    /// <summary>
    /// 说明当前编码器能不能调 —— 这是**实测**结论，不是猜的。
    ///
    /// 微软自带的软件编码器**不实现 ICodecAPI**（实测 E_NOINTERFACE），
    /// 所以码率控制方式、QP、GOP 在它上面**都是摆设**；
    /// 硬件编码器（QSV/NVENC/AMF）都实现 → 那些参数才真的有用。
    /// </summary>
    private void UpdateEncoderHint()
    {
        if (EncoderHint is null || EncoderCombo is null) return;

        bool hardware = (EncoderCombo.SelectedItem as ComboItem)?.Value == "hardware";
        EncoderHint.Text = hardware
            ? Loc.Get("Main_EncoderHint_Hardware")
            : Loc.Get("Main_EncoderHint_Software");

        // ⚠️ 选了硬件但**实际用的是软件**时，必须说出来 ——
        //    硬件编码器初始化失败会静默退回软件，用户只看"编码器"名字
        //    根本发现不了自己选的硬件没生效（码率/QP/GOP 全都成了摆设）。
        if (hardware && _lastEncoderWasSoftware && _lastEncoderName.Length > 0)
        {
            EncoderHint.Text = Loc.Get("Main_EncoderHint_Fallback", _lastEncoderName);
        }

        UpdateOverviewUi();
    }

    /// <summary>记住"实际用的编码器"，好在下一次刷新提示时判断"选了硬件却用不上"。</summary>
    private string _lastEncoderName = "";
    private bool _lastEncoderWasSoftware;

    /// <summary>把编码器名字和"是不是硬件"拼成显示文本。</summary>
    private string FormatEncoderName(string name, bool isHardware)
    {
        _lastEncoderName = name;
        _lastEncoderWasSoftware = !isHardware;
        return isHardware
            ? Loc.Get("Main_EncoderName_Hardware", name)
            : Loc.Get("Main_EncoderName_Software", name);
    }

    private void OnEncoderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        UpdateEncoderHint();
        ScheduleSave(Loc.Get("Main_What_Encoder"));
    }

    private void OnRateControlChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        UpdateOverviewUi();
        ScheduleSave(Loc.Get("Main_What_RateControl"));
    }

    /// <summary>平板端改了触摸回传开关，同步更新 Windows 端界面（以平板端为准）。</summary>
    private void OnTouchReturnChangedFromTablet(bool enabled)
    {
        Dispatcher.Invoke(() =>
        {
            if (TouchCheck.IsChecked != enabled)
            {
                TouchCheck.IsChecked = enabled;
                AppendLog(enabled ? Loc.Get("Main_Log_TouchOn") : Loc.Get("Main_Log_TouchOff"));
            }
        });
    }

    // ---------- 自动连接 ----------

    /// <summary>
    /// 启动自动连接：持续检测 USB 设备，插上即自动投屏，拔掉自动断开并等待重连。
    /// </summary>
    private void StartAutoConnect()
    {
        if (_runner is not null || _adb is null)
        {
            if (_adb is null) AppendLog(Loc.Get("Main_Log_NoAdbTunnel"));
            return;
        }

        CaptureTarget? target = BuildTarget();
        if (target is null) return;

        // 链路配置以**磁盘上的配置文件**为准 —— 设置窗口和代理读的是同一个文件，
        // 用户在这里改了「连接方式」，代理每 10 秒重读后自动生效。
        var linkOpts = ScreenLink.Windows.Core.Configuration.OptionsStore.Load();

        _runner = new LinkSessionRunner(_adb)
        {
            Target = target,
            Fps = (int)Math.Round(FpsSlider.Value),
            Bitrate = (int)Math.Round(BitrateSlider.Value) * 1_000_000,
            TouchReturn = TouchCheck.IsChecked == true,
            MaxWidth = SelectedMaxWidth(),
            MaxHeight = SelectedMaxHeight(),
            LinkMode = linkOpts.LinkMode,
            WifiHost = linkOpts.WifiHost,
            WifiPort = linkOpts.Port,
            IncomingPort = linkOpts.Port,
            DevicePort = linkOpts.Port,
            DiscoveryPort = linkOpts.DiscoveryPort,
            DiscoveryTimeoutMs = linkOpts.DiscoveryTimeoutMs,
            BroadcastMode = linkOpts.BroadcastMode,
            BroadcastMaxPeers = linkOpts.BroadcastMaxPeers,
            PairingCode = linkOpts.PairingCode,
            DeviceIdHex = linkOpts.DeviceId,
            AndroidPackage = linkOpts.AndroidPackage,
            AndroidActivity = linkOpts.AndroidActivity,
        };
        _runner.Log += AppendLog;
        _runner.StateChanged += OnStateChanged;
        _runner.StatsReceived += OnStats;
        _runner.TouchReturnChanged += OnTouchReturnChangedFromTablet;

        SetToggleTexts("Main_Btn_StopAuto", null);
        SetStatusText("Main_Status_WaitingDevice");
        _runner.Start();
    }

    /// <summary>停止自动连接（断开当前会话，不再自动重连）。</summary>
    private async Task StopAutoConnectAsync()
    {
        if (_runner is null) return;

        LinkSessionRunner runner = _runner;
        _runner = null;

        await runner.StopAsync();
        await runner.DisposeAsync();

        SetToggleTexts("Main_Btn_StartAuto", null);
        SetStatusText("Main_Status_NotConnected");
        SessionText.Text = "—";
    }

    private async void OnToggle(object sender, RoutedEventArgs e)
    {
        // ─────────────────────────────────────────────────────────────
        // 主按钮现在只是「服务状态的引导」，推流一律由服务 + Agent 负责。
        // 旧实现会让界面自己推流（StartAutoConnect），那在服务模式下会和
        // Agent 抢同一个 USB 隧道 / 5000 端口；而且服务没装时也不该偷偷
        // 降级成「关掉窗口就断」的临时推流。
        // ─────────────────────────────────────────────────────────────
        if (!ServiceInstaller.IsInstalled())
        {
            AppendLog(Loc.Get("Main_Log_ServiceNotInstalled"));

            // 「以后不再询问」→ 直接装；否则弹确认窗口（和启动流程同一套语义）
            if (ServiceInstaller.SkipPrompt)
                await AutoInstallServiceAsync();
            else
                ShowServiceSetup();
            return;
        }

        if (!ServiceRunning())
        {
            // 「服务装了但没跑」→ 真的去启动它（文案上写的就是「请启动服务」，
            // 那就得真的启动；以前这里只写一行日志，用户点了什么也没发生）。
            var start = ServiceInstaller.StartService();
            if (start.Success)
                AppendLog(Loc.Get("Main_Log_ServiceStarted"));
            else if (start.NeedElevation)
                AppendLog(Loc.Get("Main_Log_ServiceNeedAdmin", start.Message));
            else
                AppendLog(Loc.Get("Main_Log_ServiceStartFailed", start.Message));

            // 启动要几秒 —— 这里真问一次（把 10 秒缓存刷掉），
            // 让按钮立刻反映"已经开始启动了"，剩下的交给 2 秒轮询
            ServiceRunningFresh();
            RefreshServiceDependentUi();
            return;
        }

        AppendLog(Loc.Get("Main_Log_ServicePanelHint"));
        RefreshServiceDependentUi();
    }

    private CaptureTarget? BuildTarget()
    {
        if (!_uiReady) return null;

        if (RbWholeScreen.IsChecked == true)
        {
            var t = CaptureTarget.VirtualScreen();
            return t;
        }

        if (RbWindow.IsChecked == true)
        {
            if (WindowList.SelectedItem is not WindowItem item)
            {
                AppendLog(Loc.Get("Main_Log_PickWindow"));
                return null;
            }
            WindowInfo info = item.Info;
            return new CaptureTarget
            {
                Kind = SourceKind.Window,
                WindowHandle = info.Handle,
                Title = info.Title,
                X = info.Left,
                Y = info.Top,
                Width = info.Width,
                Height = info.Height,
            };
        }

        // 某块显示器（主屏 / 副屏）
        //
        // ⚠️ 这个分支以前**漏了** —— RbDisplay 选中时会掉到下面的"自定义区域"，
        //    去解析 RegionX/Y/W/H（那时用户没填过区域）→ 报"区域参数不对"，
        //    选显示器根本不生效。
        if (RbDisplay.IsChecked == true)
        {
            if (DisplayCombo.SelectedItem is not DisplayChoice choice)
            {
                AppendLog(Loc.Get("Main_Log_PickDisplay"));
                return null;
            }
            if (choice.Index < 0) return CaptureTarget.VirtualScreen();

            // 按**代理会话**的显示器列表拿几何信息（健康文件里的那份），
            // 不能用 ScreenCapture.ListDisplays()（那是本会话的屏）。
            var hd = _healthDisplays.FirstOrDefault(d => d.Index == choice.Index);
            if (hd is null)
            {
                AppendLog(Loc.Get("Main_Log_DisplayGone", choice.Index));
                return null;
            }
            return new CaptureTarget
            {
                Kind = SourceKind.Monitor,
                X = hd.Left,
                Y = hd.Top,
                Width = hd.Width,
                Height = hd.Height,
                Title = choice.Display + (choice.Detail.Length > 0 ? $"（{choice.Detail}）" : ""),
                DisplayIndex = choice.Index,
            };
        }

        // 自定义区域
        if (!int.TryParse(RegionX.Text, out int x) || !int.TryParse(RegionY.Text, out int y) ||
            !int.TryParse(RegionW.Text, out int w) || !int.TryParse(RegionH.Text, out int h) ||
            w <= 0 || h <= 0)
        {
            AppendLog(Loc.Get("Main_Log_BadRegion"));
            return null;
        }

        return new CaptureTarget
        {
            Kind = SourceKind.Region,
            X = x,
            Y = y,
            Width = w,
            Height = h,
            Title = Loc.Get("Main_Target_Region", x, y, w, h),
        };
    }

    private void OnStateChanged(ScreenLink.Windows.Core.Transport.LinkState state)
    {
        Dispatcher.Invoke(() =>
        {
            bool connected = state == ScreenLink.Windows.Core.Transport.LinkState.Connected;
            bool connecting = state == ScreenLink.Windows.Core.Transport.LinkState.Connecting;

            string key = state switch
            {
                ScreenLink.Windows.Core.Transport.LinkState.Connected => "Main_Status_Connected",
                ScreenLink.Windows.Core.Transport.LinkState.Connecting => "Main_Status_Connecting",
                _ => "Main_Status_WaitingDevice",
            };
            SetStatusText(key);
            StatusText.Foreground = connected
                ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x5A, 0xD1, 0x7E))
                : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x7F, 0xB2, 0xF0));

            SetStatusPill(key, connected ? StatusKind.Ok : connecting ? StatusKind.Busy : StatusKind.Idle);
        });
    }

    /// <summary>顶栏状态胶囊的三种状态。</summary>
    private enum StatusKind { Idle, Busy, Ok, Service }

    /// <summary>
    /// 状态胶囊当前的文案 key + 颜色（切换语言时靠它重新上屏）。
    /// </summary>
    private string _pillKey = "Main_Status_NotConnected";
    private StatusKind _pillKind = StatusKind.Idle;

    /// <summary>
    /// 设置顶栏状态胶囊的文字和颜色 —— 一眼就要能看出"现在是什么状态"。
    ///
    /// ⚠️ 参数是**文案 key**（不是已经翻译好的字符串），这样切换语言时
    ///    <see cref="ApplyStatusPill"/> 能按新语言重新上屏。
    /// </summary>
    private void SetStatusPill(string key, StatusKind kind)
    {
        _pillKey = key;
        _pillKind = kind;
        ApplyStatusPill();
    }

    /// <summary>按 <see cref="_pillKey"/> / <see cref="_pillKind"/> 上屏。</summary>
    private void ApplyStatusPill()
    {
        if (StatusPill is null || StatusDot is null || StatusPillText is null) return;

        StatusPillText.Text = Loc.Get(_pillKey);

        (int bgR, int bgG, int bgB, int bdR, int bdG, int bdB,
         int dotR, int dotG, int dotB, int fgR, int fgG, int fgB) = _pillKind switch
        {
            StatusKind.Ok => (0x14, 0x2A, 0x1E, 0x2C, 0x5A, 0x3C, 0x5A, 0xD1, 0x7E, 0x8B, 0xE6, 0xA8),
            StatusKind.Busy => (0x14, 0x22, 0x33, 0x2A, 0x44, 0x63, 0x7F, 0xB2, 0xF0, 0xA8, 0xCB, 0xF5),
            // ⚠️ 圆点用**绿色**（和 Ok 同一个色）：服务在运行就是一切正常，
            //    原来用灰蓝 (0x9A,0xA6,0xC4)，看着像"没在跑 / 状态不明"。
            //    底色/边框/文字仍保持灰蓝调 —— 用来和「已连接」区分开
            //    （那个是整颗胶囊都变绿，表示链路真的通了）。
            StatusKind.Service => (0x1A, 0x1F, 0x2B, 0x39, 0x40, 0x57, 0x5A, 0xD1, 0x7E, 0xC6, 0xD2, 0xE6),
            _ => (0x22, 0x26, 0x2E, 0x34, 0x3A, 0x45, 0x79, 0x80, 0x8E, 0xC3, 0xC9, 0xD4),
        };

        StatusPill.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)bgR, (byte)bgG, (byte)bgB));
        StatusPill.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)bdR, (byte)bdG, (byte)bdB));
        StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)dotR, (byte)dotG, (byte)dotB));
        StatusPillText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)fgR, (byte)fgG, (byte)fgB));
    }

    private void OnStats(int fps, float decodeMs)
    {
        Dispatcher.Invoke(() =>
        {
            PeerText.Text = $"{fps} fps";
            if (_runner is not null)
            {
                var size = _runner.VideoSize;
                ResolutionText.Text = size.Width > 0 ? $"{size.Width} × {size.Height}" : "—";
                EncoderText.Text = FormatEncoderName(_runner.EncoderName, _runner.EncoderIsHardware);

                string name = _runner.TabletDisplayName;
                if (name.Length > 0)
                {
                    PeerNameText.Text = name;
                    if (!name.Equals(DeviceText.Text, StringComparison.Ordinal))
                        SetDeviceTextLiteral(name);
                }
            }
        });
    }

    // ---------- 日志 ----------

    /// <summary>把日志全部复制到剪贴板（方便贴到聊天/工单里）。</summary>
    private void OnCopyLog(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrEmpty(LogText.Text)) return;
            System.Windows.Clipboard.SetText(LogText.Text);
            AppendLog(Loc.Get("Main_Log_Copied"));
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_CopyFailed", ex.Message));
        }
    }

    /// <summary>清空日志显示区（只清屏幕上的，文件里的日志不动）。</summary>
    private void OnClearLog(object sender, RoutedEventArgs e)
    {
        _log.Clear();
        LogText.Inlines.Clear();
    }

    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";

        // 已经在 UI 线程就直接写；不在就投递过去。
        // 原来的 Dispatcher.Invoke 是同步的 —— 从后台线程调用时会**阻塞那个线程**
        // 等 UI 线程处理完，而 UI 线程此刻可能正被日志重排卡住 → 越堵越慢。
        if (Dispatcher.CheckAccess()) AddLogLine(line);
        else Dispatcher.BeginInvoke(new Action(() => AddLogLine(line)));
    }

    // ------------------------------------------------------------------
    // 「书」：多页 + 翻页动画
    // ------------------------------------------------------------------
    //
    // 左侧是一本**书**，每页放一组设置。默认翻到第 1 页（当前配置总览），
    // 点顶栏的「设置」才翻到设置页。
    //
    // 翻页怎么做：给每页套一个 **RotateTransform3D（绕 Y 轴）**，
    // 配合 RenderTransformOrigin="0,0.5"（支点在左边缘中间 = 书脊）。
    // 绕 Y 轴转 = 纸面在竖直方向上侧过去，正好像翻一页纸；
    // 绕 Z 轴（普通 RotateTransform）只会像转门。
    //
    // WPF 的 2D 元素可以直接用 3D 变换渲染（Transform3DGroup 里放
    // RotateTransform3D），系统自带透视投影 —— 不用自己搭 Viewport3D，
    // 也就不会踩"ScrollViewer 塞进 3D 里滚动条/命中测试全乱"的坑。
    //
    // ⚠️ 别往 Transform3DGroup 里塞 PerspectiveTransform：
    //    ProjectionTransform 在组里有严格的子元素顺序要求，
    //    放错位置会抛 InvalidOperationException —— 启动即崩。
    //    只放 RotateTransform3D 就好，透视是自动的。
    //
    private static readonly string[] BookPageTitleKeys =
    {
        "Main_Page_Overview", "Main_Page_Link", "Main_Page_Source", "Main_Page_Quality", "Main_Page_More",
    };

    /// <summary>当前停在第几页（0 = 当前配置总览）。</summary>
    private int _bookPage = -1;

    /// <summary>翻页动画是否正在跑（跑的时候不接受新的翻页请求）。</summary>
    private bool _bookAnimating;

    /// <summary>每页的横向缩放（1 = 摊平，0 = 收到书脊里）。</summary>
    private readonly ScaleTransform?[] _bookScales = new ScaleTransform?[5];

    /// <summary>每页翻动时的小角度倾斜（让纸看起来是"立起来"的，不是被压扁）。</summary>
    private readonly RotateTransform?[] _bookTilts = new RotateTransform?[5];

    /// <summary>每页对应的 Grid。</summary>
    private FrameworkElement? BookPageElement(int index) => index switch
    {
        0 => BookPage0,
        1 => BookPage1,
        2 => BookPage2,
        3 => BookPage3,
        4 => BookPage4,
        _ => null,
    };

    /// <summary>建页签（书底部的页码条）和每页的变换。</summary>
    private void InitBook()
    {
        // 每页挂一组变换：横向缩放（纸收进书脊）+ 小角度倾斜（纸立起来）。
        //
        // ⚠️ 为什么不用真的 3D（RotateTransform3D + Viewport3D）：
        //    1) UIElement.RenderTransform 只吃 2D 的 Transform，
        //       Transform3D 是另一套继承链，塞不进去；
        //    2) 真 3D 得把控件塞进 Viewport3D/ContentVisual3D，
        //       那样**点击全废**（ContentVisual3D 不参与命中测试）——
        //       设置页里的下拉框、复选框就全点不动了。
        //    所以用 2D 的"收窄 + 微倾 + 淡入淡出"来模拟，
        //    视觉上同样是纸被翻过去，且交互一点不受影响。
        //
        // 支点：RenderTransformOrigin="0,0.5"（XAML 里设的）= 左侧书脊。
        //       缩小时纸是往书脊里收的，不是往中间压。
        for (int i = 0; i < 5; i++)
        {
            var page = BookPageElement(i);
            if (page is null) continue;

            var scale = new ScaleTransform(1, 1);
            var tilt = new RotateTransform(0);
            var group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(tilt);
            page.RenderTransform = group;

            _bookScales[i] = scale;
            _bookTilts[i] = tilt;
        }

        BuildBookTabs();
    }

    /// <summary>
    /// 建页签（书底部的页码条）。
    ///
    /// 单独拆出来是因为切换语言时要重建一遍（按钮不是绑定，不会自己刷新）。
    /// </summary>
    private void BuildBookTabs()
    {
        if (BookTabBar is null) return;
        BookTabBar.Children.Clear();
        for (int i = 0; i < BookPageTitleKeys.Length; i++)
        {
            int index = i;
            var btn = new System.Windows.Controls.Button
            {
                Content = Loc.Get(BookPageTitleKeys[i]),
                Margin = new Thickness(0, 0, 6, 0),
                Padding = new Thickness(11, 5, 11, 5),
                FontSize = 11.5,
                Tag = index,
            };
            btn.Click += (_, _) => FlipToBookPage(index);
            BookTabBar.Children.Add(btn);
        }
        UpdateBookTabHighlight();
    }

    /// <summary>翻到指定页（带动画）。</summary>
    private void FlipToBookPage(int index)
    {
        if (_bookAnimating) return;
        if (index < 0 || index >= BookPageTitleKeys.Length) return;

        var target = BookPageElement(index);
        if (target is null) return;

        // 已经在这一页了 → 什么都不做（否则会闪一下）
        if (_bookPage == index) return;

        var from = _bookPage;
        _bookPage = index;
        _bookAnimating = true;

        var fromEl = from >= 0 ? BookPageElement(from) : null;
        var fromScale = from >= 0 ? _bookScales[from] : null;
        var fromTilt = from >= 0 ? _bookTilts[from] : null;
        var toScale = _bookScales[index];
        var toTilt = _bookTilts[index];

        // 翻起来的那页要画在**上面**，否则会被新页盖住，看不到"翻"的动作
        if (fromEl is not null && BookPages is not null)
        {
            BookPages.Children.Remove(fromEl);
            BookPages.Children.Add(fromEl);
        }

        target.Visibility = Visibility.Visible;
        target.IsHitTestVisible = true;

        var dur = TimeSpan.FromMilliseconds(340);
        var ease = new System.Windows.Media.Animation.CubicEase
        {
            EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut,
        };

        var sb = new System.Windows.Media.Animation.Storyboard();

        // 旧页：横向收进书脊（1 → 0）+ 微微立起来（0° → -7°），后半程淡出。
        if (fromScale is not null)
        {
            var a = new System.Windows.Media.Animation.DoubleAnimation(1, 0, dur) { EasingFunction = ease };
            System.Windows.Media.Animation.Storyboard.SetTarget(a, fromScale);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(
                a, new System.Windows.PropertyPath(ScaleTransform.ScaleXProperty));
            sb.Children.Add(a);
        }
        if (fromTilt is not null)
        {
            var a = new System.Windows.Media.Animation.DoubleAnimation(0, -7, dur) { EasingFunction = ease };
            System.Windows.Media.Animation.Storyboard.SetTarget(a, fromTilt);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(
                a, new System.Windows.PropertyPath(RotateTransform.AngleProperty));
            sb.Children.Add(a);
        }
        if (fromEl is not null)
        {
            // 淡出放在后半程：前一段保持不透明，才看得出"整页纸在收"
            var a = new System.Windows.Media.Animation.DoubleAnimation(1, 0, dur)
            {
                BeginTime = TimeSpan.FromMilliseconds(dur.TotalMilliseconds * 0.45),
            };
            System.Windows.Media.Animation.Storyboard.SetTarget(a, fromEl);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(
                a, new System.Windows.PropertyPath(UIElement.OpacityProperty));
            sb.Children.Add(a);
        }

        // 新页：从书脊里展开（0 → 1）+ 淡入，起点比旧页晚一点
        // （先看到旧页收起来，再看到新页摊开 —— 这才是"翻"，不是"闪"）。
        if (toScale is not null)
        {
            toScale.ScaleX = 0;
            var a = new System.Windows.Media.Animation.DoubleAnimation(0, 1, dur)
            {
                EasingFunction = ease,
                BeginTime = TimeSpan.FromMilliseconds(dur.TotalMilliseconds * 0.3),
            };
            System.Windows.Media.Animation.Storyboard.SetTarget(a, toScale);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(
                a, new System.Windows.PropertyPath(ScaleTransform.ScaleXProperty));
            sb.Children.Add(a);
        }
        if (toTilt is not null)
        {
            toTilt.Angle = 5;
            var a = new System.Windows.Media.Animation.DoubleAnimation(5, 0, dur)
            {
                EasingFunction = ease,
                BeginTime = TimeSpan.FromMilliseconds(dur.TotalMilliseconds * 0.3),
            };
            System.Windows.Media.Animation.Storyboard.SetTarget(a, toTilt);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(
                a, new System.Windows.PropertyPath(RotateTransform.AngleProperty));
            sb.Children.Add(a);
        }
        {
            var a = new System.Windows.Media.Animation.DoubleAnimation(0, 1, dur)
            {
                BeginTime = TimeSpan.FromMilliseconds(dur.TotalMilliseconds * 0.3),
            };
            System.Windows.Media.Animation.Storyboard.SetTarget(a, target);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(
                a, new System.Windows.PropertyPath(UIElement.OpacityProperty));
            sb.Children.Add(a);
        }

        // 书脊阴影：翻页时压一条影在装订线上，像纸的投影
        if (BookShadow is not null)
        {
            var a = new System.Windows.Media.Animation.DoubleAnimation(0.9, 0, dur);
            System.Windows.Media.Animation.Storyboard.SetTarget(a, BookShadow);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(
                a, new System.Windows.PropertyPath(UIElement.OpacityProperty));
            sb.Children.Add(a);
        }

        sb.Completed += (_, _) =>
        {
            // 旧页收起来（还留着的话会盖住新页的点击）
            if (fromEl is not null)
            {
                fromEl.Opacity = 0;
                fromEl.IsHitTestVisible = false;
                fromEl.Visibility = Visibility.Collapsed;
            }
            if (fromScale is not null) fromScale.ScaleX = 1;
            if (fromTilt is not null) fromTilt.Angle = 0;

            target.Opacity = 1;
            target.IsHitTestVisible = true;
            if (toScale is not null) toScale.ScaleX = 1;
            if (toTilt is not null) toTilt.Angle = 0;
            if (BookShadow is not null) BookShadow.Opacity = 0;

            _bookAnimating = false;
            UpdateBookTabHighlight();
        };

        sb.Begin(this, isControllable: true);

        UpdateBookTabHighlight();
    }

    /// <summary>直接切到某页，不播动画（启动时用）。</summary>
    private void ShowBookPageImmediate(int index)
    {
        _bookPage = index;
        for (int i = 0; i < 5; i++)
        {
            var page = BookPageElement(i);
            if (page is null) continue;
            bool active = i == index;
            page.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            page.Opacity = active ? 1 : 0;
            page.IsHitTestVisible = active;
            var scale = _bookScales[i];
            if (scale is not null) scale.ScaleX = 1;
            var tilt = _bookTilts[i];
            if (tilt is not null) tilt.Angle = 0;
        }
        if (BookShadow is not null) BookShadow.Opacity = 0;
        UpdateBookTabHighlight();
    }

    /// <summary>页签高亮：当前页用亮色，其余用暗色。</summary>
    private void UpdateBookTabHighlight()
    {
        if (BookTabBar is null) return;
        foreach (var child in BookTabBar.Children)
        {
            if (child is not System.Windows.Controls.Button btn) continue;
            int index = btn.Tag is int i ? i : -1;
            bool active = index == _bookPage;
            btn.Background = active
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2F, 0x7A, 0xD6))
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x26, 0x2A, 0x31));
            btn.Foreground = active ? System.Windows.Media.Brushes.White
                                    : new System.Windows.Media.SolidColorBrush(
                                        System.Windows.Media.Color.FromRgb(0x9A, 0xA1, 0xAE));
            btn.BorderBrush = active ? new System.Windows.Media.SolidColorBrush(
                                           System.Windows.Media.Color.FromRgb(0x2F, 0x7A, 0xD6))
                                     : new System.Windows.Media.SolidColorBrush(
                                           System.Windows.Media.Color.FromRgb(0x31, 0x36, 0x3F));
        }

        // 顶栏按钮也跟着变：总览页显示「设置」，设置页显示「返回概览」
        if (SettingsToggle is null) return;
        bool onOverview = _bookPage == 0;
        SettingsToggle.Content = Loc.Get(onOverview ? "Main_Btn_Settings" : "Main_Btn_BackToOverview");
        SettingsToggle.ToolTip = Loc.Get(onOverview ? "Main_Tip_Settings" : "Main_Tip_BackToOverview");
    }

    /// <summary>顶栏「设置」按钮：在"当前配置"和"设置"之间来回翻。</summary>
    private void OnToggleSettingsPage(object sender, RoutedEventArgs e)
    {
        // 第 0 页是总览；其余都是设置页。
        // 在总览 → 跳到第一个设置页；在设置 → 回总览。
        FlipToBookPage(_bookPage == 0 ? 1 : 0);
    }

    /// <summary>总览页里的「去设置」按钮。</summary>
    private void OnOpenSettings(object sender, RoutedEventArgs e) => FlipToBookPage(1);

    /// <summary>顶栏「关于」按钮：项目介绍 / 作者 / 联系方式 / 捐赠。</summary>
    private void OnAbout(object sender, RoutedEventArgs e)
    {
        // Owner = this：模态挂在主窗口上，关掉它之前主窗口点不动
        var win = new AboutWindow { Owner = this };
        win.ShowDialog();
    }

    /// <summary>顶栏「帮助」按钮：怎么开始 / 各设置项含义 / 常见问题。</summary>
    private void OnHelp(object sender, RoutedEventArgs e)
    {
        var win = new HelpWindow { Owner = this };
        win.ShowDialog();
    }

    /// <summary>页码条：上一页。</summary>
    private void OnBookPrev(object sender, RoutedEventArgs e) => FlipToBookPage(Math.Max(0, _bookPage - 1));

    /// <summary>页码条：下一页。</summary>
    private void OnBookNext(object sender, RoutedEventArgs e) =>
        FlipToBookPage(Math.Min(BookPageTitleKeys.Length - 1, _bookPage + 1));

    // ------------------------------------------------------------------
    // 当前配置总览（第 1 页）
    // ------------------------------------------------------------------
    //
    // 这一页是**只读**的当前配置快照 —— 用户打开窗口第一眼看到的东西。
    // 数据直接从界面控件上取（控件才是用户刚改过的那份），
    // 所以改了设置翻回来看，数字一定是最新的。
    //
    private void UpdateOverviewUi()
    {
        if (OvSource is null) return;

        // ---- 投的是什么 ----
        string source = Loc.Get("Main_OvSource_WholeScreen");
        string sourceDetail = Loc.Get("Main_OvSource_WholeScreenDetail");
        if (RbWindow.IsChecked == true)
        {
            var w = WindowList.SelectedItem as WindowItem;
            source = w is null ? Loc.Get("Main_OvSource_Window") : Loc.Get("Main_OvSource_WindowNamed", w.Info.Title);
            sourceDetail = w is null ? Loc.Get("Main_OvSource_WindowNone") : $"{w.Info.ProcessName} · {w.Info.Width}×{w.Info.Height}";
        }
        else if (RbRegion.IsChecked == true)
        {
            source = Loc.Get("Main_OvSource_Region");
            sourceDetail = Loc.Get("Main_OvSource_RegionDetail", RegionW.Text, RegionH.Text, RegionX.Text, RegionY.Text);
        }
        else if (RbDisplay.IsChecked == true)
        {
            var d = DisplayCombo.SelectedItem as DisplayChoice;
            source = d is null ? Loc.Get("Main_OvSource_Display") : d.Display;
            sourceDetail = d is null ? "" : d.Detail;
        }
        SetText(OvSource, source);
        SetText(OvSourceDetail, sourceDetail);

        // ---- 四个关键数字 ----
        int mw = SelectedMaxWidth(), mh = SelectedMaxHeight();
        SetText(OvMaxRes, (mw <= 0 || mh <= 0) ? Loc.Get("Main_Ov_Unlimited") : $"{mw} × {mh}");
        SetText(OvFps, FpsText?.Text ?? "—");
        SetText(OvBitrate, BitrateText?.Text ?? "—");

        var encItem = EncoderCombo.SelectedItem as ComboItem;
        SetText(OvEncoder, encItem is null ? "—" : Loc.Get(encItem.LabelKey));

        // ---- 明细 ----
        var linkItem = LinkModeCombo.SelectedItem as ComboItem;
        SetText(OvLinkMode, linkItem is null ? "—" : ShortLinkMode(linkItem.Value));

        SetText(OvPreset, PresetCombo.SelectedItem as string ?? "—");

        var rcItem = RateControlCombo.SelectedItem as ComboItem;
        SetText(OvRateControl, rcItem is null ? "—" : Loc.Get(rcItem.LabelKey));

        SetText(OvTouch, TouchCheck.IsChecked == true
            ? Loc.Get("Main_OvTouch_On")
            : Loc.Get("Main_OvTouch_Off"));

        string host = (WifiHostBox.Text ?? "").Trim();
        SetText(OvWifiHost, host.Length == 0 ? Loc.Get("Main_Ov_AutoDiscover") : host);

        // 物理屏模式：下拉框选中项（空串 = 不接管）
        string dm = SelectedDisplayMode();
        SetText(OvDisplayMode, dm.Length == 0 ? Loc.Get("Main_Ov_DisplayNoTakeover") : dm);

        // 窗口标题（只有投窗口时才有意义）—— 非窗口模式整行隐藏，
        // 免得 overview 里出现一行没信息量的「窗口标题 —」。
        var wi = WindowList.SelectedItem as WindowItem;
        bool showTitle = RbWindow.IsChecked == true && wi is not null;
        Visibility titleVisibility = showTitle ? Visibility.Visible : Visibility.Collapsed;
        OvWindowTitleLabel.Visibility = titleVisibility;
        OvWindowTitle.Visibility = titleVisibility;
        if (showTitle) SetText(OvWindowTitle, wi!.Info.Title);
    }

    /// <summary>连接方式的短名（总览页空间小，长名塞不下）。</summary>
    private static string ShortLinkMode(string value) => value switch
    {
        "usb" => Loc.Get("Main_LinkShort_Usb"),
        "wifi" => Loc.Get("Main_LinkShort_Wifi"),
        _ => Loc.Get("Main_LinkShort_Auto"),
    };

    // ------------------------------------------------------------------
    // 日志区折叠
    // ------------------------------------------------------------------
    //
    // 默认折叠：标题栏上直接显示**最后一条日志**，
    // 这样一眼就知道"刚才发生了什么"，又不用为它让出 190px 的高度。
    //
    private bool _logExpanded;

    private void OnToggleLog(object sender, RoutedEventArgs e)
    {
        _logExpanded = !_logExpanded;
        ApplyLogCollapsed();
    }

    /// <summary>应用日志区的折叠状态。</summary>
    private void ApplyLogCollapsed()
    {
        bool expanded = _logExpanded;

        LogContent.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        LogContentRow.Height = expanded ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        LogRow.Height = expanded ? new GridLength(190) : GridLength.Auto;
        LogRow.MinHeight = expanded ? 70 : 0;

        // 折叠了就没有分隔条可拖
        LogSplitter.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        LogSplitterRow.Height = expanded ? new GridLength(6) : new GridLength(0);

        LogToggle.Content = expanded ? "▾" : "▸";
        LogToggle.ToolTip = Loc.Get(expanded ? "Main_Log_Collapse" : "Main_Log_Expand");

        // 折叠时把"自动滚动/复制/清空"收起来，只留标题 + 最后一条
        LogAutoScrollCheck.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>更新折叠状态下显示的"最后一条日志"。</summary>
    private void UpdateLogLastLine()
    {
        if (LogLastLine is null) return;
        string last = _log.Count > 0 ? _log[^1] : Loc.Get("Main_Log_Empty");
        SetText(LogLastLine, _logExpanded ? "" : last);
    }

    /// <summary>
    /// 往日志区加一行。
    ///
    /// ⚠️ 这里**不能**每次都 `LogText.Text = string.Join("\n", _log)`：
    ///    那是把整块文本重建一遍，配合 TextWrapping="Wrap" 会触发
    ///    整个 TextBlock 的重新排版 —— 300 行带换行的文本，拖一次滑块
    ///    就能触发几十次全量重排，UI 线程直接被压死。
    ///
    /// 改成往 Inlines 里**增量追加**一个 Run，只在超上限时从头部摘掉。
    /// </summary>
    private void AddLogLine(string line)
    {
        _log.Add(line);

        const int MaxLines = 400;
        while (_log.Count > MaxLines) _log.RemoveAt(0);

        LogText.Inlines.Add(new System.Windows.Documents.Run(line + "\n"));

        // 屏幕上的行数超了就整体重画一次（每 400 行才发生一次，开销可以忽略）
        if (LogText.Inlines.Count > MaxLines)
        {
            LogText.Inlines.Clear();
            foreach (string l in _log) LogText.Inlines.Add(new System.Windows.Documents.Run(l + "\n"));
        }

        if (LogAutoScrollCheck.IsChecked == true) LogScroll.ScrollToEnd();

        UpdateLogLastLine();
    }

    /// <summary>
    /// 把**服务/代理的日志**读进日志区。
    ///
    /// 场景：用户从托盘图标双击打开这个窗口，想看"到底发生了什么" ——
    /// 代理的日志才是真正有内容的地方（采集、编码、推流统计都在那儿），
    /// 本窗口自己的日志只有界面操作。
    ///
    /// 读最近两个文件：agent-YYYYMMDD.log（代理）和 screenlink-YYYYMMDD.log（服务）。
    /// </summary>
    private void LoadServiceLogs()
    {
        try
        {
            string dir = LogDirectory();
            if (!Directory.Exists(dir)) return;

            var files = Directory.GetFiles(dir, "*.log")
                .OrderByDescending(f => File.GetLastWriteTime(f))
                .Take(2)
                .ToList();
            if (files.Count == 0) return;

            foreach (string file in files)
            {
                string name = Path.GetFileName(file);
                string[] lines;
                try
                {
                    // ⚠️ 只从**文件末尾**往前读，别把整个文件读进来。
                    //    代理日志跑一天能到几十 MB，整文件读进来既慢又占内存。
                    lines = ReadTailLines(file, 120);
                }
                catch (Exception ex)
                {
                    AppendLog(Loc.Get("Main_Log_ReadFileFailed", name, ex.Message));
                    continue;
                }

                _log.Add(Loc.Get("Main_Log_FileHeader", name, lines.Length));
                _log.AddRange(lines);
            }

            // 一次性重画（这里内容是整块进来的，用 Inlines 重建比逐行加更快）
            LogText.Inlines.Clear();
            foreach (string l in _log) LogText.Inlines.Add(new System.Windows.Documents.Run(l + "\n"));

            if (LogAutoScrollCheck.IsChecked == true) LogScroll.ScrollToEnd();
            AppendLog(Loc.Get("Main_Log_ServiceLogsLoaded"));
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_LoadLogsFailed", ex.Message));
        }
    }

    /// <summary>
    /// 从文件**末尾**往前取最后 N 行（不把整个文件读进内存）。
    ///
    /// 做法：从文件尾往前一块一块读，攒够 N 行就停。
    /// 文件是 UTF-8，中文是变长编码 —— 所以先按字节读，
    /// 再用 StreamReader 按 UTF-8 解码（开头可能截断半个字符，忽略即可）。
    /// </summary>
    private static string[] ReadTailLines(string path, int maxLines)
    {
        const int BlockSize = 16 * 1024;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length == 0) return Array.Empty<string>();

        var chunks = new List<byte[]>();
        long pos = fs.Length;
        int totalBytes = 0;

        while (pos > 0 && totalBytes < BlockSize * 64)
        {
            int take = (int)Math.Min(BlockSize, pos);
            pos -= take;
            fs.Seek(pos, SeekOrigin.Begin);
            var buf = new byte[take];
            fs.ReadExactly(buf, 0, take);
            chunks.Insert(0, buf);
            totalBytes += take;

            // 粗略估计：已经读到的换行符够多就可以停了
            int nl = 0;
            foreach (byte b in buf) if (b == (byte)'\n') nl++;
            if (nl >= maxLines + 20) break;
        }

        var all = new List<byte>(totalBytes);
        foreach (var c in chunks) all.AddRange(c);

        string text = System.Text.Encoding.UTF8.GetString(all.ToArray());
        string[] lines = text.Split('\n');
        // 最后一段可能是被截断的半行，丢掉
        if (lines.Length > 0 && pos > 0) lines = lines.Skip(1).ToArray();

        return lines.Length <= maxLines
            ? lines
            : lines[^maxLines..];
    }
}
