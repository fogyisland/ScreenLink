using System;
using System.IO;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 复现 Agent 收到「名为 NUL 的文件」时的完整落盘流程，
/// 看它到底会不会回 Ack（= 对端以为传成功了）。
///
/// 这一条比路径逃逸更隐蔽：路径逃逸会被拒掉（抛异常），
/// 但 NUL 是**合法路径、Move 也成功**，只是数据写进了空设备 —— 文件根本没落盘。
/// Agent 接着照样回 FileAck，平板那边显示「已发送」，用户却找不到文件。
///
/// 用法: MfTest.exe fname4
/// </summary>
internal static class FileNameProbe4
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        string root = Path.Combine(Path.GetTempPath(), "screenlink-nul-" + Guid.NewGuid().ToString("N")[..8]);
        string recvDir = Path.Combine(root, "recv");
        Directory.CreateDirectory(recvDir);

        // 模拟 %TEMP% 里 Agent 建的 .part 临时文件
        string tempPath = Path.Combine(root, "screenlink-recv-abc.part");
        File.WriteAllBytes(tempPath, new byte[200_000]);   // 200KB

        string name = "NUL";
        string finalPath = null;
        bool acked = false;

        Console.WriteLine("模拟：平板发来一个名为 \"" + name + "\" 的 200KB 文件");
        Console.WriteLine(new string('-', 70));

        try
        {
            // ---- 复刻 Agent/Program.cs 里的那段 ----
            finalPath = Path.Combine(recvDir, Path.GetFileName(name));

            try
            {
                File.Move(tempPath, finalPath, overwrite: false);
            }
            catch (IOException)
            {
                File.Copy(tempPath, finalPath, overwrite: false);
                try { File.Delete(tempPath); } catch { }
            }

            long actual = 0;
            try { actual = new FileInfo(finalPath).Length; } catch { }

            Console.WriteLine("Move/Copy: 没有抛异常");
            Console.WriteLine("finalPath = " + finalPath);
            Console.WriteLine($"读回来的大小 = {actual} 字节（应该 >= 200000）");

            bool onDisk = File.Exists(finalPath);
            Console.WriteLine("磁盘上存在这个文件吗 = " + onDisk);

            // Agent 在这一步会回 Ack
            acked = true;
            Console.WriteLine("→ Agent 会回 FileAck（对端认为传输成功）");
        }
        catch (Exception ex)
        {
            Console.WriteLine("抛异常（安全）: " + ex.GetType().Name + " — " + ex.Message);
        }

        Console.WriteLine(new string('-', 70));

        // 接收目录里到底有什么
        var files = Directory.GetFiles(recvDir);
        Console.WriteLine($"接收目录里的文件数 = {files.Length}");
        foreach (var f in files)
            Console.WriteLine("  " + Path.GetFileName(f) + " (" + new FileInfo(f).Length + " 字节)");

        bool lost = acked && files.Length == 0;
        Console.WriteLine();
        if (lost)
        {
            Console.WriteLine("❌ 结论：文件静默丢失 —— Move 成功、回了 Ack，但磁盘上什么都没有。");
            Console.WriteLine("   用户看到「已发送」，实际文件不存在，且没有任何错误日志。");
        }
        else
        {
            Console.WriteLine("结论：文件正常落盘（" + files.Length + " 个文件）。");
        }

        try { Directory.Delete(root, true); } catch { }
        return lost ? 1 : 0;
    }
}
