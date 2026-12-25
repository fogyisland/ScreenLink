using System.Diagnostics;

// WinForms / Drawing 用**别名**引入（见 csproj 的 Using Alias），
// 免得 System.Windows.Forms 的隐式 using 把 Application / LinkState / Color 变成二义的。
using Drawing = System.Drawing;

using ScreenLink.Windows.Localization;

namespace ScreenLink.Windows;

/// <summary>
/// 系统托盘（任务栏）图标。
///
/// 需求：
/// * 服务跑起来之后，托盘里**常驻**一个图标（用户一眼能看到"投屏在跑"）；
/// * **双击图标**能拉出「设置 + 日志」窗口；
/// * 右键菜单里能直接打开日志目录、启动/停止服务、退出。
///
/// 实现说明：用 WinForms 的 <see cref="NotifyIcon"/>。
/// 它内部建了一个隐藏窗口，靠**线程的消息循环**收回调 ——
/// WPF 的 Dispatcher 正好在泵消息，所以能正常工作（不需要另起 WinForms 消息循环）。
///
/// ⚠️ 多语言：菜单项不是绑定（ToolStripItem 不支持），所以切换语言时靠
///    订阅 <see cref="Loc.LanguageChanged"/> 手工刷一遍文字。
///    另外**绝不能拿菜单项的 Text 做逻辑判断**（翻译后字符串比较会全废）——
///    服务三项现在直接持有字段引用。
/// </summary>
/// <summary>
/// 「连接到」子菜单里的一台目标平板。
/// </summary>
/// <param name="Kind">分组："paired"（已配对 / 连过）/ "usb"（当前插着）/ "lan"（局域网扫描到）。</param>
/// <param name="Label">菜单主文字（平板名字）。</param>
/// <param name="Detail">菜单提示文字（地址 / 序列号），可空。</param>
/// <param name="Transport">连它要走哪条路："usb" / "wifi"。</param>
/// <param name="Address">WiFi = IP；USB = adb 序列号。</param>
/// <param name="Port">WiFi 端口；USB = 0。</param>
public sealed record ConnectTarget(
    string Kind,
    string Label,
    string Detail,
    string Transport,
    string Address,
    int Port);

public sealed partial class TrayIcon : IDisposable
{
    /// <summary>
    /// <see cref="NotifyIcon.Text"/> 的硬上限（Win32 NOTIFYICONDATA.szTip 是 64 字节含结尾 0）。
    /// 超过会**直接抛 ArgumentOutOfRangeException** —— 所以拼完之后必须截断。
    /// </summary>
    private const int MaxTipLength = 63;

    /// <summary>托盘气泡文字的硬上限（超了会被系统截掉 / 气泡显示不全）。</summary>
    private const int MaxBalloonLength = 240;

    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _showItem;
    private readonly ToolStripMenuItem _extendItem;
    private readonly ToolStripMenuItem _connectItem;
    private readonly ToolStripMenuItem _fileTransferItem;
    private readonly ToolStripMenuItem _logItem;
    private readonly ToolStripMenuItem _uiLockItem;
    private readonly ToolStripMenuItem _auditLogItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ToolStripMenuItem _installItem;
    private readonly ToolStripMenuItem _startItem;
    private readonly ToolStripMenuItem _stopItem;
    private readonly ToolStripMenuItem _exitItem;

    /// <summary>WPF 的 Dispatcher（把扫描结果送回 UI 线程重建子菜单）。</summary>
    private readonly System.Windows.Threading.Dispatcher? _dispatcher;

    /// <summary>正在进行的「连接到」扫描（菜单又展开一次时取消上一次）。</summary>
    private CancellationTokenSource? _connectScanCts;

    /// <summary>当前状态原文（语言切换时要重新拼悬停提示，所以得留着）。</summary>
    private string _status;

    private bool _disposed;

    /// <summary>双击图标 / 点击菜单「显示主窗口」时触发。</summary>
    public event Action? ShowRequested;

    /// <summary>点击菜单「打开日志目录」时触发。</summary>
    public event Action? OpenLogFolderRequested;

    /// <summary>点击菜单「文件传递」时触发。</summary>
    public event Action? FileTransferRequested;

    /// <summary>点击菜单「转换为辅助屏幕（USB-C）」时触发。</summary>
    public event Action? ExtendDisplayRequested;

    /// <summary>点击「连接到」子菜单里的某台平板时触发。</summary>
    public event Action<ConnectTarget>? ConnectRequested;

    /// <summary>
    /// 枚举「连接到」子菜单里该列哪些平板 —— 由主窗口提供
    /// （已配对 / 连过的 + 当前插着的 USB 设备 + 局域网扫描到的）。
    ///
    /// ⚠️ 只在**菜单展开时**才调，所以可以慢一点（adb 枚举 + UDP 发现要几百毫秒到几秒）；
    /// 展开时会先显示「正在扫描…」占位，扫完再填。
    /// </summary>
    public Func<Task<IReadOnlyList<ConnectTarget>>>? ConnectTargetsProvider { get; set; }

    /// <summary>点击菜单「启动服务 / 停止服务」时触发（参数 true = 启动）。</summary>
    public event Action<bool>? ToggleServiceRequested;

    /// <summary>点击菜单「安装服务…」时触发。</summary>
    public event Action? InstallServiceRequested;

    /// <summary>点击菜单「退出」时触发。</summary>
    public event Action? ExitRequested;

    /// <summary>打开「设置锁」窗口。</summary>
    public event Action? UiLockRequested;

    /// <summary>打开「审计日志」窗口。</summary>
    public event Action? AuditLogRequested;

    public TrayIcon()
    {
        _status = Loc.Get("Tray_Status_Starting");
        _dispatcher = System.Windows.Application.Current?.Dispatcher;

        _statusItem = new ToolStripMenuItem(_status) { Enabled = false };

        _showItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_ShowMain"));
        _showItem.Click += (_, _) => ShowRequested?.Invoke();

        _extendItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_Extend"));
        _extendItem.Click += (_, _) => ExtendDisplayRequested?.Invoke();

        _connectItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_Connect"));
        _connectItem.DropDownOpening += OnConnectMenuOpening;

        _fileTransferItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_FileTransfer"));
        _fileTransferItem.Click += (_, _) => FileTransferRequested?.Invoke();

        _logItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_OpenLogs"));
        _logItem.Click += (_, _) => OpenLogFolderRequested?.Invoke();

        _uiLockItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_UiLock"));
        _uiLockItem.Click += (_, _) => UiLockRequested?.Invoke();

        _auditLogItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_AuditLog"));
        _auditLogItem.Click += (_, _) => AuditLogRequested?.Invoke();

        _installItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_Install"));
        _installItem.Click += (_, _) => InstallServiceRequested?.Invoke();

        _startItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_StartSvc"));
        _startItem.Click += (_, _) => ToggleServiceRequested?.Invoke(true);

        _stopItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_StopSvc"));
        _stopItem.Click += (_, _) => ToggleServiceRequested?.Invoke(false);

        _exitItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_Exit"));
        _exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _autoStartItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_AutoStart"))
        {
            CheckOnClick = false,
            Checked = GetAutoStart(),
        };
        _autoStartItem.Click += (_, _) =>
        {
            bool enable = !_autoStartItem.Checked;
            _autoStartItem.Checked = enable;
            SetAutoStart(enable);
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_showItem);
        menu.Items.Add(_extendItem);
        menu.Items.Add(_connectItem);
        menu.Items.Add(_fileTransferItem);
        menu.Items.Add(_logItem);
        menu.Items.Add(_uiLockItem);
        menu.Items.Add(_auditLogItem);
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_installItem);
        menu.Items.Add(_startItem);
        menu.Items.Add(_stopItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_exitItem);

        _icon = new NotifyIcon
        {
            Icon = ScreenLink.Windows.Core.Ui.TrayIconImage.Load(),
            Text = Loc.Get("Tray_Tip_Default"),
            Visible = true,
            ContextMenuStrip = menu,
        };

        // 让图标**常驻**在任务栏通知区（而不是被塞进「隐藏图标」溢出区）——
        // 否则用户得点那个小箭头才看得到，很容易以为程序没起来。
        TrayIconPromoter.PromoteAsync();

        // 双击 → 拉出主窗口
        _icon.DoubleClick += (_, _) => ShowRequested?.Invoke();
        // 左键单击也拉出来（很多人不会双击）
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowRequested?.Invoke();
        };

        // 菜单项不是绑定，切换语言得自己刷
        Loc.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>更新托盘上的状态文字（悬停提示 + 菜单第一项）。</summary>
    public void SetStatus(string status)
    {
        if (_disposed) return;
        _status = status ?? "";
        ApplyStatus();
    }

    private void ApplyStatus()
    {
        // 悬停提示 = 前缀 + 状态；⚠️ 拼完再统一截断（以前是先截状态再拼前缀，
        // 状态一长就超过 63 → NotifyIcon.Text 直接抛异常）
        string tip = Loc.Get("Tray_Tip_Status", _status);
        if (tip.Length > MaxTipLength) tip = tip[..MaxTipLength];
        _icon.Text = tip;

        _statusItem.Text = _status.Length > 50 ? _status[..50] : _status;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        try
        {
            _showItem.Text = Loc.Get("Tray_Menu_ShowMain");
        _auditLogItem.Text = Loc.Get("Tray_Menu_AuditLog");
            _extendItem.Text = Loc.Get("Tray_Menu_Extend");
            _connectItem.Text = Loc.Get("Tray_Menu_Connect");
            _fileTransferItem.Text = Loc.Get("Tray_Menu_FileTransfer");
            _logItem.Text = Loc.Get("Tray_Menu_OpenLogs");
        _uiLockItem.Text = Loc.Get("Tray_Menu_UiLock");
            _autoStartItem.Text = Loc.Get("Tray_Menu_AutoStart");
            _installItem.Text = Loc.Get("Tray_Menu_Install");
            _startItem.Text = Loc.Get("Tray_Menu_StartSvc");
            _stopItem.Text = Loc.Get("Tray_Menu_StopSvc");
            _exitItem.Text = Loc.Get("Tray_Menu_Exit");
            ApplyStatus();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("托盘菜单切换语言失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 设置菜单里服务相关三项的可用状态。
    ///   未安装 → 只留「安装服务…」
    ///   已安装 → 隐藏「安装服务…」，按运行状态启用 启动/停止
    ///
    /// ⚠️ 这里以前是遍历菜单项、拿 <c>mi.Text</c> 做字符串比较来定位的。
    ///    翻译成英文之后那三个中文字符串永远匹配不上，三项的显隐/可用状态就全废了。
    ///    现在直接用字段引用 —— 跟语言无关。
    /// </summary>
    public void SetServiceRunning(bool running)
    {
        if (_disposed) return;

        // 服务装好之后这一项就没意义了
        _installItem.Visible = !ServiceInstaller.IsInstalled();
        _startItem.Enabled = !running;
        _stopItem.Enabled = running;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loc.LanguageChanged -= OnLanguageChanged;
        try { _connectScanCts?.Cancel(); } catch { }
        _icon.Visible = false;
        _icon.Dispose();
    }

    /// <summary>
    /// 画一个托盘图标（深蓝底 + 白色屏幕框）。
    ///
    /// 不用外部 .ico 文件，免得为一个图标多一个资源文件。
    /// </summary>
    private static Icon MakeIcon()
    {
        return ScreenLink.Windows.Core.Ui.TrayIconImage.MakeDefaultIcon();
    }

    /// <summary>
    /// 开机自启：写当前用户的 Run 键。
    ///
    /// 用 HKCU 而不是 HKLM —— 不用管理员权限，每个用户各自生效，
    /// 卸载时把值删掉就行。
    /// </summary>
    public static void SetAutoStart(bool enabled)
    {
        try
        {
            using Microsoft.Win32.RegistryKey? key =
                Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (key is null) return;

            if (enabled)
            {
                string exe = Environment.ProcessPath ?? "";
                if (exe.Length > 0)
                    key.SetValue("ScreenLink", "\"" + exe + "\" --tray");
            }
            else
            {
                key.DeleteValue("ScreenLink", false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("设置开机自启失败: " + ex.Message);
        }
    }

    /// <summary>当前是否设了开机自启。</summary>
    public static bool GetAutoStart()
    {
        try
        {
            using Microsoft.Win32.RegistryKey? key =
                Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run");
            return key?.GetValue("ScreenLink") is not null;
        }
        catch
        {
            return false;
        }
    }
}
