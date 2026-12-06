using System.Diagnostics;

// WinForms / Drawing 用**别名**引入（见 csproj 的 Using Alias），
// 免得 System.Windows.Forms 的隐式 using 把 Application / LinkState / Color 变成二义的。
using Drawing = System.Drawing;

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
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private bool _disposed;

    /// <summary>双击图标 / 点击菜单「显示主窗口」时触发。</summary>
    public event Action? ShowRequested;

    /// <summary>点击菜单「打开日志目录」时触发。</summary>
    public event Action? OpenLogFolderRequested;

    /// <summary>点击菜单「启动服务 / 停止服务」时触发（参数 true = 启动）。</summary>
    public event Action<bool>? ToggleServiceRequested;

    /// <summary>点击菜单「安装服务…」时触发。</summary>
    public event Action? InstallServiceRequested;

    /// <summary>点击菜单「退出」时触发。</summary>
    public event Action? ExitRequested;

    public TrayIcon()
    {
        _statusItem = new ToolStripMenuItem("正在启动…") { Enabled = false };

        var showItem = new ToolStripMenuItem("显示主窗口（设置 + 日志）");
        showItem.Click += (_, _) => ShowRequested?.Invoke();

        var logItem = new ToolStripMenuItem("打开日志目录");
        logItem.Click += (_, _) => OpenLogFolderRequested?.Invoke();

        var installItem = new ToolStripMenuItem("安装服务…");
        installItem.Click += (_, _) => InstallServiceRequested?.Invoke();

        var svcItem = new ToolStripMenuItem("启动服务");
        svcItem.Click += (_, _) => ToggleServiceRequested?.Invoke(true);

        var stopItem = new ToolStripMenuItem("停止服务");
        stopItem.Click += (_, _) => ToggleServiceRequested?.Invoke(false);

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _autoStartItem = new ToolStripMenuItem("开机自启（登录后自动驻留托盘）")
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
        menu.Items.Add(showItem);
        menu.Items.Add(logItem);
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(installItem);
        menu.Items.Add(svcItem);
        menu.Items.Add(stopItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _icon = new NotifyIcon
        {
            Icon = ScreenLink.Windows.Core.Ui.TrayIconImage.Load(),
            Text = "ScreenLink 投屏",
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
    }

    /// <summary>更新托盘上的状态文字（悬停提示 + 菜单第一项）。</summary>
    public void SetStatus(string status)
    {
        if (_disposed) return;
        string tip = status.Length > 60 ? status[..60] : status;
        _icon.Text = "ScreenLink · " + tip;
        _statusItem.Text = status.Length > 50 ? status[..50] : status;
    }

    /// <summary>
    /// 设置菜单里服务相关三项的可用状态。
    ///   未安装 → 只留「安装服务…」
    ///   已安装 → 隐藏「安装服务…」，按运行状态启用 启动/停止
    /// </summary>
    public void SetServiceRunning(bool running)
    {
        if (_disposed) return;
        var menu = _icon.ContextMenuStrip;
        if (menu is null) return;
        foreach (ToolStripItem item in menu.Items)
        {
            if (item is not ToolStripMenuItem mi) continue;
            switch (mi.Text)
            {
                case "安装服务…":
                    // 服务装好之后这一项就没意义了
                    mi.Visible = !ServiceInstaller.IsInstalled();
                    break;
                case "启动服务":
                    mi.Enabled = !running;
                    break;
                case "停止服务":
                    mi.Enabled = running;
                    break;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
