using ScreenLink.Windows.Core;
using ScreenLink.Windows.Core.Capture;
using ScreenLink.Windows.Core.Configuration;

namespace ScreenLink.Agent;

/// <summary>
/// 副屏分辨率的处理（<see cref="Program"/> 的分部）。
///
/// 为什么需要
/// ----------
/// 平板是 3048×2032，副屏（虚拟显示器）默认只给 1920×1080 → 画面被**放大 1.59 倍**，
/// 怎么调码率都还是糊。要清晰，副屏本身就得是平板的原生分辨率（→ 1:1 像素）。
///
/// 机制见 <see cref="VirtualDisplayController"/>：模式在驱动列表里就直接切，
/// 不在就改设置文件 + 重启虚拟屏设备节点再切。
///
/// ⚠️ 重启设备节点会让**设备名变化**（\\.\DISPLAY10 → \\.\DISPLAY11），
/// 所以认副屏一律认 DeviceId（Root\MttVDD）—— 见配置项 <c>DisplayId</c>。
/// </summary>
internal static partial class Program
{
    /// <summary>处理界面写下来的「副屏分辨率」请求（<c>secondary-resolution.flag</c>）。</summary>
    private static async Task<bool> TryApplySecondaryResolutionAsync(
        LinkSessionRunner runner, ServiceOptions options)
    {
        string flag = Path.Combine(OptionsStore.ConfigDirectory, "secondary-resolution.flag");
        try
        {
            if (!File.Exists(flag)) return false;
            File.Delete(flag);
            Log("收到界面请求：切换副屏分辨率");

            // 维护窗口：改分辨率可能要重启虚拟屏设备节点 → 那几秒采集必然失败（设备被重置），
            // 不给宽限期的话，代理会在切换过程中自杀重启（实测连着重启 3 次）。
            runner.CaptureStallGraceUntil = DateTime.UtcNow.AddSeconds(60);

            bool changed = await ApplySecondaryResolutionAsync(runner, options);
            if (changed) WriteAgentHealth(runner);
            return true;
        }
        catch (Exception ex)
        {
            Log($"处理副屏分辨率请求失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>处理界面写下来的「转回主屏」请求（<c>internal-display.flag</c>）。</summary>
    ///
    /// 这是「一键切换为扩展副屏」的**反向**操作：用户已经在副屏模式了，
    /// 界面上的那个按钮这时变成「转成主屏」—— 点它就收回扩展，只留主屏。
    ///
    /// ⚠️ 收回之后必须把**采集源也切回主屏**：
    ///    配置里的 DisplayId 还指着那块虚拟屏的话，采集目标就一直是那块已经不存在的屏
    ///    → 画面全黑；而且看门狗会以为"屏掉了"又自动切回扩展（等于把用户的选择撤销了）。
    private static bool TrySwitchToInternalDisplay()
    {
        string flag = Path.Combine(OptionsStore.ConfigDirectory, "internal-display.flag");
        try
        {
            if (!File.Exists(flag)) return false;
            File.Delete(flag);        // 一次性请求，先删再干
            Log("收到界面请求：转回主屏（收回扩展副屏）");

            bool ok = DisplayTopologyManager.SwitchToInternal(out string detail);
            Log(ok ? $"已转回主屏：{detail}" : $"转回主屏失败：{detail}");

            // 采集源回到"整个桌面"（= 现在唯一还亮着的那块屏）
            try
            {
                OptionsStore.TryUpdate(c =>
                {
                    c.Source = "screen";
                    c.DisplayIndex = -1;
                    c.DisplayName = "";
                }, out _);
                Log("采集源已切回整个桌面（主屏）");
            }
            catch (Exception ex)
            {
                Log($"转回主屏后写配置失败: {ex.Message}");
            }

            return true;
        }
        catch (Exception ex)
        {
            Log($"处理转回主屏请求失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>上次自动同步「跟随平板」的时刻（限速）。</summary>
    private static DateTime _lastAutoSyncAt = DateTime.MinValue;

    /// <summary>
    /// 保持副屏分辨率与**配置**一致。
    ///
    /// * 配置是 `auto` → 目标 = 平板的原生分辨率（平板还没连上就等下一次）；
    /// * 配置是固定值（如 1920x1080）→ 目标 = 配置值。
    ///
    /// 两种都会先比一下"现在的分辨率是不是已经对了"，对了就什么都不做
    /// （别每 30 秒切一次）。限速 30 秒：切换本身要几秒（可能要重启虚拟屏设备节点）。
    ///
    /// ⚠️ 为什么要"保持一致"：改分辨率可能要重启虚拟屏设备节点（设备名会变），
    ///    重启后驱动可能回到它自己的默认分辨率 —— 这时要把配置里的分辨率再应用回去。
    /// </summary>
    private static async Task<bool> TrySyncSecondaryResolutionAsync(
        LinkSessionRunner runner, ServiceOptions options)
    {
        try
        {
            string want;
            try { want = (OptionsStore.Load().SecondaryResolution ?? "").Trim(); }
            catch { return false; }

            if (want.Length == 0) return false;

            int targetW;
            int targetH;
            int targetHz = 60;

            if (!TryResolveTargetResolution(
                    want, runner.DeviceScreenWidth, runner.DeviceScreenHeight,
                    out targetW, out targetH, out targetHz))
            {
                return false;   // 解析不出来 / 平板还没连上 → 不做任何改动
            }

            // ⚠️⚠️ **自适应缩放要由配置驱动地锁住**（2026-12-30 修）。
            //
            //    自适应缩放会为了凑目标帧率把**采集分辨率**降回去
            //    （实测 2880×1800 被压到 2304×1440 = 80% → 清晰度白提）。
            //
            //    以前这个锁写在 `ApplySecondaryResolutionAsync` 的**成功分支**里，
            //    而"分辨率本来就对得上 / 虚拟屏还没接上桌面"时根本不会走到那里
            //    → **锁就漏了** → 流一直是 80% 的 2304×1440。
            //
            //    ⇒ 只要**配置里写了副屏分辨率**，就锁住自适应缩放。
            runner.AdaptiveScaleEnabled = false;

            var now = DateTime.UtcNow;
            if ((now - _lastAutoSyncAt).TotalSeconds < 30) return false;

            // 刚应用过 → 冷却期内不再重复（设备重启后显示状态还在抖）
            if ((now - _lastAppliedAt).TotalSeconds < ApplyCooldownSeconds) return false;

            // ⚠️ 连续失败太多次 → 暂停自动同步（等用户手动干预，别再自己折腾）
            if (_syncPauseUntil.HasValue && now < _syncPauseUntil.Value) return false;

            DisplayInfo? dev = VirtualDisplayController.FindVirtualDisplay(options.DisplayId);
            if (dev is not null && dev.Width == targetW && dev.Height == targetH)
                return false;   // 已经是目标分辨率 → 不用折腾

            // ⚠️⚠️ 虚拟屏**当前没接在桌面上**（0×0 未连接）→ 别去改它的分辨率。
            //
            //    为什么：改分辨率要**重启虚拟屏设备节点**（副作用大：设备名会变、
            //    采集被打断、留下一堆僵尸显示节点）。可一块**没接在桌面上**的屏
            //    根本不需要什么分辨率 —— 纯副作用，没有收益。
            //
            //    实测（2026-12-30）：这个分支不判的话，代理每 30 秒重启一次设备节点，
            //    设备名从 DISPLAY10 一路涨到 DISPLAY30+，每次重启都把采集打断
            //    （日志「采集失败：没有新画面（设备被重置）」）。
            //    等虚拟屏真正接上桌面（扩展模式）之后，拓扑那边会把它带起来，
            //    那时再来同步分辨率才对。
            if (dev is not null && (!dev.IsAttached || dev.Width <= 0 || dev.Height <= 0))
            {
                // ⚠️ 这条日志**要限流**：同步循环每秒跑一次，不限流的话日志会每秒长一行。
                if ((now - _lastNotAttachedLogAt).TotalMinutes >= 2)
                {
                    _lastNotAttachedLogAt = now;
                    Log("副屏分辨率：虚拟屏当前没接在桌面上（0×0 未连接）→ 本轮不折腾它（等它接上桌面再同步）");
                }
                return false;
            }

            _lastAutoSyncAt = now;
            Log($"副屏分辨率：当前 {dev?.Width}x{dev?.Height}，与配置「{want}」不一致 → 重新应用");
            return await ApplySecondaryResolutionAsync(runner, options);
        }
        catch (Exception ex)
        {
            Log($"同步副屏分辨率失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 把配置里的分辨率写法解析成具体的宽高。
    ///
    /// | 写法 | 含义 |
    /// |---|---|
    /// | `auto` | 跟随**平板**的原生分辨率（1:1，最贴合） |
    /// | `primary` | 跟随**电脑主屏**当前分辨率（如 2880×1800）—— 平板上只差一点点（1.06 倍） |
    /// | `2560x1600` 等 | 指定分辨率 |
    ///
    /// 返回 false = 解析不出来（调用方只记一条日志，**不做任何改动**）。
    /// </summary>
    private static bool TryResolveTargetResolution(
        string want,
        int tabletWidth, int tabletHeight,
        out int width, out int height, out int hz)
    {
        width = height = hz = 60;

        if (want.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            // 跟随平板：平板还没连上就拿不到它的分辨率
            if (tabletWidth <= 0 || tabletHeight <= 0) return false;
            width = tabletWidth;
            height = tabletHeight;
            return true;
        }

        if (want.Equals("primary", StringComparison.OrdinalIgnoreCase))
        {
            // 跟随电脑主屏当前分辨率
            DisplayInfo? primary = ScreenCapture.ListDisplays()
                .FirstOrDefault(d => d.IsPrimary && d.Width > 0 && d.Height > 0);
            if (primary is null) return false;
            width = primary.Width;
            height = primary.Height;
            return true;
        }

        return TryParseResolution(want, out width, out height, out hz);
    }

    /// <summary>上次成功应用副屏分辨率的时刻。</summary>
    private static DateTime _lastAppliedAt = DateTime.MinValue;

    /// <summary>自动同步连续失败次数（达到上限就暂停，别再自己折腾）。</summary>
    private static int _syncFailStreak;

    /// <summary>自动同步暂停到什么时候（连续失败太多次时用）。</summary>
    private static DateTime? _syncPauseUntil;

    /// <summary>上次记「虚拟屏没接在桌面上」这条日志的时刻（限流用）。</summary>
    private static DateTime _lastNotAttachedLogAt = DateTime.MinValue;

    /// <summary>连续失败多少次后暂停自动同步。</summary>
    private const int MaxSyncFailures = 3;

    /// <summary>暂停自动同步多久（分钟）。</summary>
    private const int SyncPauseMinutes = 10;

    /// <summary>
    /// 应用完之后的冷却时间（秒）。
    ///
    /// ⚠️ 必须有：刚重启过虚拟屏设备，显示状态要抖好几秒
    ///    （设备实例会换名字、模式列表会慢慢补齐）。这时"当前分辨率 ≠ 配置"
    ///    是**正常现象**，马上再来一轮就会陷入"重启→抖→再重启"的死循环
    ///    （实测每 23 秒重启一次，设备名从 DISPLAY11 一路涨到 DISPLAY35）。
    /// </summary>
    private const int ApplyCooldownSeconds = 120;

    /// <summary>
    /// 按配置把副屏切到想要的分辨率，并把采集上限 / 帧率目标调到与之匹配。
    ///
    /// 返回 true = 实际动过（配置或采集参数变了）。
    /// </summary>
    private static async Task<bool> ApplySecondaryResolutionAsync(
        LinkSessionRunner runner, ServiceOptions options)
    {
        // ⚠️ 必须**现读磁盘上的配置**，不能用传进来的快照 ——
        //    快照是代理启动时加载的，界面后来改的配置它根本不知道
        //    （实测：界面刚写完 SecondaryResolution，代理却说"配置是「不干预」"）。
        string want = "";
        try { want = (OptionsStore.Load().SecondaryResolution ?? "").Trim(); }
        catch { want = (options.SecondaryResolution ?? "").Trim(); }

        if (want.Length == 0)
        {
            Log("副屏分辨率：配置是「不干预」，保持驱动当前的分辨率");
            return false;
        }

        if (!TryResolveTargetResolution(
                want, runner.DeviceScreenWidth, runner.DeviceScreenHeight,
                out int width, out int height, out int hz))
        {
            Log(want.Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? "副屏分辨率：平板还没连上（拿不到它的原生分辨率），本次跳过"
                : $"副屏分辨率：配置值「{want}」看不懂（应该像 2560x1600 / primary / auto）");
            return false;
        }

        Log($"副屏分辨率：目标 {width}×{height}（配置「{want}」）");

        // ⚠️ 维护窗口：改分辨率可能要**重启虚拟屏设备节点** → 那几秒采集必然失败
        //    （设备被重置），不宽限的话代理会以为"采集停滞"而自杀重启
        //    （实测连着重启 3 次）。所有走这条路的入口都要设。
        runner.CaptureStallGraceUntil = DateTime.UtcNow.AddSeconds(90);

        bool ok = VirtualDisplayController.TryApplyResolution(
            width, height, hz, options.DisplayId, out string detail);
        Log($"副屏分辨率：{detail}");

        // ⚠️⚠️ **成功失败都要记冷却时间**（2026-12-30 修）。
        //
        //    以前只在成功时记 `_lastAppliedAt`；可失败路径上 `TryApplyResolution`
        //    **可能已经把设备节点重启过了**（副作用已经发生：设备名变了、采集被打断、
        //    留下一堆僵尸显示节点）—— 不记冷却 →「保持一致」的同步每 30 秒就来一轮
        //    → 设备名一路涨（实测 DISPLAY10 → DISPLAY30+），采集被反复打断。
        _lastAppliedAt = DateTime.UtcNow;

        if (!ok)
        {
            _syncFailStreak++;
            if (_syncFailStreak >= MaxSyncFailures)
            {
                Log($"副屏分辨率：连续 {_syncFailStreak} 次应用失败 → 暂停自动同步 {SyncPauseMinutes} 分钟" +
                    "（等虚拟屏接上桌面，或在界面里手动改一次）");
                _syncPauseUntil = DateTime.UtcNow.AddMinutes(SyncPauseMinutes);
                _syncFailStreak = 0;
            }
            return false;
        }

        _syncFailStreak = 0;

        // ---- 锁定采集分辨率 ----
        // 自适应缩放会为了凑目标帧率把分辨率降回去（实测 100% → 90%），
        // 用户明确选了分辨率 → 不许它再动。
        runner.AdaptiveScaleEnabled = false;

        // ---- 采集上限要装得下这块屏 ----
        //
        // ⚠️⚠️ **绝不能把用户给的上限往上抬**（2026-12-25 修）
        //
        // 以前这里是：
        //     if (options.MaxWidth  < width) { options.MaxWidth  = width; }
        //     if (options.MaxHeight < height) { options.MaxHeight = height; }
        // 看着像"别让上限比屏幕小"，实际后果是：
        //   **用户选的分辨率上限（界面下拉 / 「省电」档位 1280×720）被抬到副屏原生分辨率**
        //   → 抬完还**写回配置** → 用户的设置被悄悄改掉 → 界面下拉显示「1080p」但实际在推 2880×1800。
        //   → CPU 一点都降不下来（实测：代理 3.7 个核，一分没省）。
        //
        // 现在的语义（**上限就是上限**）：
        //   * 用户给了上限（>0）→ **照用**（流分辨率 = min(上限, 屏幕分辨率)，
        //     缩小由 <see cref="ComputeOutputSize"/> 自然处理，不需要在这里压）；
        //   * 用户选了「不限」（0）→ 才跟随副屏的原生分辨率。
        bool limitsChanged = false;
        int userMaxWidth = options.MaxWidth;     // 用户**自己**设的上限（0 = 不限）
        int userMaxHeight = options.MaxHeight;
        if (options.MaxWidth <= 0) { options.MaxWidth = width; limitsChanged = true; }
        if (options.MaxHeight <= 0) { options.MaxHeight = height; limitsChanged = true; }

        // ---- 帧率目标 ----
        // 分辨率上去了这台机器跑不满 60fps，而自适应分辨率会为了凑 60fps
        // 把采集分辨率降回去（清晰度又白提）→ 高分辨率时把目标降到 30fps 更稳。
        bool fpsChanged = false;
        if (options.Fps >= 60 && (width > 1920 || height > 1080))
        {
            options.Fps = 30;
            fpsChanged = true;
            Log("副屏分辨率：分辨率提高，帧率目标 60 → 30（否则自适应缩放会把分辨率降回去）");
        }

        if (limitsChanged)
        {
            runner.MaxWidth = options.MaxWidth;
            runner.MaxHeight = options.MaxHeight;
            Log($"副屏分辨率：采集上限 → {options.MaxWidth}×{options.MaxHeight}");
        }
        if (fpsChanged)
        {
            runner.Fps = options.Fps;
        }
        if (limitsChanged || fpsChanged)
        {
            runner.RequestEncoderRebuild();
        }

        // ---- 落盘 ----
        //
        // ⚠️⚠️ **必须以磁盘上的最新值为基准**（2026-12-25 修）
        //
        // 以前这里写的是 `options.MaxWidth / options.Fps` —— 那是**代理启动时**
        // 读进内存的那份配置。用户后来在界面里改了帧率/分辨率（或者别的进程改了），
        // 这里一写就把用户的设置**悄悄冲回旧值**。
        // （实测：用户刚把 Fps 改成 20、分辨率上限改成 2880×1800，
        //   代理跑一次副屏同步就写回 60 / 2560×1440。）
        //
        // 现在：只写这次操作**真的要改**的字段（副屏分辨率），
        // 其余字段保持磁盘上的值；只有用户选了「不限」(0) 才跟随副屏原生分辨率。
        // ⭐ 在**跨进程锁内**读-改-写（OptionsStore.TryUpdate）：
        //    以前这里是「Load → 改 → TrySave」，和用户/服务/界面同时写时会互相覆盖
        //    （2026-12-25 实测：用户刚改的 Fps=20 / 分辨率上限 2880×1800
        //      被这里一写，变回 60 / 2560×1440）。
        int effMaxW = width, effMaxH = height, effFps = 30;
        OptionsStore.TryUpdate(c =>
        {
            c.SecondaryResolution = want;
            if (c.MaxWidth <= 0) c.MaxWidth = width;
            if (c.MaxHeight <= 0) c.MaxHeight = height;
            effMaxW = c.MaxWidth;
            effMaxH = c.MaxHeight;
            effFps = c.Fps;
        }, out _);

        // 采集上限/帧率用**磁盘上的最新值**同步给运行中的 runner
        runner.MaxWidth = effMaxW;
        runner.MaxHeight = effMaxH;
        runner.Fps = effFps;

        // ---- 重新切一次扩展 + 把采集源指回副屏 ----
        // 改分辨率可能要让虚拟屏设备节点重启 → 它会掉出扩展拓扑；
        // 而且重启后**设备名会变**（\\.\DISPLAY10 → \\.\DISPLAY11），
        // 所以这里顺带把配置的副屏标识（序号 / 设备名 / DeviceId）更新掉。
        try
        {
            var (extendOk, secondary, extendDetail) = await runner.EnableExtendedSecondaryDisplayAsync();
            Log(extendOk
                ? $"副屏分辨率：扩展副屏已重新就位（{extendDetail}）"
                : $"副屏分辨率：扩展副屏没成功（{extendDetail}）");

            if (extendOk && secondary is not null)
            {
                OptionsStore.TryUpdate(c =>
                {
                    c.DisplayIndex = secondary.Index;
                    c.DisplayName = secondary.DeviceName;
                    c.DisplayId = secondary.DeviceId;
                }, out _);
                Log($"副屏标识已更新：{secondary.DeviceName}（{secondary.DeviceId}）");
            }
        }
        catch (Exception ex)
        {
            Log($"副屏分辨率：重新切扩展副屏失败: {ex.Message}");
        }

        await Task.CompletedTask;
        return true;
    }

    /// <summary>
    /// 解析 "2560x1600" / "2560x1600@60" / "2560×1600"。
    ///
    /// 返回 false 表示看不懂（调用方会记一条日志并跳过，**不做任何改动**）。
    /// </summary>
    private static bool TryParseResolution(string text, out int width, out int height, out int hz)
    {
        width = height = hz = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string s = text.Trim().ToLowerInvariant()
                       .Replace("×", "x").Replace("*", "x").Replace(" ", "");

        int at = s.IndexOf('@');
        string sizePart = at >= 0 ? s[..at] : s;
        if (at >= 0 && !int.TryParse(s[(at + 1)..].Replace("hz", ""), out hz)) hz = 0;

        string[] parts = sizePart.Split('x');
        if (parts.Length != 2) return false;
        if (!int.TryParse(parts[0], out width) || !int.TryParse(parts[1], out height)) return false;

        if (width < 640 || height < 480 || width > 7680 || height > 4320) return false;
        if (hz < 0 || hz > 480) return false;

        return true;
    }
}
