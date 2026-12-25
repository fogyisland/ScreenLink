using System;
using System.Collections.Generic;
using System.IO;
using ScreenLink.Windows.Core.Capture;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// **色彩链路二分测试**：把纯色画面过一遍**生产用的**编码器
/// （ScreenCapture.BgraToNv12 → H264Encoder.Encode → SpsVuiPatcher），
/// 写成 Annex-B 的 .h264，再用外部解码器（ffmpeg）解回 RGB。
///
/// <para>用途：判断"平板上颜色不对"到底发生在
/// <b>我们的 RGB→YUV 转换</b>、<b>编码器</b> 还是 <b>平板端的解码/渲染</b>。
/// 如果主机上解出来就是准的 ⇒ 锅在平板端；
/// 如果解出来已经偏了 ⇒ 锅在 Windows 侧（转换或编码器）。</para>
///
/// <para>用法：<c>MfTest.exe encsolid [输出目录]</c></para>
/// </summary>
public static class EncodeSolidTest
{
    public static int Run(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        string outDir = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "encsolid");
        Directory.CreateDirectory(outDir);

        // 纯色样本：RGB + 灰阶
        var samples = new (string Name, byte R, byte G, byte B)[]
        {
            ("red", 255, 0, 0),
            ("green", 0, 255, 0),
            ("blue", 0, 0, 255),
            ("white", 255, 255, 255),
            ("gray128", 128, 128, 128),
            ("black", 0, 0, 0),
        };

        const int W = 640, H = 360;
        var results = new List<string>();

        foreach (var (name, r, g, b) in samples)
        {
            // ① 纯色 BGRA 画面
            var bgra = new byte[W * H * 4];
            for (int i = 0; i < W * H; i++)
            {
                bgra[i * 4 + 0] = b;   // B
                bgra[i * 4 + 1] = g;   // G
                bgra[i * 4 + 2] = r;   // R
                bgra[i * 4 + 3] = 255; // A
            }

            // ② 生产用的 RGB→NV12（BT.709 全范围）
            var nv12 = new byte[W * H * 3 / 2];
            ScreenCapture.BgraToNv12(bgra, nv12, W, H);

            // ③ 生产用的编码器（含 SpsVuiPatcher）
            string path = Path.Combine(outDir, name + ".h264");
            using (var enc = H264Encoder.Create(W, H, 30, 24_000_000,
                       H264Encoder.Preference.SoftwareOnly, null))
            {
                using var fs = File.Create(path);
                // 多编几帧：第一帧是 IDR，后面几帧保证 ffmpeg 能正常解
                for (int f = 0; f < 3; f++)
                {
                    byte[]? au = enc.Encode(nv12);
                    if (au is null) continue;
                    fs.Write(au, 0, au.Length);
                }
            }

            results.Add($"{name}\t{r}\t{g}\t{b}\t{path}");
            Console.WriteLine($"  {name}: 期望({r},{g},{b}) -> {path}");
        }

        // 顺带把「我们送出去的 YUV」也写出来（NV12 原始数据），方便对照
        foreach (var (name, r, g, b) in samples)
        {
            var bgra = new byte[W * H * 4];
            for (int i = 0; i < W * H; i++)
            {
                bgra[i * 4 + 0] = b; bgra[i * 4 + 1] = g; bgra[i * 4 + 2] = r; bgra[i * 4 + 3] = 255;
            }
            var nv12 = new byte[W * H * 3 / 2];
            ScreenCapture.BgraToNv12(bgra, nv12, W, H);
            File.WriteAllBytes(Path.Combine(outDir, name + ".nv12"), nv12);
        }

        File.WriteAllLines(Path.Combine(outDir, "samples.tsv"), results);
        Console.WriteLine($"输出目录: {outDir}");
        return 0;
    }
}
