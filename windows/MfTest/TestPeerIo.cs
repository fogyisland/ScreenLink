using System.Net.Sockets;
using System.Text;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 各个回环自测里"假平板"用到的最小协议工具。
///
/// ⚠️ 这里**故意手写字节布局**（不调 <see cref="ProtocolCodec"/> 的编码函数）：
///    两端如果都用同一份编码代码，写错了也会"自己对自己通过"，测不出问题。
///    只有**独立写一遍**再和被测实现对着跑，才能真正验证线上的字节。
///    （密码学原语除外 —— PBKDF2 / HMAC 用 <see cref="LinkAuth"/>，
///      它的正确性由 `MfTest.exe auth` 导出的十六进制和 Android 侧交叉断言守着。）
/// </summary>
internal static class TestPeerIo
{
    /// <summary>写一个协议帧：type:u8 + len:u32(LE) + payload。</summary>
    public static async Task WriteFrameAsync(NetworkStream s, MessageType type, byte[] payload)
    {
        var header = new byte[5];
        header[0] = (byte)type;
        BitConverter.GetBytes((uint)payload.Length).CopyTo(header, 1);
        await s.WriteAsync(header);
        if (payload.Length > 0) await s.WriteAsync(payload);
        await s.FlushAsync();
    }

    /// <summary>读一个协议帧；对端断开返回 null。</summary>
    public static async Task<(MessageType Type, byte[] Payload)?> ReadFrameAsync(NetworkStream s)
    {
        var header = new byte[5];
        if (!await ReadExactlyAsync(s, header)) return null;
        var type = (MessageType)header[0];
        int len = (int)BitConverter.ToUInt32(header, 1);
        if (len < 0 || len > 64 * 1024 * 1024) return null;
        var payload = len > 0 ? new byte[len] : Array.Empty<byte>();
        if (len > 0 && !await ReadExactlyAsync(s, payload)) return null;
        return (type, payload);
    }

    public static async Task<bool> ReadExactlyAsync(NetworkStream s, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await s.ReadAsync(buffer.AsMemory(offset));
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }

    /// <summary>
    /// 手写 Ready 的 payload（docs/PAIRING-PLAN.md §3.2）：
    ///     version:u32, nameLen:u16 + name, screenW:u32, screenH:u32, auth:u8, nonce:16
    /// </summary>
    public static byte[] BuildReadyPayload(byte authKind, byte[] nonce,
                                          string name = "假平板", int width = 1920, int height = 1080)
    {
        byte[] n = Encoding.UTF8.GetBytes(name);
        byte[] nc = nonce.Length == LinkAuth.NonceSize ? nonce : new byte[LinkAuth.NonceSize];

        var payload = new byte[4 + 2 + n.Length + 4 + 4 + 1 + LinkAuth.NonceSize];
        int p = 0;
        BitConverter.GetBytes(2u).CopyTo(payload, p); p += 4;
        BitConverter.GetBytes((ushort)n.Length).CopyTo(payload, p); p += 2;
        n.CopyTo(payload, p); p += n.Length;
        BitConverter.GetBytes((uint)width).CopyTo(payload, p); p += 4;
        BitConverter.GetBytes((uint)height).CopyTo(payload, p); p += 4;
        payload[p] = authKind; p += 1;
        nc.CopyTo(payload, p);
        return payload;
    }

    /// <summary>手解 Hello（version:u32, flags:u32, deviceId:16, mac:32）。</summary>
    public static bool TryParseHello(byte[] payload, out uint version, out uint flags,
                                     out byte[] deviceId, out byte[] mac)
    {
        version = 0; flags = 0;
        deviceId = new byte[LinkAuth.DeviceIdSize];
        mac = new byte[LinkAuth.MacSize];

        if (payload.Length < 8) return false;
        version = BitConverter.ToUInt32(payload, 0);
        flags = BitConverter.ToUInt32(payload, 4);
        if (payload.Length >= 8 + LinkAuth.DeviceIdSize)
            Array.Copy(payload, 8, deviceId, 0, LinkAuth.DeviceIdSize);
        if (payload.Length >= 8 + LinkAuth.DeviceIdSize + LinkAuth.MacSize)
            Array.Copy(payload, 8 + LinkAuth.DeviceIdSize, mac, 0, LinkAuth.MacSize);
        return true;
    }

    /// <summary>手写 HelloAck（version:u32, result:u8, mac:32）。</summary>
    public static byte[] BuildHelloAckPayload(byte result, byte[]? mac)
    {
        var payload = new byte[4 + 1 + LinkAuth.MacSize];
        BitConverter.GetBytes(2u).CopyTo(payload, 0);
        payload[4] = result;
        byte[] m = mac ?? new byte[LinkAuth.MacSize];
        Array.Copy(m, 0, payload, 5, Math.Min(m.Length, LinkAuth.MacSize));
        return payload;
    }

    /// <summary>
    /// 模拟平板走一遍**完整的协议 v2 握手**：
    ///   1. 发 Ready（带 nonce，声明这条链路要不要认证）；
    ///   2. 收 Hello，<paramref name="verifyWindowsMac"/> 时校验 mac_W；
    ///   3. 回 HelloAck(0, mac_A)。
    ///
    /// <paramref name="key"/> 为 null 时表示"不验也不回 mac"（纯免认证链路），
    /// 这时 HelloAck 的 result=0、mac 全 0 —— 网络链路千万别这么用，
    /// 这里只给"只关心后续业务消息"的测试用。
    ///
    /// 返回 Windows 侧的 deviceId（测试要按它断言时有用）。
    /// </summary>
    public static async Task<byte[]?> RunTabletHandshakeAsync(
        NetworkStream s, byte[]? key, byte[]? expectedDeviceId,
        byte authKind = ProtocolCodec.AuthKindRequired,
        byte[]? nonce = null,
        bool verifyWindowsMac = true)
    {
        byte[] nc = nonce ?? LinkAuth.NewNonce();

        await WriteFrameAsync(s, MessageType.Ready, BuildReadyPayload(authKind, nc));

        var frame = await ReadFrameAsync(s);
        if (frame is null) return null;
        if (frame.Value.Type != MessageType.Hello)
        {
            Console.WriteLine($"[tablet] 期望 Hello，实际收到 {frame.Value.Type}");
            return null;
        }

        if (!TryParseHello(frame.Value.Payload, out uint ver, out uint flags,
                           out byte[] deviceId, out byte[] macW))
        {
            Console.WriteLine("[tablet] Hello 解析失败");
            return null;
        }

        Console.WriteLine($"[tablet] 收到 Hello: version={ver} flags=0x{flags:X} " +
                          $"deviceId={Convert.ToHexString(deviceId)[..8]}… mac={(macW.All(b => b == 0) ? "全0" : "有")}");

        if (expectedDeviceId is not null && !deviceId.AsSpan().SequenceEqual(expectedDeviceId))
            Console.WriteLine("[tablet] ⚠️ deviceId 和预期不一致");

        if (verifyWindowsMac && key is not null)
        {
            byte[] expect = LinkAuth.ComputeWindowsMac(key, deviceId, nc);
            if (!LinkAuth.FixedTimeEquals(expect, macW))
            {
                Console.WriteLine("[tablet] 校验 mac_W 失败（密钥不一致）");
                await WriteFrameAsync(s, MessageType.HelloAck,
                                      BuildHelloAckPayload(ProtocolCodec.AuthResultKeyMismatch, null));
                return null;
            }
        }

        byte[] macA = key is null
            ? new byte[LinkAuth.MacSize]
            : LinkAuth.ComputeTabletMac(key, deviceId, nc);

        await WriteFrameAsync(s, MessageType.HelloAck, BuildHelloAckPayload(ProtocolCodec.AuthResultOk, macA));
        Console.WriteLine("[tablet] 已回 HelloAck（result=0）");
        return deviceId;
    }
}
