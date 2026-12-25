using System.Diagnostics;

using ScreenLink.Windows.Localization;

namespace ScreenLink.Windows;

/// <summary>
/// 托盘「连接到」子菜单 + 气泡反馈（<see cref="TrayIcon"/> 的分部）。
///
/// 单独放一个文件：这两块是"用户点了菜单之后要发生什么"，
/// 跟托盘图标本身（图标、状态文字、服务三项）没关系。
/// </summary>
public sealed partial class TrayIcon
{
    /// <summary>
    /// 弹一个托盘气泡（菜单里点了「转换为辅助屏幕 / 连接到」之后的反馈）。
    ///
    /// 主窗口在托盘模式下是 Hide() 的，用户看不到日志区 —— 没有气泡的话，
    /// 他点完菜单只能"猜有没有生效"。
    /// </summary>
    public void ShowBalloon(string message, bool isError = false)
    {
        if (_disposed) return;
        try
        {
            string text = message ?? "";
            if (text.Length > MaxBalloonLength) text = text[..MaxBalloonLength] + "…";

            _icon.BalloonTipTitle = Loc.Get("Tray_Balloon_Title");
            _icon.BalloonTipText = text;
            _icon.BalloonTipIcon = isError ? ToolTipIcon.Warning : ToolTipIcon.Info;
            _icon.ShowBalloonTip(isError ? 8000 : 5000);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("显示托盘气泡失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 「连接到」子菜单展开：先占位，再去枚举（adb + UDP 发现），扫完填进去。
    ///
    /// ⚠️ 枚举要几百毫秒到几秒，**绝不能同步做** —— 那样右键菜单会卡住不动，
    /// 用户只会以为程序死了。
    /// </summary>
    private async void OnConnectMenuOpening(object? sender, EventArgs e)
    {
        // 占位：空菜单会让人以为功能坏了
        _connectItem.DropDownItems.Clear();
        _connectItem.DropDownItems.Add(new ToolStripMenuItem(Loc.Get("Tray_Connect_Scanning")) { Enabled = false });

        // 又展开了一次 → 上一次的结果作废（否则两次会互相清空）
        try { _connectScanCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _connectScanCts = cts;

        Func<Task<IReadOnlyList<ConnectTarget>>>? provider = ConnectTargetsProvider;
        if (provider is null)
        {
            FillConnectMenu(Array.Empty<ConnectTarget>());
            return;
        }

        IReadOnlyList<ConnectTarget> targets;
        try
        {
            targets = await provider();
        }
        catch (Exception ex)
        {
            // 枚举失败绝不能把菜单搞崩：空列表 + 调试输出就够了
            Debug.WriteLine("枚举可连接的平板失败: " + ex.Message);
            targets = Array.Empty<ConnectTarget>();
        }

        if (cts.IsCancellationRequested || _disposed) return;

        // 菜单项只能在 UI 线程上建（await 正常会回到 UI 线程，这里再兜一层）
        if (_dispatcher is not null && !_dispatcher.CheckAccess())
            _dispatcher.Invoke(() => FillConnectMenu(targets));
        else
            FillConnectMenu(targets);
    }

    /// <summary>按分组把目标填进「连接到」子菜单。</summary>
    private void FillConnectMenu(IReadOnlyList<ConnectTarget> targets)
    {
        _connectItem.DropDownItems.Clear();

        if (targets.Count == 0)
        {
            _connectItem.DropDownItems.Add(new ToolStripMenuItem(Loc.Get("Tray_Connect_None")) { Enabled = false });
            return;
        }

        // 固定顺序：已配对 → USB → 局域网；每一组前面加一条置灰的小标题
        (string Kind, string HeaderKey)[] sections =
        {
            ("paired", "Tray_Connect_Section_Paired"),
            ("usb", "Tray_Connect_Section_Usb"),
            ("lan", "Tray_Connect_Section_Lan"),
        };

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool first = true;

        foreach ((string kind, string headerKey) in sections)
        {
            List<ConnectTarget> group = targets.Where(t => t.Kind == kind).ToList();
            if (group.Count == 0) continue;

            used.Add(kind);
            AddSection(headerKey, group, ref first);
        }

        // 未知分组也照样列出来（别因为 provider 多给了一种 kind 就把它们吞掉）
        List<ConnectTarget> rest = targets.Where(t => !used.Contains(t.Kind)).ToList();
        if (rest.Count > 0) AddSection("Tray_Connect_Section_Lan", rest, ref first);
    }

    private void AddSection(string headerKey, IReadOnlyList<ConnectTarget> group, ref bool first)
    {
        if (!first) _connectItem.DropDownItems.Add(new ToolStripSeparator());
        first = false;

        _connectItem.DropDownItems.Add(new ToolStripMenuItem(Loc.Get(headerKey)) { Enabled = false });

        foreach (ConnectTarget target in group)
        {
            ConnectTarget captured = target;   // 闭包要各自拿一份
            var item = new ToolStripMenuItem(captured.Label);
            if (!string.IsNullOrEmpty(captured.Detail)) item.ToolTipText = captured.Detail;
            item.Click += (_, _) => ConnectRequested?.Invoke(captured);
            _connectItem.DropDownItems.Add(item);
        }
    }
}
