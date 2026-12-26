using ScreenLink.Windows.Core;
using ScreenLink.Windows.Core.Capture;
using ScreenLink.Windows.Core.Configuration;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Agent;

/// <summary>
/// 显示布局看门狗（<see cref="Program"/> 的分部）。
///
/// 单独放一个文件是因为它跟"推流 / 文件传输 / 会话切换"都没关系，
/// 只做一件事：熄屏 / 唤醒 / 插拔 / 显卡驱动重置之后，把显示相关的状态拉回来。
///
/// ⚠️ 所有逻辑都必须在**代理会话**里跑（<c>Program.Main</c> 的 1 秒轮询里调用）——
/// 界面进程枚举到的是 RDP 会话的远程显示适配器，不是采集端真正能用的屏。
/// </summary>
internal static partial class Program
{
    /// <summary>上一次的显示布局签名（拓扑 + 每块已附着屏的序号/名字/矩形/是否主屏）。</summary>
    private static string _lastDisplaySignature = "";

    /// <summary>上次检查显示布局的时刻（限速：枚举 + CCD 查询不便宜，别每秒都做）。</summary>
    private static DateTime _lastDisplayWatchAt = DateTime.MinValue;

    /// <summary>上次尝试"重新切扩展"的时刻（限速：别跟系统 / 用户打架）。</summary>
    private static DateTime _lastReextendAt = DateTime.MinValue;

    /// <summary>显示布局看门狗的检查间隔（秒）。</summary>
    private const int DisplayWatchIntervalSeconds = 3;

    /// <summary>"要投的那块屏掉了 → 重新切扩展"的最短间隔（秒）。</summary>
    private const int ReextendIntervalSeconds = 30;

    /// <summary>
    /// 显示布局看门狗：熄屏 / 唤醒 / 插拔 / 显卡驱动重置之后把状态拉回来。
    ///
    /// 为什么需要（2026-12-24 实测）：这台机器的副屏是虚拟显示器（MttVDD）。
    /// 物理屏熄屏再亮起来之后 Windows 会重新枚举显示器，而程序这边**什么都没做** ——
    /// 采集目标里的矩形 / 序号是选屏那一刻的快照，平板上的「副屏」列表也停在旧状态，
    /// 用户看到的就是"副屏消失了"。
    ///
    /// 三个职责：
    ///
    /// 1. 显示布局变了（拓扑 / 序号 / 位置尺寸）→ 重新扫描并把新列表推给平板；
    /// 2. 采集目标是"某块显示器"但已经**过期**（屏没了、序号变了、位置尺寸变了）
    ///    → 按配置（设备名优先、其次序号）重新解析，否则采的是一块早就不是那块屏的矩形；
    /// 3. 配置要投的那块屏**整个不在了**，而系统里还有虚拟屏 / 未点亮的屏
    ///    → 重新切一次扩展（限速 30 秒），把副屏找回来。
    ///
    /// 返回 true = 状态有变化（调用方应该立刻重写健康文件）。
    /// </summary>
    private static async Task<bool> TryWatchDisplaysAsync(LinkSessionRunner runner, ServiceOptions options)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastDisplayWatchAt).TotalSeconds < DisplayWatchIntervalSeconds) return false;
        _lastDisplayWatchAt = now;

        List<DisplayInfo> displays;
        DisplayTopologyStatus topo;
        try
        {
            displays = ScreenCapture.ListDisplays();
            topo = DisplayTopologyManager.GetStatus();
        }
        catch (Exception ex)
        {
            Log($"显示看门狗：枚举显示器失败 {ex.Message}");
            return false;
        }

        var attached = displays.Where(d => d.IsAttached && d.Width > 0 && d.Height > 0).ToList();
        string signature = topo.Mode + "|" + string.Join("|", attached.Select(d =>
            $"{d.Index}:{d.DeviceName}:{d.Left},{d.Top},{d.Width}x{d.Height}:{d.IsPrimary}"));

        bool changed = false;

        // ① 布局变了 → 重新扫描 + 推给平板（第一轮只是记基准，不算变化）
        if (signature != _lastDisplaySignature)
        {
            bool first = _lastDisplaySignature.Length == 0;
            _lastDisplaySignature = signature;
            if (!first)
            {
                Log($"显示布局变化：{topo.Mode}，" + string.Join("、",
                    attached.Select(d => $"{d.DeviceName} {d.Width}×{d.Height}@({d.Left},{d.Top})")));
                try { await runner.RefreshDisplaysAsync(); }
                catch (Exception ex) { Log($"显示变化后重新扫描失败: {ex.Message}"); }
                changed = true;
            }
        }

        // 只管"投某块显示器"的目标；窗口 / 区域 / 整个桌面不归这里管
        var target = runner.Target;
        if (target.Kind != SourceKind.Monitor) return changed;

        // 按 **DeviceId** 认这块屏（索引会随虚拟屏设备节点重启而变，DeviceId 不会）。
        //
        // ⚠️ 用索引认会踩坑：虚拟屏设备节点重启后索引从 9 变成 28，
        //    按索引查就是"这块屏不见了" → 误判成"屏掉了" → 又去重启设备 → 无限循环。
        // ⚠️ 也不能直接按 DeviceId 取第一个：虚拟屏会留下多个 DeviceId 相同的节点
        //    （名字是各路适配器的名字），必须用统一的"认副屏"逻辑挑。
        // 目标现在对应哪块屏？
        //
        // ⚠️ **必须跟着"配置里那块屏"走**，不能一律按 DisplayId（副屏标识）去找：
        //    用户在平板上换成主屏后，配置里的 DisplayId 还指着副屏 ——
        //    拿它去比就会每 3 秒判成"目标过期"，然后按配置重新解析 → 弹回副屏，
        //    用户刚选的屏被吃掉（2026-12-24 实测）。
        DisplayInfo? current = null;
        if (!string.IsNullOrWhiteSpace(options.DisplayName))
        {
            var byName = displays.Where(d =>
                d.DeviceName.Contains(options.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                d.DeviceString.Contains(options.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                d.DeviceId.Contains(options.DisplayName, StringComparison.OrdinalIgnoreCase)).ToList();
            current = byName.FirstOrDefault(d => d.IsAttached && d.Width > 0 && d.Height > 0)
                   ?? byName.FirstOrDefault();
        }
        current ??= !string.IsNullOrWhiteSpace(options.DisplayId)
            ? DisplayTopologyManager.PickVirtualDisplay(displays, options.DisplayId)
            : null;
        current ??= displays.FirstOrDefault(d => d.Index == target.DisplayIndex);

        bool gone = current is null || !current.IsAttached || current.Width <= 0 || current.Height <= 0;
        bool moved = !gone &&
                     (current!.Left != target.X || current.Top != target.Y ||
                      current.Width != target.Width || current.Height != target.Height);
        if (!gone && !moved) return changed;

        // ③ 屏整个不在了 + 系统里还有虚拟屏 / 未点亮的屏 → 重新切一次扩展（限速）
        if (gone && (topo.HasInactiveDisplay || topo.HasVirtualDisplayDriver) &&
            (now - _lastReextendAt).TotalSeconds >= ReextendIntervalSeconds)
        {
            _lastReextendAt = now;
            Log($"要投的显示器（序号 {target.DisplayIndex}）不在了，重新切一次扩展副屏…");
            try
            {
                var (ok, secondary, detail) = await runner.EnableExtendedSecondaryDisplayAsync();
                Log(ok ? $"重新启用扩展副屏成功：{detail}" : $"重新启用扩展副屏未成功：{detail}");

                if (ok && secondary is not null)
                {
                    // 跟「一键扩展副屏」一样落到磁盘：下次启动直接投这块屏
                    OptionsStore.TryUpdate(cfg =>
                    {
                        cfg.Source = "display";
                        cfg.DisplayIndex = secondary.Index;
                        cfg.DisplayName = secondary.DeviceName;
                    }, out _);

                    // 同步进 lastOptions，免得下一轮 ApplyConfigChanges 又重建一次目标
                    options.Source = "display";
                    options.DisplayIndex = secondary.Index;
                    options.DisplayName = secondary.DeviceName;
                }
            }
            catch (Exception ex)
            {
                Log($"重新启用扩展副屏失败: {ex.Message}");
            }

            // runner 自己已经把采集目标切到副屏了，别再按旧目标重建一遍
            return true;
        }

        // ② 目标过期（屏挪了位置 / 换了序号 / 还是没了）→ 按配置重新解析
        CaptureTarget rebuilt;
        try { rebuilt = CaptureTargetFactory.Create(options, Log); }
        catch (Exception ex)
        {
            Log($"重新解析采集目标失败: {ex.Message}");
            return changed;
        }

        var after = runner.Target;
        if (rebuilt.Kind == after.Kind && rebuilt.DisplayIndex == after.DisplayIndex &&
            rebuilt.X == after.X && rebuilt.Y == after.Y &&
            rebuilt.Width == after.Width && rebuilt.Height == after.Height)
        {
            // 解析出来还是同一块屏、同一个矩形 → 别碰（无谓重建编码器会让画面闪一下）
            return changed;
        }

        Log($"采集目标已过期（{after.Title}），改为「{rebuilt.Title}」");
        runner.Target = rebuilt;

        // 配置里的副屏标识可能已经过期了
        // （虚拟屏设备节点重启后设备名会变：\\.\DISPLAY10 → \\.\DISPLAY11）→ 顺手更新，
        // 免得下一次又要靠"名字找不到 → 回退到第一块"这种歪路找回副屏。
        //
        // ⚠️ **DisplayName / DisplayIndex 只在"配置要投的就是那块虚拟屏"时才改** ——
        //    否则会把用户刚选的别的屏（主屏）覆盖掉，用户选屏被吃掉。
        //    DeviceId（虚拟屏的稳定标识）任何时候都可以更新。
        //
        // ⚠️ 用**统一的"认副屏"逻辑**找（不能按索引直接取）：
        //    虚拟屏在多路显卡上会各留一个节点，DeviceId 一样、DeviceString 不同。
        DisplayInfo? nowDisplay = DisplayTopologyManager.PickVirtualDisplay(displays, options.DisplayId);
        if (nowDisplay is not null && nowDisplay.IsAttached)
        {
            var cfg = OptionsStore.Load();
            bool configTargetIsVirtual =
                !string.IsNullOrWhiteSpace(options.DisplayId) &&
                (string.IsNullOrWhiteSpace(cfg.DisplayName) ||
                 cfg.DisplayName.Contains(nowDisplay.DeviceName, StringComparison.OrdinalIgnoreCase) ||
                 cfg.DisplayName.Contains(nowDisplay.DeviceString, StringComparison.OrdinalIgnoreCase));

            bool needUpdate = cfg.DisplayId != nowDisplay.DeviceId ||
                (configTargetIsVirtual &&
                 (cfg.DisplayName != nowDisplay.DeviceName || cfg.DisplayIndex != nowDisplay.Index));

            if (needUpdate)
            {
                if (configTargetIsVirtual)
                OptionsStore.TryUpdate(c =>
                {
                    if (configTargetIsVirtual)
                    {
                        c.DisplayName = nowDisplay.DeviceName;
                        c.DisplayIndex = nowDisplay.Index;
                    }
                    c.DisplayId = nowDisplay.DeviceId;
                }, out _);

                options.DisplayName = nowDisplay.DeviceName;
                options.DisplayIndex = nowDisplay.Index;
                options.DisplayId = nowDisplay.DeviceId;
                Log($"配置里的副屏标识已更新：{nowDisplay.DeviceName}（{nowDisplay.DeviceId}）");
            }
        }

        return true;
    }
}
