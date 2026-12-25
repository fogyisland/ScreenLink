using System.IO;
using System.Windows;

using ScreenLink.Windows.Core.Capture;
using ScreenLink.Windows.Core.Configuration;
using ScreenLink.Windows.Core.Transport;
using ScreenLink.Windows.Localization;

namespace ScreenLink.Windows;

/// <summary>
/// 托盘右键菜单里的两个"不用打开主窗口"的操作（<see cref="MainWindow"/> 的分部）。
///
/// * 「转换为辅助屏幕（USB-C）」—— 等价于主界面里的「一键切换为扩展副屏」；
/// * 「连接到 ▸」—— 从"已配对 / 连过的平板 + 当前 USB 设备 + 局域网扫描"里选一台，
///   把选择写进 <c>screenlink.json</c>（以后自动连接都走它）并立刻重连。
///
/// ⚠️ 这两件事**都必须由代理在交互式会话里做**（<c>SetDisplayConfig</c> 在 Session 0 里会失败；
/// 链路也只在代理手里），所以界面只负责写配置文件 + flag 文件，再从健康文件里读结果。
/// </summary>
public partial class MainWindow
{
    // ------------------------------------------------------------------
    // 转换为辅助屏幕（USB-C）
    // ------------------------------------------------------------------

    /// <summary>
    /// 托盘「转换为辅助屏幕（USB-C）」。
    ///
    /// 流程：确认服务在跑 → 单屏且没装虚拟显示器驱动时先引导装内置驱动 →
    /// 写 <c>extend-display.flag</c> 交给代理 → 等几秒读健康文件报结果。
    /// </summary>
    private async Task OnTrayExtendDisplayAsync()
    {
        if (_tray is null) return;

        try
        {
            if (!await EnsureServiceForTrayActionAsync()) return;

            // 现在有没有副屏可切（优先看代理写的健康文件，界面自己枚举的是 RDP 的屏）
            var health = SessionCatalog.ReadHealth(15_000);
            bool hasVdd;
            bool isSingle;
            if (health is not null && !string.IsNullOrEmpty(health.DisplayTopology))
            {
                hasVdd = health.HasVirtualDisplay || health.HasInactiveDisplay;
                isSingle = health.DisplayTopology == nameof(DisplayTopologyMode.Single);
            }
            else
            {
                var local = DisplayTopologyManager.GetStatus();
                hasVdd = local.HasVirtualDisplayDriver || local.HasInactiveDisplay || local.HasSecondary;
                isSingle = local.Mode == DisplayTopologyMode.Single;
            }

            if (isSingle && !hasVdd)
            {
                if (!VirtualDisplayDriverInstaller.IsBundledPackagePresent())
                {
                    _tray.ShowBalloon(Loc.Get("Main_Extend_Hint_NeedVdd"), isError: true);
                    return;
                }

                // 内置了驱动包：问一下再装 —— 装驱动要弹 UAC，不能闷头装
                var confirm = System.Windows.MessageBox.Show(
                    Loc.Get("Main_Extend_AutoInstallPrompt"),
                    Loc.Get("Main_Extend_Title"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes) return;

                _tray.ShowBalloon(Loc.Get("Tray_Extend_InstallingVdd"));
                var progress = new Progress<string>(line => AppendLog("  " + line));
                var result = await VirtualDisplayDriverInstaller.InstallAsync(null, progress);

                if (!result.Success)
                {
                    AppendLog(Loc.Get("Main_Log_VddInstallFail", result.Message));
                    _tray.ShowBalloon(Loc.Get("Main_Log_VddInstallFail", result.Message), isError: true);
                    return;
                }

                AppendLog(Loc.Get("Main_Log_VddInstallOk"));
                if (result.RebootRequired) AppendLog(Loc.Get("Main_Log_VddReboot"));

                // 给 PnP 一点时间把虚拟屏带出来，再去切扩展
                await Task.Delay(1800);
            }

            // 写 flag 交给代理（必须在交互式会话里执行 SetDisplayConfig）
            string flag = Path.Combine(OptionsStore.ConfigDirectory, "extend-display.flag");
            Directory.CreateDirectory(Path.GetDirectoryName(flag)!);
            File.WriteAllText(flag, "1");
            AppendLog(Loc.Get("Main_Log_ExtendRequested"));
            _tray.ShowBalloon(Loc.Get("Tray_Extend_Working"));

            // 等代理切完并回写健康文件（实测 1~3 秒）
            await Task.Delay(3000);

            var after = SessionCatalog.ReadHealth(15_000);
            var secondary = after?.Displays.FirstOrDefault(d => !d.IsPrimary && d.Width > 0 && d.Height > 0);

            if (after is not null
                && after.DisplayTopology == nameof(DisplayTopologyMode.Extend)
                && secondary is not null)
            {
                _tray.ShowBalloon(Loc.Get("Tray_Extend_Ok",
                    $"{secondary.DeviceString} {secondary.Width}×{secondary.Height}"));
            }
            else
            {
                string why = after is null
                    ? Loc.Get("Tray_Extend_NoAgent")
                    : Loc.Get("Tray_Extend_NoSecondary");
                _tray.ShowBalloon(Loc.Get("Tray_Extend_Fail", why), isError: true);
            }

            ReloadOptionsFromDisk();
            RefreshRemoteStatus();
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_ExtendFailed", ex.Message));
            _tray.ShowBalloon(Loc.Get("Main_Log_ExtendFailed", ex.Message), isError: true);
        }
    }

    // ------------------------------------------------------------------
    // 连接到 ▸
    // ------------------------------------------------------------------

    /// <summary>
    /// 枚举「连接到」子菜单里该列哪些平板。
    ///
    /// 三组（固定顺序）：
    ///   1. 已配对 / 连过的（<c>paired-tablets.json</c>，代理连上并通过认证时记的住址簿）；
    ///   2. 当前插着的 USB 设备（adb，带设备名）；
    ///   3. 局域网里正在监听的平板（UDP 广播发现，收齐窗口期内的所有应答）。
    ///
    /// ⚠️ 这一步会起 adb 子进程 + 等 UDP 应答（合计最多 ~2 秒），
    /// 所以只在菜单展开时调，而且由 <see cref="TrayIcon"/> 异步等。
    /// </summary>
    private async Task<IReadOnlyList<ConnectTarget>> GetConnectTargetsAsync()
    {
        var result = new List<ConnectTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ① 已配对 / 连过的
        try
        {
            foreach (PairedTablet p in PairedTabletStore.Load())
            {
                if (!seen.Add(PairedTabletStore.KeyOf(p.Transport, p.Address))) continue;

                string label = p.Name.Length > 0 ? p.Name : p.Address;
                string detail = p.Transport == "usb"
                    ? Loc.Get("Tray_Connect_Detail_Usb", p.Address)
                    : Loc.Get("Tray_Connect_Detail_Wifi", p.Address, p.Port > 0 ? p.Port : 50000);

                result.Add(new ConnectTarget("paired", label, detail, p.Transport, p.Address, p.Port));
            }
        }
        catch (Exception ex)
        {
            AppendLog("读取已配对平板名单失败: " + ex.Message);
        }

        // ② 当前插着的 USB 设备
        try
        {
            if (_adb is not null)
            {
                foreach (AdbTunnel.AdbDeviceInfo d in await _adb.ListDevicesWithNamesAsync())
                {
                    if (d.Serial.Length == 0) continue;
                    if (!seen.Add(PairedTabletStore.KeyOf("usb", d.Serial))) continue;

                    // ⚠️ 不用 Core 的 AdbDeviceInfo.Detail —— 那是写死的中文，
                    //    英文界面下会露出来（界面层自己拼）。
                    result.Add(new ConnectTarget(
                        "usb", d.DisplayName,
                        Loc.Get("Tray_Connect_Detail_Usb", d.Serial),
                        "usb", d.Serial, 0));
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog("枚举 USB 设备失败: " + ex.Message);
        }

        // ③ 局域网里的平板
        try
        {
            ServiceOptions cfg = OptionsStore.Load();
            int discoveryPort = cfg.DiscoveryPort > 0 ? cfg.DiscoveryPort : 50001;
            int defaultPort = cfg.Port > 0 ? cfg.Port : 50000;

            List<LanDiscovery.FoundTablet> found =
                await LanDiscovery.DiscoverAllAsync(discoveryPort, 1500);

            foreach (LanDiscovery.FoundTablet t in found)
            {
                if (string.IsNullOrEmpty(t.Address)) continue;
                int port = t.Port > 0 ? t.Port : defaultPort;
                if (!seen.Add(PairedTabletStore.KeyOf("wifi", t.Address))) continue;

                string label = string.IsNullOrEmpty(t.Name) ? t.Address : t.Name;
                result.Add(new ConnectTarget(
                    "lan", label,
                    Loc.Get("Tray_Connect_Detail_Wifi", t.Address, port),
                    "wifi", t.Address, port));
            }
        }
        catch (Exception ex)
        {
            AppendLog("扫描局域网平板失败: " + ex.Message);
        }

        return result;
    }

    /// <summary>
    /// 托盘「连接到」里点了某台平板。
    ///
    /// ① 把选择**写进配置**（用户要的是"以后自动连接都走这台"）；
    /// ② 写 <c>connect-now.flag</c> 请代理立刻按新配置重连（不等它 10 秒那一轮）；
    /// ③ 等几秒读健康文件，用气泡报结果。
    /// </summary>
    private async Task OnTrayConnectAsync(ConnectTarget target)
    {
        if (_tray is null) return;

        try
        {
            if (!await EnsureServiceForTrayActionAsync()) return;

            // ① 写配置
            ServiceOptions cfg = OptionsStore.Load();
            if (target.Transport == "usb")
            {
                cfg.LinkMode = "usb";
                cfg.AndroidSerial = target.Address;
            }
            else
            {
                cfg.LinkMode = "wifi";
                cfg.WifiHost = target.Address;
                cfg.Port = target.Port > 0 ? target.Port : 50000;
            }
            OptionsStore.TrySave(cfg);
            AppendLog(Loc.Get("Tray_Log_ConnectTargetSaved", target.Label));

            // ② 请代理立刻重连
            string flag = Path.Combine(OptionsStore.ConfigDirectory, "connect-now.flag");
            Directory.CreateDirectory(Path.GetDirectoryName(flag)!);
            File.WriteAllText(flag, "1");

            _tray.ShowBalloon(Loc.Get("Tray_Connect_Working", target.Label));

            // ③ 等结果（代理要先建隧道 / 拨号，平板端 App 可能还要几秒才起来）
            await Task.Delay(5000);

            var health = SessionCatalog.ReadHealth(15_000);
            if (health is { LinkConnected: true })
                _tray.ShowBalloon(Loc.Get("Tray_Connect_Ok", target.Label));
            else
                _tray.ShowBalloon(Loc.Get("Tray_Connect_Fail", target.Label), isError: true);

            ReloadOptionsFromDisk();
            RefreshRemoteStatus();
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Tray_Log_ConnectFailed", ex.Message));
            _tray.ShowBalloon(Loc.Get("Tray_Log_ConnectFailed", ex.Message), isError: true);
        }
    }

    // ------------------------------------------------------------------
    // 公共：服务没跑的时候怎么办
    // ------------------------------------------------------------------

    /// <summary>
    /// 托盘动作开工前确认服务在跑；装了没跑就顺手启一下（需要管理员）。
    ///
    /// 返回 false = 这次别继续了（已经用气泡告诉过用户为什么）。
    /// </summary>
    private async Task<bool> EnsureServiceForTrayActionAsync()
    {
        if (!ServiceInstaller.IsInstalled())
        {
            _tray?.ShowBalloon(Loc.Get("Tray_Service_NotInstalled"), isError: true);
            return false;
        }

        if (ServiceRunning()) return true;

        ServiceInstaller.InstallResult start = ServiceInstaller.StartService();
        if (!start.Success)
        {
            _tray?.ShowBalloon(Loc.Get("Main_Log_ServiceStartFailed", start.Message), isError: true);
            return false;
        }

        AppendLog(Loc.Get("Main_Log_ServiceStarted"));
        ServiceRunningFresh();
        RefreshServiceDependentUi();

        // 服务刚起来：代理要几秒才拉起并开始连。给它一点时间再继续，
        // 免得用户点了「连接到」却因为"代理还没起来"直接被判失败。
        await Task.Delay(4000);
        return true;
    }
}
