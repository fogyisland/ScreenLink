using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace ScreenLink.Windows.Core.Configuration
{
    /// <summary>
    /// **服务侧**的配置密钥仓库。
    ///
    /// <para><b>为什么需要它</b>：配置启用锁之后是**用密码派生的密钥加密**的，
    /// 而服务/代理（SYSTEM 身份）拿不到用户的密码。
    /// → 界面在设锁/改密码时，把同一把密钥用**机器密钥**（DPAPI LocalMachine）包一份，
    /// 放在「只有 SYSTEM 能读」的地方；服务取出来就能照常读写加密配置。</para>
    ///
    /// <para><b>交接流程</b>：</para>
    /// <list type="number">
    /// <item>界面写 <see cref="HandOffPath"/>（用户自己的 AppData，别的用户读不到）；</item>
    /// <item>服务每秒扫一次，捡到就写进 <see cref="KeyPath"/> 并**删掉交接文件**（明文密钥不在盘上久留）；</item>
    /// <item>服务/代理启动时从 <see cref="KeyPath"/> 读出密钥 → 就能解密配置。</item>
    /// </list>
    ///
    /// <para>⚠️ <see cref="KeyPath"/> 所在目录的 ACL 只给 SYSTEM —— 别的本机用户读不到它，
    /// 就拿不到密钥，也就读不懂加密后的配置（配对码、共享目录都在里面）。</para>
    /// </summary>
    public static class ServiceKeyStore
    {
        private const string KeyFileName = "key.dat";
        private const string SecureDirName = "svc";
        private const string HandOffFileName = "key-share.dat";

        /// <summary>服务侧密钥文件（只有 SYSTEM 能读）。</summary>
        public static string KeyPath =>
            Path.Combine(OptionsStore.ConfigDirectory, SecureDirName, KeyFileName);

        /// <summary>
        /// 界面 → 服务的密钥交接文件（放在**用户自己的** AppData 里）。
        ///
        /// ⚠️ 为什么不能放在配置目录：交接文件里是**机器密钥包装过的配置密钥**，
        ///    而 <c>CRYPTPROTECT_LOCAL_MACHINE</c> 的语义是
        ///    "**本机任何账户**都能解开"（保护的是机器，不是用户）。
        ///    ⇒ 谁读到那个文件，谁就能解开配置。
        ///    配置目录对其他登录用户是**只读**的 → 放那儿等于把密钥送人。
        ///    用户自己的 AppData 只有那个用户（+ SYSTEM / 管理员）能读 ✓。
        /// </summary>
        public static string HandOffPath =>
            HandOffPathOverride ??
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScreenLink", HandOffFileName);

        /// <summary>
        /// 交接文件的**覆盖路径**（测试 / 排障用；null = 用默认的）。
        ///
        /// ⚠️ 只有测试会设它 —— 生产代码里必须留 null，
        ///    否则密钥会写到奇怪的地方去。
        /// </summary>
        public static string? HandOffPathOverride { get; set; }

        /// <summary>
        /// 服务侧要去找交接文件时，**所有可能的路径**。
        ///
        /// ⚠️ 关键点：**服务是 SYSTEM 进程**，
        ///    它的 <c>Environment.GetFolderPath(LocalApplicationData)</c> 是
        ///    <c>C:\Windows\System32\config\systemprofile\AppData\Local</c> ——
        ///    **不是登录用户的 AppData**！
        ///    所以服务只盯着自己的 LocalApplicationData 是**永远找不到**交接文件的
        ///    （实测：交接文件躺在那儿，服务一直没捡走 → 服务/代理读不懂加密配置）。
        ///
        /// <para>⇒ 服务要按**配置拥有者的用户目录**去找：
        ///    拥有者 SID 在 <c>HKLM\Software\ScreenLink\OwnerSid</c>，
        ///    SID → 用户目录可以直接查注册表的 ProfileList（键名就是 SID）。</para>
        /// </summary>
        public static IReadOnlyList<string> HandOffSearchPaths()
        {
            var list = new List<string>();

            // ① 拥有者的用户目录（界面就是它写的）
            string? ownerSid = UiLock.OwnerSid;
            if (!string.IsNullOrWhiteSpace(ownerSid))
            {
                string? profile = ResolveProfileDirBySid(ownerSid);
                if (!string.IsNullOrEmpty(profile))
                {
                    list.Add(Path.Combine(profile, "AppData", "Local", "ScreenLink", HandOffFileName));
                }
            }

            // ② 当前进程自己的 LocalApplicationData
            //    （服务以 SYSTEM 跑时这条基本没用，但单元测试 / 同用户运行的进程靠它）
            list.Add(HandOffPath);

            return list;
        }

        /// <summary>
        /// SID → 用户配置目录（<c>C:\Users\xxx</c>）。
        ///
        /// 注册表 <c>HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList</c>
        /// 的**子键名就是 SID**，值 <c>ProfileImagePath</c> 是目录（带环境变量要展开）。
        /// </summary>
        public static string? ResolveProfileDirBySid(string sid)
        {
            if (string.IsNullOrWhiteSpace(sid)) return null;
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
                if (key is null) return null;

                using var sub = key.OpenSubKey(sid);
                string? raw = sub?.GetValue("ProfileImagePath") as string;
                if (string.IsNullOrEmpty(raw)) return null;

                raw = Environment.ExpandEnvironmentVariables(raw);
                return raw.TrimEnd('\\');
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 写交接文件（界面设锁/改密码时调用）。
        /// </summary>
        public static bool PublishHandOff(byte[] configKey)
        {
            try
            {
                string? dir = Path.GetDirectoryName(HandOffPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                byte[] blob = Dpapi.Protect(configKey, currentUser: false);
                File.WriteAllBytes(HandOffPath, blob);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ServiceKeyStore] 写交接文件失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 服务侧：捡起交接文件（写进 <see cref="KeyPath"/> 并删掉交接文件）。
        ///
        /// ⚠️ 要在**所有候选路径**里找（见 <see cref="HandOffSearchPaths"/>）——
        ///    服务是 SYSTEM 进程，它自己的 LocalApplicationData 不是用户的。
        /// </summary>
        /// <returns>新拿到的密钥；没有交接文件 → null。</returns>
        public static byte[]? ConsumeHandOff()
        {
            try
            {
                string? path = null;
                foreach (string candidate in HandOffSearchPaths())
                {
                    if (File.Exists(candidate)) { path = candidate; break; }
                }
                if (path is null) return null;

                byte[] blob = File.ReadAllBytes(path);
                byte[] key = Dpapi.Unprotect(blob, currentUser: false);
                SaveKey(key);
                try { File.Delete(path); } catch { }
                return key;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ServiceKeyStore] 处理交接文件失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>服务侧：读取已保存的密钥。</summary>
        public static byte[]? TryLoadKey()
        {
            try
            {
                if (!File.Exists(KeyPath)) return null;
                return Dpapi.Unprotect(ConfigCrypto.ReadAllBytesShared(KeyPath), currentUser: false);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>服务侧：保存密钥（目录 ACL 收紧到 SYSTEM + 配置拥有者）。</summary>
        public static void SaveKey(byte[] key)
        {
            try
            {
                string dir = Path.GetDirectoryName(KeyPath)!;
                Directory.CreateDirectory(dir);
                byte[] blob = Dpapi.Protect(key, currentUser: false);
                string tmp = KeyPath + ".tmp";
                File.WriteAllBytes(tmp, blob);
                AtomicFile.Replace(tmp, KeyPath);
                RestrictToSystemAndOwner(dir);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ServiceKeyStore] 保存密钥失败: {ex.Message}");
            }
        }

        /// <summary>服务侧：删掉密钥（用户移除锁时）。</summary>
        public static void ClearKey()
        {
            try { if (File.Exists(KeyPath)) File.Delete(KeyPath); } catch { }
        }

        /// <summary>
        /// 把目录 ACL 收紧到 **SYSTEM + 配置拥有者**（断开继承）。
        ///
        /// <para>为什么不是"只有 SYSTEM"：代理不一定跑在 SYSTEM 身份下 ——
        /// 服务用 <c>WTSQueryUserToken + CreateProcessAsUser</c> 起它时，
        /// 它是**登录用户**的身份（winlogon 那条 SYSTEM 路线只是兜底）。
        /// 只有 SYSTEM 的话，代理就读不到密钥 → 读不懂加密配置 → 拿默认值当配置用。</para>
        ///
        /// <para>为什么拥有者能读是安全的：拥有者**就是设密码的那个人** ——
        /// 他有密码、能自己解开配置，密钥给他读不增加任何风险。
        /// 真正的边界是「**其他**登录用户读不到」✓。</para>
        /// </summary>
        private static void RestrictToSystemAndOwner(string dir)
        {
            try
            {
                var acl = new DirectorySecurity();
                acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                acl.SetOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
                acl.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));

                // 拥有者：只读（够用了 —— 他本来就有密码）
                string? ownerSid = UiLock.OwnerSid;
                if (!string.IsNullOrWhiteSpace(ownerSid))
                {
                    try
                    {
                        acl.AddAccessRule(new FileSystemAccessRule(
                            new SecurityIdentifier(ownerSid),
                            FileSystemRights.Read | FileSystemRights.Synchronize,
                            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                            PropagationFlags.None,
                            AccessControlType.Allow));
                    }
                    catch { /* SID 解析不了就只留 SYSTEM */ }
                }

                new DirectoryInfo(dir).SetAccessControl(acl);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ServiceKeyStore] 收紧目录权限失败: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// DPAPI（CryptProtectData / CryptUnprotectData）的最小封装。
    ///
    /// ⚠️ 为什么不直接用 <c>System.Security.Cryptography.ProtectedData</c>：
    ///    那个包在 .NET Core 里被拆出去了，要额外引 NuGet 依赖；
    ///    这里直接 P/Invoke 系统 API，零依赖。
    /// </summary>
    internal static class Dpapi
    {
        private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;
        private const int CRYPTPROTECT_LOCAL_MACHINE = 0x4;

        [StructLayout(LayoutKind.Sequential)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool LocalFree(IntPtr hMem);

        /// <summary>加密（currentUser=true 时密钥绑定当前 Windows 账户）。</summary>
        public static byte[] Protect(byte[] plain, bool currentUser)
            => Run(plain, currentUser, protect: true);

        /// <summary>解密。</summary>
        public static byte[] Unprotect(byte[] cipher, bool currentUser)
            => Run(cipher, currentUser, protect: false);

        private static byte[] Run(byte[] input, bool currentUser, bool protect)
        {
            var inBlob = default(DATA_BLOB);
            var outBlob = default(DATA_BLOB);
            IntPtr inPtr = IntPtr.Zero;
            try
            {
                inPtr = Marshal.AllocHGlobal(input.Length);
                Marshal.Copy(input, 0, inPtr, input.Length);
                inBlob.cbData = input.Length;
                inBlob.pbData = inPtr;

                int flags = CRYPTPROTECT_UI_FORBIDDEN | (currentUser ? 0 : CRYPTPROTECT_LOCAL_MACHINE);
                bool ok = protect
                    ? CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, flags, out outBlob)
                    : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, flags, out outBlob);

                if (!ok) throw new InvalidOperationException($"DPAPI 失败（win32={Marshal.GetLastWin32Error()}）");

                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
    }
}
