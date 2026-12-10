using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 生成 FileListResp 协议负载的十六进制，用于**跨语言一致性测试**。
///
/// 这条链路现在是**双向**的：C# 编码 → 网络 → Kotlin 解码
/// （平板浏览电脑时，电脑回的就是这条）。
///
/// 和 `displayhex` 同一个思路：把 C# 端的真实输出导出来，
/// 喂给 Android 端的单元测试做断言 —— 手写的字节证明不了任何事。
///
/// 用法: MfTest.exe browsehex
/// </summary>
internal static class BrowseHexDump
{
    public static int Run()
    {
        // ① 根层：两个共享目录（share0 / share1），没有条目
        var roots = new[]
        {
            new FileRoot { Id = "share0", Name = "movie" },
            new FileRoot { Id = "share1", Name = "docs" },
        };
        byte[] rootPayload = ProtocolCodec.BuildFileListResp("req-1", "", roots, Array.Empty<FileEntry>());
        Console.WriteLine("C# BuildFileListResp(根层, share0/share1) 输出:");
        Console.WriteLine(Convert.ToHexString(rootPayload).ToLowerInvariant());

        // ② 目录层：进去 share0，一个子目录 + 两个文件
        var entries = new[]
        {
            new FileEntry { Name = "子目录", Size = 0, IsDir = true, ModifiedUnixMs = 1_700_000_000_000 },
            new FileEntry { Name = "big.bin", Size = 200_000, IsDir = false, ModifiedUnixMs = 1_700_000_001_000 },
            new FileEntry { Name = "a.txt", Size = 5, IsDir = false, ModifiedUnixMs = 0 },
        };
        byte[] dirPayload = ProtocolCodec.BuildFileListResp("req-2", "share0", Array.Empty<FileRoot>(), entries);
        Console.WriteLine("C# BuildFileListResp(目录层, share0) 输出:");
        Console.WriteLine(Convert.ToHexString(dirPayload).ToLowerInvariant());

        return 0;
    }
}
