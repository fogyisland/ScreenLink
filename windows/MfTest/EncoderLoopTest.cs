using System.Diagnostics;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 编码器重建泄漏测试。
///
/// 背景：Agent 每重连一轮就 +375 句柄 / +38 线程 / +570MB 私有内存，
/// 而且是在 0~4 秒内一次性跳上去、之后完全不动 —— 说明是"重建流水线时
/// 一次性漏掉一整套原生对象"，不是逐帧泄漏。
///
/// 日志证据：同一份 agent 日志里「编码器就绪」56 次、「重建编码器」34 次、
/// 「采集源已切换」11 次，但「释放编码器」0 次。所以先用这个工具单独
/// 量"H264Encoder.Create + Dispose 反复做 N 次"到底漏不漏。
///
/// 用法: dotnet run -- encloop [次数] [宽] [高] [pref]
///   pref: sw = SoftwareOnly（设备上真实用的那条，QSV 不可用）
///         hw = HardwareFirst（会先撞 0xC00D6D77 再退回软件，最接近现场）
/// </summary>
internal static class EncoderLoopTest
{
    public static int Run(int loops, int w, int h, string pref)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var preference = pref switch
        {
            "sw" => H264Encoder.Preference.SoftwareOnly,
            "hw" => H264Encoder.Preference.HardwareFirst,
            _ => H264Encoder.Preference.SoftwareFirst,
        };

        H264Encoder.Diagnostic += _ => { };   // 压掉 MF 噪音

        var p = Process.GetCurrentProcess();
        Console.WriteLine($"=== 编码器重建泄漏测试: {loops} 次, {w}x{h}, pref={preference} ===");
        Console.WriteLine($"起点: handles={p.HandleCount} threads={p.Threads.Count} " +
                          $"WS={p.WorkingSet64 / 1024 / 1024} MB priv={p.PrivateMemorySize64 / 1024 / 1024} MB");

        // 预热一次（第一次 Create 会初始化 MF / 加载 DLL，那部分开销是正常的）
        using (var warm = H264Encoder.Create(w, h, 30, 6_000_000, preference, null))
        {
            if (warm is null) { Console.WriteLine("预热创建失败"); return 1; }
        }
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        p.Refresh();
        Console.WriteLine($"预热后: handles={p.HandleCount} threads={p.Threads.Count} " +
                          $"WS={p.WorkingSet64 / 1024 / 1024} MB priv={p.PrivateMemorySize64 / 1024 / 1024} MB");

        int ok = 0, fail = 0;
        for (int i = 0; i < loops; i++)
        {
            H264Encoder? enc = null;
            try
            {
                enc = H264Encoder.Create(w, h, 30, 6_000_000, preference, null);
                if (enc is null) { fail++; continue; }
                ok++;

                // 真的编几帧（只 Create/Dispose 不编码可能漏掉 MF 内部按帧分配的部分）
                var frame = new byte[enc.Width * enc.Height * 3 / 2];
                Array.Fill(frame, (byte)128);
                for (int f = 0; f < 5; f++)
                {
                    frame[0] = (byte)(i + f);
                    enc.Encode(frame);
                }
            }
            catch (Exception ex)
            {
                fail++;
                Console.WriteLine($"  第 {i} 次失败: {ex.Message}");
            }
            finally
            {
                enc?.Dispose();
            }

            if ((i + 1) % 5 == 0)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                p.Refresh();
                Console.WriteLine($"  第 {i + 1,3} 次后: handles={p.HandleCount,6} threads={p.Threads.Count,4} " +
                                  $"WS={p.WorkingSet64 / 1024 / 1024,5} MB priv={p.PrivateMemorySize64 / 1024 / 1024,5} MB");
            }
        }

        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        p.Refresh();
        Console.WriteLine($"=== 结束: ok={ok} fail={fail} handles={p.HandleCount} " +
                          $"threads={p.Threads.Count} WS={p.WorkingSet64 / 1024 / 1024} MB " +
                          $"priv={p.PrivateMemorySize64 / 1024 / 1024} MB ===");
        return ok > 0 ? 0 : 1;
    }
}
