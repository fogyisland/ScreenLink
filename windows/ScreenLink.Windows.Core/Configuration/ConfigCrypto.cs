using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ScreenLink.Windows.Core.Configuration
{
    /// <summary>
    /// 配置文件的**静态加密**（AES-256-GCM）。
    ///
    /// <para><b>文件格式</b>（全部是二进制，前面固定魔数）：</para>
    /// <code>
    /// "SCFG1\0"      8 字节魔数（认这个就知道是加密文件）
    /// salt       16 字节
    /// nonce      12 字节
    /// tag        16 字节（GCM 认证标签）
    /// ciphertext 其余（AES-GCM 密文）
    /// </code>
    ///
    /// <para><b>为什么用 GCM</b>：带认证标签 —— 文件被改过（篡改配对码、改共享目录）会直接
    /// 解密失败，而不是悄悄读出被改过的内容。</para>
    ///
    /// <para><b>密钥从哪来</b>：界面的用户密码经 PBKDF2 派生（见 <see cref="UiLock"/>）；
    /// 服务/代理拿到的是**同一把密钥的机器包装**（DPAPI LocalMachine + SYSTEM 专属 ACL）。</para>
    /// </summary>
    public static class ConfigCrypto
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("SCFG1\0");
        private const int SaltBytes = 16;
        private const int NonceBytes = 12;
        private const int TagBytes = 16;

        /// <summary>是不是加密文件（看魔数）。</summary>
        public static bool IsEncryptedFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                using var fs = OpenShared(path);
                var head = new byte[Magic.Length];
                int read = fs.Read(head, 0, head.Length);
                return read == head.Length && head.AsSpan().SequenceEqual(Magic);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 打开文件读取，**允许别人同时读写/改名**。
        ///
        /// ⚠️ 为什么不能直接用 <c>File.ReadAllBytes</c> / <c>File.OpenRead</c>：
        ///    那两个用的共享模式是 <c>FileShare.Read</c> —— **不含 Delete**。
        ///    而配置文件的"原子替换"是 <c>File.Move(tmp, path, overwrite: true)</c>
        ///    （= MoveFileEx(REPLACE_EXISTING)），它需要对目标文件有 **DELETE** 权限。
        ///    ⇒ 别的进程（服务 / 代理每秒都在读配置）只要**刚好**在读，
        ///    这次替换就会抛 IOException（"进程无法访问该文件"）。
        ///
        ///    症状非常阴：界面上「启用密码」**偶尔**失败（"锁文件写了、
        ///    配置却没加密"），而且只在服务/代理正忙的时候出现。
        /// </summary>
        private static FileStream OpenShared(string path)
            => new FileStream(path, FileMode.Open, FileAccess.Read,
                             FileShare.ReadWrite | FileShare.Delete);

        /// <summary>读整个文件（共享模式允许并发改名）。</summary>
        public static byte[] ReadAllBytesShared(string path)
        {
            using var fs = OpenShared(path);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return ms.ToArray();
        }

        /// <summary>
        /// 加密并写文件（**原子**：先写 .tmp 再改名）。
        ///
        /// ⚠️ 改名会被"正在读这个文件的别的进程"挡住（见 <see cref="OpenShared"/>），
        ///    所以这里重试几次 —— 每次失败只隔几十毫秒，读方马上就会松手。
        /// </summary>
        public static void EncryptToFile(string path, byte[] plain, byte[] key)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
            byte[] nonce = RandomNumberGenerator.GetBytes(NonceBytes);
            byte[] plainKey = DeriveKey(key, salt);

            using var aes = new AesGcm(plainKey, TagBytes);
            byte[] cipher = new byte[plain.Length];
            byte[] tag = new byte[TagBytes];
            aes.Encrypt(nonce, plain, cipher, tag);

            using var ms = new MemoryStream();
            ms.Write(Magic, 0, Magic.Length);
            ms.Write(salt, 0, salt.Length);
            ms.Write(nonce, 0, nonce.Length);
            ms.Write(tag, 0, tag.Length);
            ms.Write(cipher, 0, cipher.Length);

            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, ms.ToArray());
            AtomicFile.Replace(tmp, path);
        }

        /// <summary>解密并读文件。密钥不对 / 文件被改过 → 抛异常。</summary>
        public static byte[] DecryptFromFile(string path, byte[] key)
        {
            byte[] raw = ReadAllBytesShared(path);
            int header = Magic.Length + SaltBytes + NonceBytes + TagBytes;
            if (raw.Length < header) throw new CryptographicException("加密配置长度不对");
            if (!raw.AsSpan(0, Magic.Length).SequenceEqual(Magic)) throw new CryptographicException("不是加密配置");

            int off = Magic.Length;
            byte[] salt = new byte[SaltBytes];
            Buffer.BlockCopy(raw, off, salt, 0, SaltBytes); off += SaltBytes;
            byte[] nonce = new byte[NonceBytes];
            Buffer.BlockCopy(raw, off, nonce, 0, NonceBytes); off += NonceBytes;
            byte[] tag = new byte[TagBytes];
            Buffer.BlockCopy(raw, off, tag, 0, TagBytes); off += TagBytes;

            byte[] cipher = new byte[raw.Length - off];
            Buffer.BlockCopy(raw, off, cipher, 0, cipher.Length);

            byte[] plainKey = DeriveKey(key, salt);
            byte[] plain = new byte[cipher.Length];
            using var aes = new AesGcm(plainKey, TagBytes);
            aes.Decrypt(nonce, cipher, tag, plain);
            return plain;
        }

        /// <summary>用盐 + 主密钥派生实际用的 AES 密钥（HMAC-SHA256 一步到位）。</summary>
        private static byte[] DeriveKey(byte[] masterKey, byte[] salt)
        {
            // ⚠️ 不要用 HMAC.TransformBlock(salt, 0, len, null, 0) ——
            //    输出缓冲传 null 会抛 ArgumentNullException（整个加密流程直接失败）。
            byte[] info = Encoding.ASCII.GetBytes("ScreenLink-Config-v1");
            var input = new byte[salt.Length + info.Length];
            Buffer.BlockCopy(salt, 0, input, 0, salt.Length);
            Buffer.BlockCopy(info, 0, input, salt.Length, info.Length);

            using var hmac = new HMACSHA256(masterKey);
            return hmac.ComputeHash(input);
        }
    }
}
