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
public sealed class TrayIcon : IDisposable
{
    /// <summary>
    /// <see cref="NotifyIcon.Text"/> 的硬上限（Win32 NOTIFYICONDATA.szTip 是 64 字节含结尾 0）。
    /// 超过会**直接抛 ArgumentOutOfRangeException** —— 所以拼完之后必须截断。
    /// </summary>
    private const int MaxTipLength = 63;

    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _showItem;
    private readonly ToolStripMenuItem _fileTransferItem;
    private readonly ToolStripMenuItem _logItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ToolStripMenuItem _installItem;
    private readonly ToolStripMenuItem _startItem;
    private readonly ToolStripMenuItem _stopItem;
    private readonly ToolStripMenuItem _exitItem;

    /// <summary>当前状态原文（语言切换时要重新拼悬停提示，所以得留着）。</summary>
    private string _status;

    private bool _disposed;

    /// <summary>双击图标 / 点击菜单「显示主窗口」时触发。</summary>
    public event Action? ShowRequested;

    /// <summary>点击菜单「打开日志目录」时触发。</summary>
    public event Action? OpenLogFolderRequested;

    /// <summary>点击菜单「文件传递」时触发。</summary>
    public event Action? FileTransferRequested;

    /// <summary>点击菜单「启动服务 / 停止服务」时触发（参数 true = 启动）。</summary>
    public event Action<bool>? ToggleServiceRequested;

    /// <summary>点击菜单「安装服务…」时触发。</summary>
    public event Action? InstallServiceRequested;

    /// <summary>点击菜单「退出」时触发。</summary>
    public event Action? ExitRequested;

    public TrayIcon()
    {
        _status = Loc.Get("Tray_Status_Starting");

        _statusItem = new ToolStripMenuItem(_status) { Enabled = false };

        _showItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_ShowMain"));
        _showItem.Click += (_, _) => ShowRequested?.Invoke();

        _fileTransferItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_FileTransfer"));
        _fileTransferItem.Click += (_, _) => FileTransferRequested?.Invoke();

        _logItem = new ToolStripMenuItem(Loc.Get("Tray_Menu_OpenLogs"));
        _logItem.Click += (_, _) => OpenLogFolderRequested?.Invoke();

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
        menu.Items.Add(_fileTransferItem);
        menu.Items.Add(_logItem);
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
            _fileTransferItem.Text = Loc.Get("Tray_Menu_FileTransfer");
            _logItem.Text = Loc.Get("Tray_Menu_OpenLogs");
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
