using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ScreenLink.Windows.Core.Configuration
{
    /// <summary>
    /// 设置界面的**锁**（可选密码）+ 配置文件的**静态加密**。
    ///
    /// <para><b>它解决两件事</b>：</para>
    /// <list type="number">
    /// <item><b>双击要密码才能打开</b>：锁启用后，界面启动必须输入密码；</item>
    /// <item><b>配置不落明文</b>：<c>screenlink.json</c> 用密码派生的密钥加密
    ///       （AES-256-GCM，带认证标签 —— 篡改配对码会被直接发现）。
    ///       里面可是配对码、共享目录、auto-logon 相关项。</item>
    /// </list>
    ///
    /// <para><b>密钥怎么管</b>：</para>
    /// <list type="bullet">
    /// <item>界面：密码 → PBKDF2（21 万次）→ KEK → 解开锁文件里的「配置密钥」；</item>
    /// <item>服务/代理（SYSTEM）：拿的是同一把密钥的**机器包装**（DPAPI LocalMachine），
    ///       放在只有 SYSTEM 能读的目录里（见 <see cref="ServiceKeyStore"/>）——
    ///       它们不需要用户的密码，照样能读写加密配置。</item>
    /// </list>
    ///
    /// <para><b>为什么"只有界面锁"不够</b>：配置目录对所有登录用户可写，
    /// 别人可以绕过界面直接改配置文件。所以还要配合
    /// <see cref="ConfigDirectoryAcl"/> 把**写权限只给拥有者**。</para>
    /// </summary>
    public static class UiLock
    {
        private const string FileName = "ui-lock.dat";
        private const int Iterations = 210_000;
        private const int SaltBytes = 16;
        private const int KeyBytes = 32;

        /// <summary>锁文件在配置目录里的完整路径。</summary>
        public static string LockPath => Path.Combine(OptionsStore.ConfigDirectory, FileName);

        /// <summary>锁是否启用（文件存在）。</summary>
        public static bool IsEnabled => File.Exists(LockPath);

        /// <summary>本次进程内是否已解锁。</summary>
        public static bool IsUnlocked { get; private set; }

        /// <summary>本次进程持有的**配置密钥**（用来加密/解密配置文件）。</summary>
        private static byte[]? _configKey;

        /// <summary>当前用户是不是配置的**拥有者**（拥有者才能设置/修改/移除锁）。</summary>
        public static bool IsOwner =>
            !string.IsNullOrEmpty(OwnerSid) &&
            string.Equals(OwnerSid, CurrentUserSid, StringComparison.OrdinalIgnoreCase);

        /// <summary>当前用户的 SID。</summary>
        public static string CurrentUserSid
        {
            get
            {
                using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                return id.User?.Value ?? "";
            }
        }

        /// <summary>
        /// 配置的拥有者 SID。
        ///
        /// ⚠️ 存在 **HKLM**（不是 HKCU）：普通用户要能**读到**（界面要判断自己是不是拥有者），
        ///    但只有 SYSTEM（也就是服务）能**写** —— 否则任何人都能把自己改成拥有者。
        /// </summary>
        public static string? OwnerSid
        {
            get
            {
                try
                {
                    using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                        @"Software\ScreenLink", writable: false);
                    return key?.GetValue("OwnerSid") as string;
                }
                catch
                {
                    return null;
                }
            }
        }

        private sealed record LockRecord(
            string Salt, string Hash, int Iterations,
            string KeySalt, string WrappedKey);

        /// <summary>
        /// 设置或修改锁（调用者必须是拥有者）。
        ///
        /// <para>顺带做两件事：
        ///   1. 生成一把新的**配置密钥**，把当前配置用新密钥加密落盘；
        ///   2. 把密钥的机器包装**交接给服务**（服务/代理照常能读配置）。</para>
        ///
        /// <para>⚠️ <b>顺序很重要</b>：先加密配置、**再**写锁文件。
        ///    反过来的话，一旦"加密配置"这一步失败（比如文件正被服务占用），
        ///    就会留下"**锁已启用、配置却是明文**"的状态 ——
        ///    界面要密码了，可配置在盘上还是明文，等于白设。</para>
        /// </summary>
        public static bool Set(string password)
        {
            if (string.IsNullOrEmpty(password)) return false;
            LastError = "";

            // ⚠️⚠️ 已经设过锁 → 必须**先解锁**（也就是要先有当前密码）：
            //    配置文件是用**旧密钥**加密的。不解开就拿新密钥"重新加密"，
            //    结果是旧密钥解不开、新密钥也解不开 —— 配置直接报废，
            //    而且没有任何补救手段（密码忘了 = 配置永久锁死）。
            if (IsEnabled && !IsUnlocked)
            {
                LastError = "已经设过密码 —— 修改密码前必须先输入当前密码";
                return false;
            }

            try
            {
                byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
                byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, KeyBytes);

                byte[] configKey = RandomNumberGenerator.GetBytes(KeyBytes);
                byte[] keySalt = RandomNumberGenerator.GetBytes(SaltBytes);
                byte[] kek = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(password), keySalt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
                byte[] wrappedKey = WrapKey(kek, configKey);

                var record = new LockRecord(
                    Convert.ToBase64String(salt),
                    Convert.ToBase64String(hash),
                    Iterations,
                    Convert.ToBase64String(keySalt),
                    Convert.ToBase64String(wrappedKey));

                byte[] plain = JsonSerializer.SerializeToUtf8Bytes(record);
                byte[] cipher = Dpapi.Protect(plain, currentUser: true);

                // ① 配置本来就是加密的（改密码）→ 先用**当前会话密钥**解回明文，
                //    再用新密钥加密。否则新密钥对着一份密文"加密"，
                //    谁都解不开。
                if (ConfigCrypto.IsEncryptedFile(OptionsStore.ConfigPath))
                {
                    OptionsStore.DecryptCurrentConfigInPlace();
                }

                // ② 用新密钥把配置加密落盘（明文配置从此不再留在盘上）
                _configKey = configKey;
                OptionsStore.SetSessionKey(configKey);
                OptionsStore.EncryptCurrentConfigInPlace();

                // ③ 再写锁文件（写失败就把配置还原成明文，别留下半拉子的状态）
                string? dir = Path.GetDirectoryName(LockPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = LockPath + ".tmp";
                File.WriteAllBytes(tmp, cipher);
                try
                {
                    AtomicFile.Replace(tmp, LockPath);
                }
                catch
                {
                    OptionsStore.DecryptCurrentConfigInPlace();
                    OptionsStore.SetSessionKey(null);
                    _configKey = null;
                    throw;
                }

                // ④ 把密钥交给服务（机器包装 + SYSTEM 专属目录）
                ServiceKeyStore.PublishHandOff(configKey);

                IsUnlocked = true;
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"{ex.GetType().Name}: {ex.Message}";
                System.Diagnostics.Debug.WriteLine($"[UiLock] 设置锁失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>上一次 <see cref="Set"/> / <see cref="Clear"/> 失败的原因（空 = 正常）。</summary>
        public static string LastError { get; private set; } = "";

        /// <summary>
        /// 移除锁（调用者必须是拥有者）：配置还原成明文。
        ///
        /// <para>⚠️ <b>必须给对密码</b>：配置是用「密码派生的密钥」加密的，
        ///    没有正确的密码就解不开 —— 解不开还硬删锁文件，
        ///    等于把配置**永久锁死**（谁都读不了，包括服务）。</para>
        /// </summary>
        public static bool Clear(string? password)
        {
            LastError = "";
            try
            {
                // ① 先验密码（Unlock 成功 = 拿到了配置密钥）
                if (IsEnabled)
                {
                    if (string.IsNullOrEmpty(password) || !Unlock(password))
                    {
                        LastError = "密码不对 —— 配置是用这个密码派生的密钥加密的，解不开就不能移除锁";
                        return false;
                    }
                }

                // ② 配置先解密回明文（用当前的会话密钥）
                OptionsStore.DecryptCurrentConfigInPlace();
                OptionsStore.SetSessionKey(null);
                _configKey = null;

                if (File.Exists(LockPath)) File.Delete(LockPath);
                // 告诉服务：不用加密了
                ServiceKeyStore.PublishHandOff(Array.Empty<byte>());
                ServiceKeyStore.ClearKey();

                IsUnlocked = true;
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"{ex.GetType().Name}: {ex.Message}";
                System.Diagnostics.Debug.WriteLine($"[UiLock] 移除锁失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 校验密码；成功则**解锁**（本次进程内持有配置密钥）。
        /// </summary>
        public static bool Verify(string password) => Unlock(password);

        /// <summary>
        /// 解锁：密码 → PBKDF2 → 校验 + 解出配置密钥 → 交给 <see cref="OptionsStore"/>。
        /// </summary>
        public static bool Unlock(string password)
        {
            if (string.IsNullOrEmpty(password)) return false;
            try
            {
                if (!File.Exists(LockPath)) return true;      // 本来就没锁

                byte[] cipher = File.ReadAllBytes(LockPath);
                byte[] plain = Dpapi.Unprotect(cipher, currentUser: true);
                var record = JsonSerializer.Deserialize<LockRecord>(plain);
                if (record is null) return false;

                byte[] salt = Convert.FromBase64String(record.Salt);
                byte[] expected = Convert.FromBase64String(record.Hash);
                byte[] actual = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(password), salt, record.Iterations, HashAlgorithmName.SHA256, expected.Length);
                if (!CryptographicOperations.FixedTimeEquals(expected, actual)) return false;

                byte[] keySalt = Convert.FromBase64String(record.KeySalt);
                byte[] kek = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(password), keySalt, record.Iterations, HashAlgorithmName.SHA256, KeyBytes);
                byte[] configKey = UnwrapKey(kek, Convert.FromBase64String(record.WrappedKey));

                _configKey = configKey;
                OptionsStore.SetSessionKey(configKey);
                IsUnlocked = true;
                return true;
            }
            catch
            {
                // 解不开（不是拥有者的账户 / 文件损坏）→ 视为"密码不对或不是这把钥匙"
                return false;
            }
        }

        /// <summary>
        /// 把本进程持有的配置密钥**交接给服务**（机器包装 + SYSTEM 专属目录）。
        ///
        /// <para>什么时候要调：解锁之后、每次保存配置之后 ——
        /// 服务可能刚重启过，它自己存的密钥副本要重新拿到。</para>
        /// </summary>
        public static bool PublishKeyToService()
        {
            if (_configKey is null || _configKey.Length == 0) return false;
            return ServiceKeyStore.PublishHandOff(_configKey);
        }

        /// <summary>当前用户是否**被挡住**：锁启用且本次进程还没解锁。</summary>
        public static bool IsLockedOut => IsEnabled && !IsUnlocked;

        // ---- 配置密钥的包装/解包（AES-GCM，用 KEK 作密钥）----

        private static byte[] WrapKey(byte[] kek, byte[] key)
        {
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] plain = key;
            byte[] cipher = new byte[plain.Length];
            byte[] tag = new byte[16];
            using (var aes = new AesGcm(kek, 16))
                aes.Encrypt(nonce, plain, cipher, tag);

            var outBytes = new byte[nonce.Length + tag.Length + cipher.Length];
            Buffer.BlockCopy(nonce, 0, outBytes, 0, nonce.Length);
            Buffer.BlockCopy(tag, 0, outBytes, nonce.Length, tag.Length);
            Buffer.BlockCopy(cipher, 0, outBytes, nonce.Length + tag.Length, cipher.Length);
            return outBytes;
        }

        private static byte[] UnwrapKey(byte[] kek, byte[] packed)
        {
            if (packed.Length < 28) throw new CryptographicException("密钥数据不完整");
            byte[] nonce = new byte[12];
            Buffer.BlockCopy(packed, 0, nonce, 0, 12);
            byte[] tag = new byte[16];
            Buffer.BlockCopy(packed, 12, tag, 0, 16);
            byte[] cipher = new byte[packed.Length - 28];
            Buffer.BlockCopy(packed, 28, cipher, 0, cipher.Length);

            var plain = new byte[cipher.Length];
            using (var aes = new AesGcm(kek, 16))
                aes.Decrypt(nonce, cipher, tag, plain);
            return plain;
        }
    }
}
