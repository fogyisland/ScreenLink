using System;
using System.IO;
using ScreenLink.Windows.Core.Configuration;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 验证「IPC 文件通道」的请求 id 净化（<see cref="FileTransferChannel.SafeId"/>）
/// 是否真的把路径限制在配置目录内。
///
/// 背景（这是一条真实的提权链，不是理论风险）：
///   1. C:\ProgramData\ScreenLink 的 ACL 里有
///      BUILTIN\Users:(I)(CI)(WD,AD,WEA,WA) —— 普通本地用户可写 + 可建子目录
///   2. 代理（Agent）是用 winlogon 的 SYSTEM 令牌启动的
///   3. 这个目录正是 Agent 读指令、写回执的地方，而
///      BrowseRequest.Id / BrowseResult.Id 来自**请求 JSON 的内容**
///      （不是文件名）→ 完全由写请求文件的人控制
///
///   所以 id = "..\..\..\..\Windows\Temp\pwned" 曾经能让
///   Path.Combine(ConfigDirectory, prefix + id + ".json")
///   拼出 C:\Windows\Temp\pwned.json —— **以 SYSTEM 身份写到配置目录之外**。
///
/// ⚠️ 本探针**必须调用真实的 <see cref="FileTransferChannel.BrowseResultPath"/>**。
///    早先的版本自己重写了一遍拼接逻辑（手工 Path.Combine），
///    等于在测"修复前的代码" —— 无论真实代码修没修，它都必然输出
///    「❌ 4/4 逃逸」，把已经修好的东西报成没修（实测踩过）。
///    要测真实行为，就不能自己造一份平行实现。
///
/// 用法: MfTest.exe ipc
/// </summary>
internal static class IpcPathProbe
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        string configDir = Path.GetFullPath(OptionsStore.ConfigDirectory);

        Console.WriteLine("配置目录: " + configDir);
        Console.WriteLine(new string('-', 84));

        // 这些 id 都来自**请求 JSON 的内容**（攻击者完全可控）。
        // 最后一个是我们自己生成的真实格式（Guid.NewGuid():N）—— 它必须原样保留，
        // 否则界面就永远等不到回执。
        string[] ids =
        {
            "..\\..\\..\\..\\Windows\\Temp\\pwned",
            "x\\..\\..\\..\\..\\Windows\\Temp\\pwned",
            "../../../../Windows/Temp/pwned",
            "..\\..\\..\\..\\Windows\\Temp\\pwned.json",
            "CON",
            "NUL",
            "",
            "0123456789abcdef0123456789abcdef",   // 合法：32 位十六进制
        };

        int escaped = 0;
        int broke = 0;

        foreach (string id in ids)
        {
            string path;
            string norm;
            bool escapes;
            try
            {
                // ← 真实实现，不是平行实现
                path = FileTransferChannel.BrowseResultPath(id);
                norm = Path.GetFullPath(path);
                escapes = !norm.StartsWith(configDir + Path.DirectorySeparatorChar,
                                           StringComparison.OrdinalIgnoreCase)
                          && !string.Equals(norm, configDir, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{Show(id),-46} 异常: {ex.GetType().Name}: {ex.Message}");
                broke++;
                continue;
            }

            Console.WriteLine($"id={Show(id)}");
            Console.WriteLine($"   实际拼出: {norm}");
            Console.WriteLine($"   {(escapes ? "❌ 逃出配置目录！" : "ok（在目录内）")}");
            if (escapes) escaped++;
            Console.WriteLine();
        }

        // 合法的 32 位十六进制 id 必须**原样保留**：净化不能把正常请求也改掉，
        // 否则界面发的 file-browse-request-<guid>.json 和代理写的
        // file-browse-result-<guid>.json 对不上 → 平板/PC 浏览功能整体失效。
        Console.WriteLine(new string('-', 84));
        const string goodId = "0123456789abcdef0123456789abcdef";
        string goodName = Path.GetFileName(FileTransferChannel.BrowseResultPath(goodId));
        bool goodKept = goodName == FileTransferChannel.BrowseResultPrefix + goodId + ".json";
        Console.WriteLine($"合法 id 原样保留: {(goodKept ? "ok" : "❌ 被改写了 → 界面等不到回执")}");
        if (!goodKept)
        {
            Console.WriteLine($"   期望: {FileTransferChannel.BrowseResultPrefix}{goodId}.json");
            Console.WriteLine($"   实际: {goodName}");
        }

        // 两种净化结果必须**互不相同**：如果非法 id 也退化成某条合法路径，
        // 一个恶意请求就能覆盖真实回执文件（把别人的浏览结果冲掉）。
        string invalidName = Path.GetFileName(FileTransferChannel.BrowseResultPath("../evil"));
        bool distinct = invalidName != goodName;
        Console.WriteLine($"非法 id 落到独立文件名: {(distinct ? "ok（" + invalidName + "）" : "❌ 与合法 id 撞名")}");
        if (!distinct) broke++;

        Console.WriteLine(new string('-', 84));

        bool ok = escaped == 0 && broke == 0 && goodKept && distinct;
        Console.WriteLine(ok
            ? "✅ 全部 id 都被限制在配置目录内，且合法 id 原样保留、非法 id 不撞名"
            : $"❌ 失败：逃逸 {escaped} 个 / 异常 {broke} 个 / 合法 id 保留={goodKept} / 不撞名={distinct}");
        return ok ? 0 : 1;
    }

    /// <summary>把空串和含控制字符的 id 显示成可读形式（空串直接显示会像漏了一行）。</summary>
    private static string Show(string id)
    {
        if (string.IsNullOrEmpty(id)) return "(空串)";
        return id.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\0", "\\0");
    }
}
