using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ScreenLink.Windows.Localization;

/// <summary>
/// **界面自己的**设置（目前只有语言），存在
/// <c>%LOCALAPPDATA%\ScreenLink\ui.json</c>。
///
/// ⚠️ 为什么不写进服务的 <c>%ProgramData%\ScreenLink\screenlink.json</c>：
///    那个文件是**服务**在管（服务会读它、甚至在缺字段时回写默认值）。
///    界面把语言塞进去会跟服务抢同一份文件，两边都容易把对方的字段弄丢。
///    界面自己的偏好就放用户目录，跟服务井水不犯河水。
/// </summary>
internal static class UiSettings
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ScreenLink",
        "ui.json");

    /// <summary>读上次选的语言；没存过 / 读失败 → null（由调用方跟随系统语言）。</summary>
    public static string? LoadLanguage()
    {
        try
        {
            string path = FilePath;
            if (!File.Exists(path)) return null;

            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("language", out var v)) return null;
            if (v.ValueKind != JsonValueKind.String) return null;

            string? s = v.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[UiSettings] 读语言失败: " + ex.Message);
            return null;
        }
    }

    public static void SaveLanguage(string language)
    {
        try
        {
            string path = FilePath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // 不用 File.WriteAllText 的默认编码（会带 BOM）——手写无 BOM 的 UTF-8
            var json = "{\n  \"language\": " + JsonSerializer.Serialize(language) + "\n}\n";
            File.WriteAllText(path, json, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            // 存不下就算了：本次运行内切换照样生效，只是下次启动回到默认
            Debug.WriteLine("[UiSettings] 写语言失败: " + ex.Message);
        }
    }
}
