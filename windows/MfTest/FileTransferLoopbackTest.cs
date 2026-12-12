using System.Diagnostics;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 文件传输回环自测（不需要平板）：两边都用真实的 <see cref="LinkSession"/>，
/// 通过 loopback TCP 互连，验证「发 → 收 → 落盘 → 回 Ack」整条链路。
///
/// 重点验证的是**流式接收**这条路：
///   接收方以前把整个文件攒在 MemoryStream 里（1GB 文件 = 1GB 内存），
///   现在边收边写临时文件，收完把临时文件路径交给调用方移动。
/// 这个测试用 8MB 随机数据逐字节比对，能直接证明临时文件里的内容是对的。
/// </summary>
internal static class FileTransferLoopbackTest
{
    public static async Task<int> RunAsync(int sizeMb = 8)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        int total = Math.Max(1, sizeMb) * 1024 * 1024;

        // 造测试文件（随机内容，逐字节比对才可信）
        string srcPath = Path.Combine(Path.GetTempPath(), $"sl-loop-{Guid.NewGuid():N}.bin");
        var payload = new byte[total];
        new Random(12345).NextBytes(payload);
        await File.WriteAllBytesAsync(srcPath, payload);
        Console.WriteLine($"源文件: {srcPath}（{total} 字节）\n");

        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

                // ⚠️ 两端都用 LinkSession，所以**不能**让任一端扮演平板（LinkSession 只有电脑侧语义，
        //    都要先等 Ready —— 两端都等就是死锁）。
        //    回环本来就走 127.0.0.1，按 USB 语义（免认证）跑最贴近事实；
        //    认证路径由 `MfTest.exe auth` 和 shloop / ftbrowse（裸 socket 扮演平板）覆盖。
        await using var sender = TestPairing.NewLink(usb: true);
        await using var receiver = TestPairing.NewLink(usb: true);

        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? tempReceived = null;
        long receivedSize = 0;

        sender.Log += m => Console.WriteLine("[sender] " + m);
        receiver.Log += m => Console.WriteLine("[recv]   " + m);

        receiver.FileTransferReceived += (name, size, tempPath, reqId) =>
        {
            tempReceived = tempPath;
            receivedSize = size;
            done.TrySetResult(name);
        };
        sender.FileTransferAcked += (path, reqId) => acked.TrySetResult(path);

        // 接收方拨号，发送方接上这条已建立的连接（和真实的两种连接方向等价）
        //
        // ⚠️ 协议 v2：两端都要走完整握手。两边都是 LinkSession 时，
        //    **拨号方**当平板、**接地方**当电脑：
        //      * 拨号方发 Ready（带 nonce），然后等 Hello / 回 HelloAck；
        //      * 接地方等 Ready、发 Hello、验 HelloAck。
        //    两边都由 LinkSession 自己扮演，所以只要把配对参数配成同一份就行。
        var connectTask = receiver.ConnectAsync(System.Net.IPAddress.Loopback, port);
        using var accepted = await listener.AcceptTcpClientAsync();
        await sender.AttachClientAsync(accepted);
        await connectTask;

        Console.WriteLine("两端已连接，开始发送…\n");

        var sw = Stopwatch.StartNew();
        await SendFileChunkedAsync(sender, srcPath);

        // 接收方收完 -> 我们自己把临时文件移走，再回 Ack（模拟 Agent 的落盘逻辑）
        string name = await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Console.WriteLine($"\n接收完成: {name}（{receivedSize} 字节，{sw.ElapsedMilliseconds} ms）");

        string finalPath = Path.Combine(Path.GetTempPath(), $"sl-loop-out-{Guid.NewGuid():N}.bin");
        File.Move(tempReceived!, finalPath);
        await receiver.SendFileAckAsync(finalPath);

        string savedPath = await acked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Console.WriteLine($"发起方收到 Ack: {savedPath}");

        // ---- 校验 ----
        int rc = 0;
        var got = await File.ReadAllBytesAsync(finalPath);
        if (got.Length != total)
        {
            Console.WriteLine($"[FAIL] 大小不对: 期望 {total}，实际 {got.Length}");
            rc = 1;
        }
        else if (!got.AsSpan().SequenceEqual(payload))
        {
            Console.WriteLine("[FAIL] 内容不一致（逐字节比对失败）");
            rc = 1;
        }
        else
        {
            Console.WriteLine($"[OK] 内容逐字节一致（{total} 字节），耗时 {sw.ElapsedMilliseconds} ms");
        }

        // ---- 临时文件不能残留 ----
        if (File.Exists(tempReceived))
        {
            Console.WriteLine($"[FAIL] 临时文件没被移走: {tempReceived}");
            rc = 1;
        }

        // ================================================================
        // 回归测试：**先发后收**（PC 发过一次之后，平板再发过来）
        //
        // ⚠️ 以前 `_fileTransferLocalInitiated` 只置 true 从不复位，
        //    于是 PC 发完一个文件后，平板再发来的文件会被**静默丢弃**
        //    （不建临时文件 → 不触发事件 → 文件没了，日志里也看不出异常）。
        //    这个用例就是守这条的。
        //
        //    注意方向：这一轮里 receiver 是发起方，所以**收文件的是 sender**
        //    —— 也就是那个"先发过一次"的那一端，正是出问题的那一端。
        // ================================================================
        Console.WriteLine("\n=== 回归：PC 发过一次之后，平板再发过来 ===");
        var backReceived = new TaskCompletionSource<(string Name, string TempPath)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        sender.FileTransferReceived += (name, size, tempPath, reqId) =>
            backReceived.TrySetResult((name, tempPath));

        // 现在反过来：receiver 当发起方，发给 sender
        await SendFileChunkedAsync(receiver, srcPath);

        var back = await backReceived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Console.WriteLine($"  收到平板发来的文件: {back.Name}");
        long backSize = 0;
        try { backSize = new FileInfo(back.TempPath).Length; } catch { }
        if (backSize != total)
        {
            Console.WriteLine($"[FAIL] 反向传输的文件大小不对: 期望 {total}，实际 {backSize}");
            rc = 1;
        }
        else
        {
            Console.WriteLine("[OK] 反向传输的文件收到了");
        }
        try { File.Delete(back.TempPath); } catch { }

        try { File.Delete(srcPath); } catch { }
        try { File.Delete(finalPath); } catch { }

        listener.Stop();
        return rc;
    }

    /// <summary>
    /// 复刻 <c>LinkSessionRunner.SendFileAsync</c> 的分块发送
    /// （Runner 需要 adb/采集等一堆依赖，回环测试直接用 LinkSession 更纯粹）。
    /// </summary>
    private static async Task SendFileChunkedAsync(LinkSession link, string path)
    {
        var info = new FileInfo(path);
        await link.SendFileBeginAsync(info.Name, info.Length);

        var buffer = new byte[ProtocolCodec.FileChunkSize];
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                            ProtocolCodec.FileChunkSize, true);
        int n;
        while ((n = await fs.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            await link.SendFileChunkAsync(buffer.AsMemory(0, n).ToArray());
        }

        await link.SendFileEndAsync();
    }
}
