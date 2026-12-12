using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 回环自测里"两端共用同一串配对码"的最小装配。
///
/// 配对码固定成 <see cref="Code"/>（不用随机值），这样失败时能一眼看出
/// "是不是两端算出来的 key 不一样"，而不是怀疑随机数。
///
/// ⚠️ 不要拿它来测**配对码错误**的场景 —— 那种用例要显式传另一串码
///    （见 `MfTest.exe auth`）。
/// </summary>
internal static class TestPairing
{
    /// <summary>固定的测试配对码。</summary>
    public const string Code = "123456";

    /// <summary>固定的测试电脑标识（16 字节，可读的递增序列）。</summary>
    public static byte[] DeviceId => Enumerable.Range(0x10, LinkAuth.DeviceIdSize)
                                               .Select(i => (byte)i).ToArray();

    /// <summary>派生一次（PBKDF2 600k 轮，约 200~400ms），然后**缓存**。</summary>
    public static (byte[] Key, PairingContext Context) Create()
    {
        if (_cached is not null) return _cached.Value;

        byte[] id = DeviceId;
        byte[] key = LinkAuth.DeriveKey(Code, id);
        var value = (key, new PairingContext(id, key));
        _cached = value;
        return value;
    }

    // ⚠️ PBKDF2 600k 轮要几百毫秒。每个测试都重算一次会让整批回环测试慢好几秒，
    //    而且算出来的值完全一样 —— 缓存起来。
    private static (byte[] Key, PairingContext Context)? _cached;

    /// <summary>
    /// 造一个 LinkSession 并配好配对参数（**网络链路**语义，即需要认证）。
    ///
    /// <paramref name="usb"/> = true 时模拟 adb 隧道（免认证），
    /// 这时 Key/deviceId 仍然要给 —— USB 也要发 Hello 里的 deviceId。
    /// </summary>
    public static LinkSession NewLink(bool usb = false)
    {
        var (_, ctx) = Create();
        return new LinkSession
        {
            IsUsbTransport = usb,
            Pairing = ctx,
        };
    }

    /// <summary>
    /// 按**本机真实配置**（`%ProgramData%\ScreenLink\screenlink.json`）派生配对密钥。
    ///
    /// 用途：`MfTest.exe faketablet` 要扮演一台"真平板"去接 Windows 主动发起的
    /// 广播连接 —— 而 Windows 用的是真实配置里的配对码，所以假平板必须也从
    /// 同一份配置里读，否则握手必然失败（而且失败信息只会说"密钥不匹配"，
    /// 完全看不出是"测试没配好"）。
    /// </summary>
    public static (byte[] Key, PairingContext Context)? TryFromOptions()
    {
        try
        {
            var o = ScreenLink.Windows.Core.Configuration.OptionsStore.Load();
            byte[]? id = LinkAuth.FromHex(o.DeviceId, LinkAuth.DeviceIdSize);
            if (id is null || !LinkAuth.IsValidCode(o.PairingCode)) return null;

            // ⚠️ 只派生一次：PBKDF2 600k 轮要几百毫秒，
            //    写两遍就是两倍等待（而且第二遍完全没必要）。
            byte[] key = LinkAuth.DeriveKey(o.PairingCode, id);
            return (key, new PairingContext(id, key));
        }
        catch
        {
            return null;
        }
    }
}
