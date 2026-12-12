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

        // ================================================================
        // 失败回执：接收方收下了数据但**存不下来**（磁盘满 / 改名失败），
        // 回一条空路径的 FileAck。发起方必须把这次传输判为失败并抛出，
        // 而且 `FileTransferActive` 必须复位（否则后续发送全被拒）。
        //
        // ⚠️ 以前这条路径是"发起方永远等不到 Ack → 状态永久卡在传输中"。
        // ================================================================
        Console.WriteLine("\n=== 失败回执：对端没保存成功 ===");
        var failReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFailReceived(string name, long size, string tempPath, string reqId)
        {
            try { File.Delete(tempPath); } catch { }
            _ = receiver.SendFileAckAsync("", reqId);   // 空路径 = 没保存成功
            failReceived.TrySetResult(true);
        }
        receiver.FileTransferReceived += OnFailReceived;

        bool detected = false;
        try
        {
            await sender.SendFileBeginAsync("fail-test.bin", 4);
            await sender.SendFileChunkAsync(new byte[] { 1, 2, 3, 4 });
            await sender.SendFileEndAsync();
            await failReceived.Task.WaitAsync(TimeSpan.FromSeconds(20));
            string failAckPath = await sender.WaitFileAckAsync().WaitAsync(TimeSpan.FromSeconds(20));
            // 空路径 = 对端明确说「没保存成功」（LinkSessionRunner 会据此抛 IOException）
            detected = failAckPath.Length == 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] 未预期的异常 {ex.GetType().Name}: {ex.Message}");
            rc = 1;
        }
        finally
        {
            receiver.FileTransferReceived -= OnFailReceived;
        }

        if (!detected)
        {
            Console.WriteLine("[FAIL] 对端回了空路径，发起方却没有识别成失败");
            rc = 1;
        }
        else if (sender.FileTransferActive)
        {
            Console.WriteLine("[FAIL] 失败之后 FileTransferActive 还是 true（后续发送会全被拒）");
            rc = 1;
        }
        else
        {
            Console.WriteLine("[OK] 空路径回执 → 判为失败，且传输状态已复位");
        }

        // ================================================================
        // 接收方自己的失败路径：对端声明 2 字节却发了 8 字节 → 接收中止。
        // 这时**仍然必须**在 FileEnd 时回一条空路径的 Ack ——
        // 以前中止就直接 `_fileTransferActive = false`，FileEnd 被整个跳过，
        // 发起方要干等到 120 秒超时。
        // ================================================================
        Console.WriteLine("\n=== 接收方中止后仍要回失败确认 ===");
        {
            await sender.SendFileBeginAsync("over-declared.bin", 2);
            await sender.SendFileChunkAsync(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
            await sender.SendFileEndAsync();
            try
            {
                string overAck = await sender.WaitFileAckAsync().WaitAsync(TimeSpan.FromSeconds(20));
                if (overAck.Length != 0)
                {
                    Console.WriteLine($"[FAIL] 接收方中止了，却回了成功路径: {overAck}");
                    rc = 1;
                }
                else if (sender.FileTransferActive)
                {
                    Console.WriteLine("[FAIL] 中止之后 FileTransferActive 还是 true");
                    rc = 1;
                }
                else
                {
                    Console.WriteLine("[OK] 接收方中止 → 回空路径确认，发起方状态已复位");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] 没收到中止后的失败确认: {ex.GetType().Name}: {ex.Message}");
                rc = 1;
            }
        }

        // ================================================================
        // 并发传输交叉：我们正在发，对端也开始发。
        // 两端都以**收到的 FileBegin** 为准 —— 本机那一轮作废，发起方必须
        // 拿到"被打断"的失败（不是"存储空间不足"），而不是静默混进去。
        // ================================================================
        Console.WriteLine("\n=== 两个方向同时开始发：以对端的 Begin 为准 ===");
        {
            var theirsDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // 对端发来的文件也走一次落盘 + Ack，否则临时文件会留在 %TEMP%
            void OnTheirFile(string n, long s, string tempPath, string rid)
            {
                try { File.Delete(tempPath); } catch { }
                _ = sender.SendFileAckAsync("C:\\tmp\\theirs.bin", rid);
                theirsDone.TrySetResult(true);
            }
            sender.FileTransferReceived += OnTheirFile;

            await sender.SendFileBeginAsync("mine.bin", 1024);

            // 对端（这里扮演平板）也开始发一个文件 —— 它会淘汰我们那一轮
            await receiver.SendFileBeginAsync("theirs.bin", 4);
            await receiver.SendFileChunkAsync(new byte[] { 9, 9, 9, 9 });
            await receiver.SendFileEndAsync();

            bool aborted = false;
            try
            {
                await sender.WaitFileAckAsync().WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (IOException ex)
            {
                aborted = ex.Message.Contains("作废") || ex.Message.Contains("打断");
                if (!aborted)
                    Console.WriteLine($"[FAIL] 异常原因不对（应为\"被打断/作废\"）: {ex.Message}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] 期待 IOException，实际 {ex.GetType().Name}: {ex.Message}");
            }

            if (!aborted)
            {
                Console.WriteLine("[FAIL] 对端开始发文件，本机那一轮却没有被判为失败");
                rc = 1;
            }
            else if (sender.FileTransferActive)
            {
                Console.WriteLine("[FAIL] 被打断之后 FileTransferActive 还是 true");
                rc = 1;
            }
            else
            {
                Console.WriteLine("[OK] 交叉传输 → 本机那一轮作废并抛 IOException");
            }

            // 等对端那个文件也收完（证明作废之后接收路径仍然正常）
            await theirsDone.Task.WaitAsync(TimeSpan.FromSeconds(20));
            sender.FileTransferReceived -= OnTheirFile;
        }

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
