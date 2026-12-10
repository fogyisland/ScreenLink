using System;
using System.IO;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 验证「IPC 文件通道」能不能被普通用户利用，让 SYSTEM 身份的代理
/// 写到配置目录之外 / 删掉任意文件。
///
/// 背景：C:\ProgramData\ScreenLink 的 ACL 里有
///   BUILTIN\Users:(I)(CI)(WD,AD,WEA,WA)
/// —— 普通本地用户有**写 + 建目录**权限。而这个目录正是
/// Agent（SYSTEM 身份）读指令、写回执的地方。
///
/// FileTransferChannel 把请求 JSON 里的 `Id` 直接拼进文件路径：
///   Path.Combine(ConfigDirectory, BrowseResultPrefix + id + ".json")
/// `id` 没有白名单校验 → 能不能拼出 ..\..\..\Windows\Temp\x.json ?
///
/// 用法: MfTest.exe ipc
/// </summary>
internal static class IpcPathProbe
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        string configDir = @"C:\ProgramData\ScreenLink";
        const string BrowseResultPrefix = "file-browse-result-";
        const string BrowseRequestPrefix = "file-browse-request-";

        Console.WriteLine("配置目录: " + configDir);
        Console.WriteLine(new string('-', 84));

        // Agent 实际是怎么拼的（FileTransferChannel.cs）
        //   BrowseResultPath(id) => Path.Combine(ConfigDirectory, BrowseResultPrefix + id + ".json")
        //   BrowseRequestPath(id) => Path.Combine(ConfigDirectory, BrowseRequestPrefix + id + ".json")
        //
        // 而 id 来自请求 JSON 的内容（Agent/Program.cs: result.Id = req.Id），
        // 不是文件名 —— 所以攻击者可以完全控制它。

        string[] evilIds =
        {
            "..\\..\\..\\..\\Windows\\Temp\\pwned",
            "x\\..\\..\\..\\..\\Windows\\Temp\\pwned",
            "../../../../Windows/Temp/pwned",
            "..\\..\\..\\..\\Windows\\Temp\\pwned.json",
        };

        int escapes = 0;

        foreach (string id in evilIds)
        {
            string resultPath = Path.Combine(configDir, BrowseResultPrefix + id + ".json");
            string norm;
            bool escaped;
            try
            {
                norm = Path.GetFullPath(resultPath);
                string baseDir = Path.GetFullPath(configDir);
                escaped = !norm.StartsWith(baseDir + Path.DirectorySeparatorChar,
                                          StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"id={id,-46} 异常: {ex.GetType().Name}");
                continue;
            }

            Console.WriteLine($"id={id}");
            Console.WriteLine($"   拼出来: {norm}");
            Console.WriteLine($"   {(escaped ? "❌ 逃出配置目录！" : "ok（在目录内）")}");
            if (escaped) escapes++;
            Console.WriteLine();
        }

        Console.WriteLine(new string('-', 84));

        // 反过来：如果攻击者先建一个同名目录（AD 权限允许），
        // 就能让 "..\..\" 相对于子目录生效 —— 这也是可行的。
        Console.WriteLine("另一种攻击路径：先建子目录，再让 ..\\ 在子目录里生效");
        string subDir = Path.Combine(configDir, BrowseResultPrefix + "x");
        Console.WriteLine("  需要的子目录: " + subDir);
        Console.WriteLine("  普通用户能建吗: " + CanCreateDir(subDir));
        string viaSub = Path.GetFullPath(Path.Combine(subDir, BrowseResultPrefix + "..\\..\\..\\pwned.json"));
        Console.WriteLine("  经子目录拼出来: " + viaSub);
        Console.WriteLine("  逃出? " + (!viaSub.StartsWith(Path.GetFullPath(configDir) + Path.DirectorySeparatorChar,
                                                      StringComparison.OrdinalIgnoreCase)));

        Console.WriteLine(new string('-', 84));
        Console.WriteLine(escapes > 0
            ? $"❌ 确认：请求 id 未做白名单 → 可把路径拼到配置目录之外（{escapes}/{evilIds.Length}）"
            : "所有 id 都被限制在配置目录内");
        return escapes > 0 ? 1 : 0;
    }

    private static bool CanCreateDir(string path)
    {
        try
        {
            if (Directory.Exists(path)) return true;
            Directory.CreateDirectory(path);
            Directory.Delete(path);
            return true;
        }
        catch { return false; }
    }
}
