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
        bool diag = args.Contains("--diag");
        bool publish = args.Contains("--publish");
        var sets = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--set" && i + 1 < args.Length) sets.Add(args[++i]);
        }
        if (!show && sets.Count == 0 && !diag) show = true;

        // ---- 读密码 ----
        Console.Write("配置密码（设置锁启用时需要，留空 = 不用锁）: ");
        string password = ReadPassword();
        Console.WriteLine();

        if (UiLock.IsEnabled)
        {
            if (string.IsNullOrEmpty(password))
            {
                // ⚠️⚠️ 没有密码时，先试**服务侧那把机器密钥**（2026-12-30 加）。
                //
                //    为什么需要：`OptionsStore.Load()` / `TryReadConfigJson()` 本来就会
                //    回退到 `ServiceKeyStore.TryLoadKey()`（svc\key.dat，机器包装，
                //    **拥有者能读**）—— 所以"读"其实不需要密码。
                //    但**写**路径 `TrySaveCore()` 只认**进程内的会话密钥**，
                //    没有它就会「配置已加密但本进程没有密钥 —— 跳过保存」。
                //    ⇒ 这里必须显式 SetSessionKey，才能真正写进去。
                byte[]? machineKey = null;
                try { machineKey = ServiceKeyStore.TryLoadKey(); } catch { }
                if (machineKey is not null && machineKey.Length > 0)
                {
                    OptionsStore.SetSessionKey(machineKey);
                    Console.WriteLine("（没给密码，改用服务侧的机器密钥）");
                }
                else
                {
                    Console.WriteLine("配置已加密，但没有给密码 —— 读不了也改不了。");
                    return 2;
                }
            }
            else if (!UiLock.Unlock(password))
            {
                Console.WriteLine("密码不对。");
                return 2;
            }
        }

        if (diag)
        {
            Console.WriteLine("=== 诊断 ===");
            Console.WriteLine($"  锁文件存在        : {UiLock.IsEnabled}  ({UiLock.LockPath})");
            Console.WriteLine($"  当前进程已解锁    : {UiLock.IsUnlocked}");
            Console.WriteLine($"  拥有者 SID        : {UiLock.OwnerSid}");
            Console.WriteLine($"  当前用户 SID      : {UiLock.CurrentUserSid}");
            Console.WriteLine($"  配置是密文        : {ConfigCrypto.IsEncryptedFile(OptionsStore.ConfigPath)}");
            Console.WriteLine($"  服务侧密钥文件    : {ServiceKeyStore.KeyPath}  存在={File.Exists(ServiceKeyStore.KeyPath)}");

            foreach (string p in ServiceKeyStore.HandOffSearchPaths())
            {
                Console.WriteLine($"  交接文件候选路径: {(File.Exists(p) ? "存在" : "不存在")}  {p}");
            }

            // 直接调 ConsumeHandOff（把异常显出来）
            try
            {
                byte[]? picked = ServiceKeyStore.ConsumeHandOff();
                Console.WriteLine($"  ConsumeHandOff() 返回: {(picked is null ? "null" : picked.Length.ToString() + " 字节")}");
                if (picked is not null)
                {
                    Console.WriteLine($"  拿到的钥匙指纹: {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(picked))[..16]}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  ConsumeHandOff() 抛异常: {ex.GetType().Name}: {ex.Message}");
            }

            // 三把钥匙分别是什么？
            string Hash(byte[]? k) => k is null ? "(无)" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(k))[..16];

            byte[]? machine = null;
            try { machine = ServiceKeyStore.TryLoadKey(); } catch { }
            Console.WriteLine($"  ① 服务侧钥匙 svc  : {Hash(machine)}");

            byte[]? lockKey = null;
            if (!string.IsNullOrEmpty(password) && UiLock.IsEnabled)
            {
                try { if (UiLock.Unlock(password)) lockKey = ServiceKeyStore.TryLoadKey(); } catch { }
            }
            Console.WriteLine($"  ② 锁文件里的钥匙  : {(lockKey is null ? "(取不到)" : Hash(lockKey))}");

            // 哪把能解开配置？
            foreach (var (name, key) in new[] { ("服务侧", machine), ("锁文件", lockKey) })
            {
                if (key is null) { Console.WriteLine($"  用 {name} 钥匙解密配置: (没有钥匙)"); continue; }
                try
                {
                    byte[] plain = ConfigCrypto.DecryptFromFile(OptionsStore.ConfigPath, key);
                    Console.WriteLine($"  用 {name} 钥匙解密配置: ✅ 成功（{plain.Length} 字节）");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  用 {name} 钥匙解密配置: ❌ {ex.GetType().Name}");
                }
            }
        }

        if (publish)
        {
            bool ok = UiLock.PublishKeyToService();
            Console.WriteLine(ok
                ? "已把配置密钥写进 svc\\key.dat（服务/代理会自动读取）"
                : "写入 svc\\key.dat 失败");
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
            // ⭐ 用 TryUpdate：在跨进程锁内"读-改-写"，
            //    否则和代理/服务同时写配置时会互相覆盖（2026-12-25 实测踩过）。
            OptionsStore.TryUpdate(c =>
            {
                foreach (var item in sets)
                {
                    int eq = item.IndexOf('=');
                    if (eq <= 0) continue;
                    var prop = typeof(ServiceOptions).GetProperty(item[..eq].Trim());
                    if (prop is null) continue;
                    prop.SetValue(c, Parse(item[(eq + 1)..].Trim(), prop.PropertyType));
                }
            }, out string updErr);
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
