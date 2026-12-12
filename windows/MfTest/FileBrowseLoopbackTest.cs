using System.Net;
using System.Net.Sockets;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 「浏览平板文件」协议的回环自测（不需要平板）。
///
/// 模拟端用**裸 TcpClient** 实现（不是 LinkSession）—— 这是故意的：
/// 如果两端都用 LinkSession，两边的编码/解码是同一份代码，
/// 写错了也会"自己对自己通过"，测不出问题。
/// 用裸 socket 独立解析一遍，才能真的验证线上的字节布局。
///
/// 覆盖：
///   1. FileListReq → FileListResp：reqId、相对路径、根列表、条目都能对上；
///   2. FileGetReq → FileBegin/Chunk/End：reqId 正确回传，内容逐字节一致；
///   3. FileAck（带 reqId）能配对回请求。
/// </summary>
internal static class FileBrowseLoopbackTest
{
    public static async Task<int> RunAsync()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        int rc = 0;

        // ---------- 准备一个"平板上的文件" ----------
        byte[] content = new byte[300_000];
        new Random(4242).NextBytes(content);
        string fileName = "browse-test.bin";

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // 协议 v2：这条回环按**网络链路**跑（要认证），两端用同一份配对码。
        var pairing = TestPairing.Create();
        await using var pc = TestPairing.NewLink();

        var listResult = new TaskCompletionSource<(string ReqId, string RelPath,
            List<FileRoot> Roots, List<FileEntry> Entries)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var fileResult = new TaskCompletionSource<(string Name, long Size, string TempPath, string ReqId)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        // ⚠️ 浏览下载时 **PC 是接收方**、平板是发起方 ——
        //    所以 FileAck 是 PC 发出去给平板的，ack 要在模拟端那边断言。
        var ackOnTablet = new TaskCompletionSource<(string Path, string ReqId)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        pc.RemoteListReceived += (reqId, relPath, roots, entries) =>
            listResult.TrySetResult((reqId, relPath, roots, entries));
        pc.FileTransferReceived += (name, size, tempPath, reqId) =>
            fileResult.TrySetResult((name, size, tempPath, reqId));

        // 模拟端（平板）用裸 socket
        //
        // ⚠️ 顺序：电脑侧 `ConnectAsync` 会先等 Ready（协议 v2），所以平板方必须
        //    **接上 socket 就开始握手**，握手跑完 `connectTask` 才可能返回。
        var acceptTask = listener.AcceptTcpClientAsync();
        var connectTask = pc.ConnectAsync(IPAddress.Loopback, port);
        using var tablet = await acceptTask;

        var tabletStream = tablet.GetStream();

        // 协议 v2 握手（模拟端手写字节）：Ready(nonce) → Hello → HelloAck(0, mac_A)
        byte[]? devId = await TestPeerIo.RunTabletHandshakeAsync(tabletStream, pairing.Key,
                                                                 pairing.Context.DeviceId);
        if (devId is null)
        {
            Console.WriteLine("[FAIL] 握手失败");
            listener.Stop();
            return 1;
        }

        await connectTask;
        Console.WriteLine("两端已连接（已通过配对认证）。\n");

        var tabletTask = Task.Run(() => TabletLoopAsync(tabletStream, fileName, content, ackOnTablet));

        // ---------- ① 列目录 ----------
        Console.WriteLine("=== ① 列平板的根目录 ===");
        await pc.RequestRemoteListAsync("req-list-1", "");

        var list = await listResult.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Console.WriteLine($"  reqId = {list.ReqId}");
        Console.WriteLine($"  relPath = \"{list.RelPath}\"");
        foreach (var r in list.Roots) Console.WriteLine($"  根: {r.Id} = {r.Name}");
        foreach (var e in list.Entries)
            Console.WriteLine($"  条目: {e.Name} size={e.Size} dir={e.IsDir} mtime={e.ModifiedUnixMs}");

        if (list.ReqId != "req-list-1") { Console.WriteLine("[FAIL] reqId 没对上"); rc = 1; }
        else Console.WriteLine("[OK] reqId 对上了");
        if (list.Roots.Count != 2) { Console.WriteLine("[FAIL] 根的数量不对"); rc = 1; }
        else Console.WriteLine("[OK] 根的数量对上了");
        if (list.Entries.Count != 2) { Console.WriteLine("[FAIL] 条目数量不对"); rc = 1; }
        else Console.WriteLine("[OK] 条目数量对上了");

        // ---------- ② 请求下载 ----------
        Console.WriteLine("\n=== ② 请求下载平板上的一个文件 ===");
        await pc.RequestRemoteFileAsync("req-get-1", "recv/" + fileName);

        var got = await fileResult.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Console.WriteLine($"  收到: {got.Name}（{got.Size} 字节, reqId={got.ReqId}）");

        if (got.ReqId != "req-get-1") { Console.WriteLine("[FAIL] 回传的 reqId 不对"); rc = 1; }
        else Console.WriteLine("[OK] 回传的 reqId 对上了");

        // 内容比对
        byte[] received = File.ReadAllBytes(got.TempPath);
        if (received.Length != content.Length)
        {
            Console.WriteLine($"[FAIL] 大小不对: 期望 {content.Length}，实际 {received.Length}");
            rc = 1;
        }
        else if (!received.AsSpan().SequenceEqual(content))
        {
            Console.WriteLine("[FAIL] 内容不一致");
            rc = 1;
        }
        else
        {
            Console.WriteLine($"[OK] 内容逐字节一致（{received.Length} 字节）");
        }

        // ---------- ③ 回 FileAck（带 reqId） ----------
        Console.WriteLine("\n=== ③ 回 FileAck ===");
        string savedPath = Path.Combine(Path.GetTempPath(), $"sl-browse-out-{Guid.NewGuid():N}.bin");
        File.Move(got.TempPath, savedPath);
        await pc.SendFileAckAsync(savedPath, got.ReqId);

        var ack = await ackOnTablet.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Console.WriteLine($"  模拟端收到 Ack: {ack.Path}（reqId={ack.ReqId}）");
        if (ack.ReqId != "req-get-1") { Console.WriteLine("[FAIL] Ack 的 reqId 不对"); rc = 1; }
        else Console.WriteLine("[OK] Ack 的 reqId 对上了");

        try { File.Delete(savedPath); } catch { }
        await tabletTask;

        Console.WriteLine(rc == 0 ? "\n全部通过。" : "\n有失败项。");
        listener.Stop();
        return rc;
    }

    /// <summary>
    /// 模拟平板端：解析 FileListReq / FileGetReq，并按协议回应。
    /// </summary>
    private static async Task TabletLoopAsync(NetworkStream stream, string fileName, byte[] content,
        TaskCompletionSource<(string Path, string ReqId)> ackSink)
    {
        var header = new byte[5];
        while (true)
        {
            if (!await ReadExactlyAsync(stream, header)) return;
            var type = (MessageType)header[0];
            int len = (int)BitConverter.ToUInt32(header, 1);
            byte[] payload = len > 0 ? new byte[len] : Array.Empty<byte>();
            if (len > 0 && !await ReadExactlyAsync(stream, payload)) return;

            switch (type)
            {
                case MessageType.FileListReq:
                {
                    if (!ProtocolCodec.TryParseFileBrowseRequest(payload, out string reqId, out string relPath))
                    {
                        Console.WriteLine("[tablet] FileListReq 解析失败");
                        return;
                    }
                    Console.WriteLine($"[tablet] 收到 FileListReq: reqId={reqId} relPath=\"{relPath}\"");

                    var roots = new List<FileRoot>
                    {
                        new FileRoot { Id = "recv", Name = "接收目录" },
                        new FileRoot { Id = "saf", Name = "手机上的文件夹" },
                    };
                    var entries = new List<FileEntry>
                    {
                        new FileEntry { Name = fileName, Size = content.Length, IsDir = false, ModifiedUnixMs = 1700000000000 },
                        new FileEntry { Name = "照片", Size = 0, IsDir = true, ModifiedUnixMs = 1700000000001 },
                    };

                    await SendAsync(stream, MessageType.FileListResp,
                        ProtocolCodec.BuildFileListResp(reqId, relPath, roots, entries));
                    break;
                }

                case MessageType.FileGetReq:
                {
                    if (!ProtocolCodec.TryParseFileBrowseRequest(payload, out string reqId, out string relPath))
                    {
                        Console.WriteLine("[tablet] FileGetReq 解析失败");
                        return;
                    }
                    Console.WriteLine($"[tablet] 收到 FileGetReq: reqId={reqId} relPath=\"{relPath}\"");

                    // 回传文件：FileBegin（带 reqId）→ Chunk → End
                    await SendAsync(stream, MessageType.FileBegin,
                        ProtocolCodec.BuildFileBegin(fileName, (uint)content.Length, reqId));

                    const int chunk = 64 * 1024;
                    for (int off = 0; off < content.Length; off += chunk)
                    {
                        int n = Math.Min(chunk, content.Length - off);
                        var buf = new byte[n];
                        Array.Copy(content, off, buf, 0, n);
                        await SendAsync(stream, MessageType.FileChunk, buf);
                    }

                    await SendAsync(stream, MessageType.FileEnd, ProtocolCodec.BuildFileEnd());
                    break;
                }

                case MessageType.FileAck:
                {
                    if (ProtocolCodec.TryParseFileAck(payload, out string savedPath, out string ackReqId))
                    {
                        Console.WriteLine($"[tablet] 收到 FileAck: path={savedPath} reqId={ackReqId}");
                        ackSink.TrySetResult((savedPath, ackReqId));
                    }
                    else
                    {
                        Console.WriteLine("[tablet] FileAck 解析失败");
                    }
                    return;
                }
            }
        }
    }

    private static async Task SendAsync(NetworkStream stream, MessageType type, byte[] payload)
    {
        byte[] header = ProtocolCodec.BuildHeader(type, payload.Length);
        await stream.WriteAsync(header);
        if (payload.Length > 0) await stream.WriteAsync(payload);
        await stream.FlushAsync();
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
