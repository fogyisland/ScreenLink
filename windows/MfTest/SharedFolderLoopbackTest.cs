using System.Net;
using System.Net.Sockets;
using System.Text;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 「平板浏览电脑文件」协议的回环自测（不需要平板）。
///
/// 方向和 <see cref="FileBrowseLoopbackTest"/> **相反**：
///   * 那边是 PC 主动问平板（PC 端发 FileListReq / FileGetReq）；
///   * 这边是平板主动问 PC（模拟端用**裸 socket** 发请求，
///     <see cref="LinkSession"/> 扮演电脑侧，用 <see cref="SharedFolderBrowser"/> 回应）。
///
/// 模拟端故意独立写一遍字节布局（不用 LinkSession 的发送方法），
/// 否则两端同一份代码"自己对自己通过"，测不出问题。
///
/// 覆盖：
///   1. FileListReq(空) → FileListResp：拿到共享目录列表（不是盘符）；
///   2. FileListReq(share0/子目录) → FileListResp：条目正确、目录在前；
///   3. FileGetReq → FileBegin(带 reqId)/Chunk/End：内容逐字节一致；
///   4. 越界路径（`share0/../..`）被拒（回空列表，不吐数据）。
/// </summary>
internal static class SharedFolderLoopbackTest
{
    public static async Task<int> RunAsync()
    {
        Console.OutputEncoding = Encoding.UTF8;
        int rc = 0;

        // ---------- 造两个共享目录 ----------
        string tempRoot = Path.Combine(Path.GetTempPath(), "sl-share-" + Guid.NewGuid().ToString("N"));
        string shareA = Path.Combine(tempRoot, "电影");
        string shareB = Path.Combine(tempRoot, "文档");
        Directory.CreateDirectory(shareA);
        Directory.CreateDirectory(Path.Combine(shareA, "子目录"));
        Directory.CreateDirectory(shareB);

        byte[] content = new byte[200_000];
        new Random(9999).NextBytes(content);
        string bigName = "big.bin";
        File.WriteAllBytes(Path.Combine(shareA, bigName), content);
        File.WriteAllText(Path.Combine(shareA, "小.txt"), "hello");
        File.WriteAllText(Path.Combine(shareB, "readme.md"), "# doc");

        var browser = new SharedFolderBrowser(new[] { shareA, shareB });
        if (!browser.HasShares)
        {
            Console.WriteLine("[FAIL] 共享目录没建起来");
            return 1;
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        await using var pcLink = new LinkSession();

        // ⚠️ 协议 v2：网络链路必须认证。这条回环走的是真实 LAN 语义
        //    （IsUsbTransport 默认 false），所以要给 LinkSession 配上配对上下文，
        //    模拟端也要按真实流程握手 —— 否则连 StreamConfig 都发不出去。
        var pairing = TestPairing.Create();
        pcLink.Pairing = pairing.Context;

        // LinkSession 收到请求 → 用 SharedFolderBrowser 回应（和 Agent 里同一套逻辑）
        pcLink.RemoteBrowseRequested += (reqId, relPath, isDownload) =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (isDownload)
                    {
                        var stream = browser.Open(relPath);
                        if (stream is null)
                        {
                            // 打不开：回一条空列表当"没有"（和 Agent 一致）
                            await pcLink.SendFileListRespAsync(reqId, relPath, null,
                                new List<FileEntry>());
                            return;
                        }
                        await using (stream)
                        {
                            await SendFileFromStreamAsync(pcLink,
                                Path.GetFileName(relPath), stream.Length, stream, reqId);
                        }
                        return;
                    }

                    var segs = SharedFolderBrowser.SplitPath(relPath);
                    if (segs is null)
                    {
                        await pcLink.SendFileListRespAsync(reqId, relPath, null,
                            new List<FileEntry>());
                        return;
                    }
                    if (segs.Count == 0)
                    {
                        await pcLink.SendFileListRespAsync(reqId, relPath, browser.Roots(),
                            new List<FileEntry>());
                        return;
                    }
                    var entries = browser.List(relPath) ?? new List<FileEntry>();
                    await pcLink.SendFileListRespAsync(reqId, relPath, null, entries);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[pc] 处理浏览请求失败: {ex.Message}");
                }
            });
        };

        // ⚠️ 协议 v2 的时序决定了这里的顺序很讲究：
        //    电脑侧 `ConnectAsync` 会**先等 Ready**（5 秒），所以不能 `await connectTask` 之后
        //    再开始握手 —— 那就永远等不到。必须：接上 socket → 立刻由平板方发 Ready
        //    → 握手跑完 → 电脑侧才返回。
        var acceptTask = listener.AcceptTcpClientAsync();
        var connectTask = pcLink.ConnectAsync(IPAddress.Loopback, port);
        using var tablet = await acceptTask;

        var stream2 = tablet.GetStream();

        // 模拟平板按协议 v2 握手：发 Ready（带 nonce）→ 收 Hello → 验 mac_W → 回 HelloAck。
        byte[]? devId = await TestPeerIo.RunTabletHandshakeAsync(stream2, pairing.Key,
                                                                 pairing.Context.DeviceId);
        if (devId is null)
        {
            Console.WriteLine("[FAIL] 握手失败，后面的用例没法跑");
            listener.Stop();
            return 1;
        }

        await connectTask;
        Console.WriteLine("两端已连接（已通过配对认证）。\n");

        // ---------- ① 列根 ----------
        Console.WriteLine("=== ① 平板问电脑有哪些共享目录 ===");
        var roots = await AskListAsync(stream2, "req-1", "");
        Console.WriteLine($"  reqId={roots.ReqId} relPath=\"{roots.RelPath}\"");
        foreach (var r in roots.Roots) Console.WriteLine($"  根: {r.Id} = {r.Name}");

        if (roots.ReqId != "req-1") { Console.WriteLine("[FAIL] reqId 没对上"); rc = 1; }
        else Console.WriteLine("[OK] reqId 对上了");
        if (roots.Roots.Count != 2) { Console.WriteLine("[FAIL] 根数量不对（期望 2）"); rc = 1; }
        else Console.WriteLine("[OK] 根数量对上了（两个共享目录）");
        if (roots.Roots.Any(r => r.Id == "share0")) Console.WriteLine("[OK] 根 id 是 share0/share1");
        else { Console.WriteLine("[FAIL] 根 id 不是 share 前缀"); rc = 1; }

        // ---------- ② 列子目录 ----------
        Console.WriteLine("\n=== ② 平板进到 share0 里列目录 ===");
        var dir = await AskListAsync(stream2, "req-2", "share0");
        foreach (var e in dir.Entries)
            Console.WriteLine($"  条目: {e.Name} size={e.Size} dir={e.IsDir}");

        if (dir.ReqId != "req-2") { Console.WriteLine("[FAIL] reqId 没对上"); rc = 1; }
        if (dir.Entries.Count != 3) { Console.WriteLine($"[FAIL] 条目数不对（期望 3，实际 {dir.Entries.Count}）"); rc = 1; }
        else Console.WriteLine("[OK] 条目数对上了（big.bin / 小.txt / 子目录）");
        // 目录在前
        if (dir.Entries.Count > 0 && dir.Entries[0].IsDir) Console.WriteLine("[OK] 目录排在前面");
        else { Console.WriteLine("[FAIL] 目录没有排在前面"); rc = 1; }
        if (dir.Roots.Count != 0) { Console.WriteLine("[FAIL] 列目录时不该带根列表"); rc = 1; }

        // ---------- ③ 下载一个文件 ----------
        Console.WriteLine("\n=== ③ 平板下载 share0/big.bin ===");
        var got = await AskFileAsync(stream2, "req-3", "share0/" + bigName);
        Console.WriteLine($"  收到: {got.Name}（{got.Size} 字节, reqId={got.ReqId}）");

        if (got.ReqId != "req-3") { Console.WriteLine("[FAIL] 回传的 reqId 不对"); rc = 1; }
        else Console.WriteLine("[OK] 回传的 reqId 对上了");
        if (got.Data.Length != content.Length)
        {
            Console.WriteLine($"[FAIL] 大小不对: 期望 {content.Length}，实际 {got.Data.Length}");
            rc = 1;
        }
        else if (!got.Data.AsSpan().SequenceEqual(content))
        {
            Console.WriteLine("[FAIL] 内容不一致"); rc = 1;
        }
        else Console.WriteLine($"[OK] 内容逐字节一致（{got.Data.Length} 字节）");

        // ---------- ④ 越界路径被拒 ----------
        Console.WriteLine("\n=== ④ 越界路径（share0/../..）被拒 ===");
        var evil = await AskListAsync(stream2, "req-4", "share0/../../../etc");
        if (evil.Entries.Count == 0 && evil.Roots.Count == 0)
            Console.WriteLine("[OK] 越界路径返回了空结果（没有吐出数据）");
        else
        {
            Console.WriteLine($"[FAIL] 越界路径居然返回了 {evil.Entries.Count} 项");
            rc = 1;
        }

        // 再来一个"绝对路径"尝试
        var abs = await AskListAsync(stream2, "req-5", Path.Combine(shareA, "小.txt").Replace('\\', '/'));
        if (abs.Entries.Count == 0) Console.WriteLine("[OK] 绝对路径被当成非法根，返回空");
        else { Console.WriteLine("[FAIL] 绝对路径没被挡住"); rc = 1; }

        Console.WriteLine(rc == 0 ? "\n全部通过。" : "\n有失败项。");

        try { Directory.Delete(tempRoot, true); } catch { }
        listener.Stop();
        return rc;
    }

    /// <summary>
    /// 把电脑上的文件流发给平板（和 <c>LinkSessionRunner.SendFileFromStreamAsync</c> 一致）。
    ///
    /// 这里直接调 <see cref="LinkSession"/> 的发送方法 —— 它是被测代码的一部分
    /// （FileBegin 里的 reqId 就是靠这里带出去的）。
    /// </summary>
    private static async Task SendFileFromStreamAsync(LinkSession link, string name, long size,
                                                      Stream stream, string reqId)
    {
        await link.SendFileBeginAsync(name, size, reqId);
        var buffer = new byte[ProtocolCodec.FileChunkSize];
        int n;
        while ((n = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            await link.SendFileChunkAsync(buffer.AsMemory(0, n).ToArray());
        await link.SendFileEndAsync();
    }

    private sealed class ListAnswer
    {
        public string ReqId = "";
        public string RelPath = "";
        public List<FileRoot> Roots = new();
        public List<FileEntry> Entries = new();
    }

    private sealed class FileAnswer
    {
        public string Name = "";
        public long Size;
        public string ReqId = "";
        public byte[] Data = Array.Empty<byte>();
    }

    /// <summary>模拟平板：发 FileListReq，然后独立解析 FileListResp。</summary>
    private static async Task<ListAnswer> AskListAsync(NetworkStream stream, string reqId, string relPath)
    {
        await WriteFrameAsync(stream, MessageType.FileListReq,
            BuildBrowseRequestPayload(reqId, relPath));

        var (type, payload) = await ReadFrameAsync(stream)
            ?? throw new IOException("连接断了（等 FileListResp 时）");
        if (type != MessageType.FileListResp)
            throw new IOException($"期望 FileListResp，实际 {type}");

        return ParseListResp(payload);
    }

    /// <summary>模拟平板：发 FileGetReq，然后独立解析 FileBegin/Chunk/End。</summary>
    private static async Task<FileAnswer> AskFileAsync(NetworkStream stream, string reqId, string relPath)
    {
        await WriteFrameAsync(stream, MessageType.FileGetReq,
            BuildBrowseRequestPayload(reqId, relPath));

        var answer = new FileAnswer();
        using var ms = new MemoryStream();

        while (true)
        {
            var (type, payload) = await ReadFrameAsync(stream)
                ?? throw new IOException("连接断了（等文件数据时）");

            if (type == MessageType.FileBegin)
            {
                // nameLen:u16 + name + totalSize:u32 (+ reqIdLen:u16 + reqId)
                int p = 0;
                ushort nameLen = BitConverter.ToUInt16(payload, p); p += 2;
                answer.Name = Encoding.UTF8.GetString(payload, p, nameLen); p += nameLen;
                answer.Size = BitConverter.ToUInt32(payload, p); p += 4;
                if (payload.Length >= p + 2)
                {
                    ushort ridLen = BitConverter.ToUInt16(payload, p); p += 2;
                    answer.ReqId = Encoding.UTF8.GetString(payload, p, ridLen);
                }
            }
            else if (type == MessageType.FileChunk)
            {
                ms.Write(payload);
            }
            else if (type == MessageType.FileEnd)
            {
                break;
            }
            else if (type == MessageType.FileListResp)
            {
                // 打不开文件时电脑回的是空列表 —— 当成"没有这个文件"
                answer.Data = Array.Empty<byte>();
                return answer;
            }
            else
            {
                throw new IOException($"意外的消息类型: {type}");
            }
        }

        answer.Data = ms.ToArray();
        return answer;
    }

    /// <summary>独立构造 FileListReq/FileGetReq 的 payload（不复用 ProtocolCodec，故意写一遍）。</summary>
    private static byte[] BuildBrowseRequestPayload(string reqId, string relPath)
    {
        byte[] id = Encoding.UTF8.GetBytes(reqId);
        byte[] path = Encoding.UTF8.GetBytes(relPath);
        var payload = new byte[2 + id.Length + 2 + path.Length];
        BitConverter.GetBytes((ushort)id.Length).CopyTo(payload, 0);
        id.CopyTo(payload, 2);
        BitConverter.GetBytes((ushort)path.Length).CopyTo(payload, 2 + id.Length);
        path.CopyTo(payload, 2 + id.Length + 2);
        return payload;
    }

    /// <summary>独立解析 FileListResp（不复用 ProtocolCodec）。</summary>
    private static ListAnswer ParseListResp(byte[] payload)
    {
        var answer = new ListAnswer();
        int p = 0;

        string ReadStr()
        {
            ushort len = BitConverter.ToUInt16(payload, p); p += 2;
            string s = Encoding.UTF8.GetString(payload, p, len); p += len;
            return s;
        }

        answer.ReqId = ReadStr();
        answer.RelPath = ReadStr();

        byte rootCount = payload[p]; p += 1;
        for (int i = 0; i < rootCount; i++)
            answer.Roots.Add(new FileRoot { Id = ReadStr(), Name = ReadStr() });

        uint entryCount = BitConverter.ToUInt32(payload, p); p += 4;
        for (int i = 0; i < entryCount; i++)
        {
            string name = ReadStr();
            uint size = BitConverter.ToUInt32(payload, p); p += 4;
            bool isDir = payload[p] != 0; p += 1;
            ulong mtime = BitConverter.ToUInt64(payload, p); p += 8;
            answer.Entries.Add(new FileEntry
            {
                Name = name,
                Size = size,
                IsDir = isDir,
                ModifiedUnixMs = (long)mtime,
            });
        }
        return answer;
    }

    private static async Task WriteFrameAsync(NetworkStream stream, MessageType type, byte[] payload)
    {
        var header = new byte[5];
        header[0] = (byte)type;
        BitConverter.GetBytes((uint)payload.Length).CopyTo(header, 1);
        await stream.WriteAsync(header);
        if (payload.Length > 0) await stream.WriteAsync(payload);
        await stream.FlushAsync();
    }

    private static async Task<(MessageType Type, byte[] Payload)?> ReadFrameAsync(NetworkStream stream)
    {
        var header = new byte[5];
        if (!await ReadExactlyAsync(stream, header)) return null;
        var type = (MessageType)header[0];
        int len = (int)BitConverter.ToUInt32(header, 1);
        var payload = len > 0 ? new byte[len] : Array.Empty<byte>();
        if (len > 0 && !await ReadExactlyAsync(stream, payload)) return null;
        return (type, payload);
    }
    private static async Task<bool> ReadExactlyAsync(NetworkStream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset));
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }
}
