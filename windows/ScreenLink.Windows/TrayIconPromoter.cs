using System.IO;
using Microsoft.Win32;

namespace ScreenLink.Windows;

/// <summary>
/// 让托盘图标**常驻显示**在任务栏通知区（而不是被塞进「隐藏图标」溢出区）。
///
/// # 为什么需要
///
/// Windows 10/11 默认把新加的托盘图标放进「^ 隐藏的图标」里，
/// 用户得点那个小箭头才能看到 —— 很多人根本不知道托盘图标在那儿，
/// 于是就以为"程序没起"或者"图标丢了"。
///
/// 任务栏按钮的图标的显示位置由 **explorer.exe** 存在
/// <c>HKCU\Control Panel\NotifyIconSettings\&lt;哈希&gt;\IsPromoted</c> 里，
/// 没有 API 可以直接设置，只能改注册表。
///
/// # 怎么改
///
/// 那个键的名字是 exe 路径的哈希（没法算），所以做法是：
///   1. 枚举 <c>NotifyIconSettings</c> 下的所有子键；
///   2. 找出 <c>ExecutablePath</c> 指向我们这个 exe 的那些；
///   3. 写 <c>IsPromoted = 1</c>。
///
/// explorer 是在图标加入之后**异步**创建这个键的，所以要重试几次。
///
/// # 匹配规则
///
/// <c>ExecutablePath</c> 有两种形态：
///   * 直接路径：<c>C:\Program Files\ScreenLink\ScreenLink.exe</c>
///   * AppUserModelID 形式（服务拉起时用的）：
///     <c>{6D809377-...}\ScreenLink\ScreenLink.exe</c>
///
/// 所以规则是"路径结尾是 <c>\&lt;安装目录名&gt;\&lt;exe 文件名&gt;</c>"，
/// 这样两种形态都能匹配上，而开发目录里的副本不会被误改。
/// </summary>
internal static class TrayIconPromoter
{
    /// <summary>在后台尝试把托盘图标提升为常驻显示。</summary>
    public static void PromoteAsync()
    {
        var thread = new Thread(() =>
        {
            try
            {
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    if (Promote()) return;
                    Thread.Sleep(500);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("设置托盘图标常驻显示失败: " + ex.Message);
            }
        })
        {
            IsBackground = true,
            Name = "ScreenLink 托盘图标常驻",
        };
        thread.Start();
    }

    /// <summary>尝试提升一次，返回是否成功。</summary>
    private static bool Promote()
    {
        try
        {
            string exePath = Environment.ProcessPath ?? "";
            if (exePath.Length == 0) return false;

            string exeName = Path.GetFileName(exePath);          // ScreenLink.exe
            string dirName = Path.GetFileName(Path.GetDirectoryName(exePath) ?? ""); // ScreenLink
            if (exeName.Length == 0 || dirName.Length == 0) return false;

            string suffix = "\\" + dirName + "\\" + exeName;

            using RegistryKey? baseKey =
                Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", writable: false);
            if (baseKey is null) return false;

            bool changed = false;
            foreach (string subName in baseKey.GetSubKeyNames())
            {
                using RegistryKey? sub = baseKey.OpenSubKey(subName, writable: true);
                if (sub is null) continue;

                object? pathObj = sub.GetValue("ExecutablePath");
                if (pathObj is not string path) continue;

                if (!path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;

                int promoted = sub.GetValue("IsPromoted") is int p ? p : 0;
                if (promoted == 1) return true;   // 已经是常驻显示了

                sub.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                changed = true;
                System.Diagnostics.Debug.WriteLine($"托盘图标已设为常驻显示: {path}");
            }

            return changed;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("设置托盘图标常驻显示失败: " + ex.Message);
            return false;
        }
    }
}
