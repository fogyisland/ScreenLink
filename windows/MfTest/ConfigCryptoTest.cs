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
    /// <para>后来又挖出三个更凶的（都在这里守着）：
    /// ① 服务是 SYSTEM 进程，<c>GetFolderPath(LocalApplicationData)</c>
    ///    指向 systemprofile —— **它永远找不到界面交接过来的密钥**，
    ///    于是服务/代理读不懂加密配置；
    /// ② 没有密钥的进程 <c>TrySave</c> 会用**明文**覆盖加密配置
    ///    （用户的设置 + 加密一起没了）；
    /// ③ 加密文件解密失败被当成"配置损坏"→ 备份 + 用默认值覆盖
    ///    → 配对码和 deviceId 全丢，所有平板都得重新配对。</para>
    ///
    /// <para>这里直接测生产代码（<see cref="ConfigCrypto"/> / <see cref="UiLock"/> /
    /// <see cref="OptionsStore"/>），不是照抄一遍算法。</para>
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

                // ⑥~⑧ 走**真实路径**（临时配置目录，不碰用户的真实配置）
                RunRealLockFlow(ref failed);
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

        /// <summary>
        /// 走**生产代码的真实路径**（UiLock.Set / OptionsStore.TrySave /
        /// ServiceKeyStore.ConsumeHandOff），配置目录指向临时目录。
        /// </summary>
        private static void RunRealLockFlow(ref int failed)
        {
            string dir = Path.Combine(Path.GetTempPath(), "screenlink-lockflow-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string? oldCfgDir = Environment.GetEnvironmentVariable("SCREENLINK_CONFIG_DIR");
            string? oldHandOff = ServiceKeyStore.HandOffPathOverride;
            try
            {
                Environment.SetEnvironmentVariable("SCREENLINK_CONFIG_DIR", dir);
                // ⚠️ 交接文件必须重定向 —— 否则测试会把**测试密钥**写进
                //    真实用户的 AppData，服务捡走之后就乱了。
                ServiceKeyStore.HandOffPathOverride = Path.Combine(dir, "handoff", "key-share.dat");

                string cfgPath = Path.Combine(dir, "screenlink.json");
                File.WriteAllText(cfgPath, "{\"PairingCode\":\"174636\",\"DeviceId\":\"00112233445566778899AABBCCDDEEFF\"}");

                // ---- ⑥ 设锁 ----
                bool set = UiLock.Set("Screen2026");
                Report(ref failed, set, "UiLock.Set 成功");

                bool encrypted = ConfigCrypto.IsEncryptedFile(cfgPath);
                Report(ref failed, encrypted, "Set 之后配置文件确实是加密的");

                // ---- ⑦ 密钥的"唯一真相"：svc\key.dat（界面直接写，服务/代理直接读）----
                Report(ref failed, File.Exists(ServiceKeyStore.KeyPath),
                    "界面已把密钥写进 svc\\key.dat（服务/代理直接读，不用交接）");

                // 服务侧：直接读那个文件
                byte[]? picked = ServiceKeyStore.TryLoadKey();
                Report(ref failed, picked != null && picked.Length == 32, "服务侧读到了密钥");

                // 密钥换了要被检测到（服务不能拿着旧密钥不放）
                bool detected = ServiceKeyStore.TryLoadKeyIfChanged(
                    new byte[] { 1, 2, 3 }, out byte[]? changedKey);
                Report(ref failed, detected && changedKey is not null && changedKey.Length == 32,
                    "服务侧能检测到密钥变了（会换掉旧密钥）");

                // 服务侧拿着密钥 → 能读出配置内容
                OptionsStore.SetSessionKey(picked);
                var asService = OptionsStore.Load();
                Report(ref failed, asService.PairingCode == "174636", "服务侧用保存的密钥能读出配置");

                // ---- ⑧ 没有密钥的进程**不能**用明文覆盖加密配置 ----
                OptionsStore.SetSessionKey(null);
                var changed = asService;
                changed.Fps = 11;
                OptionsStore.TrySave(changed);
                Report(ref failed, ConfigCrypto.IsEncryptedFile(cfgPath),
                    "没有密钥时 TrySave 不会用明文覆盖加密配置");
                Report(ref failed, !HasCorruptBackup(dir),
                    "没有密钥时不会触发「配置损坏」备份（不会清掉用户设置）");

                // ---- ⑨ 解密失败也不能当成「配置损坏」 ----
                //    用一把错的密钥 → Load 应该只给警告，文件原样保留
                OptionsStore.SetSessionKey(RandomNumberGenerator.GetBytes(32));
                var before = File.ReadAllBytes(cfgPath);
                var loaded = OptionsStore.Load();
                Report(ref failed, !OptionsStore.LastLoadSucceeded,
                    "解密失败时 Load 会标出「没读到配置」");
                Report(ref failed, OptionsStore.LoadWarning.Length > 0,
                    "解密失败时有警告说明");
                bool same = File.ReadAllBytes(cfgPath).AsSpan().SequenceEqual(before);
                Report(ref failed, same, "解密失败时磁盘上的文件一个字节都没动");

                // ---- ⑩ 移除锁要密码：密码不对就不许移除（否则配置永久锁死） ----
                bool clearedWrong = UiLock.Clear("wrong-password");
                Report(ref failed, !clearedWrong, "密码不对时移除锁被拒绝");
                Report(ref failed, ConfigCrypto.IsEncryptedFile(cfgPath),
                    "密码不对时配置仍是加密的（没被搞成谁也读不了的半拉子）");

                bool cleared = UiLock.Clear("Screen2026");
                Report(ref failed, cleared, "密码正确时移除锁成功");
                Report(ref failed, !ConfigCrypto.IsEncryptedFile(cfgPath),
                    "移除锁后配置恢复明文");

                // ---- ⑫ 改密码：配置不能报废 ----
                //     ⚠️ 改密码时配置是**加密**的（用旧密钥），
                //        不先解开就换新密钥 = 谁都解不开（配置永久报废）。
                bool setAgain = UiLock.Set("Screen2026");
                Report(ref failed, setAgain, "重新设锁成功");

                bool changedPwd = UiLock.Set("NewPass2026");
                Report(ref failed, changedPwd, "改密码成功");

                OptionsStore.SetSessionKey(null);
                bool oldStillWorks = UiLock.Unlock("Screen2026");
                Report(ref failed, !oldStillWorks, "旧密码失效了");

                bool newWorks = UiLock.Unlock("NewPass2026");
                Report(ref failed, newWorks, "新密码能解锁");

                var after = OptionsStore.Load();
                Report(ref failed, after.PairingCode == "174636", "改密码后配置内容没丢");

                // ---- ⑪ 服务（SYSTEM）要能找到用户 AppData 里的交接文件 ----
                //    服务自己的 LocalApplicationData 是 systemprofile ——
                //    必须按**拥有者的用户目录**去找，否则永远找不到交接文件。
                string mySid = UiLock.CurrentUserSid;
                string? profile = ServiceKeyStore.ResolveProfileDirBySid(mySid);
                Report(ref failed, !string.IsNullOrEmpty(profile),
                    "能按 SID 解析出用户目录（服务找交接文件要用）");

                var paths = ServiceKeyStore.HandOffSearchPaths();
                Report(ref failed, paths.Count >= 1, "交接文件候选路径不为空");
                bool hasUserPath = false;
                foreach (string p in paths)
                {
                    if (p.Contains("AppData") && p.Contains("key-share.dat")) { hasUserPath = true; break; }
                }
                Report(ref failed, hasUserPath, "候选路径里有用户 AppData 下的交接文件（已废弃，仅兼容旧版）");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  [FAIL] 真实路径抛异常: {ex.GetType().Name}: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
            finally
            {
                OptionsStore.SetSessionKey(null);
                ServiceKeyStore.HandOffPathOverride = oldHandOff;
                Environment.SetEnvironmentVariable("SCREENLINK_CONFIG_DIR", oldCfgDir);
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        /// <summary>目录里有没有「配置损坏」备份（screenlink.json.bad-*）。</summary>
        private static bool HasCorruptBackup(string dir)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir, ServiceOptions.FileName + ".bad-*"))
                    return true;
            }
            catch { }
            return false;
        }

        private static void Report(ref int failed, bool ok, string what)
        {
            if (ok) Console.WriteLine($"  [PASS] {what}");
            else { failed++; Console.WriteLine($"  [FAIL] {what}"); }
        }
    }
}
