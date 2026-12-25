using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ScreenLink.Windows.Core.Configuration;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 配置查看 / 修改工具（配了设置锁之后，配置是**加密**的，
/// 没有工具根本读不到当前值 —— 只能靠界面点）。
///
/// <para>用法：
/// <code>
/// MfTest.exe cfgtool --show
/// MfTest.exe cfgtool --set MaxWidth=2880 --set MaxHeight=1800
/// MfTest.exe cfgtool --set Sharpen=0.35
/// </code>
/// 密码从 **stdin** 读（不回显、不进命令行 —— 命令行里能被别的进程看见）。
/// </summary>
public static class ConfigTool
{
    public static int Run(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        bool show = args.Contains("--show");
        var sets = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--set" && i + 1 < args.Length) sets.Add(args[++i]);
        }
        if (!show && sets.Count == 0) show = true;

        // ---- 读密码 ----
        Console.Write("配置密码（设置锁启用时需要，留空 = 不用锁）: ");
        string password = ReadPassword();
        Console.WriteLine();

        if (UiLock.IsEnabled)
        {
            if (string.IsNullOrEmpty(password))
            {
                Console.WriteLine("配置已加密，但没有给密码 —— 读不了也改不了。");
                return 2;
            }
            if (!UiLock.Unlock(password))
            {
                Console.WriteLine("密码不对。");
                return 2;
            }
        }

        var cfg = OptionsStore.Load();
        if (!OptionsStore.LastLoadSucceeded)
        {
            Console.WriteLine("读配置失败：" + OptionsStore.LoadWarning);
            return 2;
        }

        if (show)
        {
            Console.WriteLine("=== 当前配置 ===");
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(
                cfg, new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true,
                }));
        }

        int changed = 0;
        foreach (string item in sets)
        {
            int eq = item.IndexOf('=');
            if (eq <= 0) { Console.WriteLine($"看不懂参数：{item}"); continue; }
            string key = item[..eq].Trim();
            string value = item[(eq + 1)..].Trim();

            var prop = typeof(ServiceOptions).GetProperty(key);
            if (prop is null) { Console.WriteLine($"没有这个配置项：{key}"); continue; }

            try
            {
                object? parsed = Parse(value, prop.PropertyType);
                prop.SetValue(cfg, parsed);
                Console.WriteLine($"  {key} = {value}");
                changed++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  {key} 设置失败：{ex.Message}");
            }
        }

        if (changed > 0)
        {
            OptionsStore.TrySave(cfg);
            if (OptionsStore.LastSaveWarning.Length > 0)
            {
                Console.WriteLine("保存失败：" + OptionsStore.LastSaveWarning);
                return 1;
            }
            Console.WriteLine($"已保存 {changed} 项（配置是**加密**落盘的）。");

            // 服务/代理（SYSTEM）要拿到同一把密钥才读得懂加密配置
            if (UiLock.PublishKeyToService())
                Console.WriteLine("已把配置密钥交接给服务。");
        }

        return 0;
    }

    private static object? Parse(string value, Type type)
    {
        if (type == typeof(string)) return value;
        if (type == typeof(bool)) return bool.Parse(value);
        if (type == typeof(int)) return int.Parse(value);
        if (type == typeof(double)) return double.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(List<string>))
            return new List<string>(value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        throw new NotSupportedException($"暂不支持的类型 {type.Name}");
    }

    /// <summary>
    /// 读一行密码。
    ///
    /// <para>交互输入时逐字符读（不回显）；**输入被重定向**（管道 / 文件，
    /// 也就是脚本调用）时不能��� <c>Console.ReadKey</c>（会抛
    /// "Cannot read keys when console input has been redirected"），
    /// 这时退回读一行。</para>
    /// </summary>
    private static string ReadPassword()
    {
        try
        {
            if (Console.IsInputRedirected) return Console.ReadLine() ?? "";

            var sb = new StringBuilder();
            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
                if (!char.IsControl(key.KeyChar)) sb.Append(key.KeyChar);
            }
            return sb.ToString();
        }
        catch
        {
            return "";
        }
    }
}
