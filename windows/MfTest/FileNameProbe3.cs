using System;
using System.IO;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 专门验证「Windows 保留设备名」的后果。
///
/// fname2 显示 name="NUL" 时 File.Move 报「写入成功」——
/// 但 NUL 是**空设备**，写进去的数据直接被丢弃，磁盘上根本没有这个文件。
/// 对文件传输来说这等于「静默丢文件」：Windows 端回 Ack 说收到了，
/// 平板那边以为传成功了，其实文件没了。
///
/// 用法: MfTest.exe fname3
/// </summary>
internal static class FileNameProbe3
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        string root = Path.Combine(Path.GetTempPath(), "screenlink-res-" + Guid.NewGuid().ToString("N")[..8]);
        string recvDir = Path.Combine(root, "recv");
        Directory.CreateDirectory(recvDir);

        Console.WriteLine("接收目录: " + recvDir);
        Console.WriteLine(new string('-', 82));

        string[] reserved =
        {
            "NUL", "CON", "PRN", "AUX", "COM1", "COM2", "LPT1", "LPT2",
            "nul.txt",      // 小写 + 扩展名
            "NUL.txt",
            "CON.txt",
            "COM1.txt",
        };

        int silentLoss = 0;

        foreach (string name in reserved)
        {
            string src = Path.Combine(root, Guid.NewGuid().ToString("N") + ".part");
            File.WriteAllText(src, "PAYLOAD-12345");

            string status;
            bool exists;
            long size = -1;

            try
            {
                string dest = Path.Combine(recvDir, name);
                File.Move(src, dest, overwrite: false);

                // 关键检查：文件到底在不在磁盘上
                exists = File.Exists(dest);
                if (exists) { try { size = new FileInfo(dest).Length; } catch { } }

                if (!exists)
                {
                    status = "❌ Move 成功但磁盘上没有这个文件（静默丢失）";
                    silentLoss++;
                }
                else if (size != 11)
                {
                    status = $"⚠ 文件在，但大小 = {size}（应为 11）";
                    silentLoss++;
                }
                else
                {
                    status = "ok";
                }
            }
            catch (Exception ex)
            {
                exists = false;
                status = "抛异常（安全）: " + ex.GetType().Name;
                try { if (File.Exists(src)) File.Delete(src); } catch { }
            }

            Console.WriteLine($"{name,-12} {status}");
        }

        // 列出接收目录里实际留下了什么
        Console.WriteLine(new string('-', 82));
        Console.WriteLine("接收目录实际内容:");
        try
        {
            foreach (var f in Directory.GetFiles(recvDir))
                Console.WriteLine("  " + Path.GetFileName(f) + "  (" + new FileInfo(f).Length + " 字节)");
            if (Directory.GetFiles(recvDir).Length == 0)
                Console.WriteLine("  （空）");
        }
        catch { }

        Console.WriteLine(new string('-', 82));
        Console.WriteLine(silentLoss > 0
            ? $"⚠ 有 {silentLoss} 个保留名会导致文件静默丢失（Windows 端回 Ack 说成功，实际磁盘上没有）"
            : "全部正常");

        try { Directory.Delete(root, true); } catch { }
        return silentLoss > 0 ? 1 : 0;
    }
}
