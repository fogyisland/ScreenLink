using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace ScreenLink.Windows.Localization;

/// <summary>
/// 界面文案的运行时多语言（中文 / English）。
///
/// ⚠️ 用法只有两种，别自己另搞一套：
///
///   1) XAML 里 —— 用标记扩展，切换语言时**自动刷新**，不用重开窗口：
///        xmlns:loc="clr-namespace:ScreenLink.Windows.Localization"
///        Text="{loc:Loc Key=About_Title}"
///
///   2) 代码里 —— 拿当前语言的字符串：
///        Loc.Get("About_Title")
///        Loc.Get("Msg_ConnectFailed", host, port)     // 带 {0} {1} 占位符
///
/// 文案本身放在两个**嵌入资源**里（改文案不用碰代码）：
///   Localization/Strings.zh-CN.json
///   Localization/Strings.en-US.json
///
/// ⚠️ 找不到 key 时会退回中文，再找不到就原样返回 key 并在 Debug 输出里报一次，
///    这样漏翻译在调试时一眼能看出来，而不是界面上一片空白。
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public const string ZhCN = "zh-CN";
    public const string EnUS = "en-US";

    /// <summary>「跟随系统语言」这个选项的代码（不是真正的语言）。</summary>
    public const string FollowSystem = "system";

    /// <summary>下拉框里可选的项。显示名要么是语言自己的写法（中文 / English），要么走多语言 key。</summary>
    public static IReadOnlyList<LanguageOption> AvailableLanguages { get; } = new[]
    {
        new LanguageOption(FollowSystem, "UI_Lang_System", string.Empty),
        new LanguageOption(ZhCN, string.Empty, "中文"),
        new LanguageOption(EnUS, string.Empty, "English"),
    };

    private static readonly Dictionary<string, Dictionary<string, string>> _maps = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    private string _language = ZhCN;

    /// <summary>给 XAML 绑定用的单例（必须实现 INotifyPropertyChanged）。</summary>
    public static Loc Instance { get; } = new();

    /// <summary>语言变了 —— 代码里**手工**拼的文案（非绑定）要靠这个事件自己刷新。</summary>
    public static event EventHandler? LanguageChanged;

    public event PropertyChangedEventHandler? PropertyChanged;

    private Loc() { }

    /// <summary>当前**实际生效**的语言代码（zh-CN / en-US）。</summary>
    public static string Language => Instance._language;

    /// <summary>用户**选的是哪一项**（可能是 <see cref="FollowSystem"/>）。下拉框用它定位选中项。</summary>
    public static string Preference { get; private set; } = FollowSystem;

    /// <summary>XAML 绑定入口：{loc:Loc Key=...} 走的就是这个索引器。</summary>
    public string this[string key] => GetInternal(key);

    /// <summary>
    /// 启动时调用一次（在建窗口**之前**）。读用户上次选的；没选过就跟随系统语言。
    /// 重复调用是安全的。
    /// </summary>
    public static void Initialize()
    {
        string? saved = UiSettings.LoadLanguage();
        Apply(string.IsNullOrWhiteSpace(saved) ? FollowSystem : saved!, persist: false);
    }

    /// <summary>系统显示语言 → 我们支持的语言。zh* 归中文，其它一律英文。</summary>
    public static string DetectSystemLanguage()
    {
        try
        {
            string name = CultureInfo.CurrentUICulture.Name;
            return name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? ZhCN : EnUS;
        }
        catch
        {
            return ZhCN;
        }
    }

    /// <summary>取当前语言的文案。找不到 → 退回中文 → 退回 key 本身。</summary>
    public static string Get(string key) => Instance.GetInternal(key);

    /// <summary>带占位符的文案（{0} {1} …）。</summary>
    public static string Get(string key, params object?[] args)
    {
        string fmt = Get(key);
        if (args.Length == 0) return fmt;
        try { return string.Format(CultureInfo.CurrentCulture, fmt, args); }
        catch (FormatException)
        {
            // 占位符写错（比如翻译时把 {0} 弄丢了）不该让界面崩，退回未格式化的原文
            Debug.WriteLine($"[Loc] 格式串占位符不匹配: {key}");
            return fmt;
        }
    }

    /// <summary>
    /// 切换语言。参数可以是 <see cref="FollowSystem"/>（跟随系统）或具体语言代码。
    /// persist=true 时写进用户配置（下次启动生效）。
    /// </summary>
    public static void SetLanguage(string preference, bool persist = true)
        => Apply(preference, persist);

    private static void Apply(string preference, bool persist)
    {
        string pref = string.IsNullOrWhiteSpace(preference) ? FollowSystem : preference.Trim();

        // 只认三种：system / zh* / en*；其它（比如配置被改坏了）一律退回「跟随系统」
        if (!pref.Equals(FollowSystem, StringComparison.OrdinalIgnoreCase)
            && !pref.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            && !pref.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            pref = FollowSystem;
        }

        Preference = pref.Equals(FollowSystem, StringComparison.OrdinalIgnoreCase) ? FollowSystem : Normalize(pref);
        Instance._language = Preference == FollowSystem ? DetectSystemLanguage() : Preference;

        if (persist) UiSettings.SaveLanguage(Preference);

        // 索引器绑定的刷新靠这个：Binding.IndexerName == "Item[]"
        // ⚠️ 全限定名：UseWindowsForms=true 让裸写 Binding 变成二义的
        Instance.PropertyChanged?.Invoke(Instance,
            new PropertyChangedEventArgs(global::System.Windows.Data.Binding.IndexerName));
        LanguageChanged?.Invoke(Instance, EventArgs.Empty);
    }

    /// <summary>把任意写法（zh / zh-CN / zh-Hans / en / en-US）规整成我们支持的代码。</summary>
    public static string Normalize(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return DetectSystemLanguage();
        string v = language.Trim();
        if (v.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return ZhCN;
        if (v.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return EnUS;
        return v;   // 未知代码：原样保留，Get 会退回中文
    }

    private string GetInternal(string key)
    {
        if (string.IsNullOrEmpty(key)) return string.Empty;

        if (TryLookup(_language, key, out string? value)) return value!;

        if (!string.Equals(_language, ZhCN, StringComparison.OrdinalIgnoreCase)
            && TryLookup(ZhCN, key, out value))
        {
            return value!;
        }

        if (_warned.Add(key)) Debug.WriteLine($"[Loc] 缺翻译: {key}（语言 {_language}）");
        return key;
    }

    private static bool TryLookup(string language, string key, out string? value)
    {
        value = null;
        var map = GetMap(language);
        return map.TryGetValue(key, out value);
    }

    private static Dictionary<string, string> GetMap(string language)
    {
        lock (_maps)
        {
            if (_maps.TryGetValue(language, out var cached)) return cached;

            var loaded = LoadMap(language);
            _maps[language] = loaded;
            return loaded;
        }
    }

    private static Dictionary<string, string> LoadMap(string language)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            Assembly asm = typeof(Loc).Assembly;

            // ⚠️ 语言段故意写成 zhCN / enUS（不带连字符）—— 见 csproj 里的说明：
            //    文件名里出现 zh-CN 这种**能被 CultureInfo 解析**的段，SDK 的 AssignCulture
            //    会把它当「带区域性的资源」→ 走卫星程序集 → 主程序集里根本没有它。
            //    所以这里两种后缀都认（兼容以后有人写回 zh-CN）。
            string compact = language.Replace("-", string.Empty);
            string[] suffixes = { $".{compact}.json", $".{language}.json" };

            // 文案按**分区**拆成多个文件（Strings.Main.zhCN.json / Strings.Help.zhCN.json …），
            // 这里全部合并 —— 好处是各块界面可以各改各的文件，不会互相冲突。
            // 资源名 = RootNamespace + 相对路径（点分隔），别写死全名 —— 改了目录就找不到。
            var names = asm.GetManifestResourceNames()
                .Where(n => n.Contains("Strings.", StringComparison.Ordinal)
                            && suffixes.Any(s => n.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(n => n, StringComparer.Ordinal);

            foreach (string name in names)
            {
                using var stream = asm.GetManifestResourceStream(name);
                if (stream is null) continue;

                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
                if (dict is null) continue;

                foreach (var kv in dict) result[kv.Key] = kv.Value;   // 同名 key：后者覆盖前者
            }

            if (result.Count == 0) Debug.WriteLine($"[Loc] 语言 {language} 没有载入任何文案");
        }
        catch (Exception ex)
        {
            // 文案加载失败绝不能挡住界面启动 —— 退化成「key 原样显示」
            Debug.WriteLine($"[Loc] 载入 {language} 失败: {ex.Message}");
        }
        return result;
    }
}

/// <summary>
/// 下拉框选项：代码 + （可选）多语言 key + （可选）语言自己的写法。
/// 显示名优先用 key（要翻译的，比如「跟随系统」），没有 key 就用 NativeName（中文 / English）。
/// </summary>
public sealed record LanguageOption(string Code, string LabelKey, string NativeName)
{
    public string DisplayName => string.IsNullOrEmpty(LabelKey) ? NativeName : Loc.Get(LabelKey);

    public override string ToString() => DisplayName;
}
