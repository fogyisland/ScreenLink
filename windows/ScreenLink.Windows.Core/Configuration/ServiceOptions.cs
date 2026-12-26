using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenLink.Windows.Core.Configuration;

/// <summary>
/// 服务 / 代理的共享配置文件（%ProgramData%\ScreenLink\screenlink.json）。
/// </summary>
public sealed class ServiceOptions
{
    /// <summary>配置文件名。</summary>
    public const string FileName = "screenlink.json";

    /// <summary>是否启用投屏。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 采集源：
    ///   session0  = **Session 0（服务会话）的桌面** —— 默认
    ///   screen    = 当前交互式会话的整个桌面（跨会话代理模式）
    ///   window    = 指定窗口
    ///   region    = 自定义区域
    ///
    /// 默认 session0 的原因：
    ///   目标程序本身就以服务运行在 Session 0，
    ///   服务进程天然就在 Session 0，不需要跨会话，
    ///   直接把采集线程绑到 WinSta0\Default 就能抓到画面。
    ///
    /// 注意：Session 0 没有物理显示器输出（无 DWM），
    ///   - DXGI Desktop Duplication 在这里不可用，只能用 GDI 采集；
    ///   - 虚拟桌面分辨率被限制为 1024×768（没有真实显示器）；
    ///   - 目标程序必须**自己**切到 WinSta0\Default（见 DemoWindow 的做法），
    ///     否则它的窗口在 Service-0x0-xxx$ 窗口站上，这里看不到。
    ///
    /// 想投"用户正在用的桌面"（而不是服务界面）时，把 Source 改成 screen，
    /// 此时会由服务在交互式会话里拉起代理进程去采集。
    /// </summary>
    public string Source { get; set; } = "session0";


    /// <summary>
    /// session0 模式下要抓的窗口标题（子串匹配，留空 = 抓整个 Session 0 桌面）。
    /// </summary>
    public string Session0WindowTitle { get; set; } = "";

    /// <summary>
    /// 采集代理（Agent）跑在哪个会话：
    ///
    ///   console = **物理控制台会话**（默认，TigerVNC / RealVNC 服务模式的行为）
    ///             显示的是物理显示器上正在显示的内容，
    ///             **不显示 RDP 远程桌面的内容**。
    ///             典型场景：人不在工位、远程连上这台机器时，
    ///             平板上看到的是工位上那台机器的屏幕，而不是远程桌面。
    ///
    ///   auto    = 当前活动的交互式会话（人正在用的那个）。
    ///             远程连入时通常就是 RDP 会话 → 平板上会看到远程桌面本身。
    ///
    /// 说明：服务在 Session 0 打开 "WinSta0" 拿到的是 **Session 0 自己的**
    /// WinSta0（虚拟屏 1024×768），并不是控制台会话的那个
    /// （控制台会话的窗口站也叫 "WinSta0"，但在别的会话里）。
    /// 要抓到控制台会话的桌面，只能把采集进程放进那个会话里跑 ——
    /// 这正是 TigerVNC 的做法（服务拉起一个进程到控制台会话里采集）。
    /// </summary>
    public string AgentSession { get; set; } = "console";

    /// <summary>
    /// 锁定采集会话，**绝不切到远程桌面**。
    ///
    /// 配合 `AgentSession: "console"` 一起用，语义就是：
    /// **平板上永远是物理控制台的画面，绝不会变成 RDP 远程桌面的内容。**
    ///
    /// 开了之后：
    ///   * 平板端的"切换会话"请求被忽略（画面永远停在控制台会话）；
    ///   * 控制台会话采不到画面时**不会**自动退回交互式会话
    ///     （否则画面会悄悄跑到 RDP 会话上去 —— 那正是要避免的）；
    ///   * 投给平板的会话列表里只有控制台这一个会话（平板不再显示切换入口）。
    /// </summary>
    public bool LockSession { get; set; } = true;

    /// <summary>
    /// 控制台会话**没有画面**时，自动发一次 Ctrl+Alt+Del 把登录界面唤出来。
    ///
    /// 场景：工位机器没人登录 → 控制台会话不渲染任何东西 → 采集不到画面，
    /// 平板上就是一片黑。发一次 CAD 之后，控制台会切到登录界面
    /// （有画面了），平板上就能看到并操作 —— 插上 USB 就有东西看。
    ///
    /// 注意：只在**物理控制台会话**里生效（别的会话不打扰）。
    /// </summary>
    public bool AutoWakeConsole { get; set; } = true;

    /// <summary>
    /// Agent 采集时附着到哪个桌面：
    ///
    ///   input   = **输入桌面**（物理屏幕当前正在显示的内容；
    ///             控制台被锁定时就是 Winlogon 锁屏）
    ///   default = 会话默认桌面 WinSta0\Default
    ///             （控制台被锁定时是用户桌面**最后一帧画面**）
    ///
    /// 默认 input —— 和 TigerVNC 一致：投"屏幕上现在是什么"。
    /// </summary>
    public string CaptureDesktop { get; set; } = "input";


    /// <summary>目标窗口标题（子串匹配，大小写不敏感）。</summary>
    public string WindowTitle { get; set; } = "";

    /// <summary>
    /// 采集源 = "display" 时要采集哪块显示器。
    ///
    /// 序号（EnumDisplayDevices 的序号）：0 起。
    /// 留空 = 自动选"已连接的第一块"（再优先主显示器）。
    /// </summary>
    public int DisplayIndex { get; set; } = -1;

    /// <summary>
    /// 按名字指定显示器（子串匹配，忽略大小写）。
    /// 可以是设备名（"\\.\DISPLAY1"）或友好名（"Generic PnP Monitor"）。
    /// 装了虚拟显示器驱动之后，用它就能锁定那块虚拟屏。
    /// </summary>
    public string DisplayName { get; set; } = "";

    /// <summary>采集区域（source = region 时使用）。</summary>
    public RegionOptions Region { get; set; } = new();

    /// <summary>推流帧率。</summary>
    public int Fps { get; set; } = 60;

    /// <summary>
    /// 目标码率（bps）。
    ///
    /// ⚠️ 这是**设定值**，不是保证值 —— 微软软件 H.264 编码器不实现 ICodecAPI，
    /// 码率只能通过媒体类型属性 `MF_MT_AVG_BITRATE` 表达，
    /// 而它默认是**变码率**：画面简单（静态桌面）时实际码率远低于设定值，
    /// 画面剧烈变化（滚动、视频）时才接近设定值。
    ///
    /// 所以判断画质要看日志里的「实测码率」，不要看配置值。
    /// 走 USB（adb forward）带宽足够，20~30 Mbps 没有压力。
    /// </summary>
    public int Bitrate { get; set; } = 24_000_000;

    /// <summary>
    /// 预锐化强度（0 = 关闭，建议 0.4 ~ 0.8）。
    ///
    /// 画面"不精细"的**主因不是码率**，而是平板端把 1920×1072 的画面
    /// 放大到 3048 宽（1.6×）时做的插值 —— 插值本身就是一次模糊，
    /// 文字边缘被抹平了。加多少码率都救不回来。
    ///
    /// 所以在**编码之前**先锐化一次（unsharp mask），把边缘提前"顶回来"，
    /// 抵消平板端那次插值带来的模糊。这是缩放的标准做法。
    ///
    /// 只锐化亮度平面，色度不动（色度锐化只会放大色块噪点）。
    /// </summary>
    public double Sharpen { get; set; } = 0.6;

    /// <summary>
    /// 最大推流宽度（0 = 不限）。
    ///
    /// 默认 2560：够覆盖 2K 工位机（2560×1440），也不会把 4K 屏
    /// 整块硬塞进软件编码器（编码耗时随像素数线性涨）。
    ///
    /// ⚠️ 注意：**分辨率上限不是"清晰度"的关键**。
    /// 上限只决定"最多推多少像素"，真正推多少取决于**源桌面本身的分辨率**
    /// —— 源是 1920×1080，推 2560 也不会多出一个像素的细节（采集端不放大）。
    /// 想要更清晰只有两条路：换更高分辨率的源，或者在平板上用「1:1」显示。
    /// </summary>
    public int MaxWidth { get; set; } = 2560;

    /// <summary>最大推流高度（0 = 不限）。默认 1440（覆盖 2K 竖屏）。</summary>
    public int MaxHeight { get; set; } = 1440;

    /// <summary>
    /// 强制把**控制台会话（物理屏）**切到这个显示模式，格式 <c>宽x高@Hz</c>（如 <c>2560x1440@30</c>）。
    /// 留空 = 不接管，保持系统当前模式。
    ///
    /// 为什么需要
    /// ----------
    /// 「原始分辨率」的上限就是 **Windows 桌面有多少像素**。
    /// 平板是 3048×2032，物理屏只有 1920×1080 时，1:1 模式只能显示 1920×1072（占屏宽 63%）。
    ///
    /// ⚠️ 只能由**跑在控制台会话里的代理**来切：
    ///   * 我们自己的 RDP 会话里切的是"远程显示适配器"，跟物理屏无关；
    ///   * 服务在 Session 0 里没有桌面，也切不了。
    ///
    /// ⚠️ 可选模式由**显示器 EDID** 决定 —— EDID 里没有的模式，
    ///    这里填了也切不过去（会报"模式不在可用列表里"）。
    ///    要加模式得先改 EDID（见 tools/add-custom-resolution.ps1）。
    /// </summary>
    public string DisplayMode { get; set; } = "";

    /// <summary>是否回传触摸到 Windows。</summary>
    public bool TouchReturn { get; set; } = true;

    /// <summary>
    /// 用哪个 H.264 编码器：
    ///
    /// | 值 | 含义 |
    /// |---|---|
    /// | `software`（默认） | 微软软件编码器 —— 实测最稳，但**不实现 ICodecAPI**，码率/QP/GOP 调不了 |
    /// | `hardware` | 优先硬件编码器（Intel QSV / NVIDIA NVENC / AMD AMF）—— 它们都实现 ICodecAPI，画质和可控性都好得多；没有就退回软件 |
    /// | `auto` | 软件优先，失败再试硬件（= software 的行为，留着做兼容） |
    ///
    /// ⚠️ 实测（Intel N150 工位机）：系统里有 8 个"硬件编码器"MFT，
    ///    但**没有一个支持 H.264** —— 能用的只有微软软件编码器。
    ///    所以这台机器上「硬件编码器」是选不上的。
    ///    换一台带核显/独显的桌面机就能用上，画质会明显更好。
    /// </summary>
    public string Encoder { get; set; } = "software";

    /// <summary>
    /// 码率控制方式（**只有编码器支持 ICodecAPI 时才生效**）：
    /// `icq`（质量优先，默认）/ `cbr`（恒定码率）/ `vbr`。
    /// </summary>
    public string RateControl { get; set; } = "icq";

    /// <summary>ICQ 质量值（1~51，越小越清晰）。只在 ICodecAPI 可用时生效。</summary>
    public int EncoderQuality { get; set; } = 22;

    /// <summary>GOP 长度（关键帧间隔，帧数）。只在 ICodecAPI 可用时生效。</summary>
    public int GopLength { get; set; } = 60;

    /// <summary>
    /// 采集线程数（1~4）。
    ///
    /// 读屏（BitBlt）是整个链路上最贵的一步（1920×1080 要 33 ms），
    /// 实测**两个线程并行**能把读屏摊薄（每帧摊到 17 ms），
    /// 于是用多个线程**错开时间**各读各的，就能把帧率提上去。
    ///
    /// 实测（Intel N150，控制台停在登录界面，1920×1080）：
    ///
    /// | 线程数 | 实测帧率 |
    /// |---|---|
    /// | 1 | 20~24 fps |
    /// | **2** | **24~26 fps**（默认） |
    /// | 3 | 23~24 fps（反而略降 —— 三个线程抢内存带宽） |
    ///
    /// ⚠️ 帧率还取决于**画面是不是静止的**：读屏耗时在 32~92 ms 之间波动，
    ///    这是"闪"的根源。
    /// </summary>
    public int CaptureThreads { get; set; } = 2;

    /// <summary>
    /// 输入注入方式。
    ///
    /// * <c>auto</c>（默认）—— 装了虚拟 HID 驱动就用驱动（能打进安全桌面），
    ///   没装就用 SendInput。**没装驱动完全不影响正常使用。**
    /// * <c>sendinput</c> —— 强制只用 SendInput（现有方式，不需要任何驱动）。
    /// * <c>virtualhid</c> —— 强制只用虚拟 HID 驱动（驱动不可用时降级并记日志）。
    /// </summary>
    public string InputMethod { get; set; } = "auto";

    /// <summary>
    /// 用什么链路连平板：
    ///
    /// | 值 | 含义 |
    /// |---|---|
    /// | `auto`（默认） | 插着 USB 就走 adb 隧道，没插就走 WiFi —— 拔线自动切，不用改设置 |
    /// | `usb` | 只用 USB（adb forward），没插线就等着 |
    /// | `wifi` | 只用网络（WiFi / 有线），完全不碰 adb |
    ///
    /// 两种模式的**协议完全一样**：都是平板在 50000 端口 listen、
    /// Windows 作为 TCP 客户端连过去。区别只在"连哪个地址"：
    ///   * usb  → 127.0.0.1:&lt;adb 分配的本地端口&gt;
    ///   * wifi → 平板在局域网里的 IP:50000
    ///
    /// 所以 WiFi 模式下平板端**不需要** adb、不需要 USB 调试，
    /// 只要和 Windows 在同一个局域网里就行。
    /// </summary>
    public string LinkMode { get; set; } = "auto";

    /// <summary>
    /// WiFi 模式下平板的地址（IP 或主机名）。留空 = 自动发现。
    ///
    /// 自动发现走 UDP 广播（见 <see cref="DiscoveryPort"/>）：
    /// Windows 广播一个探测包，平板收到后回自己的名字和端口。
    /// 路由器开了"客户端隔离"或者跨网段时广播收不到，
    /// 这时在这里手填平板的 IP（平板上「设置 → 关于」里能看到）。
    /// </summary>
    public string WifiHost { get; set; } = "";

    /// <summary>
    /// ScreenLink 的**协议端口**（默认 50000）。
    ///
    /// ⚠️ 为什么默认 50000 而不是 5000：50000 是最常见的"随便挑一个"端口，
    /// 平板 / 电脑上跑着别的软件（本地调试服务、模拟器、某些国产软件的
    /// "更新服务"…）占用它的概率不低。而占用之后的现象是
    /// **连不上**（电脑端日志：「无法在 50000 端口监听平板连入」）。
    /// 50000 这种高位端口几乎不会撞车。
    ///
    /// 这个端口用于**所有**方向：
    ///   * 平板 listen（WiFi 模式下电脑连过去）；
    ///   * 电脑 listen（平板主动连过来）；
    ///   * 电脑拨号时连平板的端口；
    ///   * `adb forward` 隧道的**目标**端口（平板侧那个）。
    ///
    /// ⚠️ 改这个值的话，**平板端必须一致**
    ///    （安卓端 `com.screenlink.android.protocol.ProtocolPorts.TCP`）——
    ///    两端没有共享代码，只能靠默认值对齐。
    /// </summary>
    public int Port { get; set; } = 50000;

    /// <summary>
    /// 【旧字段】WiFi 模式下平板监听的端口。
    ///
    /// ⚠️ 现在统一用 <see cref="Port"/>（所有方向共用一个端口）。
    ///    这个字段只为兼容旧配置文件保留，**不再生效**：
    ///    读进来就被忽略，也不再写回配置文件（JsonIgnore）。
    /// </summary>
    [Obsolete("请用 Port（所有方向共用一个端口）")]
    [JsonIgnore]
    public int WifiPort { get; set; } = 50000;

    /// <summary>
    /// 局域网自动发现用的 UDP 端口（默认 50001）。
    ///
    /// 平板在这个端口上监听探测包并回包；Windows 广播过去收回应。
    /// 改这个值的话两边必须一致（一般不需要改）。
    /// </summary>
    public int DiscoveryPort { get; set; } = 50001;

    /// <summary>
    /// WiFi 模式下最多等多久找平板（毫秒，默认 3000）。
    ///
    /// 太短会在平板休眠刚醒时找不到；太长会让"没开机"的情况下
    /// 每轮重试都卡住这么久。
    /// </summary>
    public int DiscoveryTimeoutMs { get; set; } = 3000;

    /// <summary>
    /// 是否**广播到局域网里的所有平板**。
    ///
    /// 关（默认）= 只连一台平板（现有行为，全功能）。
    /// 开 = 主平板之外，把局域网里其它平板也接进来当"镜像副屏"：
    /// 所有平板显示**同一个画面**（同一个显示器、同一个 Windows 会话），
    /// 触摸回传也都注入同一个桌面 —— 这正是"多块副屏"的用法。
    ///
    /// ⚠️ 只在 **WiFi 模式**下有意义：USB 一根线只能接一台平板。
    ///    所以 USB / auto 模式下这个开关会被忽略。
    ///
    /// 代价：
    ///   * 局域网带宽 = 台数 × 码率（6 Mbps × 5 台 = 30 Mbps，WiFi 吃得消）；
    ///   * **CPU 不会乘以台数** —— 采集和编码只有一份，发给 N 台只是多几次 socket 写。
    /// </summary>
    public bool BroadcastMode { get; set; } = false;

    /// <summary>
    /// 广播模式下最多接几台平板（0 = 不限）。
    ///
    /// 限个数的意义：教室里 30 台平板全接上，网卡会被打满，
    /// 而且每一帧都要 N 次 socket 写。默认给个保守值。
    /// </summary>
    public int BroadcastMaxPeers { get; set; } = 8;

    /// <summary>
    /// 允许**平板浏览的共享目录**（PC → 平板方向的文件浏览）。
    ///
    /// 每条是一个绝对路径（如 `D:\电影`）。空列表 = 这个功能关闭（默认）。
    /// 平板端只会看到这些目录，**看不到盘符列表、也出不了这些目录**
    /// （`..` 已被协议层拒掉，这里再做一次规范化比对）。
    ///
    /// ⚠️ 为什么不做「整个磁盘」：平板能读 C:\Windows\System32\config 这种东西
    ///    没有任何好处，而泄露代价很大。共享目录由用户在 PC 上显式指定，
    ///    语义清晰（"我把这个文件夹给你看"），也不需要额外的权限模型。
    /// </summary>
    public List<string> SharedFolders { get; set; } = new();

    /// <summary>是否由服务自动在交互式会话中拉起代理。</summary>
    public bool AutoLaunchAgent { get; set; } = true;

    /// <summary>代理可执行文件路径（留空则用同目录的 ScreenLink.Agent.exe）。</summary>
    public string AgentPath { get; set; } = "";

    /// <summary>
    /// 「设置 + 日志」窗口（ScreenLink.Windows.exe）的路径。
    /// 留空则用代理同目录下的 ScreenLink.Windows.exe。
    /// </summary>
    public string ControlPanelPath { get; set; } = "";

    /// <summary>日志目录（留空则用 %ProgramData%\ScreenLink\logs）。</summary>
    public string LogDirectory { get; set; } = "";

    /// <summary>
    /// 是否在 Session 0 的 WinSta0\\Default 上创建一个演示窗口。
    /// 用来验证 Session 0 采集链路（目标程序也必须这样切桌面才抓得到）。
    /// </summary>
    public bool ShowDemoWindow { get; set; } = false;

    /// <summary>Android 端包名。</summary>
    public string AndroidPackage { get; set; } = "com.screenlink.android";

    /// <summary>Android 端主 Activity。</summary>
    public string AndroidActivity { get; set; } = "com.screenlink.android.MainActivity";

    /// <summary>
    /// 只连这台 USB 设备（adb 序列号，如 <c>"30481af8"</c>）。空 = 自动选第一台。
    ///
    /// 托盘右键「连接到」里点了某台 USB 平板时写的就是它：
    /// 代理的监督循环每轮都读 <c>runner.Serial</c>，空 = 拿 adb 列表的第一台。
    ///
    /// ⚠️ 序列号带冒号的是 adb 网络设备（<c>192.168.1.5:5555</c>）——
    /// 别用 <c>Split(':')</c> 之类去切它（见 AdbTunnel 里转发清理踩过的坑）。
    /// </summary>
    public string AndroidSerial { get; set; } = "";

    /// <summary>
    /// 副屏（虚拟显示器）用哪个分辨率。
    ///
    /// | 值 | 含义 |
    /// |---|---|
    /// | 空 | 不管它（保持驱动当前支持的分辨率） |
    /// | `auto` | **跟随平板**：用平板自己的原生分辨率（3048×2032 → 平板上 1:1 像素） |
    /// | `1920x1080` 等 | 指定分辨率（`宽x高`，可带 `@刷新率`） |
    ///
    /// 默认 **1920x1080**：这是"流畅 + 清晰"的平衡点 —— 采集便宜（40+ fps），
    /// 而平板在源比屏幕小时会自动按 **1:1 原始像素**显示（不放大 → 字是锐的）。
    /// 想让副屏铺满平板又不在乎放大（发虚），可以选 auto / 更大分辨率。
    ///
    /// ⚠️ 副屏的分辨率**决定了画面的清晰度上限**：平板是 3048×2032，
    /// 副屏只给 1920×1080 的话，铺满显示就是放大 1.09 倍，怎么调码率都还是糊。
    ///
    /// 代价：分辨率越高，DXGI 采集（整块输出拷贝）越慢，帧率会掉
    /// （实测 1920×1080 → 40 fps，2060×1600 → 22 fps，3048×2032 → 24 fps）。
    /// </summary>
    public string SecondaryResolution { get; set; } = "1920x1080";

    /// <summary>
    /// 副屏的**稳定标识**（DeviceId，例如 <c>Root\MttVDD</c>）。
    ///
    /// ⚠️ 为什么不能只记设备名：虚拟屏的设备节点重启之后，设备名会变
    /// （实测 <c>\\.\DISPLAY10</c> → <c>\\.\DISPLAY11</c>），
    /// 而 DeviceId 一直不变 —— 认副屏必须认它，否则每次改分辨率都会"找不到那块屏"。
    /// </summary>
    public string DisplayId { get; set; } = "";

    // ------------------------------------------------------------------
    // 配对认证（协议 v2，见 docs/PAIRING-PLAN.md §6）
    // ------------------------------------------------------------------

    /// <summary>
    /// 配对码（6 位数字字符串，如 <c>"482913"</c>）。
    ///
    /// 平板**第一次**用网络（WiFi）连接这台电脑时要手输一次，之后记住派生的密钥。
    /// USB（adb forward）连接不需要配对码 —— 那条路只走 127.0.0.1。
    ///
    /// 空 = 还没生成 → <see cref="OptionsStore.Load"/> 会生成一个并立刻写回。
    /// 用户在界面上点「重新生成」时改的就是它（旧密钥全部作废）。
    /// </summary>
    public string PairingCode { get; set; } = "";

    /// <summary>
    /// 本机标识（32 位十六进制 = 16 字节，如 <c>"9F3C…"</c>）。
    ///
    /// 两个作用：
    /// 1. **进 PBKDF2 的 salt** —— 同一串配对码在不同电脑上派生出不同密钥，
    ///    一台电脑的配对码泄露不连累其它电脑；
    /// 2. **握手时告诉平板"这是哪台电脑"** —— 平板按它存"已配对的电脑"。
    ///
    /// ⚠️ **绝不能变**：变了之后所有平板的配对记录都会失效（要重新输码）。
    ///    所以只在**为空**时生成，之后永远读回磁盘上那个值。
    /// </summary>
    public string DeviceId { get; set; } = "";
}

/// <summary>采集区域配置。</summary>
public sealed class RegionOptions
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 720;
}

/// <summary>配置读写。服务与代理共用同一个文件。</summary>
public static class OptionsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>配置目录：%ProgramData%\Screenlink（可用 SCREENLINK_CONFIG_DIR 覆盖）。</summary>
    public static string ConfigDirectory =>
        Environment.GetEnvironmentVariable("SCREENLINK_CONFIG_DIR")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ScreenLink");

    /// <summary>配置文件完整路径。</summary>
    public static string ConfigPath => Path.Combine(ConfigDirectory, ServiceOptions.FileName);

    /// <summary>
    /// 读取配置；文件不存在时返回默认配置并落盘。
    ///
    /// 顺带保证配对凭据（<see cref="ServiceOptions.PairingCode"/> /
    /// <see cref="ServiceOptions.DeviceId"/>）存在 —— 缺了就生成并**立刻写回**。
    ///
    /// ⚠️ **损坏的配置文件绝不能静默地变成"全默认"**（实测踩过，代价很高）：
    ///
    ///   有次手工编辑配置时没截断文件（内容变短了 → 尾部残留旧字符），
    ///   JSON 变成不合法的。下一次 <c>Load()</c> 解析失败 → 走原来的
    ///   <c>catch { new ServiceOptions() }</c> → `EnsurePairingCredentials`
    ///   生成新配对码 → <c>TrySave</c> 把**整份用户配置覆盖成默认值**：
    ///   采集源、画质、共享目录、配对码、deviceId 全没了
    ///   （配对码一变，所有平板都要重新配对）。
    ///   而且**没有任何一条日志**说明"配置坏了、已被重置" ——
    ///   用户看到的是"程序开始用另一个显示器 / 平板连不上了"。
    ///
    /// 现在的做法：
    ///   1. 解析失败 → 先把坏文件**改名备份**（<c>screenlink.json.bad-时间戳</c>）；
    ///   2. 尽最大努力**抢救配对凭据**（正则从原文里抓
    ///      PairingCode / DeviceId，它们是纯 ASCII，坏掉的 JSON 里也还在）；
    ///   3. 写一条 <see cref="LoadWarning"/>，让服务/代理/界面都能把它记进日志；
    ///   4. 只有在**真正没有配置文件**时才用默认值（那是首次启动，正常）。
    /// </summary>
    public static ServiceOptions Load() => LoadCore(allowPairingWriteBack: true);

    /// <summary>
    /// 读配置的主体。
    ///
    /// <paramref name="allowPairingWriteBack"/> = 是否允许"缺配对凭据时把这两个字段写回磁盘"。
    /// ⚠️ **TryUpdate 内部必须传 false** —— 它本来就会再调一次 Load，
    ///    如果那次 Load 又触发写回、而写回又调 TryUpdate → **无限递归 → 爆栈**，
    ///    症状是"全新安装后配置目录里只有 config.lock，screenlink.json 永远不出现"
    ///    （2026-12-25 实测踩过）。
    /// </summary>
    private static ServiceOptions LoadCore(bool allowPairingWriteBack)
    {
        ServiceOptions result;
        bool recovered = false;
        bool encryptedWithoutKey = false;

        // 每次 Load 重新算：上一次的警告不能泄漏到这一次（同一个进程里
        // 服务/代理会多次 Load，测试也会连续 Load）。
        LoadWarning = "";
        LastLoadSucceeded = true;

        try
        {
            if (File.Exists(ConfigPath))
            {
                if (ConfigCrypto.IsEncryptedFile(ConfigPath))
                {
                    // 锁启用：配置是加密的。
                    //   · 界面：解锁后进程里就有会话密钥 → 直接解密；
                    //   · 服务/代理（SYSTEM）：拿机器包装的密钥（见 ServiceKeyStore）。
                    byte[]? key = _sessionKey ?? ServiceKeyStore.TryLoadKey();
                    if (key is null)
                    {
                        // 没有密钥 = 还没解锁（或服务还没拿到交接的密钥）。
                        //   此时**不能**当成"配置损坏"去重置 —— 那会把用户设置全清了。
                        LoadWarning = "配置文件已加密，但当前进程没有密钥（界面需要解锁；服务需要拿到交接密钥）";
                        encryptedWithoutKey = true;
                        result = new ServiceOptions();
                    }
                    else
                    {
                        try
                        {
                            byte[] plain = ConfigCrypto.DecryptFromFile(ConfigPath, key);
                            string json = Encoding.UTF8.GetString(plain);
                            result = JsonSerializer.Deserialize<ServiceOptions>(json, JsonOptions)
                                     ?? throw new JsonException("反序列化得到 null");
                        }
                        catch (Exception ex)
                        {
                            // ⚠️⚠️ 解不开**不等于**文件坏了 —— 可能是密钥不对
                            //    （用户换了密码 / 换了账户）或文件被改过。
                            //    以前这里会掉进下面的"损坏恢复"分支：
                            //    把用户的配置**改名备份**然后用默认值覆盖 ——
                            //    配对码和 deviceId 全丢，所有平板都得重新配对。
                            //    现在：只记警告，**一个字节都不动磁盘上的文件**。
                            LoadWarning =
                                $"配置文件已加密，但解密失败（{ex.GetType().Name}）—— " +
                                "文件原样保留（密钥不匹配或文件被改过）";
                            encryptedWithoutKey = true;
                            result = new ServiceOptions();
                        }
                    }
                }
                else
                {
                    string json = ReadAllTextShared(ConfigPath);
                    result = JsonSerializer.Deserialize<ServiceOptions>(json, JsonOptions)
                             ?? throw new JsonException("反序列化得到 null");
                }
            }
            else
            {
                // 首次启动：没有文件是正常的，用默认值并落盘。
                result = new ServiceOptions();
            }
        }
        catch (JsonException ex)
        {
            // ---- 真的解析不出来了：备份 + 抢救 + 重置 ----
            result = RecoverFromCorruptConfig(ex);
            recovered = true;
        }
        catch (Exception ex)
        {
            // ⚠️ I/O 层面的错误（共享冲突、权限、磁盘满……）**不能**当成"配置坏了"：
            //    重置 = 把用户的设置全清掉。宁可这一轮用默认值继续跑，
            //    也不能动用户的文件。
            LoadWarning = $"读取配置文件失败（{ex.GetType().Name}）：{ex.Message} —— 文件原样保留";
            encryptedWithoutKey = true;   // 同样**不要**写回
            result = new ServiceOptions();
        }

        // ⚠️ 配对凭据必须**落盘**：服务、代理、界面是三个进程，
        //    各自 Load 一次。只在内存里生成的话，代理算出来的 K 和界面上显示的
        //    配对码不是同一个 —— 用户按界面上的码输入永远对不上，而且没有任何
        //    报错能指出"你们看到的不是同一个码"（这种 bug 极难排查）。
        //
        // ⚠️ 从损坏配置恢复时**必须无条件写回**：否则目录里只剩一个 .bad 备份、
        //    没有当前配置 —— 用户看到"设置全丢了"，而下次启动又会当成首次启动
        //    再生成一套默认值（配对码还得再变一次）。
        //
        // ⚠️⚠️ **加密但拿不到密钥**时**绝不能写回**：
        //    这一轮拿到的是一份"空默认值"，写回去就等于
        //    把用户的加密配置用默认值覆盖（= 清空设置 + 毁掉加密）。
        if (!encryptedWithoutKey)
        {
            if (recovered)
            {
                // 配置确实损坏 → 用默认值整体恢复（**有意为之**）
                TrySave(result);
            }
            else if (EnsurePairingCredentials(result))
            {
                // ⚠️⚠️ **只是缺配对凭据 → 只写这两个字段**（2026-12-25 修）
                //
                // 以前这里是 `TrySave(result)` —— 把**整份内存配置**写回磁盘。
                // 只要这一次 Load 拿到的是一份偏旧的内容（进程启动时缓存的、
                // 或刚被别的进程改过的），用户的帧率/分辨率/锐化就全被盖回去。
                // （实测两次：代理的副屏同步、装完设好配置后 30 秒内被写回默认值。）
                //
                // ⚠️⚠️ 这里**不能走 TryUpdate** —— TryUpdate 内部会再 Load 一次，
                //    而那次 Load 又会走到这里 → **无限递归 → 爆栈**，
                //    症状：全新安装后 screenlink.json 永远建不出来（只剩 config.lock）。
                //    （2026-12-25 实测踩过：审计日志里出现十几条连续写入 = 递归。）
                //
                // 所以：**在锁内重新读一次原始文件**（不触发回写），只合并这两个字段。
                if (allowPairingWriteBack)
                {
                    try
                    {
                        using var guard = AcquireConfigWriteLock();
                        var cur = LoadCore(allowPairingWriteBack: false);
                        cur.PairingCode = result.PairingCode;
                        cur.DeviceId = result.DeviceId;
                        TrySaveCore(cur);
                    }
                    catch { }
                }
            }
        }

        // ⚠️ "读不到配置"的两种情况都要标出来（返回的是空默认值，不是真配置）：
        //    · 配置已加密但本进程没有密钥；
        //    · 读文件时出了 I/O 错误。
        LastLoadSucceeded = !encryptedWithoutKey;

        return result;
    }

    /// <summary>
    /// 上一次 <see cref="Load"/> 是否**真的读到了配置**。
    ///
    /// <para>false = 返回的是一份"空默认值"（配置已加密但本进程没有密钥 /
    /// 或者读文件时出了 I/O 错误）。<b>调用方绝不能把它当成真实配置</b> ——
    /// 拿去和"上一份配置"比差异，就会把默认值当成用户的修改应用下去
    /// （实测症状：代理把采集源从"screen"改回默认的"session0"）。</para>
    /// </summary>
    public static bool LastLoadSucceeded { get; private set; } = true;

    /// <summary>
    /// 上一次 <see cref="Load"/> 是否从**损坏的配置文件**里恢复。
    ///
    /// 非空表示有内容被丢弃（原文已备份到 <c>screenlink.json.bad-*</c>），
    /// 调用方（服务 / 代理 / 界面）应该把它写进日志 —— 否则用户
    /// 只会看到"设置全变了"而找不到原因。
    /// </summary>
    public static string LoadWarning { get; private set; } = "";

    /// <summary>
    /// 配置文件损坏时的恢复：备份原文件 → 尽量抢救配对凭据 → 返回默认配置。
    /// </summary>
    private static ServiceOptions RecoverFromCorruptConfig(Exception ex)
    {
        var result = new ServiceOptions();
        var notes = new System.Text.StringBuilder();
        notes.Append("配置文件损坏，已恢复默认设置（").Append(ex.GetType().Name);

        string backupPath = "";
        string raw = "";

        // ① 先读原文（用于抢救凭据），再改名备份。
        try { raw = ReadAllTextShared(ConfigPath); } catch { }

        try
        {
            backupPath = ConfigPath + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            File.Move(ConfigPath, backupPath, overwrite: true);
            notes.Append("；原文件已备份为 ").Append(Path.GetFileName(backupPath));
        }
        catch (Exception moveEx)
        {
            notes.Append("；备份失败（").Append(moveEx.GetType().Name).Append("）");
        }

        // ② 抢救配对凭据：它们是纯 ASCII 的固定格式，即使 JSON 结构坏了
        //    也基本都还在原文里。救回来就不用让所有平板重新配对。
        if (raw.Length > 0)
        {
            var code = FindStringField(raw, "PairingCode");
            if (code is not null && Protocol.LinkAuth.IsValidCode(code))
            {
                result.PairingCode = code;
                notes.Append("；已抢救配对码");
            }

            var devId = FindStringField(raw, "DeviceId");
            if (devId is not null && Protocol.LinkAuth.FromHex(devId, Protocol.LinkAuth.DeviceIdSize) is not null)
            {
                result.DeviceId = devId;
                notes.Append("；已抢救 deviceId");
            }
        }

        notes.Append("）");
        LoadWarning = notes.ToString();
        return result;
    }

    /// <summary>
    /// 从**可能不合法**的 JSON 原文里抓一个字符串字段的值。
    ///
    /// 只用于抢救 <c>PairingCode</c> / <c>DeviceId</c> 这种"格式固定、
    /// 内容简单"的字段 —— 不试图实现一个宽容解析器（那会把坏数据读成怪值）。
    /// </summary>
    private static string? FindStringField(string raw, string name)
    {
        try
        {
            // 形如 "PairingCode": "123456"  /  "DeviceId" : "ABCD..."
            var m = System.Text.RegularExpressions.Regex.Match(
                raw,
                "\"" + System.Text.RegularExpressions.Regex.Escape(name) + "\"\\s*:\\s*\"([^\"]*)\"",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            string v = m.Groups[1].Value.Trim();
            return v.Length > 0 ? v : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 补齐缺失 / 损坏的配对凭据，返回是否改动过（改动过就要写回磁盘）。
    ///
    /// * **配对码**缺失（老配置里没有这个字段）→ 生成一个 6 位数字；
    /// * **deviceId** 缺失或不是 32 位十六进制 → 生成 16 字节随机数。
    ///
    /// ⚠️ deviceId 一旦有了就**绝不重新生成**：它是平板"已配对电脑"记录的键，
    ///    变了等于所有平板都要重新输码。只有空 / 坏掉（手工改错了 JSON）才补。
    /// </summary>
    private static bool EnsurePairingCredentials(ServiceOptions options)
    {
        bool changed = false;

        if (!Protocol.LinkAuth.IsValidCode(options.PairingCode))
        {
            options.PairingCode = Protocol.LinkAuth.NewPairingCode();
            changed = true;
        }

        if (Protocol.LinkAuth.FromHex(options.DeviceId, Protocol.LinkAuth.DeviceIdSize) is null)
        {
            options.DeviceId = Protocol.LinkAuth.ToHex(Protocol.LinkAuth.NewDeviceId());
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// 保存配置。
    ///
    /// ⚠️ **原子写**（先写 .tmp 再改名）：直接 <c>File.WriteAllText</c> 的话，
    ///    写到一半断电 / 进程被杀 / 磁盘满，就会留下一个**半个 JSON** 的文件 ——
    ///    下次启动解析失败，用户丢掉全部设置（见 <see cref="Load"/> 的说明）。
    ///    改名在同一分区上是原子操作，所以要么是旧的完整文件，要么是新的完整文件。
    ///
    /// ⚠️ 三个进程（服务 / 代理 / 界面）会**同时**写这个文件（各自 Load → TrySave）。
    ///    并发改名时后来的会赢，但每个版本都是完整的，不会互相踩成半截。
    /// </summary>
    public static void TrySave(ServiceOptions options)
    {
        // 跨进程写锁：服务 / 代理 / 界面 / cfgtool 会同时写这个文件
        // （详见 TryUpdate 的说明）。锁在"读-改-写"时才有用，
        // 这里只是保证**写本身**不和别人交错。
        using var guard = AcquireConfigWriteLock();
        TrySaveCore(options);
    }

    /// <summary>
    /// 安全的「读-改-写」：**在跨进程锁内**完成 Load → 改 → 存。
    ///
    /// <para>为什么必须有它（2026-12-25 实测踩坑）：
    /// 服务(Session 0) / 代理(Session 1) / 界面 / cfgtool 四个进程都写同一个
    /// <c>screenlink.json</c>，各自「Load → 改 → TrySave」。
    /// 谁的 Load 早、Save 晚，谁就赢 —— **用户刚改的设置会被悄悄冲掉**
    /// （实测：用户把 Fps 改成 20、分辨率上限改成 2880×1800，
    /// 代理启动时的「副屏分辨率同步」一写，磁盘上又变回 60 / 2560×1440）。</para>
    ///
    /// <para>另外：**读不到配置就绝不写** —— 否则会把一份"默认值配置"盖到磁盘上，
    /// 把用户的配对码、共享目录、画质全冲掉（AGENTS.md 4.6 记的老坑）。</para>
    /// </summary>
    /// <param name="mutate">在锁内修改配置对象。</param>
    /// <returns>true = 已写入；false = 没写（读不到 / 写失败，原因在 <paramref name="error"/>）。</returns>
    public static bool TryUpdate(Action<ServiceOptions> mutate, out string error)
    {
        error = "";
        using var guard = AcquireConfigWriteLock();

        // ⚠️ 必须用 LoadCore(false)：Load() 的"缺配对凭据就回写"会调到 TryUpdate
        //    → TryUpdate 又调 Load → **无限递归**（2026-12-25 实测爆栈）。
        var cfg = LoadCore(allowPairingWriteBack: false);
        if (!LastLoadSucceeded)
        {
            error = LoadWarning.Length > 0 ? LoadWarning : "读不到配置，未做任何修改（避免用默认值覆盖）";
            return false;
        }

        try
        {
            mutate(cfg);
        }
        catch (Exception ex)
        {
            error = $"修改配置失败：{ex.GetType().Name}: {ex.Message}";
            return false;
        }

        TrySaveCore(cfg);
        error = LastSaveWarning;
        return error.Length == 0;
    }

    /// <summary>
    /// 跨进程写锁（文件锁）。
    ///
    /// ⚠️ **不能用命名互斥量**：它是**按会话**隔离的 ——
    ///    服务在 Session 0、代理/界面在 Session 1，根本不是同一个命名空间。
    ///    文件锁跨会话有效 ✓。
    /// </summary>
    private static IDisposable? AcquireConfigWriteLock()
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            string lockPath = Path.Combine(ConfigDirectory, "config.lock");
            for (int attempt = 0; attempt < 40; attempt++)
            {
                try
                {
                    var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    return new FileLockReleaser(fs);
                }
                catch (IOException) { Thread.Sleep(50); }
                catch (UnauthorizedAccessException) { Thread.Sleep(50); }
            }
        }
        catch { }
        // 拿不到锁也别把整个应用卡死 —— 宁可冒一点覆盖风险
        return null;
    }

    /// <summary>
    /// 配置写入审计（诊断用）：每次写盘都记一行 —— 谁、什么时候、把什么写进去了。
    ///
    /// 2026-12-25 加：用户设置反复被"改回去"（Fps/分辨率上限变回默认值，
    /// 但 Sharpen/画质这些又是对的）—— 需要知道**是哪个进程**写的。
    /// 文件：%ProgramData%\ScreenLink\logs\config-writes.log
    /// </summary>
    private static void WriteConfigAudit(ServiceOptions options)
    {
        try
        {
            string dir = Path.Combine(ConfigDirectory, "logs");
            Directory.CreateDirectory(dir);
            string line = string.Join(" | ",
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                "proc=" + System.Diagnostics.Process.GetCurrentProcess().ProcessName,
                $"Fps={options.Fps}",
                $"Max={options.MaxWidth}x{options.MaxHeight}",
                $"Sharpen={options.Sharpen}",
                $"Q={options.EncoderQuality}",
                $"Source={options.Source}",
                $"Sec={options.SecondaryResolution}");
            File.AppendAllText(Path.Combine(dir, "config-writes.log"), line + Environment.NewLine);
        }
        catch { }
    }

    /// <summary>文件锁的释放器（Dispose 时关掉句柄）。</summary>
    private sealed class FileLockReleaser : IDisposable
    {
        private readonly FileStream _stream;
        public FileLockReleaser(FileStream stream) { _stream = stream; }
        public void Dispose() { try { _stream.Dispose(); } catch { } }
    }

    /// <summary>真正的写盘（调用方已持有跨进程写锁）。</summary>
    private static void TrySaveCore(ServiceOptions options)
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            WriteConfigAudit(options);
            string json = JsonSerializer.Serialize(options, JsonOptions);

            byte[]? key = _sessionKey;
            if (key is not null && key.Length > 0)
            {
                // 锁启用：配置加密落盘（AES-256-GCM，带认证标签）
                ConfigCrypto.EncryptToFile(ConfigPath, Encoding.UTF8.GetBytes(json), key);
                return;
            }

            // ⚠️⚠️ 盘上是**加密**配置、而本进程**没有密钥**时：
            //    **绝不能写明文** —— 那会把用户的加密配置整个覆盖掉
            //    （加密没了，设置也没了 —— 用户以为只是保存了个设置）。
            //    这种情况只发生在"服务/代理还没拿到界面交接的密钥"的那几秒，
            //    拿到密钥之后自然会写回加密版本。
            if (ConfigCrypto.IsEncryptedFile(ConfigPath))
            {
                LastSaveWarning = "配置已加密但本进程没有密钥 —— 跳过保存（避免用明文覆盖加密配置）";
                return;
            }
            LastSaveWarning = "";

            string tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, json, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            // File.Move(overwrite: true) 在 Windows 上是 MoveFileEx(REPLACE_EXISTING)
            // —— 单个文件系统操作，不会出现"目标文件短暂不存在"的窗口。
            // ⚠️ 但它要求对目标文件有 DELETE 权限：别的进程正拿着这个文件
            //    （服务/代理每秒都在读）时头几次会失败 —— AtomicFile 负责重试。
            AtomicFile.Replace(tmp, ConfigPath);
        }
        catch (Exception ex)
        {
            LastSaveWarning = $"保存配置失败：{ex.GetType().Name}: {ex.Message}";
            try { File.Delete(ConfigPath + ".tmp"); } catch { }
        }
    }

    /// <summary>
    /// 上一次 <see cref="TrySave"/> 为什么没写成（空 = 正常）。
    /// 调用方（服务 / 代理）应该把它记进日志 —— 静默失败最难查。
    /// </summary>
    public static string LastSaveWarning { get; private set; } = "";

    /// <summary>
    /// **只读**地把配置读成 JSON 文本。
    ///
    /// <para>给"只想瞄一眼配置"的场合用（比如找日志目录在哪）。
    /// ⚠️ 不能用 <see cref="Load"/>：它**有副作用**（缺配对凭据时会写回配置），
    ///    一个"取个路径"的调用不该改用户的配置。</para>
    ///
    /// <para>配置加密时：只有本进程**有密钥**才读得到；
    /// 没密钥就返回 false（调用方退回默认路径）。</para>
    /// </summary>
    public static bool TryReadConfigJson(out string json)
    {
        json = "";
        try
        {
            if (!File.Exists(ConfigPath)) return false;

            if (ConfigCrypto.IsEncryptedFile(ConfigPath))
            {
                byte[]? key = _sessionKey ?? ServiceKeyStore.TryLoadKey();
                if (key is null || key.Length == 0) return false;
                json = Encoding.UTF8.GetString(ConfigCrypto.DecryptFromFile(ConfigPath, key));
                return true;
            }

            json = ReadAllTextShared(ConfigPath);
            return true;
        }
        catch
        {
            json = "";
            return false;
        }
    }

    /// <summary>
    /// 读文本文件，**允许别的进程同时改名**（见 <see cref="AtomicFile"/> 的说明）。
    ///
    /// ⚠️ 不能用 <c>File.ReadAllText</c>：它的共享模式不含 Delete，
    ///    会让「写 .tmp 再改名」的原子替换失败。
    /// </summary>
    private static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                     FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    // ================= 配置加密（配合「设置锁」）=================

    /// <summary>
    /// 本进程持有的**配置密钥**（锁启用时由 <see cref="UiLock.Unlock"/> 塞进来）。
    /// null = 走明文路径（没上锁，或者还没解锁）。
    /// </summary>
    private static byte[]? _sessionKey;

    /// <summary>设置/清除本进程的配置密钥。</summary>
    public static void SetSessionKey(byte[]? key) => _sessionKey = key;

    /// <summary>本进程当前持有的配置密钥（null = 没有）。</summary>
    public static byte[]? SessionKey => _sessionKey;

    /// <summary>本进程当前有没有配置密钥。</summary>
    public static bool HasSessionKey => _sessionKey is { Length: > 0 };

    /// <summary>
    /// 把当前配置文件**原地加密**（上锁那一刻用）。
    /// </summary>
    public static void EncryptCurrentConfigInPlace()
    {
        if (_sessionKey is null || _sessionKey.Length == 0) return;
        if (!File.Exists(ConfigPath)) return;
        if (ConfigCrypto.IsEncryptedFile(ConfigPath)) return;

        string json = ReadAllTextShared(ConfigPath);
        ConfigCrypto.EncryptToFile(ConfigPath, Encoding.UTF8.GetBytes(json), _sessionKey);
    }

    /// <summary>
    /// 把当前配置文件**原地解密**（移除锁时用）。
    /// </summary>
    public static void DecryptCurrentConfigInPlace()
    {
        if (_sessionKey is null || _sessionKey.Length == 0) return;
        if (!File.Exists(ConfigPath)) return;
        if (!ConfigCrypto.IsEncryptedFile(ConfigPath)) return;

        byte[] plain = ConfigCrypto.DecryptFromFile(ConfigPath, _sessionKey);
        string tmp = ConfigPath + ".tmp";
        File.WriteAllText(tmp, Encoding.UTF8.GetString(plain), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        AtomicFile.Replace(tmp, ConfigPath);
    }
}
