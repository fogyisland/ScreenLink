using System.IO;
using System.Windows.Controls;

using ScreenLink.Windows.Core.Configuration;
using ScreenLink.Windows.Localization;

namespace ScreenLink.Windows;

/// <summary>
/// 副屏分辨率的选择与生效（<see cref="MainWindow"/> 的分部）。
///
/// 为什么要有这个
/// --------------
/// 平板是 3048×2032，而副屏（虚拟显示器）默认只给 1920×1080 → 画面被**放大 1.59 倍**，
/// 怎么调码率都还是糊。副屏本身的分辨率才是清晰度的**上限**。
///
/// 代价（这台机器实测）：分辨率越高，DXGI 采集越慢，帧率越低
/// —— 1920×1080 → 30 fps，2560×1600 → 22 fps，3048×2032 → 13 fps。
///
/// ⚠️ 改分辨率可能要**重启虚拟屏设备节点**（只有驱动宣告了的模式才能直接切），
///    那几秒采集必然失败 —— 所以由代理（SYSTEM 身份）来做，界面只写配置 + flag。
/// </summary>
public partial class MainWindow
{
    /// <summary>副屏分辨率的可选值（写进配置的字符串）。</summary>
    private static readonly (string Value, string Label)[] SecondaryResolutionOptions =
    {
        ("1920x1080", "1920×1080"),
        ("primary", ""),             // 跟随电脑主屏当前分辨率（如 2880×1800）
        ("auto", ""),                // 跟随平板（用平板原生分辨率 → 1:1）
        ("2560x1600", "2560×1600"),
        ("3048x2032", "3048×2032"),
        ("2208x1468", "2208×1468"),
        ("3840x2160", "3840×2160"),
        ("", ""),                    // 不干预（保持驱动当前的分辨率）
    };

    /// <summary>
    /// 下拉框里的一项。
    ///
    /// ⚠️ 不能复用主窗口那个 <c>ComboItem</c> —— 它的文字来自**多语言 key**，
    /// 而这里的"2560×1600"是语言无关的固定文本。
    /// </summary>
    private sealed class SecondaryResolutionItem
    {
        public SecondaryResolutionItem(string value, string label)
        {
            Value = value;
            Label = label;
        }

        public string Value { get; }
        public string Label { get; }
        public override string ToString() => Label;
    }

    /// <summary>
    /// 程序化重建下拉框时抑制回调。
    ///
    /// ⚠️ 不能只靠 <c>_uiReady</c>：界面启动时读到的是**当时的**配置，
    ///    之后代理/托盘改了配置（副屏分辨率就是这么被改的），
    ///    界面再触发一次回调就会用**旧值**把新值盖掉
    ///    （实测：代理刚写 "primary"，界面回头写回 "auto"）。
    /// </summary>
    private bool _suppressResolutionChange;

    /// <summary>重建副屏分辨率下拉框（语言切换时也要重建 —— 项是代码建的，不是绑定）。</summary>
    private void RebuildSecondaryResolutionItems()
    {
        if (SecondaryResolutionCombo is null) return;

        string current = CurrentSecondaryResolution();

        _suppressResolutionChange = true;
        try
        {
            SecondaryResolutionCombo.ItemsSource = SecondaryResolutionOptions
                .Select(o => new SecondaryResolutionItem(
                    o.Value,
                    o.Label.Length > 0
                        ? o.Label
                        : Loc.Get(o.Value switch
                        {
                            "auto" => "Main_Extend_Res_Auto",
                            "primary" => "Main_Extend_Res_Primary",
                            _ => "Main_Extend_Res_Keep",
                        })))
                .ToList();

            int idx = Array.FindIndex(SecondaryResolutionOptions, o => o.Value == current);
            SecondaryResolutionCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }
        finally
        {
            _suppressResolutionChange = false;
        }
    }

    /// <summary>配置里当前的副屏分辨率（没配 = 空 = 不干预）。</summary>
    private string CurrentSecondaryResolution()
    {
        try
        {
            return OptionsStore.Load().SecondaryResolution ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>下拉框变了：写配置 + 请代理立刻应用。</summary>
    private void OnSecondaryResolutionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressResolutionChange) return;
        if (!_uiReady) return;
        if (SecondaryResolutionCombo?.SelectedItem is not SecondaryResolutionItem item) return;

        string value = item.Value ?? "";

        try
        {
            var cfg = OptionsStore.Load();
            if ((cfg.SecondaryResolution ?? "") == value) return;

            cfg.SecondaryResolution = value;
            OptionsStore.TrySave(cfg);

            // 请代理应用（可能要重启虚拟屏设备节点 → 会短暂断采集）
            string flag = Path.Combine(OptionsStore.ConfigDirectory, "secondary-resolution.flag");
            Directory.CreateDirectory(Path.GetDirectoryName(flag)!);
            File.WriteAllText(flag, "1");

            AppendLog(Loc.Get("Main_Log_SecondaryResolutionSet", DescribeResolution(value)));
            UpdateSecondaryResolutionHint();
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Get("Main_Log_SecondaryResolutionFailed", ex.Message));
        }
    }

    /// <summary>副屏分辨率的可读描述（写日志 / 提示用）。</summary>
    private static string DescribeResolution(string value)
    {
        if (string.IsNullOrEmpty(value)) return Loc.Get("Main_Extend_Res_Keep");
        if (value.Equals("auto", StringComparison.OrdinalIgnoreCase)) return Loc.Get("Main_Extend_Res_Auto");
        if (value.Equals("primary", StringComparison.OrdinalIgnoreCase)) return Loc.Get("Main_Extend_Res_Primary");
        return value.Replace("x", "×");
    }

    /// <summary>
    /// 副屏分辨率下方的提示文字：说清楚"清晰度的上限在哪"和"代价是什么"。
    /// </summary>
    private void UpdateSecondaryResolutionHint()
    {
        if (SecondaryResolutionHint is null) return;

        string current = CurrentSecondaryResolution();

        // 平板的原生分辨率（从健康文件拿：那是平板自己上报的）
        string tablet = "";
        try
        {
            var health = SessionCatalog.ReadHealth(15_000);
            if (health is not null && health.Width > 0 && health.Height > 0)
                tablet = $"{health.Width}×{health.Height}";
        }
        catch { /* 健康文件读不到就不显示这一段 */ }

        string msg = Loc.Get("Main_Extend_Res_Hint", DescribeResolution(current));
        if (tablet.Length > 0) msg += " " + Loc.Get("Main_Extend_Res_HintTablet", tablet);
        msg += " " + Loc.Get("Main_Extend_Res_HintCost");

        SecondaryResolutionHint.Text = msg;
    }
}
