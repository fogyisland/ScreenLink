using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ScreenLink.Windows.Core.Configuration;

namespace ScreenLink.Windows.Test
{
    /// <summary>
    /// 配置加密（AES-256-GCM）+ 设置锁密钥派生 的自测。
    ///
    /// <para>为什么要有这个：2026-12-25 第一次上锁时，
    /// <c>ConfigCrypto.DeriveKey</c> 里用了 <c>HMAC.TransformBlock(..., null, 0)</c>
    /// —— 输出缓冲传 null 会抛 <c>ArgumentNullException</c>，
    /// 于是"设锁"这一步静默失败（锁文件写了、配置却没加密），
    /// 而且只在**装完、点一次设锁**之后才暴露。</para>
    ///
    /// <para>这里直接测生产代码（<see cref="ConfigCrypto"/>），不是照抄一遍算法。</para>
    /// </summary>
    public static class ConfigCryptoTest
    {
        public static int Run()
        {
            int failed = 0;
            string tmp = Path.Combine(Path.GetTempPath(), "screenlink-crypto-test-" + Guid.NewGuid().ToString("N") + ".bin");

            try
            {
                byte[] key = RandomNumberGenerator.GetBytes(32);
                byte[] plain = Encoding.UTF8.GetBytes("{\"PairingCode\":\"174636\",\"SharedFolders\":[\"C:\\\\Users\\\\x\\\\Docs\"]}");

                // ① 加密 → 解密 = 原文
                ConfigCrypto.EncryptToFile(tmp, plain, key);
                byte[] back = ConfigCrypto.DecryptFromFile(tmp, key);
                bool ok1 = back.AsSpan().SequenceEqual(plain);
                Report(ref failed, ok1, "加密 → 解密 还原原文");

                // ② 文件头认得出来（是不是加密文件）
                bool ok2 = ConfigCrypto.IsEncryptedFile(tmp);
                Report(ref failed, ok2, "IsEncryptedFile 认出加密文件");

                // ③ 错密钥必须解不开
                byte[] wrong = RandomNumberGenerator.GetBytes(32);
                bool threw = false;
                try { ConfigCrypto.DecryptFromFile(tmp, wrong); } catch { threw = true; }
                Report(ref failed, threw, "错误的密钥 → 解密失败（抛异常）");

                // ④ 篡改一个字节 → GCM 认证标签必须发现
                byte[] raw = File.ReadAllBytes(tmp);
                raw[raw.Length - 1] ^= 0xFF;
                File.WriteAllBytes(tmp, raw);
                bool threwTamper = false;
                try { ConfigCrypto.DecryptFromFile(tmp, key); } catch { threwTamper = true; }
                Report(ref failed, threwTamper, "篡改密文 → 认证失败（解不开）");

                // ⑤ 换一把新密钥加密 → 老密钥解不开（密钥确实参与了）
                byte[] key2 = RandomNumberGenerator.GetBytes(32);
                ConfigCrypto.EncryptToFile(tmp, plain, key2);
                bool threwOld = false;
                try { ConfigCrypto.DecryptFromFile(tmp, key); } catch { threwOld = true; }
                Report(ref failed, threwOld, "换密钥后老密钥解不开");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  [FAIL] 自测过程抛异常: {ex.GetType().Name}: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }

            Console.WriteLine(failed == 0 ? "\n全部通过" : $"\n{failed} 项失败");
            return failed == 0 ? 0 : 1;
        }

        private static void Report(ref int failed, bool ok, string what)
        {
            if (ok) Console.WriteLine($"  [PASS] {what}");
            else { failed++; Console.WriteLine($"  [FAIL] {what}"); }
        }
    }
}
