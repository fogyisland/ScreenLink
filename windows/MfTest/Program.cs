using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// Media Foundation H.264 编码器的独立验证程序。
/// 作用：证明 COM interop 的 vtable 槽位、类型设置与数据流都正确，
///       产出的字节流确实是合法的 Annex-B H.264。
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (args.Length > 0 && args[0] == "probe")
        {
            EncoderProbe.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "msh264")
        {
            MsH264Probe.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "iid")
        {
            CodecApiIidProbe.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "sweep")
        {
            OutputTypeSweep.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "diff")
        {
            DiffProbe.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "posweep")
        {
            ProcessOutputSweep.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "verify")
        {
            DecodeVerify.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "capdiag")
        {
            CaptureDiag.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "sizeprobe")
        {
            SizeProbe.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "outdiag")
        {
            OutTypeDiag.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "allenc")
        {
            AllEncoderProbe.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "sbs")
        {
            SideBySide.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "trace")
        {
            FrameTrace.Run(int.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3]));
            return 0;
        }

        if (args.Length > 0 && args[0] == "adb")
        {
            return await AdbTunnelTest.Run();
        }

        if (args.Length > 0 && args[0] == "opts")
        {
            return await SetOptionsTest.Run();
        }

        if (args.Length > 0 && args[0] == "auto")
        {
            return await AutoConnectTest.Run();
        }

        if (args.Length > 0 && args[0] == "reconnect")
        {
            return await ReconnectTest.Run();
        }

        if (args.Length > 0 && args[0] == "pack")
        {
            return PackProbe.Run(args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "packprobe"));
        }

        if (args.Length > 0 && args[0] == "session")
        {
            SessionDiag.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "token")
        {
            TokenProbe.Run(args);
            return 0;
        }

        if (args.Length > 0 && args[0] == "disp")
        {
            DisplayProbe.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "svcdiag")
        {
            return ServiceDiag.Run();
        }

        if (args.Length > 0 && args[0] == "session0")
        {
            return Session0Probe.Run(args);
        }

        if (args.Length > 0 && args[0] == "winlogon")
        {
            return WinlogonProbe.Run(args);
        }

        if (args.Length > 0 && args[0] == "wts")
        {
            WtsProbe.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "sizeprobe1")
        {
            return SizeProbeOne.Run(int.Parse(args[1]), int.Parse(args[2]));
        }

        if (args.Length > 0 && args[0] == "e2e")        {
            string host = args.Length > 1 ? args[1] : "127.0.0.1";
            int port = args.Length > 2 ? int.Parse(args[2]) : 5099;
            int frames = args.Length > 3 ? int.Parse(args[3]) : 60;
            return await EndToEndTest.RunAsync(host, port, frames);
        }

        // 文件传输回环（不需要平板）：验证流式接收 + 逐字节一致性
        if (args.Length > 0 && args[0] == "ftloop")
        {
            int mb = args.Length > 1 ? int.Parse(args[1]) : 8;
            return await FileTransferLoopbackTest.RunAsync(mb);
        }

        // 浏览平板文件协议的回环（不需要平板）：模拟端用裸 socket 独立解析
        if (args.Length > 0 && args[0] == "ftbrowse")
        {
            return await FileBrowseLoopbackTest.RunAsync();
        }

        // 假平板：验证广播（多平板）链路 —— 一台真机 + 一个假的
        if (args.Length > 0 && args[0] == "faketablet")
        {
            int udpPort = args.Length > 1 ? int.Parse(args[1]) : 5001;
            int tcpPort = args.Length > 2 ? int.Parse(args[2]) : 5010;
            int secs = args.Length > 3 ? int.Parse(args[3]) : 30;
            return await FakeTablet.RunAsync(udpPort, tcpPort, secs);
        }

        // 平板浏览电脑（反向浏览）的回环：模拟端用裸 socket 发请求
        if (args.Length > 0 && args[0] == "shloop")
        {
            return await SharedFolderLoopbackTest.RunAsync();
        }

        // 文件名注入 / 路径逃逸的边界值实测
        if (args.Length > 0 && args[0] == "fname")
        {
            return FileNameProbe.Run();
        }

        // 同上，但在真实文件系统上验证后果
        if (args.Length > 0 && args[0] == "fname2")
        {
            return FileNameProbe2.Run();
        }

        // 专查 Windows 保留设备名（NUL/CON/COM1）导致的静默丢文件
        if (args.Length > 0 && args[0] == "fname3")
        {
            return FileNameProbe3.Run();
        }

        // 复现「名为 NUL 的文件」在 Agent 完整落盘流程里的后果
        if (args.Length > 0 && args[0] == "fname4")
        {
            return FileNameProbe4.Run();
        }

        // 验证 IPC 文件通道的 id 拼接能否越出配置目录
        if (args.Length > 0 && args[0] == "ipc")
        {
            return IpcPathProbe.Run();
        }

        // 验证文件名净化确实挡住了危险名字
        if (args.Length > 0 && args[0] == "fnamefix")
        {
            return FileNameFixProbe.Run();
        }

        // 手填地址（host:port）解析 —— 与 Android 的 HostPortTest 用同一批用例
        if (args.Length > 0 && args[0] == "hostport")
        {
            return HostPortProbe.Run();
        }

        // 配对认证（协议 v2）：密码学自测 + 跨语言十六进制导出
        // 配置加密 / 设置锁 的自测（见 ConfigCryptoTest 的说明）
        // 配置查看 / 修改（配了设置锁之后配置是加密的，只能靠它读）
        if (args.Length > 0 && args[0] == "cfgtool")
        {
            return ConfigTool.Run(args.Skip(1).ToArray());
        }

        // 色彩链路二分测试（纯色由生产编码器编码，外部解码器解回来对照）
        if (args.Length > 0 && args[0] == "encsolid")
        {
            return EncodeSolidTest.Run(args.Skip(1).ToArray());
        }

        if (args.Length > 0 && args[0] == "locktest")
        {
            return ConfigCryptoTest.Run();
        }

        if (args.Length > 0 && args[0] == "auth")
        {
            bool dumpHex = args.Skip(1).Any(a => a is "-hex" or "--hex");
            return await AuthProbe.RunAsync(dumpHex);
        }

        if (args.Length > 0 && args[0] == "streamsave")
        {
            int w = args.Length > 1 ? int.Parse(args[1]) : 1920;
            int h = args.Length > 2 ? int.Parse(args[2]) : 1056;
            return StreamSave.Run(w, h);
        }

        if (args.Length > 0 && args[0] == "capsave")
        {
            string? title = args.Length > 1 ? args[1] : null;
            return CapSave.Run(title);
        }

        if (args.Length > 0 && args[0] == "captime")
        {
            string? title = args.Length > 1 ? args[1] : null;
            return CapTime.Run(title);
        }

        if (args.Length > 0 && args[0] == "capcmp")
        {
            string? title = args.Length > 1 ? args[1] : null;
            return CapCmp.Run(title);
        }

        if (args.Length > 0 && args[0] == "capab")
        {
            string? title = args.Length > 1 ? args[1] : null;
            int tw = args.Length > 2 ? int.Parse(args[2]) : 1000;
            return CapAb.Run(title, tw);
        }

        if (args.Length > 0 && args[0] == "hidmap")
        {
            HidMapTest.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "hidlist")
        {
            return HidListTest.Run();
        }

        if (args.Length > 0 && args[0] == "hidkey")
        {
            return HidKeyTest.Run(args);
        }

        if (args.Length > 0 && args[0] == "hiddrv")
        {
            return HidDriverTest.Run(args);
        }

        if (args.Length > 0 && args[0] == "imgcmp")
        {
            return ImgCmp.Run(args.Skip(1).ToArray());
        }

        if (args.Length > 0 && args[0] == "nv12test")
        {
            return Nv12Test.Run();
        }

        if (args.Length > 0 && args[0] == "trayicon")
        {
            return TrayIconTest.Run(args.Skip(1).ToArray());
        }

        // 区域亮度探针自测（副屏黑屏 / 窗口兜底恢复用）
        if (args.Length > 0 && args[0] == "blankprobe")
        {
            return BlankProbe.Run(args.Skip(1).ToArray());
        }

        if (args.Length > 0 && args[0] == "displayhex")
        {
            return DisplayHexDump.Run();
        }

        // FileListResp 的真实字节（喂给 Android 端做跨语言断言）
        if (args.Length > 0 && args[0] == "browsehex")
        {
            return BrowseHexDump.Run();
        }

        if (args.Length > 0 && args[0] == "encopts")
        {
            return EncoderOptionsProbe.Run();
        }

        if (args.Length > 0 && args[0] == "hwenc")
        {
            return HwEncProbe.Run();
        }

        if (args.Length > 0 && args[0] == "cert")
        {
            return CertTool.Run(args.Skip(1).ToArray());
        }

        if (args.Length > 0 && args[0] == "frameidle")
    {
        string dev = args.Length > 1 ? args[1] : null;
        int cnt = args.Length > 2 ? int.Parse(args[2]) : 30;
        int gap = args.Length > 3 ? int.Parse(args[3]) : 50;
        Console.WriteLine(ScreenLink.Windows.Core.Tools.FrameIdleProbe.Run(dev, cnt, gap));
        return 0;
    }

if (args.Length > 0 && args[0] == "dcdot")
    {
        string dev = args.Length > 1 ? args[1] : null;
        Console.WriteLine(ScreenLink.Windows.Core.Tools.DisplayDcProbe.Run(dev));
        return 0;
    }

if (args.Length > 0 && args[0] == "dcbench")
        {
            return DcBench.Run();
        }

        if (args.Length > 0 && args[0] == "peinfo")
        {
            return PeInfo.Run(args.Skip(1).ToArray());
        }

        if (args.Length > 0 && args[0] == "api")
        {
            return ApiDump.Run(args.Skip(1).ToArray());
        }

        if (args.Length > 0 && args[0] == "capbench")
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine(ScreenLink.Windows.Core.Capture.ScreenCapture.BenchmarkCapture(30));
            return 0;
        }

        if (args.Length > 0 && args[0] == "codecapi")
        {
            return CodecApiProbe.Run();
        }

        if (args.Length > 0 && args[0] == "sharpen")
        {
            return SharpenTest.Run();
        }

        if (args.Length > 0 && args[0] == "capbench")
        {
            return CapBench.Run();
        }

        if (args.Length > 0 && args[0] == "devnode")
        {
            return HidListTest.CreateDevNode();
        }

        if (args.Length > 0 && args[0] == "mouse")
        {
            int mx = args.Length > 1 ? int.Parse(args[1]) : 600;
            int my = args.Length > 2 ? int.Parse(args[2]) : 400;
            return MouseTest.Run(mx, my);
        }
        if (args.Length > 0 && args[0] == "memtest")
        {
            int frames = args.Length > 1 ? int.Parse(args[1]) : 2000;
            int w = args.Length > 2 ? int.Parse(args[2]) : 1648;
            int h = args.Length > 3 ? int.Parse(args[3]) : 1024;
            return MemTest.Run(frames, w, h);
        }

        // 把"创建编码器"和"编码帧"分开量（定位 H264Encoder 漏在哪一步）
        if (args.Length > 0 && args[0] == "encsplit")
        {
            return EncoderSplitTest.Run();
        }

        // 硬件编码器探测路径的泄漏点（enum / act / shut 三段隔离）
        if (args.Length > 0 && args[0] == "encprobe")
        {
            string mode = args.Length > 1 ? args[1] : "act";
            int loops = args.Length > 2 ? int.Parse(args[2]) : 5;
            return EncoderLeakProbe.Run(mode, loops);
        }

        // 编码器重建泄漏（Agent 每重连一轮 +375 句柄的那条嫌疑链）
        if (args.Length > 0 && args[0] == "encloop")
        {
            int loops = args.Length > 1 ? int.Parse(args[1]) : 30;
            int w = args.Length > 2 ? int.Parse(args[2]) : 1920;
            int h = args.Length > 3 ? int.Parse(args[3]) : 1072;
            string pref = args.Length > 4 ? args[4] : "sw";
            return EncoderLoopTest.Run(loops, w, h, pref);
        }

        // 日志保留策略（按天 + 按量淘汰）
        if (args.Length > 0 && args[0] == "logret")
        {
            return LogRetentionTest.Run();
        }

        // 日志目录体检（只读，不删文件）
        if (args.Length > 0 && args[0] == "logcheck")
        {
            return LogDirReport.Run(args.Length > 1 ? args[1] : null);
        }

        // 配置损坏恢复（备份 + 抢救配对凭据 + 不让用户静默丢设置）
        if (args.Length > 0 && args[0] == "cfgcorrupt")
        {
            return ConfigCorruptTest.Run();
        }

        Console.WriteLine("=== 可用 H.264 编码器 ===");
        var names = H264Encoder.EnumerateEncoderNames();
        if (names.Count == 0) Console.WriteLine("  (枚举失败或没有编码器)");
        foreach (var n in names) Console.WriteLine("  - " + n);

        const int W = 320, H = 240, FPS = 30;
        Console.WriteLine($"\n=== 创建编码器 {W}x{H}@{FPS} ===");

        H264Encoder enc;
        // 把编码器的诊断打印出来（协商结果 / VUI 色彩声明 / ICodecAPI 返回码）
        H264Encoder.Diagnostic += m => Console.WriteLine("  " + m);
        try
        {
            enc = H264Encoder.Create(W, H, FPS, 2_000_000);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  失败: {ex.Message}");
            return 1;
        }

        Console.WriteLine($"  编码器: {enc.EncoderName} (硬件={enc.IsHardware})");

        // 构造测试帧：灰底 + 一个移动的红色方块，确保帧间有差异
        var nv12 = new byte[W * H * 3 / 2];
        int totalAUs = 0, totalBytes = 0;
        var allBytes = new List<byte>();

        for (int frame = 0; frame < 10; frame++)
        {
            FillFrame(nv12, W, H, frame);
            byte[]? au = enc.Encode(nv12);
            if (au is null) { Console.WriteLine($"  frame {frame}: (无输出)"); continue; }

            totalAUs++;
            totalBytes += au.Length;
            allBytes.AddRange(au);

            string info = DescribeAnnexB(au);
            Console.WriteLine($"  frame {frame}: {au.Length,6} 字节  {info}");
        }

        enc.Dispose();

        Console.WriteLine($"\n=== 结果 ===");
        Console.WriteLine($"  访问单元数: {totalAUs}");
        Console.WriteLine($"  总字节数:   {totalBytes}");

        if (totalAUs == 0)
        {
            Console.WriteLine("  失败：没有产出任何编码数据");
            return 1;
        }

        // 写出 .h264 供外部工具（ffprobe / Android）验证
        string outPath = Path.Combine(AppContext.BaseDirectory, "test-output.h264");
        File.WriteAllBytes(outPath, allBytes.ToArray());
        Console.WriteLine($"  已写出: {outPath}");

        // 校验：必须包含 SPS(7) 与 PPS(8)
        var all = allBytes.ToArray();
        bool hasSps = HasNalType(all, 7);
        bool hasPps = HasNalType(all, 8);
        bool hasIdr = HasNalType(all, 5);
        Console.WriteLine($"  SPS(7)={hasSps}  PPS(8)={hasPps}  IDR(5)={hasIdr}");

        if (!hasSps || !hasPps)
        {
            Console.WriteLine("  失败：缺少 SPS/PPS，Android 端无法初始化解码器");
            return 1;
        }

        Console.WriteLine("\n成功：编码器工作正常，输出为合法 Annex-B H.264。");
        return 0;
    }

    /// <summary>填充一帧 NV12 测试图像（Y 平面灰底 + U/V 平面）。</summary>
    private static void FillFrame(byte[] nv12, int w, int h, int frame)
    {
        int ySize = w * h;
        int uvSize = ySize / 4;

        // Y 平面：灰底 128，左上角画一个随帧移动的亮块
        Array.Fill(nv12, (byte)128, 0, ySize);
        int bx = (frame * 8) % Math.Max(1, w - 40);
        int by = (frame * 4) % Math.Max(1, h - 40);
        for (int y = by; y < Math.Min(h, by + 32); y++)
        {
            for (int x = bx; x < Math.Min(w, bx + 32); x++)
                nv12[y * w + x] = 220;
        }

        // U/V 平面：固定值（对应某个色度）
        for (int i = 0; i < uvSize; i++)
        {
            nv12[ySize + i] = 90;   // U
            nv12[ySize + uvSize + i] = 240; // V
        }
    }

    /// <summary>解析 Annex-B 字节流，列出各 NAL 单元类型。</summary>
    private static string DescribeAnnexB(byte[] data)
    {
        var types = new List<int>();
        int i = 0;
        while (i + 3 < data.Length)
        {
            int start = -1, scLen = 0;
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1) { start = i; scLen = 3; }
            else if (i + 4 < data.Length && data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1) { start = i; scLen = 4; }
            if (start < 0) { i++; continue; }

            int nalStart = start + scLen;
            if (nalStart < data.Length) types.Add(data[nalStart] & 0x1F);
            i = nalStart + 1;
        }
        return "NAL types: [" + string.Join(",", types) + "]";
    }

    /// <summary>检查字节流中是否存在指定类型的 NAL 单元。</summary>
    private static bool HasNalType(byte[] data, int nalType)
    {
        int i = 0;
        while (i + 3 < data.Length)
        {
            int start = -1, scLen = 0;
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1) { start = i; scLen = 3; }
            else if (i + 4 < data.Length && data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1) { start = i; scLen = 4; }
            if (start < 0) { i++; continue; }

            int nalStart = start + scLen;
            if (nalStart < data.Length && (data[nalStart] & 0x1F) == nalType) return true;
            i = nalStart + 1;
        }
        return false;
    }
}
