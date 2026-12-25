using System.Text.Json;
using System.Text.Json.Serialization;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Core.Configuration;

/// <summary>
/// 服务与代理之间的"会话目录"共享文件。
///
/// 服务（Session 0）是唯一能枚举所有 Windows 会话的进程；
/// 代理（交互式会话）连着平板，需要把会话列表转给平板，
/// 并把平板的切换请求带回服务。
///
/// 两个文件：
///   sessions.json         服务写：当前可投屏的会话列表
///   selected-session.txt  代理写：平板请求切换到的会话 id
/// </summary>
public static class SessionCatalog
{
    /// <summary>会话目录文件名。</summary>
    public const string SessionsFileName = "sessions.json";

    /// <summary>会话切换请求文件名。</summary>
    public const string SelectedFileName = "selected-session.txt";

    /// <summary>代理健康状态文件名（代理写、服务读）。</summary>
    public const string HealthFileName = "agent-health.txt";

    /// <summary>Ctrl+Alt+Del 请求文件名（代理写、服务读）。</summary>
    public const string CadRequestFileName = "cad-request.txt";

    /// <summary>"登录成功后清理自动登录配置"的请求文件名。</summary>
    public const string AutoLogonCleanupFileName = "autologon-cleanup.txt";

    /// <summary>会话目录完整路径。</summary>
    public static string SessionsPath => Path.Combine(OptionsStore.ConfigDirectory, SessionsFileName);

    /// <summary>会话切换请求完整路径。</summary>
    public static string SelectedPath => Path.Combine(OptionsStore.ConfigDirectory, SelectedFileName);

    /// <summary>代理健康状态完整路径。</summary>
    public static string HealthPath => Path.Combine(OptionsStore.ConfigDirectory, HealthFileName);

    /// <summary>Ctrl+Alt+Del 请求完整路径。</summary>
    public static string CadRequestPath => Path.Combine(OptionsStore.ConfigDirectory, CadRequestFileName);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>会话目录内容。</summary>
    public sealed class Catalog
    {
        /// <summary>当前正在投屏的会话 id（0 = 无）。</summary>
        public int Current { get; set; }

        /// <summary>可投屏的会话列表。</summary>
        public List<SessionInfo> Sessions { get; set; } = new();
    }

    /// <summary>写入会话目录。</summary>
    public static void WriteSessions(int currentSessionId, IReadOnlyList<SessionInfo> sessions)
    {
        try
        {
            Directory.CreateDirectory(OptionsStore.ConfigDirectory);
            var catalog = new Catalog { Current = currentSessionId, Sessions = sessions.ToList() };
            File.WriteAllText(SessionsPath, JsonSerializer.Serialize(catalog, JsonOptions));
        }
        catch { /* 目录不可写时忽略 */ }
    }

    /// <summary>读取会话目录；文件不存在时返回空。</summary>
    public static Catalog ReadSessions()
    {
        try
        {
            if (File.Exists(SessionsPath))
            {
                string json = File.ReadAllText(SessionsPath);
                return JsonSerializer.Deserialize<Catalog>(json, JsonOptions) ?? new Catalog();
            }
        }
        catch { /* 解析失败按空处理 */ }
        return new Catalog();
    }

    /// <summary>记录平板请求切换到的会话 id。</summary>
    public static void RequestSession(int sessionId)
    {
        try
        {
            Directory.CreateDirectory(OptionsStore.ConfigDirectory);
            File.WriteAllText(SelectedPath, sessionId.ToString());
        }
        catch { /* 忽略 */ }
    }

    /// <summary>
    /// 读取平板请求切换到的会话 id；没有请求时返回 -1。
    /// 读取后不会清除（由服务在真正切换后清除）。
    /// </summary>
    public static int ReadRequestedSession()
    {
        try
        {
            if (File.Exists(SelectedPath))
            {
                string text = File.ReadAllText(SelectedPath).Trim();
                if (int.TryParse(text, out int id) && id > 0) return id;
            }
        }
        catch { /* 忽略 */ }
        return -1;
    }

    /// <summary>清除切换请求。</summary>
    public static void ClearRequestedSession()
    {
        try { if (File.Exists(SelectedPath)) File.Delete(SelectedPath); } catch { }
    }

    // ---------- 代理健康状态 ----------

    /// <summary>健康文件里的一块显示器（代理会话里实际枚举到的）。</summary>
    public sealed class HealthDisplay
    {
        public int Index { get; set; }
        public string DeviceName { get; set; } = "";
        public string DeviceString { get; set; } = "";
        public int Left { get; set; }
        public int Top { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool IsPrimary { get; set; }
    }

    /// <summary>代理健康状态。</summary>
    public sealed class Health
    {
        /// <summary>代理所在会话 id。</summary>
        public int SessionId { get; set; }

        /// <summary>是否已经采到过画面。</summary>
        public bool HasFrames { get; set; }

        /// <summary>Unix 毫秒时间戳（判断是否过期）。</summary>
        public long Stamp { get; set; }

        /// <summary>备注（出错原因等）。</summary>
        public string Note { get; set; } = "";

        // ---- 推流统计（给设置窗口显示实时数据用） ----

        /// <summary>实际帧率。</summary>
        public double Fps { get; set; }

        /// <summary>推流宽度（0 = 还没开始）。</summary>
        public int Width { get; set; }

        /// <summary>推流高度。</summary>
        public int Height { get; set; }

        /// <summary>编码器名称。</summary>
        public string Encoder { get; set; } = "";

        /// <summary>已发送帧数。</summary>
        public long FramesSent { get; set; }

        /// <summary>平板的名字（"小米平板 6S Pro"）—— 不要只给序列号。</summary>
        public string DeviceName { get; set; } = "";

        /// <summary>当前是不是停在 Windows 登录界面（安全桌面）。</summary>
        public bool OnSecureDesktop { get; set; }

        /// <summary>虚拟 HID 驱动是否可用（可用才能点/打安全桌面）。</summary>
        public bool HidAvailable { get; set; }

        /// <summary>
        /// 平板是否**试过**注入输入（一次都没点过 → 无从判断能不能点）。
        /// </summary>
        public bool InjectionTried { get; set; }

        /// <summary>
        /// 输入注入是否**实测生效**（成功过，且成功次数 ≥ 失败次数）。
        ///
        /// ⚠️ 「停在登录界面点不动」那个警告必须看这个，不能只看
        ///    <see cref="OnSecureDesktop"/> —— 后者只是推测。
        ///    实测（2026-12-06）SendInput 在登录界面上照样生效（偏差 1px），
        ///    只看安全桌面会误报「点不动」。
        /// </summary>
        public bool InjectionWorks { get; set; }

        /// <summary>
        /// 当前实际用的链路："usb" / "wifi" / ""（没连）。
        /// 用户最容易困惑的是"我拔了线怎么画面还在"——
        /// 显示出来就清楚了（说明自动切到 WiFi 了）。
        /// </summary>
        public string Transport { get; set; } = "";

        /// <summary>
        /// 链路**是否真的已连接**（平板的 TCP 握手已完成）。
        ///
        /// ⚠️ 为什么不能只看 <see cref="Transport"/>：代理在"等设备接入 / 等平板
        ///    打开 App"时常驻着，<c>Transport</c> 也是空串，界面无法区分
        ///    "没连上"和"正在连"。有了这个字段，「文件传递」窗口就能在发送前
        ///    明确告诉用户"还没连上平板"，而不是让请求默默排队。
        /// </summary>
        public bool LinkConnected { get; set; }

        /// <summary>
        /// 最近一次链路断开的**类别**（"PeerBye" / "PeerClosed" / "NetworkError" /
        /// "ProtocolError" / "LocalShutdown" / "Unknown"）。
        ///
        /// ⚠️ 存成**枚举名**而不是数字：健康文件是给人看的（排查时直接打开读），
        ///    数字还得回去翻代码。界面认不出来就退回 <see cref="DisconnectReason"/>。
        /// </summary>
        public string DisconnectKind { get; set; } = "";

        /// <summary>
        /// 最近一次链路**断开的原因**（底层异常消息，诊断用）。
        ///
        /// ⚠️ 这是给排查用的原文，**不该直接上屏** —— .NET 的
        ///    「Unable to read data from the transport connection: 远程主机强迫关闭了一个现有的连接。」
        ///    在英文界面下会露出中文、在中文界面下会露出英文。界面按
        ///    <see cref="DisconnectKind"/> 取本地化文案，原文只放日志。
        /// </summary>
        public string DisconnectReason { get; set; } = "";

        /// <summary>
        /// 控制台会话（物理屏）当前的显示模式，如 "1920x1080@60Hz"。
        /// 不在控制台会话时为空（那个会话看到的显示器不是物理屏）。
        /// </summary>
        public string DisplayMode { get; set; } = "";

        /// <summary>
        /// 物理屏**可用**的显示模式列表（由显示器 EDID 决定）。
        /// 设置窗口用它填「显示分辨率」下拉框 —— 必须是代理在控制台会话里枚举，
        /// 界面自己（在 RDP 会话里）枚举到的是远程显示适配器，没用。
        /// </summary>
        public List<string> DisplayModes { get; set; } = new();

        /// <summary>
        /// **代理所在会话**里当前实际接着的显示器列表。
        ///
        /// ⚠️ 为什么必须有这个字段（P1）：
        ///    采集发生在代理进程里，而代理是被服务用 SYSTEM 令牌拉进
        ///    **控制台会话**的。Windows 设置窗口通常跑在另一个会话
        ///    （比如 RDP 会话）—— 它自己 `ScreenCapture.ListDisplays()`
        ///    列出来的是 RDP 的远程显示适配器，**不是**采集端真正能用的屏。
        ///    用户选了之后采集端根本找不到那块屏 → 选了不生效。
        ///
        ///    所以显示器列表必须由代理枚举、经这个文件交给界面。
        ///    平板端那条路是对的（协议 DisplayList 本来就来自代理）。
        /// </summary>
        public List<HealthDisplay> Displays { get; set; } = new();

        /// <summary>代理会话当前的显示拓扑（Single / InternalOnly / Clone / Extend）。</summary>
        public string DisplayTopology { get; set; } = "";

        /// <summary>代理会话里是否检测到虚拟显示器驱动（IddCx 等）。</summary>
        public bool HasVirtualDisplay { get; set; }

        /// <summary>代理会话里是否存在尚未点亮/未扩展的显示器。</summary>
        public bool HasInactiveDisplay { get; set; }

        /// <summary>检测到的虚拟显示器名称（若存在）。</summary>
        public string VirtualDisplayName { get; set; } = "";

        /// <summary>
        /// 当前实际用的编码器**是不是硬件编码**。
        ///
        /// ⚠️ 为什么需要这个字段：配置里写着 <c>Encoder: hardware</c> 时，
        ///    硬件编码器**可能根本用不了**（本机实测：Intel QSV 的 MFT 全部返回
        ///    MF_E_TRANSFORM_ASYNC_LOCKED，驱动初始化不了设备），
        ///    程序会**静默退回软件编码器**。用户看「编码器」名字只知道现在用的什么，
        ///    不知道"我明明选了硬件却没用上"—— 所以把这个事实也报出来。
        /// </summary>
        public bool EncoderHardware { get; set; }

        /// <summary>
        /// 广播模式下已连上的副屏平板。
        ///
        /// 界面靠它显示"现在有几块屏在放画面"，
        /// 以及让用户选「把文件发给哪一块」。
        /// </summary>
        public List<Transport.PeerInfo> Peers { get; set; } = new();

        /// <summary>是否开着广播模式。</summary>
        public bool BroadcastMode { get; set; }

        /// <summary>
        /// 「平板发来的文件」实际落在哪个目录。
        ///
        /// ⚠️ 必须由代理报上来，不能让界面自己算 ——
        ///    代理跑在 SYSTEM 身份下（winlogon 令牌），它算出来的 UserProfile
        ///    是 systemprofile；界面进程跑在登录用户下，算出来的是用户的 Downloads。
        ///    两边算的不一样 → 界面「打开接收目录」会打开一个空目录。
        /// </summary>
        public string ReceiveDirectory { get; set; } = "";
    }

    /// <summary>
    /// 代理写健康状态。
    ///
    /// 服务用它判断"控制台会话到底有没有画面"——
    /// 控制台没人登录、也没接显示器时，采集会一直是黑的，
    /// 这时服务可以自动退回交互式会话，而不是让平板一直黑屏。
    ///
    /// 设置窗口也用它显示实时状态（分辨率/帧率/编码器/平板名字）——
    /// 这样即使推流是由**代理**（服务拉起的那个进程）做的，
    /// 窗口里也能看到真实数据，而不是一排"—"。
    /// </summary>
    public static void WriteHealth(int sessionId, bool hasFrames, string note = "",
                                    double fps = 0, int width = 0, int height = 0,
                                    string encoder = "", long framesSent = 0, string deviceName = "",
                                    bool onSecureDesktop = false, bool hidAvailable = false,
                                    string transport = "",
                                    string displayMode = "", List<string>? displayModes = null,
                                    bool encoderHardware = false,
                                    bool injectionTried = false, bool injectionWorks = false,
                                    bool linkConnected = false,
                                    string disconnectKind = "",
                                    string disconnectReason = "",
                                    List<Transport.PeerInfo>? peers = null,
                                    bool broadcastMode = false,
                                    string receiveDirectory = "",
                                     IReadOnlyList<HealthDisplay>? displays = null,
                                     string displayTopology = "",
                                     bool hasVirtualDisplay = false,
                                     bool hasInactiveDisplay = false,
                                     string virtualDisplayName = "")
    {
        try
        {
            Directory.CreateDirectory(OptionsStore.ConfigDirectory);
            var h = new Health
            {
                SessionId = sessionId,
                HasFrames = hasFrames,
                Stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Note = note ?? "",
                Fps = fps,
                Width = width,
                Height = height,
                Encoder = encoder ?? "",
                FramesSent = framesSent,
                DeviceName = deviceName ?? "",
                OnSecureDesktop = onSecureDesktop,
                HidAvailable = hidAvailable,
                InjectionTried = injectionTried,
                InjectionWorks = injectionWorks,
                Transport = transport ?? "",
                LinkConnected = linkConnected,
                DisconnectKind = disconnectKind ?? "",
                DisconnectReason = disconnectReason ?? "",
                DisplayMode = displayMode ?? "",
                DisplayModes = displayModes ?? new List<string>(),
                EncoderHardware = encoderHardware,
                Peers = peers ?? new List<Transport.PeerInfo>(),
                BroadcastMode = broadcastMode,
                ReceiveDirectory = receiveDirectory ?? "",
                Displays = displays?.Select(d => new HealthDisplay
                {
                    Index = d.Index,
                    DeviceName = d.DeviceName ?? "",
                    DeviceString = d.DeviceString ?? "",
                    Left = d.Left,
                    Top = d.Top,
                    Width = d.Width,
                    Height = d.Height,
                    IsPrimary = d.IsPrimary,
                }).ToList() ?? new List<HealthDisplay>(),
                DisplayTopology = displayTopology ?? "",
                HasVirtualDisplay = hasVirtualDisplay,
                HasInactiveDisplay = hasInactiveDisplay,
                VirtualDisplayName = virtualDisplayName ?? "",
            };
            // ⚠️ **原子写**：代理每秒写一次、界面每秒读一次。直接 WriteAllText 的话，
            //    界面有概率读到写了一半的 JSON → 反序列化失败 → _lastHealth 瞬时为 null
            //    → 副屏按钮状态闪一下、"切换超时"误判。先写 .tmp 再改名，改名是原子的。
            string tmp = HealthPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(h, JsonOptions));
            // overwrite:true = MoveFileEx(REPLACE_EXISTING)。目标正被界面读着（没给 share-delete）
            // 时会失败 → 抛到外层 catch，下一秒再写，不会留下坏文件。
            File.Move(tmp, HealthPath, overwrite: true);
        }
        catch { /* 健康文件只是诊断/界面状态，写失败不影响投屏 */ }
    }

    /// <summary>读健康状态；没有或已过期返回 null。</summary>
    public static Health? ReadHealth(int maxAgeMs = 30_000)
    {
        try
        {
            if (!File.Exists(HealthPath)) return null;
            string json = File.ReadAllText(HealthPath);
            var h = JsonSerializer.Deserialize<Health>(json, JsonOptions);
            if (h is null) return null;

            long age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - h.Stamp;
            if (age > maxAgeMs) return null;   // 代理已经不在了，状态作废
            return h;
        }
        catch { return null; }
    }

    // ---------- Ctrl+Alt+Del 请求 ----------

    /// <summary>
    /// 记录一个 Ctrl+Alt+Del 请求，让 Session 0 的服务去发。
    ///
    /// 为什么需要服务来做：
    /// `sas.dll!SendSAS(FALSE)`（发到**物理控制台会话**）
    /// **只允许 Session 0 的 SYSTEM 进程调用** —— TigerVNC 的服务模式就是这么做的。
    /// </summary>
    public static void RequestCtrlAltDel()
    {
        try
        {
            Directory.CreateDirectory(OptionsStore.ConfigDirectory);
            File.WriteAllText(CadRequestPath, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
        }
        catch { /* 忽略 */ }
    }

    /// <summary>读取并清除 Ctrl+Alt+Del 请求；没有请求返回 false。</summary>
    public static bool ConsumeCtrlAltDel()
    {
        try
        {
            if (!File.Exists(CadRequestPath)) return false;
            File.Delete(CadRequestPath);
            return true;
        }
        catch { return false; }
    }

    // ---------- 自动登录配置的清理 ----------

    /// <summary>自动登录配置清理请求的完整路径。</summary>
    public static string AutoLogonCleanupPath =>
        Path.Combine(OptionsStore.ConfigDirectory, AutoLogonCleanupFileName);

    /// <summary>请求服务：登录成功后清掉注册表里的自动登录配置（含明文密码）。</summary>
    public static void RequestAutoLogonCleanup()
    {
        try
        {
            Directory.CreateDirectory(OptionsStore.ConfigDirectory);
            File.WriteAllText(AutoLogonCleanupPath, "1");
        }
        catch { }
    }

    /// <summary>有没有待处理的清理请求。</summary>
    public static bool HasAutoLogonCleanupRequest()
    {
        try { return File.Exists(AutoLogonCleanupPath); }
        catch { return false; }
    }

    /// <summary>
    /// 这个清理请求有多久了（用来做超时兜底）。
    ///
    /// 用途：远程登录**失败**时不能一直留着明文密码 ——
    /// 但也不能因为失败就马上删标记（登录可能只是慢）。
    /// 超时（默认 10 分钟）后无条件清掉注册表里的密码。
    /// </summary>
    public static TimeSpan AutoLogonCleanupAge()
    {
        try
        {
            if (!File.Exists(AutoLogonCleanupPath)) return TimeSpan.Zero;
            return DateTime.UtcNow - File.GetLastWriteTimeUtc(AutoLogonCleanupPath);
        }
        catch { return TimeSpan.Zero; }
    }

    /// <summary>清掉清理请求标记。</summary>
    public static void ClearAutoLogonCleanup()
    {
        try { if (File.Exists(AutoLogonCleanupPath)) File.Delete(AutoLogonCleanupPath); }
        catch { }
    }
}
