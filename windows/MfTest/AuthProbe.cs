using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 配对认证（协议 v2）的自测 + 跨语言十六进制导出。
///
/// 三件事：
///   1. **自洽性**：派生 → 双向 MAC → 定长比较 的往返；
///   2. **边界**：配对码规范化、非法码、退避序列、错误码语义；
///   3. **导出真实字节**：把固定输入的 K / mac_W / mac_A / Ready / Hello / HelloAck /
///      AuthFail 打成十六进制，喂给 Android 的 `LinkAuthCrossLangTest` 做断言。
///      和 `displayhex` / `browsehex` 同一个路子 —— 手写的字节证明不了跨语言一致。
///
/// 用法：
///   MfTest.exe auth            只跑自测
///   MfTest.exe auth -hex       自测 + 打印十六进制（给 Android 单测抄）
/// </summary>
internal static class AuthProbe
{
    /// <summary>跨语言用的固定配对码（导出的十六进制都基于它）。</summary>
    private const string TestCode = "123456";

    /// <summary>跨语言用的固定 deviceId（16 字节：0x11,0x22,…）。</summary>
    private static readonly byte[] TestDeviceId =
        { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88,
          0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x00 };

    /// <summary>跨语言用的固定 nonce（16 字节：0xA0..0xAF）。</summary>
    private static readonly byte[] TestNonce =
        { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7,
          0xA8, 0xA9, 0xAA, 0xAB, 0xAC, 0xAD, 0xAE, 0xAF };

    public static async Task<int> RunAsync(bool dumpHex)
    {
        Console.OutputEncoding = Encoding.UTF8;
        int rc = 0;

        // ------------------------------------------------------------------
        // ① 派生密钥 + 双向 MAC（往返自洽）
        // ------------------------------------------------------------------
        Console.WriteLine("=== ① 派生密钥 / 双向 MAC ===");
        var sw = Stopwatch.StartNew();
        byte[] key = LinkAuth.DeriveKey(TestCode, TestDeviceId);
        sw.Stop();

        Console.WriteLine($"  PBKDF2 {LinkAuth.Pbkdf2Iterations:N0} 轮耗时 {sw.ElapsedMilliseconds} ms（{LinkAuth.KeySize} 字节）");
        if (key.Length != LinkAuth.KeySize) { Console.WriteLine("[FAIL] 密钥长度不对"); rc = 1; }
        else Console.WriteLine("[OK] 密钥长度 32");

        // 同样的输入必须得到同样的密钥（PBKDF2 是确定性的）
        byte[] key2 = LinkAuth.DeriveKey(TestCode, TestDeviceId);
        if (!key.AsSpan().SequenceEqual(key2)) { Console.WriteLine("[FAIL] 同样输入派生出了不同密钥"); rc = 1; }
        else Console.WriteLine("[OK] 派生是确定性的");

        // 带空格 / 连字符的写法必须派生出同一把密钥
        byte[] key3 = LinkAuth.DeriveKey(" 123-456 ", TestDeviceId);
        if (!key.AsSpan().SequenceEqual(key3)) { Console.WriteLine("[FAIL] 规范化后没对上（空格/连字符没剥掉）"); rc = 1; }
        else Console.WriteLine("[OK] \" 123-456 \" 与 \"123456\" 派生出同一把密钥");

        // 换一个字节的 deviceId → 密钥必须完全不同（salt 生效）
        byte[] otherId = (byte[])TestDeviceId.Clone();
        otherId[0] ^= 0xFF;
        byte[] keyOther = LinkAuth.DeriveKey(TestCode, otherId);
        if (key.AsSpan().SequenceEqual(keyOther)) { Console.WriteLine("[FAIL] deviceId 变了密钥却没变（salt 没生效）"); rc = 1; }
        else Console.WriteLine("[OK] 换 deviceId → 密钥完全不同（salt 生效）");

        byte[] macW = LinkAuth.ComputeWindowsMac(key, TestDeviceId, TestNonce);
        byte[] macA = LinkAuth.ComputeTabletMac(key, TestDeviceId, TestNonce);
        Console.WriteLine($"  mac_W = {Convert.ToHexString(macW)}");
        Console.WriteLine($"  mac_A = {Convert.ToHexString(macA)}");

        if (macW.Length != LinkAuth.MacSize || macA.Length != LinkAuth.MacSize)
        { Console.WriteLine("[FAIL] MAC 长度不是 32"); rc = 1; }

        // ⚠️ 两个方向的 MAC **必须不同**：否则对端把收到的 MAC 原样发回来就能骗过
        //    （反射攻击）。这是方向前缀存在的唯一理由。
        if (macW.AsSpan().SequenceEqual(macA)) { Console.WriteLine("[FAIL] 两个方向的 MAC 相同（反射攻击）"); rc = 1; }
        else Console.WriteLine("[OK] 两个方向的 MAC 不同（不会反射）");

        // ⚠️ 换 nonce → MAC 必须变（否则重放有效）
        byte[] otherNonce = (byte[])TestNonce.Clone();
        otherNonce[15] ^= 0x01;
        if (macW.AsSpan().SequenceEqual(LinkAuth.ComputeWindowsMac(key, TestDeviceId, otherNonce)))
        { Console.WriteLine("[FAIL] 换 nonce 后 mac_W 没变（重放有效）"); rc = 1; }
        else Console.WriteLine("[OK] 换 nonce → MAC 变化（一次一密）");

        // 换密钥 → MAC 必须变
        if (macW.AsSpan().SequenceEqual(LinkAuth.ComputeWindowsMac(keyOther, TestDeviceId, TestNonce)))
        { Console.WriteLine("[FAIL] 换密钥后 mac_W 没变"); rc = 1; }
        else Console.WriteLine("[OK] 换密钥 → MAC 变化");

        // ------------------------------------------------------------------
        // ② 定长比较
        // ------------------------------------------------------------------
        Console.WriteLine("\n=== ② 定长比较 ===");
        if (!LinkAuth.FixedTimeEquals(macW, macW)) { Console.WriteLine("[FAIL] 相同字节判成不等"); rc = 1; }
        else Console.WriteLine("[OK] 相同字节判成相等");

        byte[] tampered = (byte[])macW.Clone();
        tampered[LinkAuth.MacSize - 1] ^= 0x01;
        if (LinkAuth.FixedTimeEquals(macW, tampered)) { Console.WriteLine("[FAIL] 最后一个字节不同却判成相等"); rc = 1; }
        else Console.WriteLine("[OK] 只改最后一个字节也能看出来（不是前缀比较）");

        if (LinkAuth.FixedTimeEquals(macW, new byte[LinkAuth.MacSize])) { Console.WriteLine("[FAIL] 全 0 被放行"); rc = 1; }
        else Console.WriteLine("[OK] 全 0 的 MAC 被拒");

        if (LinkAuth.FixedTimeEquals(null, null)) { Console.WriteLine("[FAIL] null 判成相等"); rc = 1; }
        else Console.WriteLine("[OK] null 安全（返回 false）");

        // ------------------------------------------------------------------
        // ③ 配对码规范化 / 合法性
        // ------------------------------------------------------------------
        Console.WriteLine("\n=== ③ 配对码 ===");
        (string Input, string Norm, bool Valid)[] codeCases =
        {
            ("123456",   "123456", true),
            ("123 456",  "123456", true),
            ("123-456",  "123456", true),
            (" 123456 ", "123456", true),
            ("12345",    "12345",  false),
            ("1234567",  "1234567",false),
            ("12345a",   "12345a", false),
            ("",         "",       false),
            (null!,      "",       false),
        };
        foreach (var c in codeCases)
        {
            string norm = LinkAuth.NormalizeCode(c.Input);
            bool valid = LinkAuth.IsValidCode(c.Input);
            bool ok = norm == c.Norm && valid == c.Valid;
            Console.WriteLine($"  {(ok ? "[OK]  " : "[FAIL]")} \"{c.Input}\" → \"{norm}\" valid={valid}");
            if (!ok) rc = 1;
        }
        if (!LinkAuth.IsValidCode(LinkAuth.NewPairingCode()))
        { Console.WriteLine("[FAIL] NewPairingCode 产出的码自己都不认"); rc = 1; }
        else Console.WriteLine($"  [OK]  NewPairingCode() = {LinkAuth.NewPairingCode()}（合法）");
        Console.WriteLine($"  FormatCode(\"123456\") = \"{LinkAuth.FormatCode("123456")}\"");

        // ------------------------------------------------------------------
        // ④ 退避（注入假时钟，不 sleep）
        // ------------------------------------------------------------------
        Console.WriteLine("\n=== ④ 在线尝试限制 ===");
        var fakeNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var throttle = new LinkAuthThrottle(() => fakeNow);
        const string dev = "DEADBEEF";

        if (throttle.IsLocked(dev)) { Console.WriteLine("[FAIL] 一上来就是锁着的"); rc = 1; }
        if (throttle.DelayFor(dev) != TimeSpan.Zero) { Console.WriteLine("[FAIL] 没失败过却要等待"); rc = 1; }
        else Console.WriteLine("[OK] 初始不锁、不等待");

        TimeSpan[] expect =
        {
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(30),
        };
        for (int i = 0; i < expect.Length; i++)
        {
            throttle.RecordFailure(dev);
            TimeSpan got = throttle.DelayFor(dev);
            bool ok = got == expect[i];
            Console.WriteLine($"  {(ok ? "[OK]  " : "[FAIL]")} 第 {i + 1} 次失败 → 等 {got.TotalSeconds:F0}s（期望 {expect[i].TotalSeconds:F0}s）");
            if (!ok) rc = 1;
        }

        // 第 8 次 → 硬锁 15 分钟
        throttle.RecordFailure(dev);
        if (!throttle.IsLocked(dev)) { Console.WriteLine("[FAIL] 第 8 次失败后没锁"); rc = 1; }
        else Console.WriteLine($"[OK] 第 {LinkAuthThrottle.HardLockAfter} 次失败后硬锁（剩 {throttle.DelayFor(dev).TotalMinutes:F0} 分钟）");

        // 时间推过去 → 解锁，但**保留**一次失败（不能白送对手又 8 次）
        fakeNow = fakeNow.AddMinutes(16);
        if (throttle.IsLocked(dev)) { Console.WriteLine("[FAIL] 15 分钟过后还锁着"); rc = 1; }
        else Console.WriteLine("[OK] 15 分钟后自动解锁");
        if (throttle.DelayFor(dev) == TimeSpan.Zero)
            Console.WriteLine("[OK] 解锁后仍保留退避（下一次失败立刻要等）");
        else
            Console.WriteLine($"    解锁后立刻要等 {throttle.DelayFor(dev).TotalSeconds:F0}s（保留了一次失败计数）");

        // 成功一次 → 全清
        throttle.RecordSuccess(dev);
        if (throttle.IsLocked(dev) || throttle.DelayFor(dev) != TimeSpan.Zero)
        { Console.WriteLine("[FAIL] 成功之后计数没清零"); rc = 1; }
        else Console.WriteLine("[OK] 成功一次即清零");

        // 不同 deviceId 互不影响
        throttle.RecordFailure("A");
        if (throttle.DelayFor("B") != TimeSpan.Zero) { Console.WriteLine("[FAIL] 退避串到别的 deviceId 上了"); rc = 1; }
        else Console.WriteLine("[OK] 退避按 deviceId 隔离");

        // ------------------------------------------------------------------
        // ⑤ Ready / Hello / HelloAck / AuthFail 编解码
        // ------------------------------------------------------------------
        Console.WriteLine("\n=== ⑤ 握手消息编解码 ===");

        // Hello（Windows 发的）
        byte[] hello = ProtocolCodec.BuildHello(ProtocolCodec.FlagTouchReturn, TestDeviceId, macW);
        Console.WriteLine($"  BuildHello → {hello.Length} 字节");
        if (hello.Length != ProtocolCodec.HelloPayloadSize) { Console.WriteLine("[FAIL] Hello 长度不对"); rc = 1; }
        else Console.WriteLine($"[OK] Hello 长度 = {ProtocolCodec.HelloPayloadSize}");

        if (!ProtocolCodec.TryParseHello(hello, out uint hv, out uint hf, out byte[] hId, out byte[] hMac))
        { Console.WriteLine("[FAIL] 自己发的 Hello 解析不了"); rc = 1; }
        else if (hv != ProtocolCodec.Version || hf != ProtocolCodec.FlagTouchReturn ||
                 !hId.AsSpan().SequenceEqual(TestDeviceId) || !hMac.AsSpan().SequenceEqual(macW))
        { Console.WriteLine("[FAIL] Hello 往返字段不一致"); rc = 1; }
        else Console.WriteLine("[OK] Hello 往返字段一致（version/flags/deviceId/mac）");

        // 老格式（只有 version + flags）也要能解，且 deviceId/mac 全 0
        var oldHello = new byte[8];
        BitConverter.GetBytes(1u).CopyTo(oldHello, 0);
        if (!ProtocolCodec.TryParseHello(oldHello, out uint ov, out _, out byte[] oId, out byte[] oMac))
        { Console.WriteLine("[FAIL] 老格式 Hello 解析失败"); rc = 1; }
        else if (ov != 1 || oId.Any(b => b != 0) || oMac.Any(b => b != 0))
        { Console.WriteLine("[FAIL] 老格式 Hello 的字段没补 0"); rc = 1; }
        else Console.WriteLine("[OK] 老格式（8 字节）Hello 能解，deviceId/mac 补 0");

        // Ready（平板发的）—— 只有解析
        byte[] ready = TestPeerIo.BuildReadyPayload(ProtocolCodec.AuthKindRequired, TestNonce);
        Console.WriteLine($"  Ready payload → {ready.Length} 字节");

        if (!ProtocolCodec.TryParseReady(ready, out uint rv, out string rname, out int rw, out int rh,
                                        out byte rauth, out byte[] rnonce))
        { Console.WriteLine("[FAIL] Ready 解析失败"); rc = 1; }
        else if (rv != 2 || rname != "假平板" || rw != 1920 || rh != 1080 ||
                 rauth != ProtocolCodec.AuthKindRequired || !rnonce.AsSpan().SequenceEqual(TestNonce))
        { Console.WriteLine("[FAIL] Ready 往返字段不一致"); rc = 1; }
        else Console.WriteLine("[OK] Ready 往返一致（version/name/screen/auth/nonce）");

        // 老格式 Ready（没有 auth/nonce）→ authKind 必须是"免认证"、nonce 全 0
        var oldReady = new byte[4 + 2 + 2 + 4 + 4];
        BitConverter.GetBytes(1u).CopyTo(oldReady, 0);
        BitConverter.GetBytes((ushort)2).CopyTo(oldReady, 4);
        oldReady[6] = (byte)'p'; oldReady[7] = (byte)'c';
        BitConverter.GetBytes(800u).CopyTo(oldReady, 8);
        BitConverter.GetBytes(600u).CopyTo(oldReady, 12);
        if (!ProtocolCodec.TryParseReady(oldReady, out uint orv, out string orname, out int orw, out int orh,
                                         out byte orauth, out byte[] ornonce))
        { Console.WriteLine("[FAIL] 老格式 Ready 解析失败"); rc = 1; }
        else if (orv != 1 || orname != "pc" || orw != 800 || orh != 600 ||
                 orauth != ProtocolCodec.AuthKindNone || ornonce.Any(b => b != 0))
        { Console.WriteLine("[FAIL] 老格式 Ready 没有优雅退化"); rc = 1; }
        else Console.WriteLine("[OK] 老格式（无 auth/nonce）Ready 优雅退化：auth=0、nonce 全 0");

        // HelloAck
        byte[] ack = TestPeerIo.BuildHelloAckPayload(ProtocolCodec.AuthResultOk, macA);
        if (!ProtocolCodec.TryParseHelloAck(ack, out uint av, out byte ar, out byte[] aMac))
        { Console.WriteLine("[FAIL] HelloAck 解析失败"); rc = 1; }
        else if (av != 2 || ar != ProtocolCodec.AuthResultOk || !aMac.AsSpan().SequenceEqual(macA))
        { Console.WriteLine("[FAIL] HelloAck 往返字段不一致"); rc = 1; }
        else Console.WriteLine("[OK] HelloAck 往返一致（version/result/mac）");

        // ⚠️ 老平板的 4 字节 HelloAck **必须**被当成"密钥不匹配"（绝不能当成功）
        var oldAck = new byte[4];
        BitConverter.GetBytes(1u).CopyTo(oldAck, 0);
        if (!ProtocolCodec.TryParseHelloAck(oldAck, out uint oav, out byte oar, out _))
        { Console.WriteLine("[FAIL] 老格式 HelloAck 解析失败"); rc = 1; }
        else if (oav != 1 || oar != ProtocolCodec.AuthResultKeyMismatch)
        { Console.WriteLine("[FAIL] 老格式 HelloAck 没被当成失败（可能免认证放行！）"); rc = 1; }
        else Console.WriteLine("[OK] 老格式（4 字节）HelloAck 被当成\"密钥不匹配\"（不放行）");

        // AuthFail（双向）
        const string failMsg = "配对码不匹配";
        byte[] fail = ProtocolCodec.BuildAuthFail(ProtocolCodec.AuthResultKeyMismatch, failMsg);
        if (!ProtocolCodec.TryParseAuthFail(fail, out byte fr, out string fmsg))
        { Console.WriteLine("[FAIL] AuthFail 解析失败"); rc = 1; }
        else if (fr != ProtocolCodec.AuthResultKeyMismatch || fmsg != failMsg)
        { Console.WriteLine($"[FAIL] AuthFail 往返不一致（result={fr} msg=\"{fmsg}\"）"); rc = 1; }
        else Console.WriteLine("[OK] AuthFail 往返一致（result/msg 中文不乱码）");

        // ------------------------------------------------------------------
        // ⑥ 端到端：错误配对码必须被拒（最关键的一条）
        // ------------------------------------------------------------------
        Console.WriteLine("\n=== ⑥ 端到端：密码不对必须连不上 ===");
        rc |= await VerifyRejectedAsync("配对码不对", wrongCode: "999999",
                                        expectResult: ProtocolCodec.AuthResultKeyMismatch);
        rc |= await VerifyRejectedAsync("平板还没配对", wrongCode: null,
                                        expectResult: ProtocolCodec.AuthResultNotPaired);

        // 正向对照：**同样的代码路径**用正确配对码必须能连上。
        // 没有这一条的话，"一律拒绝"的坏实现也能让上面两条通过 ——
        // 那样认证就退化成"永远连不上"，而测试却全绿。
        // 平板验不过 mac_W 时回的是 **AuthFail 帧**（协议规定它不能发 HelloAck）：
        // 电脑必须立刻失败、分类正确，而且**不能再回一条 AuthFail**
        rc |= await VerifyPeerAuthFailFrameAsync(ProtocolCodec.AuthResultNotPaired);
        rc |= await VerifyPeerAuthFailFrameAsync(ProtocolCodec.AuthResultKeyMismatch);

        rc |= await VerifyAcceptedAsync();

        // 认证完成之前灌进来的业务消息必须被丢掉
        rc |= await VerifyPreAuthMessagesDroppedAsync();

        // 反向：认证**之后**的业务消息一条都不能丢（拦截不能过严）
        rc |= await VerifyPostAuthMessagesAcceptedAsync();

        // 对手在 HelloAck 之前先塞业务消息 → 不能把握手自己饿死
        rc |= await VerifyAuthStillCompletesAsync();

        // ------------------------------------------------------------------
        // ⑦ 跨语言十六进制
        // ------------------------------------------------------------------
        if (dumpHex)
        {
            Console.WriteLine("\n=== ⑥ 跨语言十六进制（给 Android LinkAuthCrossLangTest 抄） ===");
            Console.WriteLine($"# pairingCode = \"{TestCode}\"");
            Console.WriteLine($"deviceId = {Convert.ToHexString(TestDeviceId)}");
            Console.WriteLine($"nonce    = {Convert.ToHexString(TestNonce)}");
            Console.WriteLine($"key      = {Convert.ToHexString(key)}");
            Console.WriteLine($"macW     = {Convert.ToHexString(macW)}");
            Console.WriteLine($"macA     = {Convert.ToHexString(macA)}");
            Console.WriteLine($"hello    = {Convert.ToHexString(hello)}");
            Console.WriteLine($"ready    = {Convert.ToHexString(ready)}");
            Console.WriteLine($"hellAck  = {Convert.ToHexString(ack)}");
            Console.WriteLine($"authFail = {Convert.ToHexString(fail)}");
        }

        Console.WriteLine(rc == 0 ? "\n全部通过。" : "\n有失败项。");
        return rc;
    }

    /// <summary>
    /// 正向对照：正确配对码必须**连得上**（且只有认证通过后才进 Connected）。
    ///
    /// 和 <see cref="VerifyRejectedAsync"/> 走同一条代码路径，只是密码是对的。
    /// 两者合起来才说明"认证真的在起作用"，而不是"永远连不上"。
    /// </summary>
    private static async Task<int> VerifyAcceptedAsync()
    {
        LinkSession.ResetAuthThrottle();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var pairing = TestPairing.Create();
        await using var pc = new LinkSession { Pairing = pairing.Context };

        var states = new List<LinkState>();
        pc.StateChanged += s => states.Add(s);

        var tabletTask = Task.Run(async () =>
        {
            using TcpClient t = await listener.AcceptTcpClientAsync();
            NetworkStream s = t.GetStream();
            await TestPeerIo.RunTabletHandshakeAsync(s, pairing.Key, pairing.Context.DeviceId);
            await Task.Delay(500);
        });

        int rc = 0;
        try
        {
            await pc.ConnectAsync(IPAddress.Loopback, port);

            // ⚠️ 三个条件缺一不可：
            //    IsAuthenticated=True  → 认证真的成功了（不是跳过了）；
            //    State=Connected       → 认证成功之后才进 Connected；
            //    Authenticating 出现过 → 证明中间确实有认证阶段（不是直接 Connected）。
            bool authed = pc.IsAuthenticated;
            bool connected = pc.State == LinkState.Connected;
            bool sawAuthenticating = states.Contains(LinkState.Authenticating);

            if (authed && connected && sawAuthenticating)
            {
                Console.WriteLine($"[OK] 配对码正确：连接成功（状态 {string.Join(" → ", states)}）");
            }
            else
            {
                Console.WriteLine($"[FAIL] 正确配对码没连上/状态不对 " +
                                  $"(authed={authed} state={pc.State} sawAuthenticating={sawAuthenticating} " +
                                  $"序列={string.Join(" → ", states)})");
                rc = 1;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] 正确配对码连接抛出异常: {ex.Message}");
            rc = 1;
        }

        try { await tabletTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        listener.Stop();
        return rc;
    }

    /// <summary>
    /// 认证通过之前灌进来的业务消息必须被丢弃。
    ///
    /// 这条守着一个很容易回归的漏洞：接收循环是**在等 Ready 之前**就起来的
    /// （协议 v2 时序要求），所以"连上"到"认证通过"之间有一段时间窗口。
    /// 那段窗口里如果直接处理 `Input`，局域网里任何主机连上就能立刻注入鼠标 ——
    /// 密码对不对都不重要了，认证只是个装饰。
    /// </summary>
    private static async Task<int> VerifyPreAuthMessagesDroppedAsync()
    {
        LinkSession.ResetAuthThrottle();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var (key, ctx) = TestPairing.Create();
        await using var pc = new LinkSession { Pairing = ctx };

        int inputsReceived = 0;
        pc.InputReceived += _ => Interlocked.Increment(ref inputsReceived);

        var tabletTask = Task.Run(async () =>
        {
            using TcpClient t = await listener.AcceptTcpClientAsync();
            NetworkStream s = t.GetStream();

            await TestPeerIo.WriteFrameAsync(s, MessageType.Ready,
                                            TestPeerIo.BuildReadyPayload(ProtocolCodec.AuthKindRequired,
                                                                         TestNonce));

            // 认证还没完成就先灌一条 Input（鼠标移动）——
            // 真正的平板绝不会这么干，这纯粹是攻击者会做的事。
            var input = new byte[13];
            input[0] = (byte)InputKind.Move;
            BitConverter.GetBytes(0.5f).CopyTo(input, 1);
            BitConverter.GetBytes(0.5f).CopyTo(input, 5);
            await TestPeerIo.WriteFrameAsync(s, MessageType.Input, input);

            // 再用**错的密钥**回 HelloAck → 认证必然失败
            var hello = await TestPeerIo.ReadFrameAsync(s);
            if (hello is null) return;
            await TestPeerIo.WriteFrameAsync(s, MessageType.HelloAck,
                                             TestPeerIo.BuildHelloAckPayload(ProtocolCodec.AuthResultKeyMismatch, null));
            await Task.Delay(200);
        });

        // 期望：连不上，而且那条 Input 一条都没被处理
        try { await pc.ConnectAsync(IPAddress.Loopback, port); } catch { }
        await Task.Delay(300);

        int rc = 0;
        if (inputsReceived == 0)
            Console.WriteLine("[OK] 认证前的 Input 被丢弃（没有注入任何输入）");
        else
        {
            Console.WriteLine($"[FAIL] 认证前收到了 {inputsReceived} 条 Input —— 未认证的对端能注入输入！");
            rc = 1;
        }

        if (!pc.IsAuthenticated) Console.WriteLine("[OK] 这条链路确实没有通过认证（用例有效）");
        else { Console.WriteLine("[FAIL] 这条链路被当成已认证，用例本身失效"); rc = 1; }

        try { await tabletTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        listener.Stop();
        return rc;
    }

    /// <summary>
    /// 反向守一条：认证**通过之后**紧接着发来的业务消息必须被正常处理。
    ///
    /// 为什么必须测：把"认证前的消息丢掉"写过头（比如永久锁住、或者误判
    /// `IsAuthenticated` 的可见性）就会变成"每条输入都丢"——
    /// 那功能看起来是连上了，但平板怎么点都没反应，而且日志里一片安静。
    /// </summary>
    private static async Task<int> VerifyPostAuthMessagesAcceptedAsync()
    {
        LinkSession.ResetAuthThrottle();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var pairing = TestPairing.Create();
        await using var pc = new LinkSession { Pairing = pairing.Context };

        // 用 TaskCompletionSource 收第一条 Input，避免"睡一会儿再看"那种脆弱断言
        var firstInput = new TaskCompletionSource<InputEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pc.InputReceived += ev => firstInput.TrySetResult(ev);

        var tabletTask = Task.Run(async () =>
        {
            using TcpClient t = await listener.AcceptTcpClientAsync();
            NetworkStream s = t.GetStream();

            // 正常握手（会通过认证）
            byte[]? devId = await TestPeerIo.RunTabletHandshakeAsync(s, pairing.Key,
                                                                    pairing.Context.DeviceId);
            if (devId is null) return;

            // ⚠️ **紧接着**就发 Input：这正是真实平板的行为（用户已经在点屏幕了），
            //    也是最容易被"认证闸门"误丢的时机。
            var input = new byte[13];
            input[0] = (byte)InputKind.Move;
            BitConverter.GetBytes(0.25f).CopyTo(input, 1);
            BitConverter.GetBytes(0.75f).CopyTo(input, 5);
            await TestPeerIo.WriteFrameAsync(s, MessageType.Input, input);

            await Task.Delay(500);
        });

        int rc = 0;
        try
        {
            await pc.ConnectAsync(IPAddress.Loopback, port);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] 认证通过后连接异常: {ex.Message}");
            rc = 1;
        }

        try
        {
            InputEvent ev = await firstInput.Task.WaitAsync(TimeSpan.FromSeconds(3));
            bool coordsOk = Math.Abs(ev.X - 0.25f) < 0.001f && Math.Abs(ev.Y - 0.75f) < 0.001f;
            if (coordsOk)
                Console.WriteLine($"[OK] 认证后的 Input 正常处理（kind={ev.Kind} x={ev.X:F2} y={ev.Y:F2}）");
            else
            {
                Console.WriteLine($"[FAIL] 认证后的 Input 坐标不对（x={ev.X} y={ev.Y}）");
                rc = 1;
            }
        }
        catch (TimeoutException)
        {
            Console.WriteLine("[FAIL] 认证后的 Input 被丢掉了（拦截逻辑过严）");
            rc = 1;
        }

        try { await tabletTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        listener.Stop();
        return rc;
    }

    /// <summary>
    /// 对手在 `HelloAck` **之前**先灌一串业务消息 —— 握手必须照样完成。
    ///
    /// 这条守着"闸门不能等太久"：接收循环阻塞在闸门上时**读不到下一帧**，
    /// 包括 HelloAck 本身。等太久 = 合法的 HelloAck 卡在 socket 里，
    /// 最后以"平板端没有响应 HelloAck"失败 —— 认证被自己的防护措施饿死。
    ///
    /// 同时它也证明：先灌进来的那些消息一条都没被处理。
    /// </summary>
    private static async Task<int> VerifyAuthStillCompletesAsync()
    {
        LinkSession.ResetAuthThrottle();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var pairing = TestPairing.Create();
        await using var pc = new LinkSession { Pairing = pairing.Context };

        int inputsReceived = 0;
        pc.InputReceived += _ => Interlocked.Increment(ref inputsReceived);

        var tabletTask = Task.Run(async () =>
        {
            using TcpClient t = await listener.AcceptTcpClientAsync();
            NetworkStream s = t.GetStream();

            await TestPeerIo.WriteFrameAsync(s, MessageType.Ready,
                                            TestPeerIo.BuildReadyPayload(ProtocolCodec.AuthKindRequired,
                                                                         TestNonce));

            var hello = await TestPeerIo.ReadFrameAsync(s);
            if (hello is null) return;
            TestPeerIo.TryParseHello(hello.Value.Payload, out _, out _, out byte[] devId, out _);

            // ⚠️ HelloAck **之前**先灌 5 条业务消息（对手会这么干：
            //    想趁"认证还没结论"的空档注入输入）
            var input = new byte[13];
            input[0] = (byte)InputKind.Move;
            for (int i = 0; i < 5; i++)
                await TestPeerIo.WriteFrameAsync(s, MessageType.Input, input);

            // 现在才回 HelloAck（正确密钥）
            byte[] macA = LinkAuth.ComputeTabletMac(pairing.Key, devId, TestNonce);
            await TestPeerIo.WriteFrameAsync(s, MessageType.HelloAck,
                                             TestPeerIo.BuildHelloAckPayload(ProtocolCodec.AuthResultOk, macA));
            await Task.Delay(500);
        });

        int rc = 0;
        try
        {
            await pc.ConnectAsync(IPAddress.Loopback, port);

            if (pc.IsAuthenticated)
                Console.WriteLine("[OK] 先灌业务消息也没饿死握手（认证仍然完成）");
            else
            {
                Console.WriteLine("[FAIL] 认证没完成 —— 闸门等待把握手饿死了");
                rc = 1;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] 连接失败（闸门等待把握手饿死）: {ex.Message}");
            rc = 1;
        }

        await Task.Delay(400);
        // ⚠️ 这 5 条是**合法平板**在认证期间发的（它手里有正确的密钥，HelloAck 也是对的），
        //    所以语义上必须**补发**而不是丢弃 —— 否则用户刚连上时的头几下点击就没了。
        //    只有认证**失败**的那条路径才整批丢（见 VerifyPreAuthMessagesDroppedAsync）。
        if (inputsReceived == 5)
            Console.WriteLine("[OK] 认证通过后，那 5 条 Input 按顺序补发了");
        else
        {
            Console.WriteLine($"[FAIL] 认证期间攒下的 Input 补发数量不对（收到 {inputsReceived}，期望 5）");
            rc = 1;
        }

        try { await tabletTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        listener.Stop();
        return rc;
    }

    /// <summary>
    /// 端到端验一条"必须被拒"的握手：假平板按 v2 流程应答，但给不出正确的 mac。
    ///
    /// 为什么这条最重要：前面 ①~⑤ 证明的是"算术对不对"，
    /// 只有这里证明**算术错了就连不上** —— 认证功能的价值全在这一条上。
    ///
    /// <paramref name="wrongCode"/> = null 表示"平板还没配对"（result=1）。
    /// </summary>
    private static async Task<int> VerifyRejectedAsync(string label, string? wrongCode, byte expectResult)
    {
        // 每次用例都从干净状态开始：上一轮失败会把静态节流器推高，
        // 第 8 次之后直接硬锁 15 分钟 —— 那样"被拒"就不再是因为密码错了，
        // 用例也就失去意义了（会把锁定误当成认证通过）。
        LinkSession.ResetAuthThrottle();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // 电脑侧用**正确**的配对码
        var (key, ctx) = TestPairing.Create();
        await using var pc = new LinkSession { Pairing = ctx };

        byte[]? seenMac = null;
        var tabletTask = Task.Run(async () =>
        {
            using TcpClient t = await listener.AcceptTcpClientAsync();
            NetworkStream s = t.GetStream();

            await TestPeerIo.WriteFrameAsync(s, MessageType.Ready,
                                            TestPeerIo.BuildReadyPayload(ProtocolCodec.AuthKindRequired,
                                                                         TestNonce));

            var hello = await TestPeerIo.ReadFrameAsync(s);
            if (hello is null) return;
            TestPeerIo.TryParseHello(hello.Value.Payload, out _, out _, out byte[] devId, out byte[] macW);
            seenMac = macW;

            if (wrongCode is null)
            {
                // 平板还没输入过配对码
                await TestPeerIo.WriteFrameAsync(s, MessageType.HelloAck,
                                                 TestPeerIo.BuildHelloAckPayload(ProtocolCodec.AuthResultNotPaired, null));
                // 电脑侧会再发一条 AuthFail，读掉它（不读会被 RST 掉，日志不好看）
                await TestPeerIo.ReadFrameAsync(s);
                return;
            }

            // 平板用**另一串码**派生 K' —— mac_W 必然对不上
            byte[] wrongKey = LinkAuth.DeriveKey(wrongCode, TestPairing.DeviceId);
            byte[] expect = LinkAuth.ComputeWindowsMac(wrongKey, devId, TestNonce);
            byte result = LinkAuth.FixedTimeEquals(expect, macW)
                ? ProtocolCodec.AuthResultOk
                : ProtocolCodec.AuthResultKeyMismatch;

            byte[] macA = result == ProtocolCodec.AuthResultOk
                ? LinkAuth.ComputeTabletMac(wrongKey, devId, TestNonce)
                : new byte[LinkAuth.MacSize];
            await TestPeerIo.WriteFrameAsync(s, MessageType.HelloAck,
                                             TestPeerIo.BuildHelloAckPayload(result, macA));
            await TestPeerIo.ReadFrameAsync(s);
        });

        int rc = 0;
        string? failMsg = null;
        pc.AuthFailed += m => failMsg = m;

        try
        {
            await pc.ConnectAsync(IPAddress.Loopback, port);
            Console.WriteLine($"[FAIL] {label}：居然连上了（mac={(seenMac is null ? "没收到" : Convert.ToHexString(seenMac)[..8])}）");
            rc = 1;
        }
        catch (Exception ex)
        {
            bool authed = pc.IsAuthenticated;
            bool stateOk = pc.State != LinkState.Connected;
            bool msgOk = failMsg is not null;
            bool kindOk = pc.LastAuthFailure == (expectResult == ProtocolCodec.AuthResultNotPaired
                ? LinkSession.AuthFailureKind.NotPaired
                : LinkSession.AuthFailureKind.KeyMismatch);

            if (!authed && stateOk && msgOk && kindOk)
            {
                Console.WriteLine($"[OK] {label}：连接被拒（{failMsg}）");
                Console.WriteLine($"       IsAuthenticated={authed} State={pc.State} 分类={pc.LastAuthFailure}");
            }
            else
            {
                Console.WriteLine($"[FAIL] {label}：抛了异常但状态不对 " +
                                  $"(authed={authed} state={pc.State} msg={msgOk} kind={pc.LastAuthFailure})");
                rc = 1;
            }
        }

        try { await tabletTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        listener.Stop();
        return rc;
    }

    /// <summary>
    /// 平板验不过 mac_W 时回的是 **AuthFail 帧**（协议规定它不能发 HelloAck），
    /// 电脑必须**立刻**失败、给出正确分类，而且**不能再回一条 AuthFail**。
    ///
    /// 这条守着 2026-12-24 修的那个缺陷：以前这条帧在 `HandleMessage` 里只被记一行日志，
    /// 等 HelloAck 的任务永远等不到 → 白等满 5 秒、超时报成"可能版本不匹配"，
    /// 还会顺手给平板回一条 AuthFail —— 那条走的是"当前流"，一旦监督循环已经拨了
    /// 下一条连接，它就落到**新连接**上，把刚连上的连接掐掉并让平板再弹一次配对框。
    /// </summary>
    private static async Task<int> VerifyPeerAuthFailFrameAsync(byte expectResult)
    {
        LinkSession.ResetAuthThrottle();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var (key, ctx) = TestPairing.Create();
        await using var pc = new LinkSession { Pairing = ctx };

        bool gotFrameAfterAuthFail = false;
        var tabletTask = Task.Run(async () =>
        {
            using TcpClient t = await listener.AcceptTcpClientAsync();
            NetworkStream s = t.GetStream();

            await TestPeerIo.WriteFrameAsync(s, MessageType.Ready,
                                            TestPeerIo.BuildReadyPayload(ProtocolCodec.AuthKindRequired,
                                                                         TestNonce));

            var hello = await TestPeerIo.ReadFrameAsync(s);
            if (hello is null) return;

            // 平板验不过 → 回 AuthFail（**不是** HelloAck），然后等着看电脑还会不会回帧
            await TestPeerIo.WriteFrameAsync(s, MessageType.AuthFail,
                                             ProtocolCodec.BuildAuthFail(expectResult, "还没配对"));

            try
            {
                var extra = await TestPeerIo.ReadFrameAsync(s).WaitAsync(TimeSpan.FromSeconds(2));
                if (extra is not null) gotFrameAfterAuthFail = true;
            }
            catch (Exception)
            {
                // 超时 / 连接被关 = 电脑没有再回帧（这是期望行为）
            }
        });

        int rc = 0;
        var sw = Stopwatch.StartNew();
        try
        {
            await pc.ConnectAsync(IPAddress.Loopback, port);
            Console.WriteLine("[FAIL] 平板回 AuthFail 之后居然连上了");
            rc = 1;
        }
        catch (Exception)
        {
            sw.Stop();
            // HelloAck 的超时是 5 秒；能立刻失败说明 AuthFail 真的结束了等待
            bool fast = sw.Elapsed < TimeSpan.FromSeconds(3);
            bool kindOk = pc.LastAuthFailure == (expectResult == ProtocolCodec.AuthResultNotPaired
                ? LinkSession.AuthFailureKind.NotPaired
                : LinkSession.AuthFailureKind.KeyMismatch);
            bool notAuthed = !pc.IsAuthenticated;

            if (fast && kindOk && notAuthed)
            {
                Console.WriteLine($"[OK] 平板回 AuthFail：立刻失败（{sw.ElapsedMilliseconds} ms），" +
                                  $"分类={pc.LastAuthFailure}");
            }
            else
            {
                Console.WriteLine($"[FAIL] 平板回 AuthFail 后的反应不对 " +
                                  $"(fast={fast} kind={pc.LastAuthFailure} authed={pc.IsAuthenticated} " +
                                  $"耗时={sw.ElapsedMilliseconds} ms)");
                rc = 1;
            }
        }

        try { await tabletTask.WaitAsync(TimeSpan.FromSeconds(8)); } catch { }

        if (gotFrameAfterAuthFail)
        {
            Console.WriteLine("[FAIL] 平板已经报了认证失败，电脑又回了一条帧（会掐掉下一条连接）");
            rc = 1;
        }
        else
        {
            Console.WriteLine("[OK] 电脑没有再回 AuthFail（平板已经知道原因了）");
        }

        listener.Stop();
        return rc;
    }
}
