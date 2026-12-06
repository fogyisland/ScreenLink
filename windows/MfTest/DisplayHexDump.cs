using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 生成"显示器列表"协议负载的十六进制，用于**跨语言一致性测试**。
///
/// 这条链路是 C# 编码 → 网络 → Kotlin 解码。
/// 字段顺序错一个字节就全乱，而两端是分开开发的、编译时互相看不见，
/// 所以把 C# 端的真实输出导出来，喂给 Android 端的单元测试。
///
/// 用法: MfTest.exe displayhex
/// </summary>
internal static class DisplayHexDump
{
    public static int Run()
    {
        var displays = new[]
        {
            new DisplayEntry
            {
                Index = 0,
                DeviceName = @"\\.\DISPLAY1",
                DeviceString = "Generic PnP Monitor",
                Left = 0,
                Top = 0,
                Width = 1920,
                Height = 1080,
                IsPrimary = true,
            },
        };

        byte[] payload = ProtocolCodec.BuildDisplayList(displays);
        Console.WriteLine("C# BuildDisplayList 输出:");
        Console.WriteLine(Convert.ToHexString(payload).ToLowerInvariant());

        // 再来一个主屏 + 副屏的完整场景
        var two = new[]
        {
            new DisplayEntry
            {
                Index = 0, DeviceName = @"\\.\DISPLAY1", DeviceString = "Generic PnP Monitor",
                Left = 0, Top = 0, Width = 1920, Height = 1080, IsPrimary = true,
            },
            new DisplayEntry
            {
                Index = 1, DeviceName = @"\\.\DISPLAY2", DeviceString = "Dell U2720Q",
                Left = 1920, Top = -200, Width = 2560, Height = 1440, IsPrimary = false,
            },
        };
        Console.WriteLine("C# BuildDisplayList 输出（主屏+副屏）:");
        Console.WriteLine(Convert.ToHexString(ProtocolCodec.BuildDisplayList(two)).ToLowerInvariant());

        // SelectDisplay
        Console.WriteLine("C# BuildSelectDisplay(1) 输出:");
        Console.WriteLine(Convert.ToHexString(ProtocolCodec.BuildSelectDisplay(1)).ToLowerInvariant());
        Console.WriteLine("C# BuildSelectDisplay(-1) 输出:");
        Console.WriteLine(Convert.ToHexString(ProtocolCodec.BuildSelectDisplay(-1)).ToLowerInvariant());

        // RemoteLogon —— 两端曾经差 2 字节填充，这里导出真实字节给 Android 端做断言
        Console.WriteLine("C# BuildRemoteLogon('admin','pw123') 输出:");
        Console.WriteLine(Convert.ToHexString(
            ProtocolCodec.BuildRemoteLogon("admin", "pw123")).ToLowerInvariant());

        return 0;
    }
}
