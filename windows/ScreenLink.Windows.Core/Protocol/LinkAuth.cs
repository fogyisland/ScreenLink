using System.Security.Cryptography;
using System.Text;

namespace ScreenLink.Windows.Core.Protocol;

/// <summary>
/// 网络链路配对的密码学原语（Windows 侧）。
///
/// 设计见 `docs/PAIRING-PLAN.md`。要点：
///
/// * **配对码只有 6 位数字（约 20 bit）** —— 靠 <see cref="Pbkdf2Iterations"/> 的慢派生
///   抬高离线穷举成本，靠 <see cref="LinkAuthThrottle"/> 限制在线尝试次数。
/// * **配对码只在首次配对时跑一次 KDF**；配对成功后两端各自持久化派生出来的
///   <see cref="KeySize"/> 字节密钥，之后每次连接只做 HMAC（微秒级）。
/// * **每次连接都不一样**：平板在 `Ready` 里给一个 <see cref="NonceSize"/> 字节的随机数，
///   两端用它算 MAC → 抓到的握手包重放没用。
///
/// ⚠️ 这份实现必须与 Android 侧 `android/.../net/LinkAuth.kt` **逐字节一致**
///    （salt 常量、MAC 前缀、拼接顺序）。改任何一处都要两端同时改，
///    并用 `MfTest.exe auth` 导出的十六进制做交叉验证。
/// </summary>
public static class LinkAuth
{
    /// <summary>随机数（nonce）长度。16 字节 = 128 bit，足够防重放。</summary>
    public const int NonceSize = 16;

    /// <summary>MAC 长度（HMAC-SHA256 的输出）。</summary>
    public const int MacSize = 32;

    /// <summary>电脑标识长度。16 字节的随机数（不是 GUID，不需要可读性）。</summary>
    public const int DeviceIdSize = 16;

    /// <summary>派生密钥长度。</summary>
    public const int KeySize = 32;

    /// <summary>
    /// PBKDF2 迭代次数。
    ///
    /// 实测约 200~400 ms。只在首次配对时跑（Windows 生成配对码时 / 平板输码时），
    /// 之后两端都用持久化的 K。用户输完码等这半秒可以接受，而攻击者每猜一次
    /// 要付同样的代价 —— 配合在线退避后单个 IP 每秒试不到 2 次。
    /// </summary>
    public const int Pbkdf2Iterations = 600_000;

    /// <summary>派生用的 salt 后缀。换版本时改这里 = 让所有旧密钥失效。</summary>
    private const string SaltSuffix = "ScreenLink-Pair-v1";

    /// <summary>
    /// MAC 的域分隔前缀。两个方向用**不同**前缀 —— 否则对端把收到的 MAC
    /// 原样发回来就能骗过验证（反射攻击）。
    /// </summary>
    private const string MacPrefixWindows = "SCREENLINK-AUTH/W";
    private const string MacPrefixTablet = "SCREENLINK-AUTH/A";

    /// <summary>
    /// 由配对码 + 电脑标识派生密钥。
    ///
    /// `deviceId` 进 salt 的作用：同一串配对码在**不同电脑**上派生出不同密钥
    /// —— 一台电脑的配对码泄露不连累其它电脑。
    ///
    /// <paramref name="pairingCode"/> 允许带空格 / 连字符（界面上显示成 `123 456`），
    /// 内部会先剥掉。返回 32 字节。
    /// </summary>
    public static byte[] DeriveKey(string pairingCode, byte[] deviceId)
    {
        string code = NormalizeCode(pairingCode);

        byte[] saltSuffix = Encoding.ASCII.GetBytes(SaltSuffix);
        byte[] id = new byte[DeviceIdSize];
        if (deviceId is not null)
            Array.Copy(deviceId, id, Math.Min(deviceId.Length, DeviceIdSize));

        var salt = new byte[id.Length + saltSuffix.Length];
        id.CopyTo(salt, 0);
        saltSuffix.CopyTo(salt, id.Length);

        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.ASCII.GetBytes(code),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            KeySize);
    }

    /// <summary>
    /// Windows 发给平板的 MAC：HMAC-SHA256(K, "SCREENLINK-AUTH/W" ‖ deviceId ‖ nonce)。
    ///
    /// 三段都必须包含：
    /// * `deviceId` —— 把 MAC 绑死在这台电脑上；
    /// * `nonce`    —— 一次一密（防重放）；
    /// * 方向前缀    —— 两个方向的 MAC 不能互换。
    /// </summary>
    public static byte[] ComputeWindowsMac(byte[] key, byte[] deviceId, byte[] nonce)
        => ComputeMac(key, MacPrefixWindows, deviceId, nonce);

    /// <summary>平板发给 Windows 的 MAC（前缀不同，见 <see cref="ComputeWindowsMac"/>）。</summary>
    public static byte[] ComputeTabletMac(byte[] key, byte[] deviceId, byte[] nonce)
        => ComputeMac(key, MacPrefixTablet, deviceId, nonce);

    private static byte[] ComputeMac(byte[] key, string prefix, byte[] deviceId, byte[] nonce)
    {
        byte[] p = Encoding.ASCII.GetBytes(prefix);
        byte[] id = deviceId ?? Array.Empty<byte>();
        byte[] n = nonce ?? Array.Empty<byte>();

        var message = new byte[p.Length + id.Length + n.Length];
        p.CopyTo(message, 0);
        id.CopyTo(message, p.Length);
        n.CopyTo(message, p.Length + id.Length);

        // 静态 HashData 不需要 using/Dispose，也不会漏一个 HMAC 实例
        return HMACSHA256.HashData(key ?? Array.Empty<byte>(), message);
    }

    /// <summary>
    /// 定长时间比较。
    ///
    /// 不用 `SequenceEqual`：它会按字节提前返回，时间差会泄露"前几位猜对了"。
    /// 长度不同直接返回 false —— 长度不是秘密。
    /// </summary>
    public static bool FixedTimeEquals(byte[]? a, byte[]? b)
    {
        if (a is null || b is null) return false;
        if (a.Length != b.Length) return false;
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>
    /// 生成一个 6 位数字配对码（`"000000"`~`"999999"`）。
    ///
    /// ⚠️ **不能用 `random % 1_000_000`**：`RandomNumberGenerator.GetInt32` 内部做了
    ///    拒绝采样，是均匀的；自己取模会把 2^32 不能整除 10^6 的那点偏差
    ///    留在低位数字上（虽然影响很小，但没有理由不用正确做法）。
    /// </summary>
    public static string NewPairingCode()
    {
        int value = RandomNumberGenerator.GetInt32(1_000_000);
        return value.ToString("D6");
    }

    /// <summary>生成一个新的 nonce（每次连接一把）。</summary>
    public static byte[] NewNonce() => RandomNumberGenerator.GetBytes(NonceSize);

    /// <summary>生成一个新的电脑标识（首次运行时生成，写进 screenlink.json）。</summary>
    public static byte[] NewDeviceId() => RandomNumberGenerator.GetBytes(DeviceIdSize);

    /// <summary>剥掉空格 / 连字符 / 制表符，只留原样字符（不做其它改写）。</summary>
    ///
    /// 为什么不"顺手只留数字"：用户输错了（比如把 O 当成 0）时，
    /// 静默改写成"看起来对"的码只会让人更困惑 —— 保持原样，认证自然失败。
    public static string NormalizeCode(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c is ' ' or '-' or '\t' or '\u00A0') continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>是不是合法的 6 位纯数字配对码。</summary>
    public static bool IsValidCode(string? raw)
    {
        string c = NormalizeCode(raw);
        if (c.Length != 6) return false;
        foreach (char ch in c)
            if (ch < '0' || ch > '9') return false;
        return true;
    }

    /// <summary>按 `123 456` 的分组显示（便于用户抄写 / 核对）。</summary>
    public static string FormatCode(string? raw)
    {
        string c = NormalizeCode(raw);
        return c.Length == 6 ? c[..3] + " " + c[3..] : c;
    }

    /// <summary>十六进制（大写，写配置 / 日志用）。</summary>
    public static string ToHex(byte[] bytes) => Convert.ToHexString(bytes);

    /// <summary>
    /// 解析十六进制；长度不对返回 null（**不抛异常** —— 坏配置当"没有"处理）。
    /// </summary>
    public static byte[]? FromHex(string? hex, int expectedSize)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        try
        {
            byte[] bytes = Convert.FromHexString(hex.Trim());
            return bytes.Length == expectedSize ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
