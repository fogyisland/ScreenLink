using System;
using System.Windows.Markup;

namespace ScreenLink.Windows.Localization;

/// <summary>
/// XAML 里取多语言文案的标记扩展：<c>Text="{loc:Loc Key=About_Title}"</c>。
///
/// 实现方式是**返回一个绑定**（绑定到 <see cref="Loc.Instance"/> 的索引器），
/// 所以切换语言时界面会自动刷新，不需要重开窗口。
///
/// ⚠️ 写法约束：Key 里不要出现 <c>.</c> <c>[</c> <c>]</c> —— 索引器路径会解析失败。
///    统一用 <c>区域_用途</c> 这种下划线命名（About_Title / Main_Status_Running）。
///
/// ⚠️ 这里必须写**全限定名**：UseWindowsForms=true 把 System.Windows.Forms 加进了隐式 using，
///    裸写 `Binding` 是二义的（System.Windows.Data.Binding vs System.Windows.Forms.Binding）。
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension() { }

    public LocExtension(string key) => Key = key;

    /// <summary>文案 key（对应 Strings.*.json 里的条目）。</summary>
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new System.Windows.Data.Binding
        {
            Path = new System.Windows.PropertyPath($"[{Key}]"),
            Source = Loc.Instance,
            Mode = System.Windows.Data.BindingMode.OneWay,
        };
        return binding.ProvideValue(serviceProvider);
    }
}
