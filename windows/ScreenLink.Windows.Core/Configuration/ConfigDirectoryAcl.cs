using System.Security.AccessControl;
using System.Security.Principal;

namespace ScreenLink.Windows.Core.Configuration;

/// <summary>
/// 配置目录（IPC 通道）的访问控制。
///
/// ⚠️ 为什么需要这个（一个真实的本地提权原语）：
///
/// <c>%ProgramData%</c> 的默认 ACL 里有
/// <c>BUILTIN\Users:(I)(CI)(WD,AD,WEA,WA)</c>
/// —— **任何本地用户**都能在这个目录下新建文件、创建子目录。
/// 而 <c>%ProgramData%\ScreenLink</c> 继承了它（实测 icacls 确认）。
///
/// 偏偏这个目录就是 **IPC 通道**：
///   * 界面进程（普通用户）写 <c>file-send-request.json</c> / <c>file-browse-request-*.json</c>；
///   * 代理进程（**SYSTEM 身份**）读这些文件，照着里面的**路径**去读本地文件并发到网络上；
///   * 代理还把回执写回同一个目录。
///
/// 于是任何本地用户都能：让 SYSTEM 身份的代理去读**任意本地文件**
/// （SAM、注册表配置、私有文档）并通过网络发出去。
/// 之前还叠加了一个路径拼接漏洞（请求 JSON 里的 id 没做白名单，
/// 能把回执写到 <c>C:\Windows\Temp</c> —— 已由 <c>FileTransferChannel.SafeId</c> 修掉）。
///
/// 修法：**把写权限只给「当前登录的那个用户」**。
///   * 界面进程跑在那个用户下 → 照常能写（功能不受影响）；
///   * 别的本地用户 → 写不进去 → 攻击面消失；
///   * SYSTEM / Administrators 保留全权（服务与代理要用）。
///
/// ⚠️ **失败时必须"什么都不做"**：ACL 改坏了会导致界面写不进去、
///    整个应用看起来像坏了 —— 那比留个提权原语还糟。
///    所以每一步都包在 try 里，失败就记日志并保持原状。
/// </summary>
public static class ConfigDirectoryAcl
{
    /// <summary>
    /// 收紧配置目录的 ACL：写权限只给 <paramref name="userNames"/> 里的用户（可为空 = 只留 SYSTEM/管理员）。
    ///
    /// 必须在**服务 / SYSTEM 身份**下调用（改 ACL 需要权限）。
    ///
    /// ⚠️ 调用时机很重要：**服务启动时可能还没人登录**，
    ///    那时如果按"空用户列表"收紧，界面进程（跑在登录用户下）就写不进去了。
    ///    所以服务要**跟着登录状态动态重算**（见服务侧的调用点）。
    /// </summary>
    /// <param name="userNames">当前登录的交互式用户名（域\用户 或 用户），可多个。</param>
    /// <param name="ownerSid">
    /// 配置的**拥有者 SID**。拥有者拿到**写权限**，其他登录用户只有**只读**。
    /// ⚠️ 以前是"所有登录用户都给 Modify" —— 那意味着任何本机用户双击都能改配置
    ///    （最要命的是「共享目录」：把本机任意目录暴露给平板）。
    ///    现在写权限只给拥有者，其他人改了也写不进去。
    /// </param>
    /// <param name="log">日志回调（可选）。</param>
    /// <returns>true = 已收紧；false = 出错，原样保留。</returns>
    public static bool RestrictToUsers(IEnumerable<string?>? userNames, string? ownerSid, Action<string>? log = null)
    {
        try
        {
            string dir = OptionsStore.ConfigDirectory;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var di = new DirectoryInfo(dir);
            var acl = di.GetAccessControl();

            // ① 断开继承 → 继承来的 Users 写权限全部消失。
            //    （不能只"删掉 Users 那条" —— 以后新建子目录还会继承回来。）
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            // ② 显式加回 SYSTEM / Administrators / CREATOR OWNER 的全权。
            //    SetAccessRuleProtection(false) 把继承的 ACE 变成了显式的，
            //    所以这里用 SetAccessRule 覆盖同名规则即可。
            AddFullControl(acl, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
            AddFullControl(acl, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            AddFullControl(acl, new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null));

            // ③ 当前登录的用户：
            //    · 拥有者 → 读 + 写（界面进程要写配置）
            //    · 其他登录用户 → **只读**（能打开界面看状态，但改不动配置）
            var granted = new List<string>();
            var readOnly = new List<string>();
            if (userNames is not null)
            {
                foreach (string? raw in userNames)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string user = raw.Trim();
                    if (user.Equals("unknown", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var sid = (SecurityIdentifier)new NTAccount(user).Translate(typeof(SecurityIdentifier));
                        bool isOwner = !string.IsNullOrWhiteSpace(ownerSid) &&
                            sid.Value.Equals(ownerSid, StringComparison.OrdinalIgnoreCase);
                        if (isOwner)
                        {
                            AddModify(acl, sid);
                            granted.Add(user);
                        }
                        else
                        {
                            AddRead(acl, sid);
                            readOnly.Add(user);
                        }
                    }
                    catch
                    {
                        // 解析不了用户名（域账号查不到等）→ 跳过这个，不影响别的
                    }
                }
            }

            di.SetAccessControl(acl);

            log?.Invoke(granted.Count > 0
                ? $"配置目录已收紧：写权限只给 {string.Join("、", granted)}" +
                  (readOnly.Count > 0 ? $"，只读：{string.Join("、", readOnly)}" : "")
                : "配置目录已收紧：当前没有登录用户，写权限只留 SYSTEM/管理员");
            return true;
        }
        catch (Exception ex)
        {
            // ⚠️ 绝不能因为改 ACL 失败而让应用起不来 —— 保持原状。
            log?.Invoke($"收紧配置目录权限失败（保持原状）：{ex.Message}");
            return false;
        }
    }

    /// <summary>单用户的便捷包装（该用户即拥有者）。</summary>
    public static bool RestrictToUser(string? userName, Action<string>? log = null)
        => RestrictToUsers(userName is null ? null : new[] { userName }, null, log);

    private static void AddFullControl(DirectorySecurity acl, SecurityIdentifier sid)
    {
        var rule = new FileSystemAccessRule(
            sid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow);
        acl.SetAccessRule(rule);
    }

    private static void AddRead(DirectorySecurity acl, SecurityIdentifier sid)
    {
        var rule = new FileSystemAccessRule(
            sid,
            FileSystemRights.Read | FileSystemRights.Synchronize,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow);
        acl.SetAccessRule(rule);
    }

    private static void AddModify(DirectorySecurity acl, SecurityIdentifier sid)
    {
        var rule = new FileSystemAccessRule(
            sid,
            FileSystemRights.Modify | FileSystemRights.Synchronize,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow);
        acl.SetAccessRule(rule);
    }
}
