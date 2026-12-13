using System;
using System.IO;
using System.Text;
using ScreenLink.Windows.Core.Configuration;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 配置损坏恢复自测（<c>MfTest.exe cfgcorrupt</c>）。
///
/// 在**临时配置目录**里跑（<c>SCREENLINK_CONFIG_DIR</c> 指过去），完全不碰
/// <c>%ProgramData%\ScreenLink</c> 里的真配置。
///
/// 守的是一条真实事故：有次手工改配置没截断文件 → JSON 尾部残留旧字符
/// → 解析失败 → <c>Load()</c> 静默返回默认值 → <c>TrySave</c> 把用户
/// 全部设置（采集源/画质/共享目录/配对码/deviceId）覆盖成默认。
/// 配对码一变，**所有平板都要重新配对**。
/// </summary>
internal static class ConfigCorruptTest
{
    public static int Run()
    {
        int failures = 0;
        string dir = Path.Combine(Path.GetTempPath(), "screenlink-cfgcorrupt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("SCREENLINK_CONFIG_DIR", dir);

        try
        {
            Console.WriteLine($"=== 配置损坏恢复自测（临时目录 {dir}）===");

            // ---- 用例 1：尾部残留旧字符（当初的真实场景）----
            Console.WriteLine("\n[1] JSON 合法开头 + 尾部残留旧字符");
            string file = Path.Combine(dir, ServiceOptions.FileName);

            // 先写一份"完整"配置，再把内容截掉一段、末尾粘上旧尾巴
            // —— 这正是 `[System.IO.File]::Open(...,'Write')` 不截断造成的效果。
            File.WriteAllText(file,
                "{\n" +
                "  \"Source\": \"display\",\n" +
                "  \"MaxWidth\": 1920,\n" +
                "  \"PairingCode\": \"481592\",\n" +
                "  \"DeviceId\": \"ECF0B04DADE41F2EA467756D68D19833\",\n" +
                "  \"SharedFolders\": [ \"D:\\\\Share\" ],\n" +
                "  \"WifiHost\": \"\n" +
                "3\",\n" +                       // ← 残留的旧尾巴，让 JSON 坏掉
                "  \"BroadcastMode\": true\n" +
                "}\n");

            ServiceOptions loaded = OptionsStore.Load();
            Console.WriteLine($"    LoadWarning = {OptionsStore.LoadWarning}");

            failures += Assert(OptionsStore.LoadWarning.Length > 0,
                "[1] 必须给出 LoadWarning（否则用户不知道配置被重置）");
            failures += Assert(loaded.PairingCode == "481592",
                $"[1] 配对码必须被抢救回来（实际 {loaded.PairingCode}）");
            failures += Assert(loaded.DeviceId == "ECF0B04DADE41F2EA467756D68D19833",
                "[1] deviceId 必须被抢救回来");

            int backups = Directory.GetFiles(dir, ServiceOptions.FileName + ".bad-*").Length;
            failures += Assert(backups == 1, $"[1] 坏文件应被备份（实际找到 {backups} 份）");
            Console.WriteLine($"    备份: {string.Join(", ", Directory.GetFiles(dir, ServiceOptions.FileName + ".bad-*").Select(Path.GetFileName))}");

            // ---- 用例 2：恢复后的配置一定是**合法 JSON ----**
            Console.WriteLine("\n[2] 恢复后写回的文件必须是合法 JSON");
            string text = File.ReadAllText(OptionsStore.ConfigPath);
            bool okJson = true;
            try { System.Text.Json.JsonDocument.Parse(text); } catch { okJson = false; }
            failures += Assert(okJson, "[2] screenlink.json 必须能再解析（否则下次启动又坏）");
            failures += Assert(!text.Contains("\"WifiHost\": \"\n"), "[2] 残留的坏尾巴不该被写回去");

            // ---- 用例 3：正常配置不受影响 ----
            Console.WriteLine("\n[3] 正常配置：不给警告、不改内容");
            foreach (string f in Directory.GetFiles(dir)) { try { File.Delete(f); } catch { } }
            File.WriteAllText(file,
                "{\n  \"Source\": \"display\",\n  \"PairingCode\": \"112233\",\n" +
                "  \"DeviceId\": \"00112233445566778899AABBCCDDEEFF\"\n}\n");

            loaded = OptionsStore.Load();
            failures += Assert(OptionsStore.LoadWarning.Length == 0,
                "[3] 正常配置不该有警告，实际：" + OptionsStore.LoadWarning);
            failures += Assert(loaded.Source == "display", "[3] Source 应保持 display，实际 " + loaded.Source);
            failures += Assert(loaded.PairingCode == "112233", "[3] 配对码应保持 112233");

            // ---- 用例 4：原子写（不该留下 .tmp）----
            Console.WriteLine("\n[4] 保存后不该留下 .tmp");
            loaded.MaxWidth = 1600;
            OptionsStore.TrySave(loaded);
            string[] temps = Directory.GetFiles(dir, "*.tmp");
            failures += Assert(temps.Length == 0, $"[4] 不该残留 .tmp（实际 {temps.Length} 个）");
            var again = OptionsStore.Load();
            failures += Assert(again.MaxWidth == 1600, "[4] 保存的值应能读回来");

            // ---- 用例 5：配置文件不存在 = 首次启动（正常，无警告）----
            Console.WriteLine("\n[5] 没有配置文件（首次启动）");
            foreach (string f in Directory.GetFiles(dir)) { try { File.Delete(f); } catch { } }
            var fresh = OptionsStore.Load();
            failures += Assert(OptionsStore.LoadWarning.Length == 0,
                "[5] 首次启动不该报配置损坏");
            failures += Assert(fresh.PairingCode.Length == 6, "[5] 应生成 6 位配对码，实际 " + fresh.PairingCode);

            // ---- 用例 6：空文件也算损坏（不是"首次启动"）----
            Console.WriteLine("\n[6] 空文件（0 字节）应当成损坏处理");
            foreach (string f in Directory.GetFiles(dir)) { try { File.Delete(f); } catch { } }
            File.WriteAllText(file, "");
            OptionsStore.Load();
            failures += Assert(OptionsStore.LoadWarning.Length > 0, "[6] 空文件应给出警告");
            failures += Assert(Directory.GetFiles(dir, ServiceOptions.FileName + ".bad-*").Length == 1,
                "[6] 空文件也应被备份");

            Console.WriteLine();
            if (failures == 0) Console.WriteLine("=== 全部通过 ===");
            else Console.WriteLine($"=== 失败 {failures} 项 ===");
            return failures == 0 ? 0 : 1;
        }
        finally
        {
            try { Environment.SetEnvironmentVariable("SCREENLINK_CONFIG_DIR", null); } catch { }
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static int Assert(bool ok, string message)
    {
        Console.WriteLine((ok ? "    ✓ " : "    ✗ ") + message);
        return ok ? 0 : 1;
    }
}
