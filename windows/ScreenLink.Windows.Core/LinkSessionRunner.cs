using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Capture;
using ScreenLink.Windows.Core.Configuration;
using ScreenLink.Windows.Core.Input;
using ScreenLink.Windows.Core.Media;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;
using ScreenLink.Windows.Core.Diagnostics;

namespace ScreenLink.Windows.Core;

/// <summary>采集目标。</summary>
public sealed class CaptureTarget
{
    /// <summary>采集类型。</summary>
    public required SourceKind Kind { get; init; }

    /// <summary>窗口句柄（Kind = Window 时有效）。</summary>
    public IntPtr WindowHandle { get; init; }

    /// <summary>桌面区域（Kind = Screen/Region 时有效）。</summary>
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>显示名称。</summary>
    public string Title { get; init; } = "";

    /// <summary>
    /// 这是哪一块显示器（`ScreenCapture.ListDisplays()` 里的 `Index`）。
    ///
    /// -1 = 整个虚拟桌面 / 窗口 / 自定义区域（都不是"按显示器采集"）。
    ///
    /// ⚠️ 必须跟着 <see cref="CaptureTarget"/> 走，而不是单独一个字段 ——
    ///    代理启动时用 `CaptureTargetFactory.Create()` 从配置建目标，
    ///    那条路径**不会**去设 runner 上的显示器序号。序号随目标带过来的话，
    ///    StreamConfig 才能如实告诉平板"现在投的是哪块屏"。
    /// </summary>
    public int DisplayIndex { get; init; } = -1;

    /// <summary>整个虚拟桌面。</summary>
    public static CaptureTarget VirtualScreen()
    {
        var (x, y, w, h) = ScreenCapture.GetVirtualScreen();
        return new CaptureTarget
        {
            Kind = SourceKind.Screen,
            X = x,
            Y = y,
            Width = w,
            Height = h,
            Title = "整个桌面",
            DisplayIndex = -1,
        };
    }
}

/// <summary>
/// 会话：把「采集 → 编码 → 传输 → 输入回注」串成一条流水线。
///
/// 采集与编码在后台线程进行；与平板的连接由 <see cref="LinkSession"/> 负责，
/// 断线后自动重连，重连成功会重新握手并重发流参数。
/// </summary>
public sealed class LinkSessionRunner : IAsyncDisposable
{
    /// <summary>
    /// 链路类型（"usb" / "wifi" / "auto"）。决定连平板的哪条路径。
    ///
    /// 两种路径的**协议完全相同**，只是连接目标不同：
    ///   * usb  → 走 adb forward，连 127.0.0.1:&lt;隧道端口&gt;；
    ///   * wifi → 直接连平板在局域网里的 IP:50000（需要先发现）。
    /// </summary>
    public string LinkMode { get; set; } = "auto";

    /// <summary>WiFi 模式下平板的地址；留空 = 自动发现。</summary>
    public string WifiHost { get; set; } = "";

    /// <summary>WiFi 模式下平板监听的端口（默认 50000）。</summary>
    public int WifiPort { get; set; } = 50000;

    /// <summary>局域网自动发现用的 UDP 端口（默认 50001）。</summary>
    public int DiscoveryPort { get; set; } = 50001;

    /// <summary>
    /// adb 隧道**目标**端口（平板侧 listen 的那个，必须和 <see cref="WifiPort"/> 一致）。
    ///
    /// ⚠️ 以前写死成 5000（<c>AdbTunnel.DevicePort</c>）；现在跟着协议端口走，
    ///    否则平板改了监听端口、隧道还指着老端口，就成了"连得上但没画面"。
    /// </summary>
    public int DevicePort { get; set; } = 50000;

    /// <summary>WiFi 模式下最多等多久找平板（毫秒）。</summary>
    public int DiscoveryTimeoutMs { get; set; } = 3000;

    /// <summary>
    /// 是否**广播到局域网里的所有平板**。
    ///
    /// 关（默认）= 只连一台平板（现有行为，全功能）。
    /// 开 = 主平板之外，把局域网里其它平板也接进来当"镜像副屏"：
    /// 所有平板显示**同一个画面**（同一个显示器、同一个 Windows 会话）。
    ///
    /// ⚠️ 只在 WiFi 模式有意义（USB 一根线只能接一台）。
    /// </summary>
    public bool BroadcastMode { get; set; }

    /// <summary>广播模式下最多接几台副屏（0 = 不限）。</summary>
    public int BroadcastMaxPeers { get; set; } = 8;

    /// <summary>
    /// 平板端 App 的包名（自动拉起用）。
    ///
    /// ⚠️ 配置里的 <c>AndroidPackage</c> / <c>AndroidActivity</c> 以前**谁都不读** ——
    /// 拉起 App 时写死的是默认值。改个 applicationId（比如装个 debug 包）就没法自动拉起了。
    /// 现在由宿主（代理 / 服务 / 设置窗口）把配置传进来。
    /// </summary>
    public string AndroidPackage { get; set; } = "com.screenlink.android";

    /// <summary>平板端 App 的主 Activity（自动拉起用）。</summary>
    public string AndroidActivity { get; set; } = "com.screenlink.android.MainActivity";

    /// <summary>
    /// 当前实际用的链路（"usb" / "wifi" / "" = 还没连上）。
    ///
    /// 设置窗口拿它显示"现在走的哪条路" —— 用户最关心的一件事是
    /// "我拔了线怎么画面还在"（说明自动切到 WiFi 了）。
    /// </summary>
    public string ActiveTransport { get; private set; } = "";

    /// <summary>
    /// 是否接受**平板主动连进来**（默认开）。
    ///
    /// 这条路是平板当客户端、Windows 当服务端 —— 用户在平板上填
    /// Windows 的 IP 然后点「连接」。它在下面这些场景里是唯一可行的：
    ///   * 路由器开了「客户端隔离」（设备之间互相不可见，广播也收不到）；
    ///   * 平板在 NAT 后面 / 防火墙不允许入站到平板。
    /// 因为是平板**往外拨号**，出站连接几乎从不被拦。
    /// </summary>
    public bool AcceptIncoming { get; set; } = true;

    /// <summary>接受平板连入的监听端口（与 <see cref="WifiPort"/> 同一个，两边不冲突）。</summary>
    public int IncomingPort { get; set; } = 50000;

    private TcpListener? _listener;
    private Task<TcpClient?>? _pendingAccept;

    /// <summary>
    /// 确保监听 socket 起来了（幂等）。
    ///
    /// 顺带放行防火墙入站：Windows 防火墙默认拦入站，
    /// 不放行的话平板连进来会一直超时 —— 而这个错误在平板上
    /// 只表现为"连不上"，用户很难自己定位。
    /// </summary>
    private void EnsureListener()
    {
        int port = IncomingPort > 0 ? IncomingPort : 50000;

        if (_listener is null)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                _listener = listener;
                _pendingAccept = AcceptAsync(listener);
                Log?.Invoke($"已在 {port} 端口等待平板主动连接（平板上填本机 IP 即可）");
            }
            catch (Exception ex)
            {
                // 端口被占用很常见（比如另一个 ScreenLink 实例）—— 不致命，
                // 主动拨号那条路仍然可用。
                Log?.Invoke($"无法在 {port} 端口监听平板连入（{ex.Message}）—— 平板主动连接不可用，" +
                            $"Windows 主动连平板不受影响");
                _listener = null;
                _pendingAccept = null;
                return;
            }

            EnsureFirewallRule(port);
            return;
        }

        // 监听 socket 已经在，但 **accept 任务可能已经被消费掉了**
        // （上一条连接用掉了，或者某次 accept 抛了异常返回 null）。
        //
        // ⚠️ 不重新挂上的后果很隐蔽：内核照样会把平板的连接放进 backlog，
        //    平板那边 `connect()` 成功、日志显示"已连接"，
        //    但我们永远不去 accept —— 平板收不到 Hello，15 秒后超时断开。
        //    （2026-12-04 实测踩到：平板手动连接"成功"但一直没画面。）
        if (_pendingAccept is null) _pendingAccept = AcceptAsync(_listener);
    }

    private static async Task<TcpClient?> AcceptAsync(TcpListener listener)
    {
        try { return await listener.AcceptTcpClientAsync(); }
        catch { return null; }
    }

    /// <summary>
    /// 放行防火墙入站（TCP）。
    ///
    /// 规则名固定，重复添加前先删掉旧的，避免堆一堆同名规则。
    /// 没权限（不是管理员）时只记日志，不影响别的功能。
    /// </summary>
    private void EnsureFirewallRule(int port)
    {
        const string RuleName = "ScreenLink 投屏（平板连入）";
        try
        {
            // 先看有没有
            var check = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall show rule name=\"{RuleName}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (check is null) return;
            string outText = check.StandardOutput.ReadToEnd();
            check.WaitForExit(5000);

            if (check.ExitCode == 0 && outText.Contains(port.ToString()))
                return;   // 规则已在

            var add = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow " +
                            $"protocol=TCP localport={port} profile=any",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (add is null) return;
            string addOut = add.StandardOutput.ReadToEnd();
            add.WaitForExit(5000);

            if (add.ExitCode == 0)
                Log?.Invoke($"已放行防火墙入站 TCP {port}（平板主动连接需要）");
            else
                Log?.Invoke($"放行防火墙入站 TCP {port} 失败（需要管理员权限）：{addOut.Trim()}");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"放行防火墙失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 接受一条平板主动连入的连接并开始推流。
    ///
    /// 返回 true 表示"连上过且推流循环已退出"（需要重来）；
    /// false 表示暂时没有平板连进来。
    /// </summary>
    private async Task<bool> TryIncomingAsync(TcpClient client, CancellationToken ct)
    {
        string who = "?";
        try { who = client.Client.RemoteEndPoint?.ToString() ?? "?"; } catch { }

        try
        {
            ActiveTransport = "wifi";

            // 平板主动连进来的那条路**必须认证**：
            // 监听在 IPAddress.Any:5000，局域网里任何主机都能连 — 哪怕用户选的是
            // usb 模式（ActiveTransport 在这里也一律是 "wifi"）。
            ApplyPairing(_link, usb: false);

            // 审计：来源先填好（配对事件就发生在 AttachClientAsync 里面）
            _auditConnectedAt = DateTime.Now;
            _auditRemote = who;
            _auditTransport = "wifi";

            await _link.AttachClientAsync(client, ct);

            // 记下主平板的地址 —— 广播时要把它从副屏名单里排除掉。
            // ⚠️ 平板主动连进来这条路也要记：不然广播会把同一台平板
            //    当成"另一台"再连一次（平板只接受一条连接，第二条会被拒）。
            try
            {
                if (client.Client.RemoteEndPoint is IPEndPoint ep)
                {
                    PrimaryAddress = ep.Address.ToString();
                    PrimaryPort = ep.Port;
                }
            }
            catch { }

            Log?.Invoke($"平板主动连入（{who}），开始推流");

            // 审计：谁连进来了（来源 IP / 连接时间）
            ConnectionAudit.Connect("wifi", who, _link.DeviceName, _link.IsAuthenticated);

            await SendSessionListAsync(ct);
            // ⚠️ 平板主动连入也必须发显示器列表 —— 以前漏了这一行，
            //    导致平板手动连接 / 多实例模式下永远拿不到 DisplayList，顶栏「副屏」按钮始终置灰。
            await SendDisplayListAsync(ct);
            await SendStatusAsync(ct);

            _capture.Paused = false;
            _streamTask = Task.Run(() => StreamLoopAsync(ct), ct);
            await _streamTask;
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (ConsumeRestartRequest())
                Log?.Invoke("连接方式已变更，正在按新配置重新连接…");
            else
                Log?.Invoke($"平板连入的连接中断（{who}）: {ex.Message}");
            return false;
        }
        finally
        {
            _capture.Paused = true;
            _link.Disconnect();
            ActiveTransport = "";

            // 审计：断开（带连接时长）
            if (_auditConnectedAt != DateTime.MinValue)
            {
                ConnectionAudit.Disconnect(_auditTransport, _auditRemote, _link.DeviceName,
                    DateTime.UtcNow - _auditConnectedAt, null);
                _auditConnectedAt = DateTime.MinValue;
            }

            // 重新挂一个 accept：这条连接已经用掉了
            if (_listener is not null) _pendingAccept = AcceptAsync(_listener);
        }
    }

    private readonly AdbTunnel _adb;
    private readonly LinkSession _link = new();

    // ---- 审计日志（连接建立/断开）----
    private DateTime _auditConnectedAt = DateTime.MinValue;
    private string _auditRemote = "";
    private string _auditTransport = "-";

    // ------------------------------------------------------------------
    // 配对认证（协议 v2）
    //
    // Windows 侧要提供给 LinkSession 的只有两样：本机的 deviceId + 由配对码
    // 派生出来的密钥 K。派生一次约 200~400ms（PBKDF2 600k 轮），所以**缓存**：
    // WiFi 掉线重连可能每几秒一次，每次重算会让重连明显变慢。
    // ------------------------------------------------------------------

    /// <summary>配对码（6 位数字）。由宿主从 <c>ServiceOptions.PairingCode</c> 填进来。</summary>
    public string PairingCode { get; set; } = "";

    /// <summary>本机标识（32 位十六进制 = 16 字节）。由宿主从 <c>ServiceOptions.DeviceId</c> 填进来。</summary>
    public string DeviceIdHex { get; set; } = "";

    /// <summary>派生密钥的缓存（配对码 + deviceId 变了就失效）。</summary>
    private readonly PairingKeyCache _pairingKeys = new();

    /// <summary>
    /// 认证失败的通知（给界面用）。
    ///
    /// 参数：机器可读分类 + 给用户看的中文说明。
    /// 主链路和副屏都会走这里 —— 用户最需要知道的是"为什么连不上"。
    /// </summary>
    public event Action<LinkSession.AuthFailureKind, string>? AuthFailed;


    /// <summary>把认证失败的分类转成人能看懂的文字（审计日志用）。</summary>
    private static string DescribeAuthFailure(LinkSession.AuthFailureKind kind) =>
        kind switch
        {
            LinkSession.AuthFailureKind.NotPaired => "设备未配对（配对码不对或设备清除了记录）",
            LinkSession.AuthFailureKind.KeyMismatch => "密钥不匹配（配对码错了）",
            _ => "认证失败",
        };

    /// <summary>
    /// 给一条链路配上认证参数（**每次连接之前**都要调）。
    ///
    /// <paramref name="usb"/> 只有 adb 拨号那一条路传 true —— 见
    /// <see cref="LinkSession.IsUsbTransport"/> 的注释（为什么不能从配置/ActiveTransport 推）。
    /// </summary>
    private void ApplyPairing(LinkSession link, bool usb)
    {
        link.IsUsbTransport = usb;
        link.Pairing = _pairingKeys.Get(PairingCode, DeviceIdHex);
    }

    /// <summary>
    /// 配对码 → 密钥（K）的缓存。
    ///
    /// 为什么要缓存：PBKDF2 600k 轮 ≈ 200~400ms（笔记本上可能更久）。
    /// WiFi 环境下监督循环重连很频繁（掉线、切网、平板休眠），每次重连都重算
    /// 就是每次多几百毫秒 —— 而且是**同步阻塞**在监督循环里，会推迟整个重连。
    ///
    /// 失效条件：配对码或 deviceId 变了（用户点了「重新生成配对码」）。
    /// 只留一份：配对码只有 6 位，同时存在多份缓存纯属浪费，也更难判"哪份是当前的"。
    /// </summary>
    private sealed class PairingKeyCache
    {
        private readonly object _lock = new();
        private string _code = "";
        private string _deviceId = "";
        private PairingContext? _context;

        public PairingContext? Get(string pairingCode, string deviceIdHex)
        {
            lock (_lock)
            {
                if (_context is not null && _code == pairingCode && _deviceId == deviceIdHex)
                    return _context;

                _code = pairingCode ?? "";
                _deviceId = deviceIdHex ?? "";

                // deviceId 坏了（空 / 不是 32 位十六进制）→ 明确返回 null。
                // 调用方（LinkSession.AuthenticateAsync）会说"本机还没配对码"并拒绝，
                // 而不是拿一个全 0 的 deviceId 去认证（那会让所有机器共用同一个 salt）。
                byte[]? id = LinkAuth.FromHex(_deviceId, LinkAuth.DeviceIdSize);
                if (id is null)
                {
                    _context = null;
                    return null;
                }

                _context = new PairingContext(id, LinkAuth.DeriveKey(_code, id));
                return _context;
            }
        }
    }

    // ------------------------------------------------------------------
    // 广播（多平板）
    //
    // 主链路 `_link` 完全保持原样 —— 它是"主平板"，拥有全部功能
    // （会话切换、显示器选择、文件传输目标…）。
    //
    // 副屏平板放在 `_peers` 里：只接收画面 + 回传输入 + 参与文件传输，
    // 显示的是**同一个画面**（由主平板的决策同步过去）。
    //
    // 采集和编码只有一份（`_capture` / `_encoder`），
    // 所以**CPU 不会乘以台数** —— 只是每帧多几次 socket 写。
    // ------------------------------------------------------------------

    private readonly List<TabletPeer> _peers = new();
    private readonly object _peersLock = new();
    private CancellationTokenSource? _peersCts;
    private Task? _peersTask;

    /// <summary>
    /// 当前连着的副屏平板（对外只读快照，给界面显示）。
    /// </summary>
    public List<PeerInfo> BroadcastPeers
    {
        get
        {
            lock (_peersLock)
                return _peers.Select(p => p.ToInfo()).ToList();
        }
    }

    /// <summary>主平板当前的地址（用来在发现结果里跳过它）。空 = 还没连上。</summary>
    public string PrimaryAddress { get; private set; } = "";

    /// <summary>
    /// 主平板当前的端口（WiFi 拨号 / 平板主动连入时有效；USB 恒为 0）。
    ///
    /// 给代理记「已配对 / 连过的平板」用 —— 只记 IP 不记端口的话，
    /// 用户做了端口转发（非 5000）之后再从菜单点它就连不上了。
    /// </summary>
    public int PrimaryPort { get; private set; }

    /// <summary>
    /// 当前 USB 链路实际用的 adb 序列号（空 = 现在没走 USB）。
    ///
    /// 监督循环里选设备用的是局部变量，外面看不到；托盘「连接到」要靠它
    /// 才知道"刚才连上的到底是哪台"。
    /// </summary>
    public string ActiveSerial { get; private set; } = "";

    /// <summary>
    /// 主平板的 id（空串）。
    ///
    /// 文件传输靠它区分"这是主平板发来的"和"这是某台副屏发来的"。
    /// 用空串而不是 "primary"：空串 = 走默认路径（主平板），
    /// 老代码不传这个参数时行为不变。
    /// </summary>
    public const string PrimaryId = "";

    /// <summary>
    /// 按 id 找一条链路（主平板 = 空 id）。
    ///
    /// 文件传输要用：平板发过来的文件必须回 Ack 给**它自己那条链路**，
    /// 回给主平板的话，发起方永远收不到确认（它的发送会一直挂着）。
    /// </summary>
    private LinkSession? FindLink(string targetId)
    {
        if (string.IsNullOrEmpty(targetId)) return _link;
        lock (_peersLock)
            return _peers.FirstOrDefault(p => p.Id == targetId)?.Link;
    }

    /// <summary>
    /// 输入注入后端。
    ///
    /// 默认是 SendInput（现有方式，不需要任何驱动）；
    /// 装了虚拟 HID 驱动的话可以切过去 —— 那是唯一能在
    /// **安全桌面**（Windows 登录界面 / UAC）上打进键盘的办法。
    /// </summary>
    private IInputInjector _injector = new SendInputInjector();

    /// <summary>
    /// 选输入注入后端。
    ///
    /// 必须在 <see cref="Start"/> 之前调用（代理启动时调一次）。
    /// </summary>
    public void UseInputMethod(string? method)
    {
        _inputMethodSetting = method;
        _injector = InputInjectorFactory.Create(method, Log);
    }

    /// <summary>配置里的输入方式（"auto" / "sendinput" / "virtualhid"）。</summary>
    private string? _inputMethodSetting;

    /// <summary>
    /// 重新评估输入后端。
    ///
    /// 场景：代理启动时驱动还没装（退回 SendInput），
    /// 后来用户装上了驱动 —— 这时应该自动切过去，
    /// 不用重启服务。
    /// </summary>
    public void RefreshInputMethod()
    {
        if (_inputMethodSetting is null) return;
        if (InputInjectorFactory.ParseMethod(_inputMethodSetting) != InputMethod.Auto) return;

        // 已经是 HID 了就不用管
        if (_injector.IsHid) return;

        // 探一下驱动在不在。
        // 用完必须 Dispose —— 否则每次探测都漏一个设备句柄。
        var probe = new VirtualHidInjector();
        if (!probe.IsAvailable)
        {
            probe.Dispose();
            return;
        }

        Log?.Invoke("检测到虚拟 HID 驱动，切到虚拟 HID 注入方式");
        _injector = probe;   // 移交给 _injector，由它负责释放
    }
    private readonly ScreenCapture _capture = new();
    private H264Encoder? _encoder;

    private CancellationTokenSource? _cts;
    private Task? _streamTask;
    private Task? _superviseTask;

    /// <summary>目标设备序列号（为空表示自动选择第一个设备）。</summary>
    public string? Serial { get; set; }

    /// <summary>
    /// 当前连着的平板的**名字**（由平板自己通过协议报上来，最准）。
    /// </summary>
    public string DeviceName { get; private set; } = "";

    /// <summary>
    /// 链路是否真的已连上**且已通过配对认证**（可以推流）。
    ///
    /// 界面用它决定「能不能发文件 / 浏览平板」—— 光看 <see cref="ActiveTransport"/>
    /// 不行：代理在等设备时常驻，那时 Transport 也是空串。
    ///
    /// ⚠️ 必须带上 <see cref="LinkSession.IsAuthenticated"/>：TCP 连上 ≠ 能用。
    ///    文件传输的调用方（SessionCatalog → 界面）靠这个字段判断"链路在不在"，
    ///    只看 State 的话，一条还没认证的连接会让文件被"发出去"（其实是发给一个
    ///    连配对码都没提供的陌生人）。
    /// </summary>
    public bool IsLinkConnected => _link.State == LinkState.Connected && _link.IsAuthenticated;

    /// <summary>
    /// 最近一次链路断开的**类别**（界面据此选本地化文案）。
    ///
    /// 为什么要有类别：<see cref="LastDisconnectReason"/> 是底层异常消息
    /// （`.NET` 的「Unable to read data from the transport connection: 远程主机强迫关闭了一个现有的连接。」），
    /// 直接上屏用户看不懂、中英文混杂。界面按类别取文案，细节只在需要时附在后面。
    /// </summary>
    public DisconnectKind LastDisconnectKind { get; private set; } = DisconnectKind.Unknown;

    /// <summary>
    /// 最近一次链路断开的原因（底层异常消息 / 对端给的原因）。
    ///
    /// ⚠️ 这是**诊断信息**，只该进日志，不该直接上屏（见 <see cref="LastDisconnectKind"/>）。
    /// 空串 = 这一轮还没断过（或已经重新连上、原因已清）。
    /// </summary>
    public string LastDisconnectReason { get; private set; } = "";

    /// <summary>
    /// 平板端是不是「用户手动退出投屏」了（平板上写了 quit.flag）。
    ///
    /// 这时代理**不会**再自动拉起 App（用户的退出意图要尊重），
    /// 于是 Windows 端看起来就是"怎么都连不上" —— 用户完全不知道原因。
    /// ⇒ 健康文件把这个状态带上去，界面据此明确提示
    /// 「平板端已退出投屏，请重新打开 App」。
    /// </summary>
    public bool TabletQuitRequested { get; private set; }

    /// <summary>最近一次断开的时间（UTC）；<see cref="DateTime.MinValue"/> = 没断过。</summary>
    public DateTime LastDisconnectAt { get; private set; } = DateTime.MinValue;

    /// <summary>主链路最近一次配对认证失败的分类（None = 没失败过）。</summary>
    public LinkSession.AuthFailureKind LastAuthFailure { get; private set; } = LinkSession.AuthFailureKind.None;

    /// <summary>
    /// 认证失败之后的重连等待（毫秒）。
    ///
    /// ⚠️ 为什么单独给这么长的等待：认证失败（平板还没配对 / 配对码不对）时，
    /// **每 1~5 秒去戳一次平板，平板那边就可能弹一次「配对这台电脑」**。
    /// 用户看到的不是"这台电脑在重连"，而是"这台电脑一直骚扰我"。
    /// （2026-12-24 实测：局域网里另一台没配对的电脑每 9 秒拨一次，
    ///  平板上的配对框就没停过。）
    ///
    /// 30 秒：既能让用户输完码很快连上，又不会把平板的弹窗刷成噪音。
    /// </summary>
    private const int AuthFailureBackoffMs = 30_000;

    /// <summary>
    /// 上一轮是不是**因为认证失败**而没连上（而不是网络不通 / 设备不在）。
    ///
    /// ⚠️ 读的是 <see cref="LinkSession.LastAuthFailure"/>（**当前这条**），
    /// 不是本类缓存的 <see cref="LastAuthFailure"/> ——
    /// 缓存那份只在下一次认证失败时才会更新，会一直"过期"着。
    /// <see cref="LinkSession"/> 每次 attach 都会把它复位成 None，
    /// 所以这里读到的就是"最近这轮"的结论。
    /// </summary>
    private bool LastAttemptFailedAuth =>
        _link.LastAuthFailure is LinkSession.AuthFailureKind.NotPaired
            or LinkSession.AuthFailureKind.KeyMismatch
            or LinkSession.AuthFailureKind.TooManyAttempts
            or LinkSession.AuthFailureKind.NotConfigured;

    /// <summary>
    /// 重连前的等待，**返回下一次该用的退避值**。
    ///
    /// 认证失败 → 等 <see cref="AuthFailureBackoffMs"/>（别去骚扰平板）；
    /// 其它失败 → 原来的退避（500ms → 5s 封顶）。
    ///
    /// ⚠️ 不能用 <c>ref</c> 参数：异步方法不允许 ref/in/out 参数。
    /// </summary>
    private async Task<int> DelayBeforeRetryAsync(CancellationToken ct, int backoffMs)
    {
        if (LastAttemptFailedAuth)
        {
            Log?.Invoke("配对认证未通过（平板还没配对 / 配对码不对），" +
                        $"{AuthFailureBackoffMs / 1000} 秒后再试（不反复去打扰平板）");
            await Task.Delay(AuthFailureBackoffMs, ct);
            return backoffMs;
        }

        await Task.Delay(backoffMs, ct);
        return Math.Min(backoffMs * 2, 5000);
    }

    /// <summary>
    /// 当前是否有文件传输在进行（我们在发，或者在收）。
    ///
    /// 协议没有"传输 id"，同一时刻只允许一个传输 —— 两个方向交叉的话，
    /// Chunk 会互相串到对方的文件里，两边都变成坏文件。
    /// </summary>
    public bool FileTransferActive => _link.FileTransferActive;

    /// <summary>
    /// 用 adb 查到的平板名字（连接之前就能显示）。
    /// </summary>
    public string AdbDeviceName { get; private set; } = "";

    /// <summary>
    /// 界面显示用的平板名字：平板自己报的优先，连上之前用 adb 查的。
    /// </summary>
    public string TabletDisplayName =>
        DeviceName.Length > 0 ? DeviceName : AdbDeviceName;

    /// <summary>查平板的名字（查不到就退回序列号）。</summary>
    private async Task<string> QueryDeviceNameAsync(string serial)
    {
        try
        {
            var infos = await _adb.ListDevicesWithNamesAsync();
            var info = infos.FirstOrDefault(i => i.Serial == serial);
            return info?.DisplayName ?? serial;
        }
        catch
        {
            return serial;
        }
    }

    /// <summary>目标帧率。</summary>
    public int Fps { get; set; } = 30;

    /// <summary>目标码率（bps）。只是**设定值** —— 实测码率要看日志里的"实测码率"。</summary>
    public int Bitrate { get; set; } = 6_000_000;

    /// <summary>用哪个编码器（默认软件优先 —— 实测最稳）。</summary>
    public H264Encoder.Preference EncoderPreference { get; set; } = H264Encoder.Preference.SoftwareFirst;

    /// <summary>码率控制方式："icq"（质量优先）/ "cbr" / "vbr"。</summary>
    public string RateControl { get; set; } = "icq";

    /// <summary>ICQ 质量值（1~51，越小越清晰）。</summary>
    public int EncoderQuality { get; set; } = 22;

    /// <summary>GOP 长度（关键帧间隔，帧数）。</summary>
    public int GopLength { get; set; } = 60;

    /// <summary>采集线程数（读屏是最贵的一步，多线程能把它摊薄）。</summary>
    public int CaptureThreads
    {
        get => _capture.CaptureThreads;
        set => _capture.CaptureThreads = value;
    }

    /// <summary>请求重建编码器（改了编码器相关参数时调用）。</summary>
    private volatile bool _encoderRebuildRequested;

    /// <summary>请求重建编码器（改了码率/帧率/编码器选择后调用）。</summary>
    public void RequestEncoderRebuild() => _encoderRebuildRequested = true;

    /// <summary>虚拟 HID 驱动当前是否可用（可用才能点/打安全桌面）。</summary>
    public bool IsHidAvailable => _injector.IsHid && _injector.IsAvailable;

    /// <summary>
    /// 平板是否**真的注入成功过**。
    ///
    /// ⚠️ 界面上「停在登录界面，点不动」那个警告**不能**只看
    ///    「当前是不是安全桌面」—— 那只是推测。实测（2026-12-06）这台机器
    ///    在登录界面上 SendInput 照样生效（光标跟到请求位置，偏差 1px），
    ///    原来的判断会误报「点不动」。所以改成看**实际注入结果**。
    /// </summary>
    public bool InputInjectionWorks => _injectOkCount > 0 && _injectOkCount >= _injectFailCount;

    /// <summary>平板是否**试过**注入（一次都没点过 → 无从判断能不能点）。</summary>
    public bool InputInjectionTried => _injectOkCount + _injectFailCount > 0;

    /// <summary>注入成功次数（SendInput / HID 返回非 0）。</summary>
    private int _injectOkCount;

    /// <summary>注入失败次数（返回 0）。</summary>
    private int _injectFailCount;

    /// <summary>把界面上的设置拼成编码器参数。</summary>
    private H264Encoder.Tuning BuildTuning() => new()
    {
        Mode = string.IsNullOrEmpty(RateControl) ? "icq" : RateControl,
        Bitrate = Bitrate,
        Quality = EncoderQuality,
        GopLength = GopLength,
    };

    /// <summary>
    /// 预锐化强度（0 = 关闭，默认 0.6）。
    ///
    /// 平板把 1920×1072 放大到 3048 宽（1.6×）时的插值本身就是一次模糊，
    /// 文字边缘被抹平 —— 这是"画面不精细"的主因，加码率救不回来。
    /// 在编码前先锐化一次，把边缘顶回来，抵消那次插值。
    /// </summary>
    public double Sharpen { get; set; } = 0.6;

    /// <summary>是否回传触摸。</summary>
    public bool TouchReturn { get; set; } = true;

    /// <summary>
    /// 当前采集目标。修改后会自动生效：
    /// 采集源变化会重建编码器与流参数；分辨率变化由编码器自行调整。
    /// </summary>
    public CaptureTarget Target
    {
        get => _target;
        set
        {
            _target = value;
            _targetChanged = true;

            // 采集目标变了 → 当前投的显示器序号跟着变。
            //
            // ⚠️ 这个序号要**如实上报给平板**（StreamConfig.displayIndex），
            //    否则平板刚连上时不知道 Windows 实际投的是哪块屏，
            //    勾选列表只能默认停在「整个桌面」—— 显示的和实际投的对不上，
            //    用户点「整个桌面」还会被幂等判断吃掉（点了没反应）。
            SelectedDisplayIndex = value.DisplayIndex;

            // 外部（配置 / 平板端切会话）重新指定了采集目标 →
            // 之前的"坏窗口"记录不再作废。
            if (value.Kind == SourceKind.Window)
                _badWindows.Remove(value.WindowHandle);

            // 外部（配置 / 平板端 / 一键扩展副屏）换了采集目标 →
            // "窗口兜底之前投的是哪儿"必须作废，否则 <see cref="TryRecoverToOrigin"/>
            // 会把用户刚选的屏又换成兜底之前那块。
            //
            // 兜底自己切窗口时用 <see cref="_keepFallbackOrigin"/> 保住原目标
            // （它必须先记住原目标，才能在窗口也抓不到时退回去）。
            if (!_keepFallbackOrigin) ResetFallbackState();
        }
    }
    private CaptureTarget _target = CaptureTarget.VirtualScreen();
    private volatile bool _targetChanged;

    /// <summary>
    /// 窗口采集连续失败次数。
    ///
    /// 用来在"切到窗口抓取"之后还能**退回屏幕采集** ——
    /// 否则窗口抓不到画面时就会一帧都发不出去（平板画面永久冻结）。
    /// </summary>
    private int _windowFailCount;

    /// <summary>窗口采集连续返回全黑的次数。</summary>
    private int _windowBlankCount;

    /// <summary>上一次采集失败的原因（已经打过日志）。</summary>
    private bool _captureErrorLogged;

    /// <summary>上一次记录采集失败的时刻。</summary>
    private DateTime _lastCaptureErrorAt;

    /// <summary>连续采集硬失败的次数。</summary>
    private int _captureFailStreak;

    /// <summary>连续采集硬失败开始的时刻。</summary>
    private DateTime _captureFailSince = DateTime.MinValue;

    /// <summary>采集连续失败多久就退出代理（让服务在当前控制台会话里重新拉起）。</summary>
    private const int CaptureStallExitSeconds = 15;

    /// <summary>
    /// 采集一直失败，代理自己修不了了。
    ///
    /// 宿主（Agent）收到后应该退出进程 ——
    /// 服务会在**当前**的物理控制台会话里重新拉起它。
    /// </summary>
    public event Action<string>? CaptureStalled;

    /// <summary>
    /// 采集停滞退出（代理自杀让服务重拉）的**宽限截止时刻**。
    ///
    /// 改显示分辨率要**重启虚拟屏设备节点** → 那几秒采集必然失败（设备被重置）。
    /// 不放宽限的话，代理会在切换过程中自杀重启（实测连着重启 3 次）。
    ///
    /// 用法：改动显示相关状态之前先把它设成"现在 + 30 秒"。
    /// </summary>
    public DateTime CaptureStallGraceUntil { get; set; } = DateTime.MinValue;

    /// <summary>"跳过登录界面窗口"这条提示是否已经打过（避免每帧刷屏）。</summary>
    private bool _logonWindowSkippedLogged;

    /// <summary>
    /// 试过但抓不到画面的窗口句柄。
    ///
    /// 避免"每 10 秒（冷却一过）就重试一次同一个坏窗口"——
    /// 那会让画面周期性地卡一下。
    /// </summary>
    private readonly HashSet<IntPtr> _badWindows = new();

    /// <summary>「平板端已手动退出」这条日志只打一次，别刷屏。</summary>
    private bool _quitLogged;

    /// <summary>上次打印过的设备序列号（变了才打日志）。</summary>
    private string? _lastSeenSerial;

    /// <summary>
    /// 多久之内不再尝试"屏幕全黑 → 改抓窗口"。
    ///
    /// 防止来回抖：屏幕黑 → 切窗口 → 窗口也抓不到 → 退回屏幕 → 屏幕又黑 → 再切…
    /// 每来一次切换都要重建编码器，平板端也会跟着重建解码器，画面会不停闪；
    /// 更糟的是这种死循环会让两端都停在"抓不到任何东西"的状态。
    /// </summary>
    private DateTime _windowFallbackCooldownUntil = DateTime.MinValue;

    /// <summary>连续抓到全黑屏幕帧的次数（避免冷启动或单帧黑屏误切到窗口模式）。</summary>
    private int _screenBlankCount;

    /// <summary>自动退回窗口采集前的原始屏幕/显示器目标，窗口不可用时还原回来。</summary>
    private CaptureTarget? _fallbackOriginTarget;

    /// <summary>
    /// 兜底切窗口时置 true：别让 <see cref="Target"/> 的 setter 把原目标清掉。
    ///
    /// 只在"屏幕全黑 → 改抓前台窗口"那一条路径上、赋值 <see cref="Target"/> 的
    /// 那一瞬间为 true（try/finally 包住）。
    /// </summary>
    private bool _keepFallbackOrigin;

    /// <summary>兜底期间"原目标已经有画面"连续确认了几次。</summary>
    private int _originRecoverStreak;

    /// <summary>下次探测"原目标有没有画面"的时刻。</summary>
    private DateTime _nextOriginProbeAt = DateTime.MinValue;

    /// <summary>兜底期间多久探测一次原目标（秒）。</summary>
    private const int OriginProbeIntervalSeconds = 5;

    /// <summary>
    /// 连续几次确认原目标有画面才切回去。
    ///
    /// 2 次 = 至少隔 <see cref="OriginProbeIntervalSeconds"/> 秒 —— 单次探测可能被
    /// 冷启动、锁屏动画、切分辨率那一瞬间骗过去，切回去马上又全黑就会来回抖
    /// （每次切换都要重建编码器 + 平板重建解码器）。
    /// </summary>
    private const int OriginRecoverConfirmations = 2;

    /// <summary>"明确选中的屏 / 区域持续全黑"这条提示是否已经打过。</summary>
    private bool _displayBlankLogged;

    /// <summary>采集目标切换的冷却时间（秒）。</summary>
    private const int WindowFallbackCooldownSeconds = 10;

    /// <summary>
    /// 清掉"窗口兜底"的全部状态。
    ///
    /// 采集目标被外部换掉时必须清 —— 否则"回到原目标"的恢复逻辑会把用户刚选的屏
    /// 又换成兜底之前那块（2026-12-24 实测：副屏黑屏 → 兜底抓窗口 → 用户在平板上
    /// 重选副屏 → 恢复逻辑又切回旧目标）。
    /// </summary>
    private void ResetFallbackState()
    {
        _fallbackOriginTarget = null;
        _originRecoverStreak = 0;
        _nextOriginProbeAt = DateTime.MinValue;
        _screenBlankCount = 0;
        _windowFailCount = 0;
        _windowBlankCount = 0;
        _displayBlankLogged = false;
        _screenCaptureWarned = false;
        _logonWindowSkippedLogged = false;
    }

    private static bool IsConsoleSession()
    {
        // 只有控制台会话里"某块显示器全黑"才可能是合法内容（空的第二块屏 / 黑壁纸）；
        // RDP 会话里屏幕 DC 本身可能就是空的，那种情况要保留"改抓窗口"的兜底。
        //
        // 判不出来（API 抛异常）一律当"不是控制台会话" —— 保守：宁可多兜底一次，
        // 也不要因为判错而把一块黑屏当成正常内容一直投着。
        try
        {
            return ScreenCapture.GetCurrentSessionId() == (int)Win32.WTSGetActiveConsoleSessionId();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 窗口兜底期间定期问一句：原来投的那块屏现在有画面了吗？有就切回去。
    ///
    /// 为什么需要：退回抓窗口是为了应对"RDP 会话里屏幕 DC 是空的"。
    /// 但用户随后可能把 RDP 断了 / 屏幕重新亮起来 —— 这时应该切回屏幕，
    /// 否则会一直停在窗口采集：帧率低（实测 7~8 fps）、投的也不是用户选的那块屏，
    /// 而且窗口一关就彻底没画面。
    ///
    /// 探测用一次性的 GDI 取样（<see cref="ScreenCapture.ProbeRegionLuma"/>），
    /// **不碰正在跑的采集流水线**；连续 <see cref="OriginRecoverConfirmations"/> 次
    /// 都有画面才切，避免来回抖。
    /// </summary>
    private void TryRecoverToOrigin()
    {
        CaptureTarget? origin = _fallbackOriginTarget;
        if (origin is null) return;

        // 只可能从"屏幕 / 显示器 / 区域"退回窗口；窗口目标没法用屏幕 DC 探测
        if (origin.Kind == SourceKind.Window) return;

        if (DateTime.UtcNow < _nextOriginProbeAt) return;
        _nextOriginProbeAt = DateTime.UtcNow.AddSeconds(OriginProbeIntervalSeconds);

        if (ScreenCapture.IsRegionBlank(origin.X, origin.Y, origin.Width, origin.Height))
        {
            _originRecoverStreak = 0;
            return;
        }

        if (++_originRecoverStreak < OriginRecoverConfirmations) return;

        Log?.Invoke($"屏幕画面已恢复，切回「{origin.Title}」");
        _originRecoverStreak = 0;
        _windowFallbackCooldownUntil = DateTime.UtcNow.AddSeconds(WindowFallbackCooldownSeconds);

        // setter 会顺手清掉兜底状态（_keepFallbackOrigin 为 false）
        Target = origin;
    }

    /// <summary>最后一次成功发出画面的时刻（用于看门狗）。</summary>
    private DateTime? _lastFrameSentAt;

    /// <summary>
    /// 设备（USB）掉线过没有。
    ///
    /// 用来实现"拔插 USB = 重新开始"：
    /// 用户在平板上点了「完全退出」之后，Windows 端不会自动拉起 App；
    /// 但如果用户**把 USB 拔了再插上**，那就当作"我又要看了" ——
    /// 清掉退出标记，恢复自动拉起。
    /// </summary>
    private volatile bool _deviceDisappeared;

    /// <summary>
    /// 调试用：把屏幕采集**假装**成"全黑"。
    ///
    /// 用来复现 2026-12-02 那次断链的触发条件：
    /// 屏幕采集返回全黑 → 采集目标切到「Windows 登录」窗口 → 那个窗口抓不到画面
    /// → 一帧都发不出去 → 平板端画面永久冻结、fps 变 0。
    ///
    /// 注意：**画面照发**，只是让"是不是全黑"的判断为真 ——
    /// 这样能直接看出链路会不会断，而不用等真的黑屏。
    /// </summary>
    public volatile bool SimulateBlankCapture;

    /// <summary>
    /// 调试用：假装当前**不在**安全桌面上。
    ///
    /// 配合 <see cref="SimulateBlankCapture"/> 可以强制走"屏幕黑 → 改抓窗口"
    /// 这条分支，用来验证：**即使走进了这条分支，也不会切到登录界面窗口。**
    /// </summary>
    public volatile bool SimulateNonSecureDesktop;

    /// <summary>平板分辨率变化后需要重算输出尺寸。</summary>
    private volatile bool _scaleDirty;

    /// <summary>
    /// 采集源的原始像素尺寸（缩放之前）。
    /// 用来算宽高比 —— 决定平板是按宽度还是按高度铺满。
    /// </summary>
    private int SourceWidth
    {
        get
        {
            if (Target.Kind == SourceKind.Window && Target.WindowHandle != IntPtr.Zero
                && Win32.GetClientRect(Target.WindowHandle, out var client) && client.Width > 0)
            {
                return client.Width;
            }
            return Target.Width;
        }
    }

    /// <summary>采集源的原始像素高度（缩放之前）。</summary>
    private int SourceHeight
    {
        get
        {
            if (Target.Kind == SourceKind.Window && Target.WindowHandle != IntPtr.Zero
                && Win32.GetClientRect(Target.WindowHandle, out var client) && client.Height > 0)
            {
                return client.Height;
            }
            return Target.Height;
        }
    }

    /// <summary>
    /// 实际生效的输出尺寸上限。
    ///
    /// 关键点：平板是按视频宽高比等比缩放显示的（letterbox），
    /// 所以视频宽高比与平板不一致时，平板一定会做拉伸 —— 画面就发虚。
    ///
    /// 解决办法：让视频尺寸尽量贴近平板的原生分辨率，
    /// 让平板的缩放系数接近 1（1:1 像素，不模糊）。
    /// 规则与平板端 VideoGeometry.contentRect 保持一致：
    ///   - 视频比屏幕"更宽" → 平板按宽度铺满 → 视频宽度取平板宽度；
    ///   - 视频比屏幕"更高" → 平板按高度铺满 → 视频高度取平板高度。
    /// 最终还要受 MaxWidth / MaxHeight（配置上限）约束。
    /// </summary>
    private (int MaxWidth, int MaxHeight) EffectiveLimits(int srcWidth, int srcHeight)
    {
        int maxW = MaxWidth;
        int maxH = MaxHeight;

        if (DeviceScreenWidth > 0 && DeviceScreenHeight > 0 && srcWidth > 0 && srcHeight > 0)
        {
            double srcAspect = (double)srcWidth / srcHeight;
            double dstAspect = (double)DeviceScreenWidth / DeviceScreenHeight;

            if (srcAspect > dstAspect)
            {
                // 平板按宽度铺满：视频宽度 = 平板宽度（高度按比例）
                int want = DeviceScreenWidth;
                maxW = maxW > 0 ? Math.Min(maxW, want) : want;
            }
            else
            {
                // 平板按高度铺满：视频高度 = 平板高度（宽度按比例）
                int want = DeviceScreenHeight;
                maxH = maxH > 0 ? Math.Min(maxH, want) : want;
            }
        }

        return (maxW, maxH);
    }

    /// <summary>
    /// 推流的最大宽度（0 表示不限制）。
    /// 默认 2560 —— 覆盖 2K 工位机。
    ///
    /// ⚠️ 这只是**上限**，实际推多少像素取决于源桌面本身。
    /// 源是 1920×1080 时，推 2560×1440 也不会多出细节（采集端不做放大）。
    /// </summary>
    public int MaxWidth { get; set; } = 2560;

    /// <summary>
    /// 推流的最大高度（0 表示不限制）。
    /// 默认 1440。
    /// </summary>
    public int MaxHeight { get; set; } = 1440;

    /// <summary>编码器名（建立连接后有效）。</summary>
    public string EncoderName => _encoder?.EncoderName ?? "未初始化";

    /// <summary>
    /// 当前实际用的编码器**是不是硬件编码**。
    ///
    /// 配置里选了 hardware 也不保证是硬件 —— 硬件编码器初始化失败时会**静默退回软件**
    /// （本机实测：Intel QSV 的 MFT 全部返回 MF_E_TRANSFORM_ASYNC_LOCKED）。
    /// 这个属性让界面能如实告诉用户"你选的硬件没用上"。
    /// </summary>
    public bool EncoderIsHardware => _encoder?.IsHardware ?? false;

    /// <summary>已发送帧数。</summary>
    public long FramesSent => _link.FramesSent;

    /// <summary>已发送的视频字节数（用于实测码率）。</summary>
    public long BytesSent => _link.BytesSent;

    /// <summary>实际使用的视频尺寸。</summary>
    public (int Width, int Height) VideoSize { get; private set; }

    /// <summary>状态变化。</summary>
    public event Action<string>? Log;

    /// <summary>连接状态变化。</summary>
    public event Action<LinkState>? StateChanged;

    /// <summary>统计信息（来自平板端）。</summary>
    public event Action<int, float>? StatsReceived;

    /// <summary>上次采集耗时（毫秒）。</summary>
    public double LastCaptureMs { get; private set; }
    /// <summary>最近一次采集各段的耗时（诊断用）。</summary>
    public string LastCaptureTimings => ScreenCapture.LastTimings;

    /// <summary>上次编码耗时（毫秒）。</summary>
    public double LastEncodeMs { get; private set; }

    // ★ 静止画面优化（2026-12-25）：桌面静止时相邻帧**完全一样**
    //   （实测抽样 29/29 相同），但代理每秒还在重复编码 20 帧一模一样的画面
    //   —— 编码那一段是 ~1.2 个核的纯浪费。
    //   做法：编码前逐字节比较，画面没变就**直接重发上一帧的编码结果**。
    private byte[]? _lastEncodedInput;      // 上次编码用的 NV12（副本，用于"画面有没有变"的比对）
    private int _lastEncodedInputLen;
    private int _frameUnchangedCount;       // 连续多少次"画面没变"
    private int _frameEncodeCount;          // 真编码了几帧

    /// <summary>"画面没变"的帧数 —— 代理状态日志里会显示。</summary>
    public int FrameUnchangedCount => _frameUnchangedCount;

    // ★ 静止时**降低采集频率**（2026-12-25）。
    //   静止帧跳过编码之后，剩下的最大开销是"BitBlt 读一个没变化的屏幕"
    //   （实测 44~51 ms/帧，20 fps ≈ 1.2 个核）。
    //   屏幕没变化时改成 5 fps 读屏，其余轮次直接重发缓存帧 ——
    //   平板那边帧率照旧（还是每轮都收东西）、画面不变。
    private const int StaticFrameIntervalMs = 200;     // 静止时整个循环的间隔（5 fps）
    private const int StaticEnterDelayMs = 1000;       // 连续多久没变化算"静止"
    private bool _screenStatic;
    private DateTime _lastScreenChangeAt = DateTime.UtcNow;
    private DateTime _nextStaticCaptureAt = DateTime.MinValue;
    private DateTime _staticSince = DateTime.MinValue;
    private int _lastFrameWidth, _lastFrameHeight;
    private bool _staticModeLogged;

    /// <summary>现在是不是"静止模式"（降频读屏）。</summary>
    public bool ScreenStatic => _screenStatic;

    /// <summary>真正编码的帧数。</summary>
    public int FrameEncodeCount => _frameEncodeCount;

    /// <summary>静止模式下实际跑的帧率（0 = 没在静止模式）。</summary>
    public int StaticFps => _screenStatic ? 1000 / StaticFrameIntervalMs : 0;


    /// <summary>上次发送耗时（毫秒）。</summary>
    public double LastSendMs { get; private set; }

    /// <summary>
    /// Windows 端实际产出的帧率（近 1 秒窗口）。
    ///
    /// ⚠️ 必须是**计算属性**。
    /// 之前它是 `AddFrameSample` 里顺手赋值的普通属性 ——
    /// 一旦停止发帧（比如采集目标切到了一个抓不到画面的窗口），
    /// 就再也不会有人去更新它，值会**永远冻结在最后一帧的数值上**。
    /// 实测出现过「日志里写着 18.0 fps，实际一帧都发不出去」的情况，
    /// 排查时被这条假数据带偏了很久。现在改成读的时候自己按时间窗裁剪。
    /// </summary>
    public double MeasuredFps
    {
        get
        {
            lock (_fpsWindow)
            {
                long cutoff = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
                while (_fpsWindow.Count > 0 && _fpsWindow[0] < cutoff)
                    _fpsWindow.RemoveAt(0);
                return _fpsWindow.Count;
            }
        }
    }

    /// <summary>帧率统计窗口（记录每帧时刻，近 1 秒内的帧数）。</summary>
    private readonly List<long> _fpsWindow = new();

    /// <summary>
    /// 自适应采集缩放系数。
    ///
    /// 采集（PrintWindow）在 RDP 会话里要 30~175ms，是帧率的主要瓶颈。
    /// 为了保证目标帧率，这里按实测耗时动态调整采集分辨率：
    /// 超预算就降一点，有余量就升一点。
    /// 调整是渐进的，不会来回抖动。
    /// </summary>
    private double _captureScale = 1.0;

    /// <summary>采集缩放下限（再低就没法看了）。</summary>
    private const double MinCaptureScale = 0.4;

    /// <summary>采集缩放上限。</summary>
    private const double MaxCaptureScale = 1.0;

    /// <summary>是否已经提示过"屏幕采集是黑的"。</summary>
    private bool _screenCaptureWarned;

    /// <summary>每隔多少帧评估一次缩放（避免频繁重建编码器）。</summary>
    private const int ScaleAdjustInterval = 30;

    /// <summary>距离上次调整缩放的帧数。</summary>
    private int _framesSinceScaleAdjust;

    /// <summary>单帧耗时的指数滑动平均（用来滤掉偶发尖峰）。</summary>
    private double _frameMsEma;

    /// <summary>
    /// 是否允许**自适应降采集分辨率**。
    ///
    /// ⚠️ 默认开着（为了凑目标帧率）。但用户明确选了"副屏分辨率"之后**必须关掉** ——
    ///    否则自适应缩放会为了凑 60fps 把分辨率降回去（实测 100% → 90%），
    ///    清晰度刚提上来又被压回去，等于白干。
    /// </summary>
    public bool AdaptiveScaleEnabled { get; set; } = true;

    /// <summary>
    /// 根据**实测帧率**调整采集分辨率。
    ///
    /// ⚠️ 以前是按"单帧耗时"（采集+编码+发送）判断的 —— 那个值**极不稳定**：
    ///    采集是**流水线**（多个线程并行），消费端取帧时
    ///    *有时*要等新帧（耗时 35 ms），*有时*帧早就转好了（耗时 0.1 ms）。
    ///    于是这个值在 0 和 37 之间来回跳，控制器就跟着
    ///    100% → 90% → 97% → 100% → … **无限震荡**，
    ///    每次变化都要重建编码器（平板端也要重建解码器）→ 画面周期性卡顿。
    ///    （实测日志里这个循环每 10 秒就复现一次。）
    ///
    /// 改用**实测帧率**（1 秒窗口）跟目标帧率比 —— 这才是用户真正在意的量，
    /// 而且它天生稳定：
    ///   * 明显达不到目标 → 降一档分辨率试试；
    ///   * 稳定达到目标且有余量 → 慢慢升回去（要求**连续两次**达标，避免震荡）；
    ///   * 降了也没用 → 恢复并停止折腾（瓶颈不在分辨率，比如安全桌面或网络）。
    /// </summary>
    private void AdjustCaptureScale(double frameMs)
    {
        _frameMsEma = _frameMsEma <= 0 ? frameMs : _frameMsEma * 0.7 + frameMs * 0.3;

        // 用户锁定了采集分辨率（选了副屏分辨率）→ 不许自适应缩放把它降回去
        if (!AdaptiveScaleEnabled)
        {
            if (_captureScale < MaxCaptureScale)
            {
                _captureScale = MaxCaptureScale;
                Log?.Invoke("已锁定采集分辨率（用户选了副屏分辨率），恢复 100% 缩放");
            }
            return;
        }

        // 预热期不调整：刚连上时前几帧特别慢（建编码器、分配位图）
        if (_warmupFrames < 30)
        {
            _warmupFrames++;
            return;
        }

        if (++_framesSinceScaleAdjust < ScaleAdjustInterval) return;
        _framesSinceScaleAdjust = 0;

        double target = Math.Max(1, Fps);
        double fps = MeasuredFps;
        if (fps <= 0) return;   // 还没跑起来，别乱调

        double old = _captureScale;

        if (_scaleDropUseless)
        {
            // 已经证明降分辨率没用（远程桌面里 PrintWindow 是固定开销），
            // 不再折腾，保持画质。
            return;
        }

        if (_awaitingScaleCheck)
        {
            // 上一次降分辨率之后，看看帧率有没有真的涨上来
            _awaitingScaleCheck = false;
            if (fps < _fpsBeforeDrop * 1.05)
            {
                _captureScale = _lastScaleBeforeDrop;
                _scaleDropUseless = true;
                Log?.Invoke($"降分辨率对帧率没有帮助（瓶颈不在采集分辨率，" +
                            $"{_fpsBeforeDrop:F1} → {fps:F1} fps），已恢复到 {_captureScale:P0} 分辨率");
                return;
            }
        }

        if (fps < target * 0.75)
        {
            // 明显达不到目标帧率 → 降一档试试
            _lastScaleBeforeDrop = _captureScale;
            _fpsBeforeDrop = fps;
            _awaitingScaleCheck = true;
            _captureScale = Math.Max(MinCaptureScale, _captureScale * 0.90);
            _scaleGoodStreak = 0;
        }
        else if (fps >= target * 0.98)
        {
            // 达标了。**连续两次**达标才升回去 —— 单次达标可能只是运气好
            // （否则会在 90% ↔ 97% 之间来回抖）。
            _scaleGoodStreak++;
            if (_scaleGoodStreak >= 2 && _captureScale < MaxCaptureScale)
            {
                _captureScale = Math.Min(MaxCaptureScale, _captureScale * 1.08);
                _scaleGoodStreak = 0;
            }
        }
        else
        {
            _scaleGoodStreak = 0;
        }

        if (Math.Abs(_captureScale - old) < 0.001) return;

        Log?.Invoke($"自适应分辨率: 缩放系数 {old:P0} → {_captureScale:P0}"
                    + $"（实测 {fps:F1} fps / 目标 {target:F0} fps，单帧 {_frameMsEma:F0} ms）");
    }

    /// <summary>预热期已处理的帧数。</summary>
    private int _warmupFrames;

    /// <summary>等待验证"上一次降分辨率是否有效"。</summary>
    private bool _awaitingScaleCheck;

    /// <summary>降分辨率之前的缩放系数。</summary>
    private double _lastScaleBeforeDrop = 1.0;

    /// <summary>降分辨率之前的实测帧率。</summary>
    private double _fpsBeforeDrop;

    /// <summary>连续"帧率达标"的次数（升分辨率前要连续两次）。</summary>
    private int _scaleGoodStreak;

    /// <summary>已确认"降分辨率对帧率没用"（固定开销型瓶颈）。</summary>
    private bool _scaleDropUseless;

    /// <summary>平板端改变了触摸回传开关。</summary>
    public event Action<bool>? TouchReturnChanged;

    /// <summary>平板端信息就绪（设备名 + 原生分辨率）。</summary>
    public event Action<string, int, int>? DeviceInfoReceived;

    /// <summary>平板端请求切换到某个 Windows 会话。</summary>
    public event Action<int>? SelectSessionRequested;

    /// <summary>
    /// 文件传输：对端（接收方）开始传文件，参数是文件名 + 总大小。
    ///
    /// 只在**我们是接收方**（对端是发起方）时触发。
    /// </summary>
    public event Action<string, long>? FileTransferStarted;

    /// <summary>
    /// 文件传输：收到完整文件，参数是文件名、大小、**临时文件路径**、reqId、来源 id。
    ///
    /// ⚠️ 传的是磁盘上的临时文件路径，不是 byte[]（大文件整进内存会 OOM）。
    /// 调用方把它移到最终位置、删掉临时文件，然后回 <see cref="SendFileAckAsync"/>。
    ///
    /// reqId 为空 = 平板主动发的；非空 = 我们请求的下载（见 <see cref="RequestRemoteFileAsync"/>）。
    ///
    /// **来源 id**：空 = 主平板；非空 = 广播模式下的某台副屏（值是它的地址）。
    /// 回 Ack 时必须用同一个 id —— 回给主平板的话，发起方永远收不到确认。
    /// </summary>
    public event Action<string, long, string, string, string>? FileTransferReceived;

    /// <summary>
    /// 文件传输：我们发起的传输完成，对端确认把文件保存到了 [savedPath]。
    /// 第二个参数是这轮传输的 reqId，第三个是目标平板的 id。
    /// </summary>
    public event Action<string, string, string>? FileTransferAcked;

    /// <summary>
    /// 收到平板的目录列表（回复 <see cref="RequestRemoteListAsync"/>）。
    /// 参数：reqId、相对路径、可浏览的根（只有列根时非空）、条目、来源平板 id。
    /// </summary>
    public event Action<string, string, List<Protocol.FileRoot>, List<Protocol.FileEntry>, string>? RemoteListReceived;

    /// <summary>
    /// **平板请求浏览电脑的文件**（它发来 FileListReq / FileGetReq）。
    ///
    /// 参数：reqId、相对路径、是不是下载请求、来源平板 id。
    /// 代理（<c>ScreenLink.Agent</c>）订阅它，用 <see cref="SharedFolders"/> 回应。
    ///
    /// ⚠️ 这条和 <see cref="RemoteListReceived"/> 是**相反方向**的：
    ///    那个是"平板给我列表"（PC 浏览平板），这个是"平板要我给它列表"。
    /// </summary>
    public event Action<string, string, bool, string>? RemoteBrowseRequested;

    /// <summary>
    /// 电脑上允许平板浏览的共享目录（PC → 平板方向）。
    ///
    /// 由代理在启动 / 配置变化时设置；空 = 这个功能关闭。
    /// </summary>
    public SharedFolderBrowser? SharedFolders { get; set; }

    /// <summary>最近一次测到的链路往返延迟（毫秒，Ping/Pong）。</summary>
    public double LinkRttMs => _link.RttMs;

    /// <summary>测到链路往返延迟时触发。</summary>
    public event Action<double>? RttMeasured;

    /// <summary>
    /// 实际使用的帧间隔（毫秒）。
    /// <summary>
    /// 目标帧间隔（毫秒），随 <see cref="Fps"/> 实时生效（界面调帧率滑块无需重连）。
    /// </summary>
    private double FrameIntervalMs => 1000.0 / Math.Max(1, Fps);


    /// <summary>
    /// 根据平板端上报的"在途帧数"做拥塞控制。
    /// </summary>
    private void AdjustForPendingFrames(int pending)
    {
        _pendingFrames = pending;

        // 60fps 高帧率时，网络传输 + 硬解管线自然存在 2~3 帧在途，适当放宽避免误限流
        int targetDepth = Fps >= 45 ? 3 : 2;

        if (pending > targetDepth)
        {
            // 按超出量决定暂停多久（解码器按帧间隔一个个消化）
            int over = pending - targetDepth;
            int pauseMs = (int)Math.Clamp(over * FrameIntervalMs, 10, 400);
            _pauseUntil = DateTime.UtcNow.AddMilliseconds(pauseMs);
        }
        else if (pending == 0)
        {
            // 解码器闲着 —— 立刻恢复发送，别让它等
            _pauseUntil = DateTime.MinValue;
        }
    }

    /// <summary>平板端最近上报的在途帧数。</summary>
    private int _pendingFrames = -1;



    /// <summary>暂停发送的截止时刻（用于让平板端排空解码队列）。</summary>
    private DateTime _pauseUntil = DateTime.MinValue;

    /// <summary>
    /// 提供可投屏会话目录的回调。
    /// 由服务（Session 0）实现 —— 它是唯一能枚举所有会话的地方。
    /// </summary>
    public Func<SessionCatalog.Catalog>? SessionCatalogProvider { get; set; }

    /// <summary>
    /// 当前正在投屏的会话 id。
    /// 由 <see cref="SessionListProvider"/> 提供的目录里带出来。
    /// </summary>
    public int CurrentSessionId { get; private set; }

    /// <summary>平板端原生屏幕宽度（0 = 未知）。</summary>
    public int DeviceScreenWidth { get; private set; }

    /// <summary>平板端原生屏幕高度（0 = 未知）。</summary>
    public int DeviceScreenHeight { get; private set; }

    public LinkSessionRunner(AdbTunnel adb)
    {
        _adb = adb;
        // DXGI 复制的诊断（原生崩溃前最后一行日志就靠它定位是哪个输出）
        DxgiCapture.Trace = msg => Log?.Invoke(msg);
        // 链路级诊断转发到本对象的日志通道 —— Agent 是 WinExe、Service 是 Windows 服务，
        // 两者都没有控制台，以前 LinkSession 里的 Console.WriteLine 全是白写。
        _link.Log += msg => Log?.Invoke(msg);
        _link.StateChanged += s =>
        {
            // 重新连上就把"上次断开的原因"清掉 —— 否则界面会一直挂着一条
            // 已经过时的故障提示（用户以为现在还有问题）。
            if (s == LinkState.Connected)
            {
                LastDisconnectReason = "";
                LastDisconnectKind = DisconnectKind.Unknown;
            }
            StateChanged?.Invoke(s);
        };
        _link.StatsReceived += (fps, ms) =>
        {
            StatsReceived?.Invoke(fps, ms);
        };

        // ⚠️ **必须订阅 Disconnected**。
        //
        // 断线的真正原因（"负载读取中断" / "帧长度非法: 1234" / "平板端主动断开"）
        // 只在 LinkSession 的这个事件里。不订阅的话它只往 `LinkSession.Log` 里写，
        // 而推流循环抛的是自己造的那句「链路已断开（状态 Disconnected）」——
        // 日志里只剩这句话，用户和排查者**永远看不到根因**
        // （这一轮就吃过亏：查了半小时才发现是协议层帧长度非法）。
        _link.Disconnected += (kind, detail) =>
        {
            LastDisconnectKind = kind;
            LastDisconnectReason = detail;
            LastDisconnectAt = DateTime.UtcNow;
            Log?.Invoke($"链路断开[{kind}]: {detail}");
        };
        _link.PendingFramesReceived += pending => AdjustForPendingFrames(pending);
        _link.OptionsChanged += on => TouchReturnChanged?.Invoke(on);
        _link.InputReceived += OnInput;
        _link.SelectSessionReceived += id => SelectSessionRequested?.Invoke(id);
        _link.SelectDisplayReceived += OnSelectDisplay;
        _link.DisplayListRefreshRequested += () => _ = RefreshDisplaysAsync();
        _link.KeyEventReceived += (vk, ch, down, mods) => OnKeyEvent(vk, ch, down, mods);
        _link.CtrlAltDelReceived += OnCtrlAltDel;
        _link.RemoteLogonReceived += OnRemoteLogon;
        _link.FileTransferStarted += (name, size) => FileTransferStarted?.Invoke(name, size);
        _link.FileTransferReceived += (name, size, data, reqId) =>
            FileTransferReceived?.Invoke(name, size, data, reqId, PrimaryId);
        _link.FileTransferAcked += (savedPath, reqId) => FileTransferAcked?.Invoke(savedPath, reqId, PrimaryId);
        _link.RemoteListReceived += (reqId, relPath, roots, entries) =>
            RemoteListReceived?.Invoke(reqId, relPath, roots, entries, PrimaryId);
        // 平板要浏览电脑：转发给代理（它用 SharedFolders 回应）
        _link.RemoteBrowseRequested += (reqId, relPath, isDownload) =>
            RemoteBrowseRequested?.Invoke(reqId, relPath, isDownload, PrimaryId);

        // 桌面 attach 的结果变化时记一笔 ——
        // 会话锁屏/解锁时输入桌面会换，抓不到新桌面是最难查的一类问题。
        //
        // ⚠️ `Win32.AttachChanged` 是**静态**事件：匿名 lambda 会把这个 runner
        //    （连带采集引擎、编码器、链路）永久钉住 —— 界面「停止自动连接」之后
        //    那些对象还在，下一轮再 new 一个就多一份。所以存下委托，Dispose 时摘掉。
        _attachChangedHandler = d => Log?.Invoke($"桌面 attach: {d}");
        Win32.AttachChanged += _attachChangedHandler;
        _link.RttMeasured += rtt => RttMeasured?.Invoke(rtt);

        // 配对认证失败 → 往上抛（界面要显示"平板还没配对"这类提示）+
        // 记进日志（用户排查时第一眼要能看到原因）。
        _link.AuthFailed += message =>
        {
            LastAuthFailure = _link.LastAuthFailure;
            Log?.Invoke($"配对认证失败: {message}");

            // 审计：配对（匹配）失败 —— 谁、从哪、为什么
            ConnectionAudit.Pairing(_auditRemote.Length > 0 ? _auditRemote : PrimaryAddress,
                null, false, DescribeAuthFailure(_link.LastAuthFailure));

            AuthFailed?.Invoke(_link.LastAuthFailure, message);
        };

        _link.DeviceInfoReceived += (name, w, h) =>        {
            bool changed = w != DeviceScreenWidth || h != DeviceScreenHeight;
            DeviceName = name;

            // 审计：配对（匹配）成功
            ConnectionAudit.Pairing(_auditRemote.Length > 0 ? _auditRemote : PrimaryAddress,
                name, true, null);

            DeviceScreenWidth = w;
            DeviceScreenHeight = h;
            DeviceInfoReceived?.Invoke(name, w, h);

            // 平板分辨率变了 → 重新计算输出尺寸，让视频与平板 1:1 像素
            if (changed && w > 0 && h > 0)
            {
                Log?.Invoke($"平板分辨率: {w}x{h}，重新计算推流尺寸");
                _scaleDirty = true;
            }
        };
    }

    /// <summary>启动（连接 + 推流）。</summary>
    public void Start()
    {
        if (_streamTask is not null) return;

        if (_disposed) return;

        _cts = new CancellationTokenSource();
        _link.TouchReturnEnabled = TouchReturn;

        _superviseTask = Task.Run(() => SuperviseAsync(_cts.Token));

        // 广播：另起一个循环去发现并连接副屏平板。
        // 与主链路**完全独立** —— 副屏连不上 / 变慢都不影响主链路。
        _peersCts = new CancellationTokenSource();
        _peersTask = Task.Run(() => PeerSuperviseAsync(_peersCts.Token));
    }

    /// <summary>
    /// 让监督循环重新选路（改了链路模式/平板地址之后调用）。
    ///
    /// 为什么需要：监督循环一旦连上就卡在 `await _streamTask` 上，
    /// 配置里的链路模式变了它完全不知道 —— 必须主动把链路掐断，
    /// 让推流循环抛异常退出，监督循环才会在下一轮按新模式重连。
    /// </summary>
    public void RestartLink()
    {
        // ⚠️ 只有**真的连着**的时候才置标记。
        //    没连接时置了也没人消费，会一直留到下一次真正断线，
        //    把那次真故障误报成"连接方式已变更"（日志里就查不到原因了）。
        if (_link.State == LinkState.Disconnected) return;

        _restartRequested = true;
        try { _link.Disconnect(); } catch { }
    }

    /// <summary>是否刚主动掐过链路（RestartLink 置位，各处 catch 消费）。</summary>
    private volatile bool _restartRequested;

    /// <summary>
    /// 取走"主动重启"标记。
    ///
    /// 返回 true 表示这次断开是配置变更导致的，不是故障，调用方应当安静处理。
    /// </summary>
    private bool ConsumeRestartRequest()
    {
        if (!_restartRequested) return false;
        _restartRequested = false;
        return true;
    }

    /// <summary>停止。</summary>
    public async Task StopAsync()
    {
        try { _cts?.Cancel(); } catch { }
        try { _peersCts?.Cancel(); } catch { }

        _link.Disconnect();

        // 副屏也要断开（否则它们的 socket 还开着，端口不释放）
        await DisconnectAllPeersAsync();

        if (_superviseTask is not null)
        {
            try { await _superviseTask; } catch { }
        }
        if (_streamTask is not null)
        {
            try { await _streamTask; } catch { }
        }
        if (_peersTask is not null)
        {
            try { await _peersTask; } catch { }
        }

        _superviseTask = null;
        _streamTask = null;
        _peersTask = null;
        _cts?.Dispose();
        _cts = null;
        _peersCts?.Dispose();
        _peersCts = null;

        // ⚠️ **必须关掉监听器**。
        //
        // 以前 StopAsync / DisposeAsync 都不关它 → 停掉自动连接后，
        // 监听 socket 仍然占着 0.0.0.0:50000：
        //   * 端口不释放 → 别的实例起不来；
        //   * 进来的连接会被 AcceptAsync 接走，但**没人消费也不释放**
        //     → socket 句柄泄漏。
        StopListener();
    }

    /// <summary>
    /// 关掉"等平板主动连入"的监听器（并作废正在等的 accept）。
    /// </summary>
    private void StopListener()
    {
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _pendingAccept = null;
    }

    /// <summary>
    /// 监督循环：保持链路与 TCP 连接，失败自动重试。
    ///
    /// 三种链路模式（<see cref="LinkMode"/>）：
    ///   * <c>usb</c>  —— 只等 USB（adb forward）；
    ///   * <c>wifi</c> —— 只走局域网（UDP 发现 → TCP 直连）；
    ///   * <c>auto</c> —— 插着 USB 就用 USB，没插就找 WiFi。
    ///
    /// 三条路最后都收敛到"连上平板 50000 端口的 TCP 服务端"，
    /// 所以握手、推流、输入回注全部共用一套代码。
    /// </summary>
    private async Task SuperviseAsync(CancellationToken ct)
    {
        int backoffMs = 500;
        bool loggedNoDevice = false;
        bool loggedNoWifi = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                string mode = (LinkMode ?? "auto").Trim().ToLowerInvariant();

                // 上一轮可能残留（正常路径在 finally 里清，这里是兜底）
                if (_link.State != LinkState.Disconnected)
                {
                    _link.Disconnect();
                    _capture.Paused = true;
                }

                // ------------------------------------------------------------------
                // 平板主动连入（任何模式都要支持）
                //
                // 用户在平板上点「手动连接」是**明确意图**，优先级最高 ——
                // 哪怕现在正插着 USB 走隧道，也得把监听挂起来接住它。
                // 监听 socket 很轻（只是 accept 挂在那儿），常驻没有代价。
                // ------------------------------------------------------------------
                if (AcceptIncoming)
                {
                    EnsureListener();

                    if (_pendingAccept is { IsCompleted: true })
                    {
                        TcpClient? incoming = await _pendingAccept;
                        _pendingAccept = null;
                        if (incoming is not null)
                        {
                            await TryIncomingAsync(incoming, ct);
                            backoffMs = 500;
                            continue;   // 推流循环退出后重来
                        }

                        // accept 失败（连接被中止等）→ 重新挂上，别让监听"哑掉"
                        EnsureListener();
                    }
                }

                // ------------------------------------------------------------------
                // WiFi 模式：完全不走 adb（平板上不用开 USB 调试）
                // ------------------------------------------------------------------
                if (mode is "wifi" or "lan" or "network")
                {
                    if (await TryConnectWifiAsync(ct, () => loggedNoWifi, v => loggedNoWifi = v))
                    {
                        backoffMs = 500;
                        loggedNoWifi = false;
                        continue;   // 推流循环退出后重来
                    }

                    backoffMs = await DelayBeforeRetryAsync(ct, backoffMs);
                    continue;
                }

                // ------------------------------------------------------------------
                // USB 模式（auto 也会先试这条）
                // ------------------------------------------------------------------
                string? serial = Serial;
                if (string.IsNullOrEmpty(serial))
                {
                    List<string> devices = await _adb.ListDevicesAsync();

                    // ⚠️ **跳过安卓模拟器**（序列号形如 emulator-5554）：
                    //    机器上同时插着平板和模拟器时，adb 列表第一个可能是模拟器 ——
                    //    它上面通常没装我们的 App，连上以后只会"连上→断开"空转
                    //    （实测日志里满屏 PeerClosed，每秒一轮）。
                    List<string> physical = devices
                        .Where(d => !d.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (physical.Count > 0) devices = physical;

                    if (devices.Count == 0)
                    {
                        // 设备（USB）掉线了 —— 记下来。
                        // 之后再插上时，"用户手动退出"就该作废了：
                        // 拔插 USB 是用户明确表达的"重新开始"。
                        _deviceDisappeared = true;
                        AdbDeviceName = "";
                        ActiveSerial = "";

                        // auto 模式：USB 没有就看 WiFi 有没有。
                        // 这正是"拔了线画面还在"的实现（用户最先问的就是这个）。
                        if (mode == "auto" &&
                            await TryConnectWifiAsync(ct, () => loggedNoWifi, v => loggedNoWifi = v))
                        {
                            backoffMs = 500;
                            loggedNoWifi = false;
                            continue;
                        }

                        // 静默等待设备接入，避免每轮刷屏
                        if (!loggedNoDevice)
                        {
                            Log?.Invoke(mode == "auto"
                                ? "等待设备接入（插 USB 或打开平板上的 App）…"
                                : "等待安卓设备接入 USB…（插上后自动投屏）");
                            loggedNoDevice = true;
                        }
                        // ⚠️ 这里是 auto 模式"USB 不在 → 试 WiFi"那条路：
                        //    认证失败时同样要等 30 秒（每 1 秒去戳一次，
                        //    平板那边就可能弹一次「配对这台电脑」）。
                        if (LastAttemptFailedAuth)
                        {
                            backoffMs = await DelayBeforeRetryAsync(ct, backoffMs);
                        }
                        else
                        {
                            await Task.Delay(1000, ct);
                        }
                        continue;
                    }
                    loggedNoDevice = false;
                    serial = devices[0];
                    // 只在设备变化时打日志 —— 平板端退出后我们会安静地轮询等待，
                    // 每轮都打「检测到设备」同样会刷屏。
                    if (serial != _lastSeenSerial)
                    {
                        // 显示**名字**而不是序列号：多台平板时序列号根本分不清。
                        AdbDeviceName = await QueryDeviceNameAsync(serial);
                        Log?.Invoke($"检测到设备: {AdbDeviceName}（{serial}）");
                        _lastSeenSerial = serial;
                    }
                }

                // 2. 启动平板端应用（若未运行），保证 50000 端口有人监听
                //
                // ⚠️ 但用户**在平板上点了「完全退出」**的话就不能再拉起来了 ——
                // 否则"退出"会被立刻撤销（用户反馈：退出后又被自动拉起来）。
                // 平板端退出时会写一个标记文件，这里先问一下。
                //
                // 例外：**拔插过 USB** 就恢复自动拉起 ——
                // 拔线再插上是用户明确表达的"重新开始"，比退出标记更重要。
                bool quitRequested = false;
                try
                {
                    quitRequested = await _adb.IsAndroidAppQuitRequestedAsync(serial);
                }
                catch { /* 读不到标记就当没有 */ }

                // ⚠️ **把「平板端已手动退出」这个状态记下来**（2026-12-30）。
                //    代理这时会安静地等着（不建隧道、不连），
                //    用户在 Windows 端看到的却是"连不上"却不知道为什么 ——
                //    健康文件会带上这个标志，界面据此明确告诉用户
                //    「平板端已退出投屏，请重新打开 App」。
                TabletQuitRequested = quitRequested;

                if (quitRequested && _deviceDisappeared)
                {
                    Log?.Invoke("检测到 USB 拔插，清除平板端的「已手动退出」标记，恢复自动投屏");
                    await _adb.ClearAndroidQuitMarkerAsync(serial);
                    _deviceDisappeared = false;
                    quitRequested = false;
                }

                if (quitRequested)
                {
                    if (!_quitLogged)
                    {
                        Log?.Invoke("平板端已手动退出，不再自动拉起（拔插 USB 或在平板上重新打开 App 可恢复）");
                        _quitLogged = true;
                    }

                    // ⚠️ 平板端已经退出，就**不要建隧道、不要连** ——
                    // 连过去没人监听，只会不停地「连接→断开→重连」刷屏。
                    // 这里安静地等着：
                    //   * 用户重新插 USB → 上面那段逻辑会清掉退出标记并恢复投屏；
                    //   * 用户在平板上重新打开 App → 它自己会清标记，下一轮就恢复。
                    // 代理**不退出** —— 退出了服务会立刻再拉起一个，又变成死循环。
                    await Task.Delay(2000, ct);
                    continue;
                }

                _quitLogged = false;

                try { await _adb.LaunchAndroidAppAsync(serial, AndroidPackage, AndroidActivity); } catch { /* 忽略 */ }

                // 3. 建立 USB 隧道
                int localPort = await _adb.CreateForwardAsync(serial, DevicePort);
                ActiveTransport = "usb";
                ActiveSerial = serial ?? "";

                // ⚠️ **这是唯一**把 IsUsbTransport 置 true 的地方。
                //    adb forward 的本地端是 127.0.0.1，局域网里谁也连不进来，
                //    所以这条路免配对认证。其余所有路径（WiFi 拨号、平板主动连入、
                //    广播副屏）都必须认证 —— 见各处 ApplyPairing(link, usb: false)。
                ApplyPairing(_link, usb: true);

                Log?.Invoke($"已建立 USB 隧道: 127.0.0.1:{localPort} → 平板:{AdbTunnel.DevicePort}");

                try
                {
                    // 4. 连接并持续推流
                    // 审计：来源先填好（配对事件就发生在 ConnectAsync 里面）
                    _auditConnectedAt = DateTime.Now;
                    _auditRemote = $"127.0.0.1:{localPort}";
                    _auditTransport = "usb";

                    await _link.ConnectAsync(localPort, ct);
                    Log?.Invoke("已连接平板端，开始推流（USB）");

                    ConnectionAudit.Connect("usb", _auditRemote, _link.DeviceName, true);

                    // 4.1 平板分辨率：优先用平板端上报的（旧版本没有就问 adb）
                    await EnsureDeviceScreenSizeAsync(serial, ct);

                    // 4.2 把可投屏的会话列表告诉平板端（平板端可选择投哪个会话）
                    await SendSessionListAsync(ct);

                    // 4.3 把显示器列表告诉平板端（平板端可选择投主屏还是副屏）
                    await SendDisplayListAsync(ct);

                    // 4.4 告诉平板端当前的运行状态（能不能注入输入）
                    await SendStatusAsync(ct);

                    backoffMs = 500;
                    _capture.Paused = false;   // 开始推流 → 恢复采集
                    _streamTask = Task.Run(() => StreamLoopAsync(ct), ct);
                    await _streamTask;
                }
                finally
                {
                    // 审计：断开（带连接时长）
                    if (_auditConnectedAt != DateTime.MinValue)
                    {
                        ConnectionAudit.Disconnect(_auditTransport, _auditRemote, _link.DeviceName,
                            DateTime.UtcNow - _auditConnectedAt, null);
                        _auditConnectedAt = DateTime.MinValue;
                    }

                    // 没在推流就别再读屏了 ——
                    // 采集线程是常驻的，不暂停的话**没人看的时候也在满负荷读屏**
                    // （实测白白吃掉 1.3 个核）。
                    _capture.Paused = true;
                    _link.Disconnect();
                    ActiveTransport = "";
                    try { await _adb.RemoveForwardAsync(localPort); } catch { /* 忽略 */ }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // 设备可能被拔出：下一轮会重新走"查找设备"分支，
                // 因此这里要把"已提示无设备"的标记复位，设备重新接入时才会正常提示。
                loggedNoDevice = false;

                // 主动掐链路（配置变更）不算故障
                if (ConsumeRestartRequest())
                    Log?.Invoke("连接方式已变更，正在按新配置重新连接…");
                else
                    Log?.Invoke($"连接中断: {ex.Message}，等待设备或自动重连…");
            }

            try { backoffMs = await DelayBeforeRetryAsync(ct, backoffMs); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// 走 WiFi 连平板：**等平板连入** / 发现 / 拨号，三条路谁先成就用谁。
    ///
    /// 返回 true 表示"连上过并且推流循环正常退出"（需要重来），
    /// false 表示没连上（调用方决定退避多久）。
    /// </summary>
    private async Task<bool> TryConnectWifiAsync(CancellationToken ct, Func<bool> isLogged,
                                                 Action<bool> setLogged)
    {
        // 0. 先把监听挂起来 —— 平板可能在任何时刻主动连进来。
        //    这条路优先级最高：用户都手动点「连接」了，别跟他抢。
        if (AcceptIncoming)
        {
            EnsureListener();

            // 已经有人连上了（上一轮 accept 完成了）→ 直接用
            if (_pendingAccept is { IsCompleted: true })
            {
                TcpClient? ready = await _pendingAccept;
                _pendingAccept = null;
                if (ready is not null) return await TryIncomingAsync(ready, ct);
                EnsureListener();   // accept 失败 → 重新挂上
            }
        }

        // 1. 找平板：手填地址优先，否则 UDP 广播发现
        //
        // 地址允许写成 `host:port` —— 跨网段时用户常常做端口转发，
        // 目标端口不是 5000（见 HostPort.Parse 的注释）。
        string host = (WifiHost ?? "").Trim();
        int port = WifiPort > 0 ? WifiPort : 50000;

        if (!string.IsNullOrEmpty(host))
        {
            var parsed = HostPort.Parse(host, port);
            if (parsed is { } hp)
            {
                host = hp.Host;
                port = hp.Port;
            }
        }

        bool usedConfiguredHost = !string.IsNullOrEmpty(host);
        if (string.IsNullOrEmpty(host))
        {
            // 广播发现期间也要盯着监听 socket —— 否则平板主动连进来
            // 要等发现超时（3 秒）才被接住，用户会觉得"点了没反应"。
            Task<LanDiscovery.FoundTablet?> discover = LanDiscovery.DiscoverAsync(
                DiscoveryPort > 0 ? DiscoveryPort : 50001,
                DiscoveryTimeoutMs > 0 ? DiscoveryTimeoutMs : 3000,
                null, ct);

            Task<TcpClient?>? accept = _pendingAccept;

            if (accept is not null)
            {
                Task first = await Task.WhenAny(discover, accept);
                if (first == accept)
                {
                    TcpClient? client = await accept;
                    _pendingAccept = null;
                    if (client is not null)
                    {
                        // 发现任务还在跑，让它自己结束（它有超时，不会泄漏）
                        _ = discover.ContinueWith(_ => { }, TaskScheduler.Default);
                        return await TryIncomingAsync(client, ct);
                    }

                    // accept 失败 → 重新挂上，否则监听会"哑掉"
                    EnsureListener();
                }
            }

            LanDiscovery.FoundTablet? found = await discover;

            if (found is null)
            {
                if (!isLogged())
                {
                    Log?.Invoke("WiFi 模式：没找到平板。请确认平板与电脑在同一局域网且平板端已开启「网络模式」，" +
                                "或在平板上填本机 IP 主动连过来（见设置窗口的「连接方式」）。");
                    setLogged(true);
                }
                return false;
            }

            host = found.Address;
            if (found.Port > 0) port = found.Port;
            if (found.Name.Length > 0 && found.Name != found.Address)
                AdbDeviceName = found.Name;

            Log?.Invoke($"WiFi 发现平板: {found.Name}（{host}:{port}）");
        }

        setLogged(false);

        // 2. 连过去（若保存的旧 IP 连不上，自动再跑一次局域网 UDP 发现兜底，避免换 WiFi 后旧 IP 永久卡死）
        async Task<IPAddress?> ResolveIpv4Async(string targetHost)
        {
            if (IPAddress.TryParse(targetHost, out IPAddress? parsedIp)) return parsedIp;
            try
            {
                IPAddress[] all = await Dns.GetHostAddressesAsync(targetHost, ct);
                return all.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            }
            catch (Exception ex)
            {
                Log?.Invoke($"WiFi 模式：解析主机名 {targetHost} 失败: {ex.Message}");
                return null;
            }
        }

        IPAddress? addr = await ResolveIpv4Async(host);
        if (addr is null)
        {
            Log?.Invoke($"WiFi 模式：找不到 {host} 的 IPv4 地址");
            return false;
        }

        bool connectedOnce = false;
        try
        {
            ActiveTransport = "wifi";

            // WiFi 拨号：真实局域网地址，必须认证
            ApplyPairing(_link, usb: false);

            try
            {
                await _link.ConnectAsync(addr, port, ct);
            }
            catch (Exception firstEx) when (usedConfiguredHost && !ct.IsCancellationRequested && !ConsumeRestartRequest())
            {
                // 手填/缓存的旧地址连不上 → 自动广播找一次当前局域网里的平板
                Log?.Invoke($"WiFi 连接 {addr}:{port} 失败（{firstEx.Message}），尝试局域网自动发现…");
                _link.Disconnect();
                var fallback = await LanDiscovery.DiscoverAsync(
                    DiscoveryPort > 0 ? DiscoveryPort : 50001,
                    DiscoveryTimeoutMs > 0 ? DiscoveryTimeoutMs : 3000,
                    null, ct);
                if (fallback is null || string.IsNullOrEmpty(fallback.Address))
                    throw;

                int fbPort = fallback.Port > 0 ? fallback.Port : port;
                IPAddress? fbAddr = await ResolveIpv4Async(fallback.Address);
                if (fbAddr is null || (fbAddr.Equals(addr) && fbPort == port))
                    throw;

                Log?.Invoke($"WiFi 自动发现平板新地址: {fallback.Name}（{fbAddr}:{fbPort}），正在连接…");
                addr = fbAddr;
                port = fbPort;
                if (fallback.Name.Length > 0 && fallback.Name != fallback.Address)
                    AdbDeviceName = fallback.Name;
                ApplyPairing(_link, usb: false);
                await _link.ConnectAsync(addr, port, ct);
            }

            connectedOnce = true;
            // 记下主平板的地址 —— 广播时要把它从副屏名单里排除掉
            PrimaryAddress = addr.ToString();
            PrimaryPort = port;
            Log?.Invoke($"已连接平板端，开始推流（WiFi {addr}:{port}）");
            // WiFi 模式下不一定有 adb，平板分辨率靠平板端自己上报（Ready 消息）
            await SendSessionListAsync(ct);
            await SendDisplayListAsync(ct);
            await SendStatusAsync(ct);

            _capture.Paused = false;
            _streamTask = Task.Run(() => StreamLoopAsync(ct), ct);
            await _streamTask;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 配置变更（连接方式/平板地址）时我们会主动掐链路，
            // 推流循环随之抛异常 —— 这不是故障，别报成"连接失败"。
            if (ConsumeRestartRequest())
            {
                Log?.Invoke("连接方式已变更，正在按新配置重新连接…");
            }
            else if (!connectedOnce)
            {
                Log?.Invoke($"WiFi 连接失败（{addr}:{port}）: {ex.Message}");
            }
            else
            {
                Log?.Invoke($"WiFi 推流中断（{addr}:{port}）: {ex.Message}");
            }
            return false;
        }
        finally
        {
            _capture.Paused = true;
            _link.Disconnect();
            ActiveTransport = "";

            // 拨号这条路结束后，重新挂一个 accept，
            // 免得平板之后主动连进来时没人接。
            if (_listener is not null && _pendingAccept is null)
                _pendingAccept = AcceptAsync(_listener);
        }

        return true;
    }

    /// <summary>推流循环：采集 → 编码 → 发送。</summary>
    /// <summary>
    /// 画面和上次编码的那一帧**逐字节完全一样**时，直接重发上次的编码结果。
    ///
    /// <para>为什么值得：虚拟屏相邻帧实测 100% 相同（桌面静止时），
    /// 而编码一段要 ~1.2 个核。跳过它 = 白捡 40% 的代理 CPU。</para>
    ///
    /// <para>为什么安全：
    /// * 比较是**逐字节**的，不会漏掉任何变化（光标、时钟、任何像素变化都会被发现）；
    /// * 重发的是同一个 P 帧 —— 解码器解出来就是同一画面；
    /// * 编码器的参考帧和��板显示的画面始终一致（跳过的帧内容本来就一样）。</para>
    /// </summary>
    private bool IsFrameUnchanged(byte[] nv12, int w, int h)
    {
        if (_lastEncodedInput is null) return false;

        int len = w * h * 3 / 2;
        if (len <= 0 || _lastEncodedInputLen != len) return false;
        if (_lastEncodedInput.Length < len || nv12.Length < len) return false;

        // 7.7 MB 的 memcmp ≈ 0.8 ms —— 相比编码（~6 ms 墙钟 / 几十 ms CPU）可以忽略
        return _lastEncodedInput.AsSpan(0, len).SequenceEqual(nv12.AsSpan(0, len));
    }

    /// <summary>记住"刚编码的这一帧"，供下一帧比较；同时缓存可重发的 P 帧。</summary>
    private void RememberEncodedFrame(byte[] nv12, int w, int h, byte[] au)
    {
        _frameEncodeCount++;

        int len = w * h * 3 / 2;
        if (len <= 0) return;
        if (_lastEncodedInput is null || _lastEncodedInput.Length < len)
            _lastEncodedInput = new byte[len];
        Buffer.BlockCopy(nv12, 0, _lastEncodedInput, 0, len);
        _lastEncodedInputLen = len;

        // ⚠️ **不再缓存"可重发帧"**（2026-12-25 修）
        //   重发 P 帧是**码流语义错误**：P 帧的残差相对"编码器的参考帧"算，
        //   解码器拿它当参考反复解 → 残差被反复叠加 → 画面漂移出彩色噪点。
        //   现在静止时改成"整个循环降速"，每次都真编码 → 码流链始终一致。
    }

    /// <summary>编码器重建 / 分辨率变了 → 缓存作废（尺寸对不上、参考帧也变了）。</summary>
    private void InvalidateFrameCache()
    {
        _lastEncodedInput = null;
        _lastEncodedInputLen = 0;
    }

    /// <summary>Annex-B 里有没有 IDR（NAL 类型 5）→ 有就是关键帧。</summary>
    private static bool IsIdrFrame(byte[] data)
    {
        for (int i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;
            int p = i + 2;
            if (data[p] == 0) p++;                 // 00 00 00 01
            if (p + 1 >= data.Length) break;
            if (data[p] != 1) continue;            // 起始码
            int type = data[p + 1] & 0x1F;
            if (type == 5) return true;           // IDR
            i = p;
        }
        return false;
    }

    private async Task StreamLoopAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long nextFrameTicks = 0;

        // 重连后必须清零本次会话的计时基准，否则 sw 从 0 重新计时而 _lastStatusMs 仍保留上一次连接的值。
        _lastStatusMs = 0;
        _lastFrameSentAt = DateTime.UtcNow;

        // 重连后重新开始统计（旧的采样点属于上一条链路的时间轴）
        lock (_fpsWindow) _fpsWindow.Clear();

        // 独立心跳后台任务：与采集/编码循环解耦，每 1.5 秒稳定发一次 Ping。
        // 这样即使在切屏、锁屏、切分辨率或重建编码器期间，平板端 5 秒 STREAM_TIMEOUT 也不会误断链。
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeatTask = Task.Run(async () =>
        {
            while (!heartbeatCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1500, heartbeatCts.Token);
                    if (_link.State == LinkState.Connected && _link.IsAuthenticated)
                    {
                        uint id = Interlocked.Increment(ref _pingId);
                        await _link.SendPingAsync(id, heartbeatCts.Token);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { /* 发送失败会由主循环/接收循环统一感知并重连 */ }
            }
        }, CancellationToken.None);

        // 开启 1 ms 高精度系统定时器，彻底消除 Windows 默认 15.6 ms 睡眠粒度导致的帧率腰斩
        Win32.BeginHighResTimer();
        try
        {
        while (!ct.IsCancellationRequested)
        {
            if (_link.State != LinkState.Connected || !_link.IsAuthenticated)
                throw new IOException($"链路已断开（状态 {_link.State}），重新连接");

            // 每 5 秒同步一次运行状态（会话断开/恢复时平板端能及时知道）
            if (sw.ElapsedMilliseconds - _lastStatusMs >= 5000)
            {
                _lastStatusMs = sw.ElapsedMilliseconds;
                try { await SendStatusAsync(ct); } catch { /* 忽略 */ }
            }

            // 按目标帧率精确节流（相位锁定：不因单帧轻微超时而永久漂移）
            // ★ 静止模式下**整个循环降速**（采集+编码+发送一起）——
            //   这样每次都真编码、码流链始终一致（画面精确），
            //   同时把最贵的两件事（BitBlt 55 ms + 软件编码 ~70 ms）都省下来。
            double effectiveIntervalMs = _screenStatic ? StaticFrameIntervalMs : FrameIntervalMs;
            long intervalTicks = (long)(effectiveIntervalMs * Stopwatch.Frequency / 1000.0);
            long elapsed = sw.ElapsedTicks;
            if (elapsed < nextFrameTicks)
            {
                await WaitUntilAsync(sw, nextFrameTicks, ct);
                elapsed = sw.ElapsedTicks;
            }
            if (nextFrameTicks == 0 || elapsed - nextFrameTicks > intervalTicks)
                nextFrameTicks = elapsed + intervalTicks;
            else
                nextFrameTicks += intervalTicks;

            // 拥塞控制：平板端积压时暂停发送，让它的解码队列排空
            if (DateTime.UtcNow < _pauseUntil)
            {
                await Task.Delay(8, ct);
                nextFrameTicks = sw.ElapsedTicks + intervalTicks;
                continue;
            }

            // 采集源变化时：重建编码器与流参数（让平板端知道新的源区域）
            bool sourceChanged = _targetChanged;
            if (sourceChanged) _targetChanged = false;

            // 平板分辨率变化 → 重新计算输出尺寸
            bool scaleChanged = _scaleDirty;
            if (scaleChanged) _scaleDirty = false;

            // 采集
            byte[]? nv12 = null;
            int w = 0, h = 0;
            var capSw = Stopwatch.StartNew();

            try
            {
                var (limW, limH) = EffectiveLimits(SourceWidth, SourceHeight);

                if (Target.Kind == SourceKind.Window)
                {
                    // 兜底期间定期看看原目标有没有恢复（有画面就切回去）。
                    // 切回去了就下一轮再采 —— 这一轮还按窗口采会白发一帧旧画面。
                    TryRecoverToOrigin();
                    if (Target.Kind != SourceKind.Window) continue;

                    nv12 = _capture.CaptureWindow(Target.WindowHandle, out w, out h, limW, limH, _captureScale);

                    // ⚠️ 窗口采集失败时**必须能退回去**（这是本次断链的根因）。
                    //
                    // 之前这里只在"屏幕采集全黑"时切到窗口，但**切过去就没有退路**了：
                    // 一旦那个窗口抓不到画面（LogonUI 登录窗口画在 Winlogon 的安全桌面上，
                    // PrintWindow 拿不到内容），就变成"一帧都发不出去"——
                    // 平板端解码器收不到任何输入，Render:0、fps:0，画面永久冻结。
                    //
                    // 实测：16:54:50 切到「Windows 登录」窗口后，画面立刻冻在 16:54，
                    // 之后 40 多分钟 fps 一直是 0（链路本身是通的，RTT 正常），
                    // 而 Windows 侧「已发送帧数」永远停在 12487。
                    if (nv12 is null || w <= 0 || h <= 0)
                    {
                        _windowFailCount++;
                        if (_windowFailCount >= 3)
                        {
                            Log?.Invoke($"窗口「{Target.Title}」连续 {_windowFailCount} 次采集失败，退回屏幕采集");
                            _windowFailCount = 0;
                            _windowBlankCount = 0;

                            // 记住这个窗口抓不到，别再选它（否则每 10 秒重试一次）
                            if (Target.WindowHandle != IntPtr.Zero)
                                _badWindows.Add(Target.WindowHandle);

                            Target = _fallbackOriginTarget ?? CaptureTarget.VirtualScreen();
                            _fallbackOriginTarget = null;
                            _screenBlankCount = 0;
                            _targetChanged = true;

                            // 冷却：别马上又切回窗口（切来切去每次都要重建编码器）
                            _windowFallbackCooldownUntil =
                                DateTime.UtcNow.AddSeconds(WindowFallbackCooldownSeconds);
                            continue;
                        }
                    }
                    else if (ScreenCapture.IsBlank(nv12, w, h))
                    {
                        // 抓到窗口了但内容是全黑 —— 也算抓不到画面
                        // （另一个桌面的窗口或透明覆盖层用 PrintWindow 抓出来就是这样）。
                        // 连续黑很多次才放弃，避免正常的黑底应用被误伤。
                        _windowBlankCount++;
                        if (_windowBlankCount >= 30)
                        {
                            Log?.Invoke($"窗口「{Target.Title}」连续 {_windowBlankCount} 帧全黑，退回屏幕采集");
                            _windowFailCount = 0;
                            _windowBlankCount = 0;

                            if (Target.WindowHandle != IntPtr.Zero)
                                _badWindows.Add(Target.WindowHandle);

                            Target = _fallbackOriginTarget ?? CaptureTarget.VirtualScreen();
                            _fallbackOriginTarget = null;
                            _screenBlankCount = 0;
                            _targetChanged = true;
                            _windowFallbackCooldownUntil =
                                DateTime.UtcNow.AddSeconds(WindowFallbackCooldownSeconds);
                            continue;
                        }
                    }
                    else
                    {
                        _windowFailCount = 0;
                        _windowBlankCount = 0;
                    }
                }
                else
                {
                    // 静止时采集也降到 5 fps（采集引擎自己的限速）
                    int captureFps = _screenStatic ? 1000 / StaticFrameIntervalMs : Fps;
                    nv12 = _capture.CaptureRegion(Target.X, Target.Y, Target.Width, Target.Height, out w, out h, limW, limH,
                                                 Sharpen, captureFps);

                    // 远程桌面会话里屏幕 DC 是空的（BitBlt 出来全黑）。
                    // 检测到就自动退回到"抓前台窗口"（PrintWindow 能拿到画面）。
                    //
                    // **但要排除安全桌面**：会话锁屏后输入桌面换成 Winlogon 的安全桌面，
                    // 凭据界面（用户名/密码）就画在那个桌面上。
                    // 如果这时画面偏黑就改抓窗口，用户看到的反而是锁屏前的旧桌面 ——
                    // 永远看不到登录界面。所以安全桌面上不退回。
                    //
                    // ⚠️ 另外必须**冷却**：每次切换都要重建编码器 + 平板重建解码器，
                    // 来回切会把画面搞得不停闪。而且切过去又切回来会形成死循环
                    // （屏幕黑 → 切窗口 → 窗口也黑 → 切回屏幕 → 屏幕又黑 → …），
                    // 最后卡在"哪个都抓不到"的状态。
                    // ⚠️ 关键：nv12 == null 仅代表后台采集线程（如 DXGI 首次初始化）还没产出第一帧，
                    //    绝不是"屏幕采集返回全黑"！以前把 null 直接送给 IsBlank(null) == true，
                    //    导致双显卡冷启动超过 200ms 时首帧立刻误判黑屏、强行切去抓透明窗口。
                    bool frameIsBlank = nv12 is not null && w > 0 && h > 0 && ScreenCapture.IsBlank(nv12, w, h);
                    if (frameIsBlank)
                        _screenBlankCount++;
                    else if (nv12 is not null && w > 0 && h > 0)
                    {
                        _screenBlankCount = 0;
                        // 画面恢复了 → 下次再遇到"屏幕全黑"时允许再提示一次
                        _screenCaptureWarned = false;
                    }

                    // 必须连续多帧真的全黑才判定为远程桌面会话限制（避免切屏/冷启动偶发 1 帧全黑误切换）
                    bool mightBeBlank = _screenBlankCount >= 15 || SimulateBlankCapture;

                    // 采集目标是**明确选中的某块显示器 / 自定义区域**、而且我们跑在**控制台会话**里时，
                    // 全黑是**合法内容**：空的第二块屏、黑壁纸、全屏黑的应用、熄屏后还没重绘的虚拟屏……
                    //
                    // ⚠️ 这时绝不能当成"远程桌面会话抓不到画面"改抓前台窗口 ——
                    // 那是"平板上的副屏凭空消失"的直接原因（2026-12-24 实测）：
                    //   副屏黑 → 采集目标被换成窗口 → StreamConfig.displayIndex 变成 -1
                    //   → 平板把副屏勾选"纠正"回整个桌面 → 用户看到的就是副屏没了，
                    //     而且再也回不来（窗口一直能抓到，兜底没有回头路）。
                    //
                    // ⚠️ 只在控制台会话里放宽：RDP 会话里屏幕 DC 本身可能就是空的，
                    //    那种情况下"改抓窗口"是必要的兜底，不能一起禁掉。
                    //    （IsConsoleSession 有两次 P/Invoke，所以只在真的连续全黑时才问。）
                    bool explicitArea = mightBeBlank
                                        && (Target.Kind == SourceKind.Monitor || Target.Kind == SourceKind.Region)
                                        && IsConsoleSession();

                    bool treatAsBlank = !explicitArea && mightBeBlank;

                    // 安全桌面（锁屏/登录界面）上画面偏黑是**正常内容**，不能退回抓窗口。
                    //
                    // ⚠️ 只在真的"全黑"时才去问一次桌面状态 ——
                    // `IsSecureDesktop()` 要开/关句柄，每帧调用没必要。
                    bool onSecureDesktop =
                        treatAsBlank && !SimulateNonSecureDesktop && Win32.IsSecureDesktop();

                    if (treatAsBlank && !onSecureDesktop)
                    {
                        if (!_screenCaptureWarned)
                        {
                            _screenCaptureWarned = true;
                            Log?.Invoke("屏幕采集返回全黑（多半是远程桌面会话限制），自动改为抓取前台窗口");
                        }

                        // 冷却中：先老老实实用屏幕采集（哪怕是黑的），
                        // 不要来回切。等冷却过了再考虑切窗口。
                        if (DateTime.UtcNow < _windowFallbackCooldownUntil)
                        {
                            // 落到下面统一处理（nv12 为空 → 标记"没有画面"）
                        }
                        else
                        {
                            List<WindowInfo> visible = ScreenCapture.ListWindows();

                            // 之前试过但抓不到画面的窗口不再选 ——
                            // 否则每 10 秒（冷却一过）就重试一次，画面会周期性地卡一下。
                            // 全都不合格就**不切换**，老老实实抓屏幕（哪怕是黑的）。
                            if (_badWindows.Count > 0)
                                visible = visible.Where(x => !_badWindows.Contains(x.Handle)).ToList();

                            // 前台窗口常常是不可见的辅助窗口（输入法候选框之类），
                            // 抓它等于抓了个黑屏 —— 这种情况改用最大的真实窗口。
                            WindowInfo? pick = CaptureTargetFactory.PickBestWindow(
                                visible, Win32.GetForegroundWindow());

                            // 排除登录界面窗口：它画在 Winlogon 的安全桌面上，
                            // PrintWindow 抓出来是黑的 —— 切过去等于把链路打死。
                            if (pick is not null && ScreenCapture.IsLogonWindow(pick))
                            {
                                if (!_logonWindowSkippedLogged)
                                {
                                    _logonWindowSkippedLogged = true;
                                    Log?.Invoke("当前是 Windows 登录界面窗口（画在安全桌面上，抓不到），不切换采集目标");
                                }
                                pick = null;
                            }

                            if (pick is not null)
                            {
                                Log?.Invoke($"采集目标改为: {pick.Title} ({pick.Width}×{pick.Height})");

                                // 记住兜底之前投的是哪儿：窗口也抓不到时退回去，
                                // 屏幕恢复有画面了也切回去（TryRecoverToOrigin）。
                                _fallbackOriginTarget = Target;
                                _originRecoverStreak = 0;
                                _nextOriginProbeAt =
                                    DateTime.UtcNow.AddSeconds(OriginProbeIntervalSeconds);
                                _screenBlankCount = 0;

                                // ⚠️ 必须让 setter 知道"这是兜底自己切的"——
                                // 否则它会把刚记住的原目标清掉（见 Target 的 setter）。
                                _keepFallbackOrigin = true;
                                try
                                {
                                    Target = new CaptureTarget
                                    {
                                        Kind = SourceKind.Window,
                                        WindowHandle = pick.Handle,
                                        X = pick.Left,
                                        Y = pick.Top,
                                        Width = pick.Width,
                                        Height = pick.Height,
                                        Title = pick.Title,
                                    };
                                }
                                finally
                                {
                                    _keepFallbackOrigin = false;
                                }

                                _targetChanged = true;
                                _windowFallbackCooldownUntil =
                                    DateTime.UtcNow.AddSeconds(WindowFallbackCooldownSeconds);
                                continue;
                            }
                        }
                    }

                    // 画面恢复正常 → 下次再遇到登录界面窗口时允许再提示一次
                    if (!treatAsBlank) _logonWindowSkippedLogged = false;

                    // 明确选中的屏 / 区域持续全黑：只提示一次，**不换采集目标**
                    // （换了就等于"副屏消失"，见上面 explicitArea 的说明）。
                    if (explicitArea && _screenBlankCount >= 15)
                    {
                        if (!_displayBlankLogged)
                        {
                            _displayBlankLogged = true;
                            Log?.Invoke($"「{Target.Title}」画面持续全黑" +
                                        "（空的第二块屏 / 黑壁纸 / 熄屏后还没重绘的虚拟屏都算正常），" +
                                        "保持投这块屏，不改抓窗口");
                        }
                    }
                    else if (_screenBlankCount == 0)
                    {
                        _displayBlankLogged = false;
                    }
                }
            }
            catch (Exception ex)
            {
                Log?.Invoke($"采集失败: {ex.Message}");
            }
            LastCaptureMs = capSw.Elapsed.TotalMilliseconds;

            if (nv12 is null || w <= 0 || h <= 0)
            {
                // 采集失败时仍然要先把 StreamConfig 发出去，
                // 否则平板端等不到流参数会在超时后判定断开。
                await EnsureStreamConfigAsync(w, h, ct);

                // 标记"没有画面"，状态里带给平板端，让它提示用户
                // （控制台会话没人登录时就是这个状态）
                _noPictureSince ??= DateTime.UtcNow;

                // ⚠️ 必须把**失败原因**记下来 ——
                // 之前这里静默 continue，日志里只看到"没帧发出去"，
                // 根本看不出是 attach 失败、BitBlt 失败还是桌面换了。
                // （2026-12-02 的又一次 0fps 就是这么查了半天才找到的。）
                if (!string.IsNullOrEmpty(ScreenCapture.LastCaptureError))
                {
                    if (!_captureErrorLogged ||
                        (DateTime.UtcNow - _lastCaptureErrorAt).TotalSeconds > 10)
                    {
                        _captureErrorLogged = true;
                        _lastCaptureErrorAt = DateTime.UtcNow;
                        Log?.Invoke($"采集失败：{ScreenCapture.LastCaptureError}");
                    }
                }

                // 采集**硬失败**（不是"画面是黑的"）持续太久 →
                // 这个代理多半待在一个已经失效的会话里（物理控制台会话被重建了）。
                // 自己修不了 —— 退出，让服务在**当前**的控制台会话里重新拉起我们。
                if (_captureFailStreak == 0) _captureFailSince = DateTime.UtcNow;
                _captureFailStreak++;

                // 维护窗口内不自杀（见 CaptureStallGraceUntil 的说明）
                bool inGrace = DateTime.UtcNow < CaptureStallGraceUntil;

                if (!inGrace && (DateTime.UtcNow - _captureFailSince).TotalSeconds >= CaptureStallExitSeconds)
                {
                    Log?.Invoke($"采集连续失败 {(DateTime.UtcNow - _captureFailSince).TotalSeconds:F0} 秒，" +
                                $"退出代理让服务在当前控制台会话里重新拉起" +
                                $"（最后原因：{ScreenCapture.LastCaptureError}）");
                    CaptureStalled?.Invoke(ScreenCapture.LastCaptureError);
                }

                TryAutoWakeConsole();

                await Task.Delay(10, ct);
                continue;
            }

            _captureErrorLogged = false;
            _captureFailStreak = 0;

            _noPictureSince = null;

            // 控制台会话没画面 → 自动发 CAD 把登录界面唤出来（插上 USB 就有东西看）
            TryAutoWakeConsole();

            // 采集源变化：重建编码器（分辨率可能完全不同）
            if (sourceChanged && _encoder is not null)
            {
                _encoder.Dispose();
                _encoder = null;
                InvalidateFrameCache();
                Log?.Invoke($"采集源已切换: {Target.Title}");
            }

            // 编码器参数变了（码率/帧率/码率控制方式/编码器选择…）→ 也要重建
            // （编码器创建时就把这些参数固化进去了，改属性不会自动生效）
            if (_encoderRebuildRequested && _encoder is not null)
            {
                _encoderRebuildRequested = false;
                _encoder.Dispose();
                _encoder = null;
                InvalidateFrameCache();
                Log?.Invoke("编码器参数已更新，重建编码器");
            }

            // 编码器尺寸变化时调整（采集尺寸已按 16 对齐，编码器无需再变）
            if (_encoder is null)
            {
                try
                {
                    _encoder = H264Encoder.Create(w, h, Fps, Bitrate, EncoderPreference, BuildTuning());

                    VideoSize = (w, h);
                    InvalidateFrameCache();
                    Log?.Invoke($"编码器就绪: {_encoder.EncoderName} {w}x{h}@{Fps}" +
                                (_encoder.SupportsCodecApi
                                    ? $"（支持 ICodecAPI，可调码率/QP/GOP）"
                                    : "（不支持 ICodecAPI，码率由内容决定）"));

                    // 告知平板端流参数（分辨率变化时平板会重建解码器）
                    await SendStreamParamsAsync(w, h, ct);
                    // 重置看门狗计时起点：刚建好编码器还没送过帧，不能把建编码器的时间算作"卡死"
                    _lastFrameSentAt = DateTime.UtcNow;
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"创建编码器失败: {ex.Message}");
                    _encoder = null;
                    await Task.Delay(500, ct);
                    continue;
                }
            }
            else if (_encoder.Width != w || _encoder.Height != h)
            {
                try
                {
                    _encoder.Resize(w, h);
                    VideoSize = (w, h);
                    InvalidateFrameCache();
                    Log?.Invoke($"分辨率变化: {w}x{h}");

                    await SendStreamParamsAsync(w, h, ct);
                    _lastFrameSentAt = DateTime.UtcNow;
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"调整编码器失败: {ex.Message}");
                    _encoder.Dispose();
                    _encoder = null;
                    await Task.Delay(200, ct);
                    continue;
                }
            }

            // 编码
            byte[]? au;
            var encSw = Stopwatch.StartNew();

            // 看门狗：采集正常，但已经好几秒没发出任何画面 →
            // 多半是编码器卡住了（MF 编码器偶尔会在某次输入后不再吐数据）。
            // 重建编码器比让链路僵死强得多。
            if (_lastFrameSentAt.HasValue &&
                (DateTime.UtcNow - _lastFrameSentAt.Value).TotalSeconds > 5)
            {
                Log?.Invoke("超过 5 秒没有发出任何画面，重建编码器");
                try { _encoder?.Dispose(); } catch { }
                _encoder = null;
                _lastFrameSentAt = DateTime.UtcNow;
                await Task.Delay(100, ct);
                continue;
            }

            // ⚠️ **每一帧都真编码** —— 码流链必须始终一致
            //   （重发缓存 P 帧会让残差反复叠加 → 画面漂移出彩色噪点，2026-12-25 实测踩过）。
            //   省 CPU 靠的是"静止时整个循环降速"，不是"跳过编码"。
            bool unchanged = IsFrameUnchanged(nv12, w, h);
            if (unchanged)
            {
                _frameUnchangedCount++;
            }
            else
            {
                _frameUnchangedCount = 0;
                _lastScreenChangeAt = DateTime.UtcNow;
                if (_screenStatic)
                {
                    _screenStatic = false;
                    _staticModeLogged = false;
                    Log?.Invoke("画面有变化 → 恢复全速");
                }
            }

            try
            {
                au = _encoder.Encode(nv12);
            }
            catch (Exception ex)
            {
                Log?.Invoke($"编码失败: {ex.Message}");
                _encoder?.Dispose();
                _encoder = null;
                await Task.Delay(200, ct);
                continue;
            }
            if (au is not null && au.Length > 0)
            {
                RememberEncodedFrame(nv12, w, h, au);
            }

            // 连续 1 秒画面没变 → 进入静止模式（整个循环降到 5 fps）
            if (!_screenStatic &&
                (DateTime.UtcNow - _lastScreenChangeAt).TotalMilliseconds >= StaticEnterDelayMs)
            {
                _screenStatic = true;
                _staticSince = DateTime.UtcNow;
                if (!_staticModeLogged)
                {
                    _staticModeLogged = true;
                    Log?.Invoke($"画面静止 → 整个循环降到 1/{StaticFrameIntervalMs / 1000.0:F1} 秒一次（省 CPU）");
                }
            }
            LastEncodeMs = encSw.Elapsed.TotalMilliseconds;

            if (au is null || au.Length == 0)
            {
                await Task.Yield();
                continue;
            }

            // 发送
            var sendSw = Stopwatch.StartNew();
            try
            {
                await _link.SendVideoFrameAsync(au, ct);
            }
            catch (Exception ex)
            {
                Log?.Invoke($"发送失败: {ex.Message}");
                throw; // 交给监督循环重连
            }
            LastSendMs = sendSw.Elapsed.TotalMilliseconds;
            _lastFrameSentAt = DateTime.UtcNow;

            // 广播：同一帧也发给所有副屏平板。
            //
            // ⚠️ 这里**不能 await** —— 副屏的发送是"发了就忘"的
            //    （慢的那台会自己丢帧，见 BroadcastFrameToPeers）。
            //    一台卡住的副屏绝不能拖慢主平板的画面。
            BroadcastFrameToPeers(au, ct);

            // 实测帧率（1 秒滑动窗口）
            //
            // ⚠️ 必须用 `Stopwatch.GetTimestamp()`，不能用 `sw.ElapsedTicks` ——
            // 后者的零点是这个推流循环的起点，和 `Stopwatch.GetTimestamp()`
            // 不是同一个时间基准，拿去和帧率窗口的截止时间比较会把所有采样点
            // 都判成"过期"清空（表现为帧率恒为 0）。
            AddFrameSample(Stopwatch.GetTimestamp());

            // 自适应分辨率：保证目标帧率
            AdjustCaptureScale(LastCaptureMs + LastEncodeMs + LastSendMs);
        }
        }
        finally
        {
            Win32.EndHighResTimer();
            heartbeatCts.Cancel();
            try { await heartbeatTask; } catch { }
        }
    }

    /// <summary>上次同步运行状态的时刻（毫秒）。</summary>
    private long _lastStatusMs;

    /// <summary>Ping 的序号。</summary>
    private uint _pingId = 1;

    /// <summary>
    /// 精确等待到指定时刻。
    ///
    /// Task.Delay 的最小有效粒度约 15ms（系统时钟分辨率），直接用它做帧节流
    /// 会白白丢掉一半帧率。这里先用 Task.Delay 睡到接近目标，
    /// 最后 2ms 用自旋补齐精度。
    /// </summary>
    private static async Task WaitUntilAsync(Stopwatch sw, long targetTicks, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            long remainTicks = targetTicks - sw.ElapsedTicks;
            if (remainTicks <= 0) return;

            double remainMs = remainTicks * 1000.0 / Stopwatch.Frequency;
            if (remainMs > 2.5)
            {
                try { await Task.Delay((int)(remainMs - 1.5), ct); }
                catch (OperationCanceledException) { return; }
            }
            else
            {
                // 最后 2ms 内轻量自旋，保证 60/90fps 帧间隔精度
                Thread.SpinWait(150);
            }
        }
    }

    /// <summary>记录一帧（帧率由 <see cref="MeasuredFps"/> 按时间窗实时计算）。</summary>
    private void AddFrameSample(long ticks)
    {
        lock (_fpsWindow)
        {
            _fpsWindow.Add(ticks);
            long cutoff = ticks - Stopwatch.Frequency;
            while (_fpsWindow.Count > 0 && _fpsWindow[0] < cutoff)
                _fpsWindow.RemoveAt(0);
        }
    }

    /// <summary>
    /// 发送运行状态给平板端。
    ///
    /// 最重要的是告诉平板端"现在点不动 Windows"：
    /// RDP 会话一旦断开，输入桌面就交给安全桌面（Winlogon），
    /// `SendInput` 会被 Windows 拒绝 —— 平板上点了没反应就是这个原因。
    /// 让平板端直接显示出来，比让用户猜要靠谱。
    /// </summary>
    private async Task SendStatusAsync(CancellationToken ct)
    {
        var flags = StatusFlags.None;

        int sessionId = ScreenCapture.GetCurrentSessionId();
        string state = Win32.GetSessionState(sessionId);
        if (state == "已断开" || state == "空闲" || state == "未知")
        {
            flags |= StatusFlags.InputUnavailable;
        }

        // 采集目标没有画面（控制台会话没人登录时，屏幕 DC 抓不到东西）
        if (_noPictureSince.HasValue)
        {
            flags |= StatusFlags.NoPicture;
        }

        // 一次性提示：刚发过 Ctrl+Alt+Del
        if (_cadSentAt.HasValue && (DateTime.UtcNow - _cadSentAt.Value).TotalSeconds < 10)
        {
            if (_cadFailed)
                flags |= StatusFlags.CtrlAltDelFailed;
            else
                flags |= StatusFlags.CtrlAltDelSent;
        }

        // 停在 Windows 登录界面（安全桌面）→ 注入会被系统拒绝，如实告诉平板
        if (ScreenCapture.IsOnSecureDesktop())
            flags |= StatusFlags.SecureDesktop;

        if (flags != _lastStatusFlags)
        {
            _lastStatusFlags = flags;
            Log?.Invoke($"会话{ sessionId} 状态={state}，触摸回传" +
                       (flags.HasFlag(StatusFlags.InputUnavailable) ? "不可用" : "可用") +
                       (flags.HasFlag(StatusFlags.NoPicture) ? "，采集无画面" : "") +
                       (flags.HasFlag(StatusFlags.CtrlAltDelSent) ? "，已发 CAD" : ""));
        }

        try
        {
            await _link.SendStatusAsync(flags, ct);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"发送状态失败: {ex.Message}");
        }

        // 广播：状态也要同步给副屏（副屏上也会显示"输入不可用"等提示）
        await SyncToPeersAsync(l => l.SendStatusAsync(flags, ct), ct);
    }

    /// <summary>上一次发送的状态标志。</summary>
    private StatusFlags _lastStatusFlags = StatusFlags.None;

    /// <summary>是否已向平板端发送过流参数（避免重复发送）。</summary>
    private bool _streamConfigSent;

    /// <summary>
    /// 发送一个文件到平板（协议 FileBegin / FileChunk / FileEnd）。
    ///
    /// 从 filePath 分块读取并发发；对端收到完整文件后会回 FileAck，
    /// 成功会通过 <see cref="LinkSession.FileTransferAcked"/> 事件上报保存路径。
    ///
    /// 注意：只有**已建立的链路**（连接/手动连接）上有效。
    /// </summary>
    /// <param name="progress">每块发完回调一次（已发字节, 总字节）。可为 null。</param>
    /// <param name="targetId">发给哪台平板：空 = 主平板；非空 = 广播模式下的副屏 id（= 地址）。</param>
    public Task SendFileAsync(string filePath, IProgress<(long Sent, long Total)>? progress = null,
                              CancellationToken ct = default, string targetId = "")
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
            throw new FileNotFoundException("要发送的文件不存在", filePath);

        long size = info.Length;
        string name = Path.GetFileName(filePath);

        return SendFileChunkedAsync(name, size, filePath, progress, ct, targetId);
    }

    private async Task SendFileChunkedAsync(string name, long size, string filePath,
                                            IProgress<(long, long)>? progress, CancellationToken ct,
                                            string targetId = "")
    {
        var link = FindLink(targetId)
                   ?? throw new IOException(targetId.Length == 0
                       ? "链路未连接"
                       : $"找不到平板 {targetId}");

        await link.SendFileBeginAsync(name, size, ct);

        var buffer = new byte[ProtocolCodec.FileChunkSize];
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, ProtocolCodec.FileChunkSize, true);
        long sent = 0;
        int n;
        while ((n = await fs.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
        {
            await link.SendFileChunkAsync(buffer.AsMemory(0, n).ToArray(), ct);
            sent += n;
            progress?.Report((sent, size));
        }

        await link.SendFileEndAsync(ct);

        // ⚠️ 必须等对端的 FileAck。
        //
        // 以前发完 End 就返回了，于是：
        //   * "发送成功"只是"字节写出去了"——平板可能磁盘满 / 改不了名 / 根本没收到；
        //   * 平板不回 Ack 时 `_fileTransferActive` 永远是 true，
        //     代理那边 `if (runner.FileTransferActive) 放弃本次发送` 就再也发不出任何文件
        //     （只能重启代理）。
        // 现在超时 / 断开都会抛 IOException，状态也已经复位 —— 上层能如实报失败。
        string savedPath = await link.WaitFileAckAsync(ct);
        if (savedPath.Length == 0)
            throw new IOException("对端没有保存文件（磁盘空间不足或存储不可用）");
    }

    /// <summary>
    /// 从**一个已打开的流**发送（平板请求下载电脑文件时用）。
    ///
    /// 和 <see cref="SendFileAsync"/> 的区别：
    ///   * 带 <paramref name="reqId"/>（平板靠它配对"这个文件是我请求的"）；
    ///   * 数据源是流，不是磁盘路径（共享目录那条路已经 <c>Resolve</c> 过了）。
    /// </summary>
    public async Task SendFileFromStreamAsync(string name, long size, Stream stream, string reqId,
                                              string targetId, CancellationToken ct = default)
    {
        var link = FindLink(targetId);
        if (link is null) return;

        await link.SendFileBeginAsync(name, size, reqId, ct);

        var buffer = new byte[ProtocolCodec.FileChunkSize];
        int n;
        while ((n = await stream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
            await link.SendFileChunkAsync(buffer.AsMemory(0, n).ToArray(), ct);

        await link.SendFileEndAsync(ct);

        // 等对端确认（理由同 SendFileChunkedAsync）—— 下载失败要让平板的
        // 「下载到平板」按钮知道结果，而不是干等 120 秒超时。
        string savedPath = await link.WaitFileAckAsync(ct);
        if (savedPath.Length == 0)
            throw new IOException("平板没有保存文件（磁盘空间不足或存储不可用）");
    }

    /// <summary>对端确认收到文件已保存（回复 FileEnd 的回执）。</summary>
    public Task SendFileAckAsync(string savedPath, CancellationToken ct = default)
        => _link.SendFileAckAsync(savedPath, ct);

    /// <summary>带 reqId 的 FileAck —— 对端用它配对请求。</summary>
    public Task SendFileAckAsync(string savedPath, string reqId, CancellationToken ct = default)
        => _link.SendFileAckAsync(savedPath, reqId, ct);

    /// <summary>
    /// 给**指定那台平板**回 Ack。
    ///
    /// ⚠️ 广播模式下这一步很关键：平板发来的文件必须回给它自己那条链路，
    ///    回给主平板的话，发起方永远收不到确认（它的发送会一直挂着，
    ///    直到 120 秒超时）。
    /// </summary>
    public Task SendFileAckAsync(string savedPath, string reqId, string targetId,
                                 CancellationToken ct = default)
    {
        var link = FindLink(targetId);
        if (link is null) return Task.CompletedTask;   // 那台平板已经走了，没什么可回的
        return link.SendFileAckAsync(savedPath, reqId, ct);
    }

    // ------------------------------------------------------------------
    // 平板文件浏览（PC 端看平板上有哪些文件）
    // ------------------------------------------------------------------

    /// <summary>请平板列一个目录（<paramref name="relPath"/> 为空 = 列可浏览的根）。</summary>
    public Task RequestRemoteListAsync(string reqId, string relPath, CancellationToken ct = default)
        => _link.RequestRemoteListAsync(reqId, relPath, ct);

    /// <summary>请平板把某个文件发过来（平板用 FileBegin/Chunk/End 回传，带同一个 reqId）。</summary>
    public Task RequestRemoteFileAsync(string reqId, string relPath, CancellationToken ct = default)
        => _link.RequestRemoteFileAsync(reqId, relPath, ct);

    /// <summary>请**指定那台**平板列目录（<paramref name="targetId"/> 空 = 主平板）。</summary>
    public Task RequestRemoteListAsync(string reqId, string relPath, string targetId,
                                        CancellationToken ct = default)
    {
        var link = FindLink(targetId);
        if (link is null) throw new IOException("目标平板未连接");
        return link.RequestRemoteListAsync(reqId, relPath, ct);
    }

    /// <summary>请**指定那台**平板把某个文件发过来。</summary>
    public Task RequestRemoteFileAsync(string reqId, string relPath, string targetId,
                                       CancellationToken ct = default)
    {
        var link = FindLink(targetId);
        if (link is null) throw new IOException("目标平板未连接");
        return link.RequestRemoteFileAsync(reqId, relPath, ct);
    }

    // ------------------------------------------------------------------
    // 平板浏览电脑（PC → 平板方向）
    // ------------------------------------------------------------------

    /// <summary>
    /// 回复平板的 FileListReq（把电脑上那个目录的内容发过去）。
    ///
    /// <paramref name="targetId"/> 空 = 主平板；非空 = 某台副屏 —— 必须回给发起方自己那条链路。
    /// </summary>
    public Task SendFileListRespAsync(string reqId, string relPath,
                                      IReadOnlyList<Protocol.FileRoot>? roots,
                                      IReadOnlyList<Protocol.FileEntry> entries,
                                      string targetId, CancellationToken ct = default)
    {
        var link = FindLink(targetId);
        if (link is null) return Task.CompletedTask;   // 那台平板已经走了
        return link.SendFileListRespAsync(reqId, relPath, roots, entries, ct);
    }

    // ------------------------------------------------------------------
    // 广播：副屏平板的管理
    // ------------------------------------------------------------------

    /// <summary>
    /// 副屏平板的监督循环：定期发现局域网里的平板，把还没连上的接进来。
    ///
    /// ⚠️ 这个循环**完全独立于主链路**：
    ///   * 副屏连不上 → 只是它自己没有画面，主平板不受任何影响；
    ///   * 副屏变慢 → 帧会被丢掉（见 <see cref="TabletPeer.Sending"/>），
    ///     主平板的画面不会被拖慢。
    /// 这是"一台坏平板不能拖垮全场"的关键。
    /// </summary>
    private async Task PeerSuperviseAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!BroadcastMode || !IsWifiMode)
                {
                    // 模式关了 → 把副屏都断开（别让用户以为还在广播）
                    await DisconnectAllPeersAsync();
                    await Task.Delay(1000, ct);
                    continue;
                }

                var found = await LanDiscovery.DiscoverAllAsync(
                    DiscoveryPort > 0 ? DiscoveryPort : 50001,
                    1500, null, ct);

                if (found.Count > 0)
                {
                    string primary = PrimaryAddress;
                    int max = BroadcastMaxPeers > 0 ? BroadcastMaxPeers : int.MaxValue;

                    foreach (var t in found)
                    {
                        if (ct.IsCancellationRequested) break;
                        // 主平板不在副屏名单里
                        if (primary.Length > 0 &&
                            string.Equals(t.Address, primary, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (PeersCount() >= max) break;
                        await EnsurePeerAsync(t, ct);
                    }
                }

                // 清掉连不上的（地址已经不在发现结果里，或一直连不上）
                await PruneDeadPeersAsync(found);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log?.Invoke($"广播：副屏发现失败: {ex.Message}");
            }

            try { await Task.Delay(3000, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// 现在是不是真的走 WiFi（广播只在这种情况下有意义）。
    ///
    /// ⚠️ **看实际用的链路，不看配置里的模式**：
    ///    配置是 "auto" 时，实际可能走 USB（插着线）也可能走 WiFi（没插线）。
    ///    按配置判断的话，"auto + 没插线" 这种最常见的组合就没法广播了。
    /// </summary>
    private bool IsWifiMode => ActiveTransport == "wifi";

    private int PeersCount()
    {
        lock (_peersLock) return _peers.Count;
    }

    /// <summary>确保某台平板作为副屏连着（没连就起一条连接任务）。</summary>
    private Task EnsurePeerAsync(LanDiscovery.FoundTablet t, CancellationToken ct)
    {
        TabletPeer? peer;
        lock (_peersLock)
        {
            peer = _peers.FirstOrDefault(p =>
                string.Equals(p.Address, t.Address, StringComparison.OrdinalIgnoreCase));
        }

        if (peer is not null)
        {
            if (peer.Connected) return Task.CompletedTask;
            // 已经在连了 / 刚失败过，别疯狂重试
            if (peer.ConnectCts is not null) return Task.CompletedTask;
            if ((DateTime.UtcNow - peer.LastTryAt).TotalSeconds < 5) return Task.CompletedTask;
            peer.LastTryAt = DateTime.UtcNow;
        }
        else
        {
            peer = new TabletPeer(t.Address, t.Name.Length > 0 ? t.Name : t.Address, t.Address,
                                  t.Port > 0 ? t.Port : WifiPort);
            lock (_peersLock) _peers.Add(peer);
            peer.LastTryAt = DateTime.UtcNow;
            Log?.Invoke($"广播：发现平板 {peer.Name}（{peer.Address}）");
        }

        WirePeerEvents(peer);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        peer.ConnectCts = cts;
        _ = Task.Run(() => ConnectPeerAsync(peer, cts));
        return Task.CompletedTask;
    }

    /// <summary>连一台副屏平板（连上后做握手；失败就断开，等下一轮重试）。</summary>
    private async Task ConnectPeerAsync(TabletPeer peer, CancellationTokenSource cts)
    {
        try
        {
            if (!IPAddress.TryParse(peer.Address, out var addr))
            {
                Log?.Invoke($"广播：{peer.Address} 不是合法 IP，跳过");
                return;
            }

            // 广播副屏也是**网络链路**，必须认证 ——
            // 漏掉这里的话广播模式会静默绕过配对（安全漏洞）。
            ApplyPairing(peer.Link, usb: false);

            await peer.Link.ConnectAsync(addr, peer.Port, cts.Token);
            // 副屏要知道流参数才能解码 —— 把主平板的那份同步过去
            if (_link.PendingStream is not null)
                await peer.Link.SendStreamConfigAsync(_link.PendingStream, cts.Token);
            if (_link.PendingParams is not null)
                await peer.Link.SendVideoParamsAsync(_link.PendingParams, cts.Token);

            await SendSessionListAsync(cts.Token);
            await SendDisplayListAsync(cts.Token);
            await SendStatusAsync(cts.Token);

            Log?.Invoke($"广播：副屏已连接 {peer.Name}（{peer.Address}）");
        }
        catch (OperationCanceledException) { /* 正常取消 */ }
        catch (Exception ex)
        {
            Log?.Invoke($"广播：连接副屏 {peer.Address} 失败: {ex.Message}");
            try { peer.Link.Disconnect(); } catch { }
        }
        finally
        {
            peer.ConnectCts = null;
            cts.Dispose();
        }
    }

    /// <summary>断开所有副屏（广播关掉时调用）。</summary>
    private async Task DisconnectAllPeersAsync()
    {
        List<TabletPeer> peers;
        lock (_peersLock)
        {
            peers = _peers.ToList();
            _peers.Clear();
        }

        foreach (var p in peers)
        {
            try { p.ConnectCts?.Cancel(); } catch { }
            try { p.Link.Disconnect(); } catch { }
            try { await p.Link.DisposeAsync(); } catch { }
        }
    }

    /// <summary>
    /// 清掉已经不可用的副屏。
    ///
    /// 判据：这一轮发现里没有它了，而且它当前也是断开的 —— 那就是
    /// 「平板关机 / 离开 WiFi 了」，留着只会让列表里挂一个僵尸。
    /// </summary>
    private async Task PruneDeadPeersAsync(List<LanDiscovery.FoundTablet> found)
    {
        List<TabletPeer> dead;
        lock (_peersLock)
        {
            // ⚠️ 锁里只做"挑出来 + 移出列表"；释放要放到锁外面 await
            //   （以前在 lock 里 .GetAwaiter().GetResult() —— 跑在无线程上下文的线程上才没死锁）
            dead = _peers.Where(p =>
                !p.Connected &&
                p.ConnectCts is null &&
                !found.Any(f => string.Equals(f.Address, p.Address, StringComparison.OrdinalIgnoreCase))
            ).ToList();

            foreach (var p in dead) _peers.Remove(p);
        }

        foreach (var p in dead)
        {
            try { await p.Link.DisposeAsync(); } catch { }
        }
    }

    /// <summary>
    /// 把一帧视频发给所有副屏平板。
    ///
    /// ⚠️ **慢的副屏不能拖慢主平板**：
    ///   * 上一帧还没发完 → 这一帧直接丢掉（不排队）；
    ///   * 发送失败 → 断开那台副屏，不影响其它平板。
    /// 主平板的发送在 <see cref="StreamLoopAsync"/> 里是 await 的，
    /// 这里如果也 await 全部副屏，一台卡住的平板就能让全场画面变卡。
    /// </summary>
    private void BroadcastFrameToPeers(byte[] annexB, CancellationToken ct)
    {
        List<TabletPeer> peers;
        lock (_peersLock)
        {
            if (_peers.Count == 0) return;
            peers = _peers.Where(p => p.Connected).ToList();
        }

        foreach (var p in peers)
        {
            // 上一帧还没发完 → 丢这一帧（副屏少几帧没关系，主屏卡住才是灾难）
            if (Interlocked.CompareExchange(ref p.Sending, 1, 0) != 0) continue;

            _ = Task.Run(async () =>
            {
                try
                {
                    await p.Link.SendVideoFrameAsync(annexB, ct);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Log?.Invoke($"广播：发给副屏 {p.Address} 失败: {ex.Message}");
                    try { p.Link.Disconnect(); } catch { }
                }
                finally
                {
                    Volatile.Write(ref p.Sending, 0);
                }
            });
        }
    }

    /// <summary>
    /// 把一条控制消息（会话列表 / 显示器列表 / 状态 / 流参数）同步给所有副屏。
    ///
    /// 广播的语义是"所有平板显示同一个画面"，所以这些决定由主平板做出，
    /// 结果同步给副屏。
    /// </summary>
    private async Task SyncToPeersAsync(Func<LinkSession, Task> send, CancellationToken ct)
    {
        List<TabletPeer> peers;
        lock (_peersLock) peers = _peers.Where(p => p.Connected).ToList();

        foreach (var p in peers)
        {
            try { await send(p.Link); }
            catch (Exception ex) { Log?.Invoke($"广播：同步副屏 {p.Address} 失败: {ex.Message}"); }
        }
    }

    /// <summary>
    /// 把某台副屏的事件接到和主平板**同一套**处理器上。
    ///
    /// 为什么可以直接复用：广播的语义是"所有平板显示同一个画面"，
    /// 所以：
    ///   * 触摸/按键 → 注入同一个桌面（多块副屏共用一个桌面，这正是用途）；
    ///   * 「切换到某个 Windows 会话」→ 整个广播一起切（会话是全局的）；
    ///   * 「切换到某个显示器」→ 整个广播一起切（画面是同一个）。
    /// </summary>
    private void WirePeerEvents(TabletPeer peer)
    {
        var link = peer.Link;

        link.Log += msg => Log?.Invoke($"[广播 {peer.Address}] {msg}");
        link.InputReceived += OnInput;
        link.SelectSessionReceived += id =>
        {
            Log?.Invoke($"广播：副屏 {peer.Address} 请求切换到会话 {id}");
            SelectSessionRequested?.Invoke(id);
        };
        link.SelectDisplayReceived += OnSelectDisplay;
        link.DisplayListRefreshRequested += () => _ = RefreshDisplaysAsync(peer.Id);
        link.KeyEventReceived += (vk, ch, down, mods) => OnKeyEvent(vk, ch, down, mods);
        link.CtrlAltDelReceived += OnCtrlAltDel;
        link.RemoteLogonReceived += OnRemoteLogon;
        link.OptionsChanged += on => TouchReturnChanged?.Invoke(on);

        // 文件传输：来源 id 必须是**这台副屏的 id**，回 Ack 时才能回给它自己
        link.FileTransferStarted += (name, size) =>
            FileTransferStarted?.Invoke(name, size);
        link.FileTransferReceived += (name, size, data, reqId) =>
            FileTransferReceived?.Invoke(name, size, data, reqId, peer.Id);
        link.FileTransferAcked += (savedPath, reqId) =>
            FileTransferAcked?.Invoke(savedPath, reqId, peer.Id);
        link.RemoteListReceived += (reqId, relPath, roots, entries) =>
            RemoteListReceived?.Invoke(reqId, relPath, roots, entries, peer.Id);
        link.RemoteBrowseRequested += (reqId, relPath, isDownload) =>
            RemoteBrowseRequested?.Invoke(reqId, relPath, isDownload, peer.Id);

        link.DeviceInfoReceived += (name, w, h) =>
        {
            peer.Name = name.Length > 0 ? name : peer.Name;
            Log?.Invoke($"广播：副屏 {peer.Address} 上报分辨率 {w}x{h}");
        };

        // 副屏掉线必须看得见 —— 以前只有"发帧失败"才记一条，而且那句话
        // 是 `SendVideoFrameAsync` 抛异常时的消息（常常只剩 "IOException"）。
        // 平板主动退出 / 网络断的情况根本没声音：用户只看到"那块屏黑了"，
        // 日志里一片安静，完全查不出什么时候掉的。
        link.Disconnected += (kind, detail) =>
            Log?.Invoke($"广播：副屏 {peer.Name}（{peer.Address}）已断开[{kind}]: {detail}");
    }

    /// <summary>
    /// 确保知道平板的原生分辨率。
    ///
    /// 新版平板端会在 Ready 消息里上报；旧版没有，
    /// 这时用 `adb shell wm size` 问一次（设备本来就在 adb 上，代价很小）。
    /// 有了分辨率才能把视频调到 1:1 像素，避免平板拉伸发虚。
    /// </summary>
    private async Task EnsureDeviceScreenSizeAsync(string serial, CancellationToken ct)
    {
        if (DeviceScreenWidth > 0 && DeviceScreenHeight > 0) return;

        // WiFi 模式下没有 adb（也不需要）—— 平板端会在 Ready 消息里
        // 上报原生分辨率，这里等着就行。
        if (string.IsNullOrEmpty(serial)) return;

        try
        {
            var (w, h) = await _adb.GetScreenSizeAsync(serial);
            if (w > 0 && h > 0)
            {
                DeviceScreenWidth = w;
                DeviceScreenHeight = h;
                Log?.Invoke($"平板分辨率: {w}x{h}（向 adb 查询）");
                _scaleDirty = true;
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"查询平板分辨率失败: {ex.Message}");
        }
    }
    /// 发送可投屏的会话列表。
    /// 平板端拿到后就能在界面上选择"投哪个 Windows 会话"。
    /// </summary>
    private async Task SendSessionListAsync(CancellationToken ct)
    {
        if (SessionCatalogProvider is null) return;

        SessionCatalog.Catalog catalog;
        try
        {
            catalog = SessionCatalogProvider();
        }
        catch (Exception ex)
        {
            Log?.Invoke($"获取会话列表失败: {ex.Message}");
            return;
        }

        IReadOnlyList<SessionInfo> sessions = catalog.Sessions;
        if (sessions.Count == 0) return;

        CurrentSessionId = catalog.Current;

        try
        {
            await _link.SendSessionListAsync(CurrentSessionId, sessions, ct);
            Log?.Invoke($"已发送会话列表: {string.Join(", ", sessions.Select(s => $"{s.Id}({s.UserName})"))}");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"发送会话列表失败: {ex.Message}");
        }

        // 广播：副屏也要能看到会话列表（万一它想切换）
        await SyncToPeersAsync(
            l => l.SendSessionListAsync(CurrentSessionId, sessions, ct), ct);
    }

    // ------------------------------------------------------------------
    // 显示器列表（主屏 / 副屏）
    // ------------------------------------------------------------------

    /// <summary>
    /// 当前投的显示器序号（-1 = 整个虚拟桌面）。
    ///
    /// 平板端选的。切换时要把采集目标换掉并重发流参数，
    /// 平板端才知道分辨率变了、要重建解码器。
    /// </summary>
    public int SelectedDisplayIndex { get; private set; } = -1;

    /// <summary>平板端请求切换显示器时触发（参数是显示器序号，-1 = 整个桌面）。</summary>
    public event Action<int>? SelectDisplayRequested;

    /// <summary>发送可投屏的显示器列表（平板端拿它显示"主屏 / 副屏"选择器）。</summary>
    private async Task SendDisplayListAsync(CancellationToken ct)
    {
        List<DisplayEntry> displays;
        try
        {
            displays = ScreenCapture.ListDisplays()
                .Where(d => d.IsAttached)
                .Select(d => new DisplayEntry
                {
                    Index = d.Index,
                    DeviceName = d.DeviceName,
                    DeviceString = d.DeviceString,
                    Left = d.Left,
                    Top = d.Top,
                    Width = d.Width,
                    Height = d.Height,
                    IsPrimary = d.IsPrimary,
                    // bit1：告诉平板"这块是虚拟屏"（否则它会挑错副屏）
                    IsVirtual = DisplayTopologyManager.IsVirtualDisplayDevice(d),
                })
                .ToList();

            if (displays.Count == 0) return;

            await _link.SendDisplayListAsync(displays, ct);
            Log?.Invoke($"已发送显示器列表: {string.Join(", ", displays.Select(d => $"{d.DeviceName}{(d.IsPrimary ? "(主屏)" : "")}"))}");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"发送显示器列表失败: {ex.Message}");
            return;
        }

        // 广播：副屏的显示器选择器也要能填（切的是同一个画面）
        await SyncToPeersAsync(l => l.SendDisplayListAsync(displays, ct), ct);
    }

    /// <summary>
    /// 平板端选中了某个显示器 → 换采集目标 → 重发流参数。
    /// </summary>
    private void OnSelectDisplay(int index)
    {
        if (index == SelectedDisplayIndex) return;
        SelectedDisplayIndex = index;

        // 换成该显示器的采集目标
        var target = BuildDisplayTarget(index);
        if (target is null)
        {
            Log?.Invoke("切换显示器失败：找不到该显示器");
            return;
        }

        Target = target;
        Log?.Invoke($"已切换到 {target.Title}");
        SelectDisplayRequested?.Invoke(index);

        // ⚠️ 不用自己重发流参数 —— 赋 Target 会置 _targetChanged，
        //    推流循环看到后会重建编码器并重发（分辨率可能完全不同）。
    }

    /// <summary>
    /// **重新扫描**显示器：重新枚举一遍，把新列表推回平板，并让界面也能拿到。
    ///
    /// 触发来源：
    ///   * 平板点了「扫描」（协议消息 RequestDisplayList）→ <paramref name="targetId"/> 指定回给谁；
    ///   * Windows 界面点了「扫描」（写 rescan-displays.flag）→ 由 Agent 的轮询调用。
    ///
    /// ⚠️ 这里枚举的是**代理自己会话**的显示器 —— 采集就发生在这一会话里，
    ///    所以这份列表才是"真正可用"的（界面进程自己枚举的那个是错的，见 P1）。
    /// </summary>
    public async Task RefreshDisplaysAsync(string targetId = "")
    {
        List<Protocol.DisplayEntry> displays;
        try
        {
            displays = ScreenCapture.ListDisplays()
                .Where(d => d.IsAttached)
                .Select(d => new Protocol.DisplayEntry
                {
                    Index = d.Index,
                    DeviceName = d.DeviceName,
                    DeviceString = d.DeviceString,
                    Left = d.Left,
                    Top = d.Top,
                    Width = d.Width,
                    Height = d.Height,
                    IsPrimary = d.IsPrimary,
                })
                .ToList();
        }
        catch (Exception ex)
        {
            Log?.Invoke($"重新扫描显示器失败: {ex.Message}");
            return;
        }

        Log?.Invoke($"重新扫描显示器完成: {displays.Count} 块（{string.Join(", ", displays.Select(d => $"{d.Width}×{d.Height}{(d.IsPrimary ? " 主屏" : "")}"))}）");

        // 把结果广播给所有已连接的屏幕（主 + 副），并交给健康文件那一路
        DisplaysChanged?.Invoke(displays);

        try
        {
            if (string.IsNullOrEmpty(targetId))
            {
                await _link.SendDisplayListAsync(displays);
                await SyncToPeersAsync(l => l.SendDisplayListAsync(displays), CancellationToken.None);
            }
            else
            {
                // 只回给发起扫描的那台副屏
                var peerLink = FindLink(targetId);
                if (peerLink is not null)
                    await peerLink.SendDisplayListAsync(displays);
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"推送新显示器列表失败: {ex.Message}");
        }
    }

    /// <summary>枚举到的显示器列表变化时触发（给健康文件 / Windows 界面用）。</summary>
    public event Action<IReadOnlyList<Protocol.DisplayEntry>>? DisplaysChanged;

    /// <summary>
    /// 一键启用「扩展副屏」：把 Windows 切到扩展显示模式，重新扫描显示器，
    /// 并将采集目标自动切到副屏，同时推送最新显示器列表给平板。
    /// </summary>
    public async Task<(bool Ok, DisplayInfo? Secondary, string Detail)> EnableExtendedSecondaryDisplayAsync()
    {
        bool ok = DisplayTopologyManager.EnsureExtendedSecondaryDisplay(out DisplayInfo? secondary, out string detail);
        Log?.Invoke($"扩展副屏: {detail}");

        await RefreshDisplaysAsync();

        if (!ok || secondary is null)
            return (false, null, detail);

        Target = new CaptureTarget
        {
            Kind = SourceKind.Monitor,
            X = secondary.Left,
            Y = secondary.Top,
            Width = secondary.Width,
            Height = secondary.Height,
            Title = $"{secondary.DeviceString}（{secondary.DeviceName} · 副屏）",
            DisplayIndex = secondary.Index,
        };
        Log?.Invoke($"扩展副屏: 采集目标已自动切换到副屏 {secondary.DeviceString} ({secondary.Width}×{secondary.Height})");
        return (true, secondary, detail);
    }

    /// <summary>按显示器序号建采集目标（-1 = 整个虚拟桌面）。</summary>
    private CaptureTarget? BuildDisplayTarget(int index)
    {
        if (index < 0) return CaptureTarget.VirtualScreen();

        var all = ScreenCapture.ListDisplays();
        var d = all.FirstOrDefault(x => x.Index == index);
        if (d is null) return null;

        return new CaptureTarget
        {
            Kind = SourceKind.Monitor,
            X = d.Left,
            Y = d.Top,
            Width = d.Width,
            Height = d.Height,
            Title = $"{d.DeviceString}（{d.DeviceName}{(d.IsPrimary ? " · 主屏" : "")}）",
            DisplayIndex = d.Index,
        };
    }

    /// <summary>发送流参数与编码参数（分辨率变化时重发）。</summary>
    private async Task SendStreamParamsAsync(int width, int height, CancellationToken ct)
    {
        _link.PendingStream = BuildStreamParams(width, height);
        _link.PendingParams = new VideoParamSettings
        {
            Bitrate = Bitrate,
            Fps = Fps,
            GopSeconds = 2,
        };
        await _link.SendStreamConfigAsync(_link.PendingStream, ct);
        await _link.SendVideoParamsAsync(_link.PendingParams, ct);
        _streamConfigSent = true;

        // 广播：副屏的解码器也要按新分辨率重建
        var stream = _link.PendingStream;
        var pars = _link.PendingParams;
        await SyncToPeersAsync(async l =>
        {
            l.PendingStream = stream;
            l.PendingParams = pars;
            await l.SendStreamConfigAsync(stream, ct);
            await l.SendVideoParamsAsync(pars, ct);
        }, ct);
    }

    /// <summary>
    /// 确保平板端已经收到 StreamConfig。
    ///
    /// 采集失败（例如远程桌面会话下抓不到屏幕）时，编码器无法建立，
    /// 但平板端仍在等待流参数 —— 若不发送，它会在 10 秒后判定超时并断开。
    /// 因此这里用采集目标的原始尺寸先发一份，让链路保持存活。
    /// </summary>
    private async Task EnsureStreamConfigAsync(int width, int height, CancellationToken ct)
    {
        if (_streamConfigSent) return;

        int srcW = width > 0 ? width : Target.Width;
        int srcH = height > 0 ? height : Target.Height;

        // 窗口采集用的是客户区尺寸（与 CaptureWindow 保持一致）
        if (width <= 0 && Target.Kind == SourceKind.Window && Target.WindowHandle != IntPtr.Zero
            && Win32.GetClientRect(Target.WindowHandle, out var client) && client.Width > 0)
        {
            srcW = client.Width;
            srcH = client.Height;
        }

        if (srcW <= 0 || srcH <= 0) return;

        // 用与采集流程完全相同的规则算尺寸，保证平板端解码器尺寸和实际码流一致
        var (limW, limH) = EffectiveLimits(srcW, srcH);
        var (w, h) = ScreenCapture.ComputeOutputSize(srcW, srcH, limW, limH);

        try
        {
            _link.PendingStream = BuildStreamParams(w, h);
            _link.PendingParams = new VideoParamSettings
            {
                Bitrate = Bitrate,
                Fps = Fps,
                GopSeconds = 2,
            };
            await _link.SendStreamConfigAsync(_link.PendingStream, ct);
            await _link.SendVideoParamsAsync(_link.PendingParams, ct);
            _streamConfigSent = true;
            Log?.Invoke($"已发送流参数 {w}x{h}（画面采集尚未成功，继续重试）");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"发送流参数失败: {ex.Message}");
        }
    }

    /// <summary>构造流参数（供平板端布局与坐标映射使用）。</summary>
    private StreamParams BuildStreamParams(int width, int height)    {
        // 窗口场景：origin 为窗口客户区在桌面上的位置
        int originX = Target.X, originY = Target.Y;
        int regionW = Target.Width, regionH = Target.Height;

        if (Target.Kind == SourceKind.Window && Target.WindowHandle != IntPtr.Zero)
        {
            if (Win32.GetClientRect(Target.WindowHandle, out var client))
            {
                var pt = new Win32.POINT { X = 0, Y = 0 };
                if (Win32.ClientToScreen(Target.WindowHandle, ref pt))
                {
                    originX = pt.X;
                    originY = pt.Y;
                }
                regionW = client.Width;
                regionH = client.Height;
            }
        }

        return new StreamParams
        {
            Width = width,
            Height = height,
            Fps = Fps,
            SourceKind = Target.Kind,
            OriginX = originX,
            OriginY = originY,
            RegionWidth = regionW,
            RegionHeight = regionH,
            Title = Target.Title,
            DisplayIndex = SelectedDisplayIndex,
        };
    }

    /// <summary>
    /// 处理平板端回传的键盘事件。
    ///
    /// 优先按字符注入（KEYEVENTF_UNICODE）：不依赖 Windows 键盘布局，
    /// 平板上的软键盘/外接键盘打出的中文、符号都能正确输入。
    /// </summary>
    private void OnKeyEvent(int vkCode, int unicodeChar, bool down, KeyModifiers mods)
    {
        if (!TouchReturn) return;

        // 停在 Windows 登录界面（安全桌面）时：
        //   1) **先试正常注入** —— 如果 attach 到了输入桌面（OpenInputDesktop 用
        //      MAXIMUM_ALLOWED 才拿得到切换桌面的权限），SendInput 是能进去的；
        //   2) 注入被拒（err=5）才退回"缓冲 + UIA/LogonUser"方案。
        //
        // 一开始就缓冲的话，方案一根本没机会生效。
        //
        // ⚠️ 用了虚拟 HID 后端时**不能走这条"先试 SendInput"的路** ——
        // SendInput 在安全桌面上必然失败（err=5），会白白走进缓冲分支，
        // 而真正能用的 HID 路径反而没被试到。
        if (ScreenCapture.IsOnSecureDesktop() && !_injector.IsHid)
        {
            if (ScreenCapture.InjectKey(vkCode, unicodeChar, down))
            {
                // 注入了（安全桌面上 SendInput 通常会被拒 → 返回 false）
                _secureInjectCount++;
                if (_secureInjectCount <= 3 || _secureInjectCount % 20 == 0)
                    Log?.Invoke($"安全桌面注入 #{_secureInjectCount}: vk=0x{vkCode:X2} " +
                               $"字符={(unicodeChar > 0 ? ((char)unicodeChar).ToString() : "-")}");
                return;
            }

            BufferCredentialKey(vkCode, unicodeChar, down);
            return;
        }

        // 诊断：记一笔，确认按键确实到了 Windows 端（尤其是退格）
        //
        // ⚠️ **不要记录字符内容** —— 用户在任何一个密码框里刚开始输入时，
        // 前 8 个字符会落到明文日志里。只记 vk 和按下/抬起就够了。
        _keyEventCount++;
        if (_keyEventCount <= 8 || _keyEventCount % 50 == 1)
        {
            Log?.Invoke($"键盘事件: vk=0x{vkCode:X2} " +
                       $"{(down ? "按下" : "抬起")} 修饰={mods}");
        }

        bool ok = _injector.SendKey(vkCode, unicodeChar, down, mods);
        if (!ok)
        {
            _keyFailures++;
            if (_keyFailures <= 3 || _keyFailures % 50 == 0)
                Log?.Invoke($"键盘注入失败（{_keyFailures} 次）。{ScreenCapture.LastInjectError}");
        }
        else
        {
            if (_lastKeyInjectMode != ScreenCapture.LastInjectMode)
            {
                _lastKeyInjectMode = ScreenCapture.LastInjectMode;
                Log?.Invoke($"键盘注入方式：{_lastKeyInjectMode}");
            }
            if (_lastKeyInjectDiag != ScreenCapture.LastInjectDiag)
            {
                _lastKeyInjectDiag = ScreenCapture.LastInjectDiag;
                Log?.Invoke($"键盘注入诊断：{_lastKeyInjectDiag}");
            }

            // **注入节奏**：按键之间留一点间隔。
            // 真实键盘的按键间隔约 30ms；XAML 这类界面如果来得太快
            // 会把字符合并/丢掉 —— 表现为"密码打进去少几个字符"。
            // 按下和抬起都等一下，两个间隙都有了。
            if (!string.IsNullOrEmpty(ScreenCapture.LastInjectError))
            {
                // 注入失败过（安全桌面）就不等了
            }
            else
            {
                Thread.Sleep(KeyInjectDelayMs);
            }
        }
    }

    /// <summary>
    /// 两次按键注入之间的间隔（毫秒）。
    ///
    /// 真实键盘的按键间隔约 30ms；XAML 这类界面如果来得太快会把字符合并。
    /// 太小会丢字，太大会让打字发飘 —— 10ms 是折中（每字符 20ms ≈ 50 字符/秒）。
    /// </summary>
    private const int KeyInjectDelayMs = 10;

    private string _lastKeyInjectDiag = "";

    // ---------- 安全桌面（Windows 登录界面）下的键盘输入 ----------

    private readonly System.Text.StringBuilder _credBuffer = new();
    private DateTime? _lastCredKeyAt;

    /// <summary>
    /// 登录界面下缓冲按键，回车时用 UI Automation 提交。
    ///
    /// Windows 的安全桌面不接受注入的键盘输入（SendInput → ACCESS_DENIED），
    /// 但 UI Automation 可以**直接写控件的值** —— KVM 类产品就是这么远程登录的。
    /// </summary>
    private void BufferCredentialKey(int vkCode, int unicodeChar, bool down)
    {
        if (!down) return;

        // ⚠️ **绝不记录字符内容** —— 这里缓冲的正是用户在 Windows 登录框里
        // 敲的密码。写进日志就等于把登录密码明文留在磁盘上
        // （%ProgramData%\ScreenLink\logs\agent-*.log，按天累积、不自动清理）。
        // 只记 vk 和"已缓冲几个字符"。
        Log?.Invoke($"登录界面：缓冲按键 vk=0x{vkCode:X2} " +
                   $"(已缓冲 {_credBuffer.Length} 字符)");

        // 30 秒没动静就丢弃（别把上一次的残留密码带进去）
        if (_lastCredKeyAt.HasValue &&
            (DateTime.Now - _lastCredKeyAt.Value).TotalSeconds > 30)
        {
            _credBuffer.Clear();
        }
        _lastCredKeyAt = DateTime.Now;

        if (vkCode == 0x0D)   // Enter → 提交
        {
            string pwd = _credBuffer.ToString();
            _credBuffer.Clear();
            SubmitCredential(pwd);
            return;
        }

        if (vkCode == 0x09)   // Tab → 分隔用户名和密码
        {
            _credBuffer.Append('\t');
            return;
        }

        if (vkCode == 0x08)   // Backspace
        {
            if (_credBuffer.Length > 0) _credBuffer.Length--;
            return;
        }

        if (unicodeChar > 0 && unicodeChar < 0x10000)
        {
            _credBuffer.Append((char)unicodeChar);
        }
    }

    /// <summary>用 CredentialTyper.exe（UI Automation）把密码填进登录界面并提交。</summary>
    private void SubmitCredential(string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            Log?.Invoke("登录界面：密码为空，不提交");
            return;
        }

        // 平板上可以用 Tab 分隔用户名和密码： "用户名" + Tab + "密码" + Enter
        string user = "", pwd = password;
        int tab = password.IndexOf('\t');
        if (tab >= 0)
        {
            user = password.Substring(0, tab).Trim();
            pwd = password.Substring(tab + 1);
        }
        else
        {
            // 没写用户名就用控制台会话的默认用户（AutoAdminLogon / LastUsedUsername）
            user = GetDefaultConsoleUser();
        }

        // ① 首选：**用密码直接登录**（绕过安全桌面）
        //    安全桌面不接收注入的输入，凭据界面又是 XAML 的（UIA 看不到控件），
        //    所以直接用密码换令牌、再在会话里启动桌面 —— 这正是登录界面内部做的事。
        //
        //    注意：这个调用**必须放在独立进程里**：
        //    LogonUser 交互式登录要传 LOGONUI_INFO_4，参数不对会直接访问冲突，
        //    在代理进程里崩掉就太难看了。
        if (TryRemoteLogon(user, pwd)) return;

        // ② 退一步：UI Automation 直接往凭据界面里填
        //    （Windows 10 的传统凭据框、或用户磁贴已选中时有效）
        SubmitCredentialViaUia(pwd);
    }

    /// <summary>用 CredentialTyper.exe（独立进程）做远程登录。</summary>
    private bool TryRemoteLogon(string user, string password)
    {
        if (string.IsNullOrWhiteSpace(user))
        {
            Log?.Invoke("登录界面：没有用户名，无法自动登录");
            return false;
        }

        string exe = Win32.CredentialTyperPath;
        if (!File.Exists(exe))
        {
            Log?.Invoke($"登录界面：找不到 {exe}，无法自动登录");
            return false;
        }

        string domain = "";
        int slash = Math.Max(user.IndexOf('\\'), user.IndexOf('@'));
        if (slash > 0)
        {
            domain = user.Substring(0, slash);
            user = user.Substring(slash + 1);
        }
        if (domain.Length == 0) domain = Environment.MachineName;

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                Arguments = "logon",
            };

            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) { Log?.Invoke("登录界面：启动 CredentialTyper 失败"); return false; }

            // 用户名 <TAB> 域 <TAB> 密码 —— 密码走 stdin，不进命令行
            proc.StandardInput.WriteLine(user + "\t" + domain + "\t" + password);
            proc.StandardInput.Close();

            string output = proc.StandardOutput.ReadToEnd();
            string error = proc.StandardError.ReadToEnd();
            proc.WaitForExit(20000);

            Log?.Invoke($"登录界面：远程登录（退出码 {proc.ExitCode}）{output.Trim()} {error.Trim()}");

            // 21 = 密码错误
            _lastLogonFailed = proc.ExitCode == 21;
            return proc.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"登录界面：远程登录异常 {ex.Message}");
            return false;
        }
    }

    /// <summary>最近一次自动登录是否失败。</summary>
    private bool _lastLogonFailed;

    /// <summary>控制台会话的默认登录用户名（AutoAdminLogon / LastUsedUsername）。</summary>
    private static string GetDefaultConsoleUser()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon");
            return key?.GetValue("DefaultUserName") as string ?? "";
        }
        catch { return ""; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreateProcessAsUser(IntPtr token, string? appName, string? cmdLine,
        IntPtr procAttrs, IntPtr threadAttrs, bool inherit, uint flags, IntPtr env,
        string? curDir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenDesktop(string desktop, uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SwitchDesktop(IntPtr hDesktop);

    /// <summary>
    /// 关闭桌面句柄。
    ///
    /// ⚠️ 桌面是 USER 对象，只能用 `CloseDesktop` 释放。
    ///    `CloseHandle` 对它**永远失败**（err=6）并且**句柄不释放** ——
    ///    静默泄漏，日志里看不出来（见 Win32.CloseDesktop 的注释）。
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesk);

    /// <summary>把输入桌面切回会话的 Default 桌面（登录成功后要切回来）。</summary>
    private void SwitchToDefaultDesktop()
    {
        try
        {
            IntPtr desk = OpenDesktop("Default", 0, false, 0x0100 /*SWITCHDESKTOP*/);
            if (desk == IntPtr.Zero) { Log?.Invoke("切回 Default 桌面失败"); return; }
            bool ok = SwitchDesktop(desk);
            Log?.Invoke($"切回 Default 桌面: {ok}");
            CloseDesktop(desk);   // ⚠️ 不能用 CloseHandle（桌面句柄会静默泄漏）
        }
        catch (Exception ex) { Log?.Invoke($"切回 Default 桌面异常: {ex.Message}"); }
    }

    /// <summary>用 UI Automation 往凭据界面里填密码并回车。</summary>
    private void SubmitCredentialViaUia(string password)
    {
        string exe = Win32.CredentialTyperPath;
        if (!File.Exists(exe))
        {
            Log?.Invoke($"登录界面：找不到 {exe}，无法自动填写密码");
            return;
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            // 把凭据窗口的 HWND 传过去（比让它自己找可靠）
            IntPtr hwnd = Win32.GetForegroundWindow();
            if (hwnd != IntPtr.Zero) psi.Arguments = hwnd.ToInt64().ToString();

            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) { Log?.Invoke("登录界面：启动 CredentialTyper 失败"); return; }

            // 密码走 stdin —— 不进命令行，进程列表里看不到
            proc.StandardInput.WriteLine(password);
            proc.StandardInput.Close();

            string output = proc.StandardOutput.ReadToEnd();
            string error = proc.StandardError.ReadToEnd();
            proc.WaitForExit(10000);

            Log?.Invoke($"登录界面：UIA 提交密码（退出码 {proc.ExitCode}）{output.Trim()} {error.Trim()}");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"登录界面：提交密码异常 {ex.Message}");
        }
    }

    /// <summary>
    /// 控制台会话没有画面时，自动发一次 CAD 把登录界面唤出来。
    ///
    /// 这样"插上 USB 就有东西看"：控制台没人登录 → 会话不渲染 → 采集是黑的
    /// → 自动锁一次控制台 → 登录界面出现 → 采集得到 → 平板显示登录框。
    /// </summary>
    private void TryAutoWakeConsole()
    {
        if (!AutoWakeConsole) return;
        if (!_noPictureSince.HasValue) return;
        if ((DateTime.UtcNow - _noPictureSince.Value).TotalSeconds < 5) return;

        // 只在物理控制台会话里做，不打扰别的会话
        uint console = Win32.WTSGetActiveConsoleSessionId();
        if (console == 0 || console == 0xFFFFFFFF) return;
        if (Win32.GetCurrentSessionId() != (int)console) return;

        // **控制台里有人登录的话绝对不能锁** —— 那会把人家正在用的会话锁掉！
        // 自动唤醒只在"控制台根本没人用"（本来就停在登录界面）时才有意义。
        string consoleUser = Win32.GetSessionUserName((int)console);
        if (!string.IsNullOrEmpty(consoleUser))
        {
            if (!_autoWakeSkippedLogged)
            {
                _autoWakeSkippedLogged = true;
                Log?.Invoke($"控制台会话有用户（{consoleUser}）在用，不自动发送 Ctrl+Alt+Del");
            }
            return;
        }

        // 两分钟一次，别反复锁
        if (_lastAutoWakeAt.HasValue &&
            (DateTime.UtcNow - _lastAutoWakeAt.Value).TotalMinutes < 2) return;

        _lastAutoWakeAt = DateTime.UtcNow;
        Log?.Invoke("控制台会话没有画面且没有登录用户，自动发送 Ctrl+Alt+Del 唤出登录界面");
        LockCurrentWorkstation();
    }

    private bool _autoWakeSkippedLogged;

    private DateTime? _lastAutoWakeAt;

    /// <summary>是否允许"没画面时自动唤醒控制台"。</summary>
    public bool AutoWakeConsole { get; set; } = true;

    /// <summary>锁定当前会话（锁屏 → 出现用户名/密码登录界面）。</summary>
    private static bool LockCurrentWorkstation()
    {
        try
        {
            if (Win32.LockWorkStation()) return true;
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 平板端发来远程登录的凭据 → 写自动登录配置 + 注销会话。
    ///
    /// **为什么这么做**：
    /// 会话停在登录界面时是"安全桌面"，Windows 禁止任何用户态程序注入输入，
    /// 凭据界面又是 XAML 的（UIA 也看不到控件）——
    /// 所以没法"在平板上敲密码进 Windows"。
    ///
    /// 但**自动登录**是 Windows 自己的机制：会话回到登录界面时，
    /// 它会自动用注册表里的账号密码完成登录。
    /// 于是我们：
    ///   1. 写 AutoAdminLogon（用户名/密码）
    ///   2. 注销当前会话（`ExitWindowsEx(EWX_LOGOFF)`）
    ///   3. Windows 自动登录 → 控制台会话里有了用户 → 桌面能渲染、输入能注入
    ///   4. 登录成功后（服务检测到会话有用户）**删掉注册表里的密码**
    /// </summary>
    private void OnRemoteLogon(string user, string password)
    {
        Log?.Invoke("收到远程登录请求");

        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password))
        {
            Log?.Invoke("远程登录：用户名或密码为空");
            return;
        }

        string domain = Environment.MachineName;
        int slash = Math.Max(user.IndexOf('\\'), user.IndexOf('@'));
        if (slash > 0)
        {
            domain = user.Substring(0, slash);
            user = user.Substring(slash + 1);
        }

        if (!Win32.WriteAutoLogon(user, password, domain))
        {
            Log?.Invoke("远程登录：写自动登录配置失败");
            return;
        }
        Log?.Invoke($"远程登录：已写入自动登录配置（{domain}\\{user}），准备注销会话");

        // 告诉服务：等会话登录成功后把注册表里的密码清掉
        SessionCatalog.RequestAutoLogonCleanup();

        // 注销会话 → Windows 回到登录界面 → 自动登录生效
        // （这会杀掉本进程 —— 这是预期的）
        Task.Run(() =>
        {
            Thread.Sleep(300);
            Win32.LogoffCurrentSession();
        });
    }

    /// <summary>
    /// 平板端请求发送 Ctrl+Alt+Del。
    ///
    /// 优先在本进程所在会话里发（`SendSAS(TRUE)`）——
    /// 代理本来就跑在我们锁定的那个会话里，这样最直接、也最快。
    /// 发不出去（比如会话不是控制台）就写个请求文件，
    /// 让 **Session 0 的服务**用 `SendSAS(FALSE)` 发到物理控制台会话
    /// （TigerVNC 服务模式就是这么做的）。
    /// </summary>
    private void OnCtrlAltDel()
    {
        Log?.Invoke("收到 Ctrl+Alt+Del 请求");

        _cadSentAt = DateTime.UtcNow;
        _cadFailed = false;

        // **目标永远是物理控制台会话**，绝不是当前的 RDP 远程桌面。
        //
        // 之前没判断会话，结果 CAD 把用户正在用的 RDP 会话给锁了 ——
        // 用户明确说过"我们不需要锁定到远程桌面"。
        int mySession = Win32.GetCurrentSessionId();
        uint console = Win32.WTSGetActiveConsoleSessionId();
        bool inConsole = console != 0 && console != 0xFFFFFFFF && (int)console == mySession;

        if (!inConsole)
        {
            // 当前会话不是控制台（多半是 RDP 远程桌面）——
            // 绝不能锁它（用户正在用的桌面会被踢掉）。
            // 交给 Session 0 的服务，用 SendSAS(FALSE) 发到物理控制台会话。
            _cadFailed = true;
            SessionCatalog.RequestCtrlAltDel();
            Log?.Invoke($"当前在会话 {mySession}（不是物理控制台 {console}），" +
                        "不锁当前会话；已转交服务向控制台会话发送 Ctrl+Alt+Del");
            return;
        }

        // ① 锁屏：把控制台切到锁屏界面
        //    （已经锁着时 LockWorkstation 直接返回 TRUE，什么也不做）
        if (LockCurrentWorkstation())
            Log?.Invoke("已锁定物理控制台会话（锁屏界面）");
        else
            Log?.Invoke($"LockWorkStation 失败 err={Marshal.GetLastWin32Error()}");

        // ② 发 SAS：把**锁屏界面**切换到「输入用户名/密码」的登录界面。
        //    这一步只能由 Session 0 的 SYSTEM 进程做
        //    （sas.dll!SendSAS(FALSE) 发到物理控制台会话）。
        //
        //    锁屏界面上**没有密码框**（UIA 只能看到时钟、日期、用户名），
        //    必须先切到登录界面，UI Automation 才找得到密码框、才能填密码。
        SessionCatalog.RequestCtrlAltDel();
        Log?.Invoke("已请求服务发送 SAS（切到用户名/密码登录界面）");
    }

    /// <summary>
    /// 取一份最近一帧的 BGRA 拷贝（调试用）。
    ///
    /// ⚠️ 流水线采集默认**不留副本**（每帧拷 8 MB 太贵），
    ///    所以要先调 <see cref="RequestFrameSnapshot"/> 让下一帧留一份。
    /// </summary>
    public byte[]? CaptureLastFrameBgra() => _capture.CopyLastBgra();

    /// <summary>请求下一帧留一份副本（存 PNG 用）。</summary>
    public void RequestFrameSnapshot() => _capture.RequestSnapshot();

    /// <summary>最近一帧的宽高（调试用）。</summary>
    public (int Width, int Height) LastFrameSize =>
        (_capture.LastFrameWidth, _capture.LastFrameHeight);

    /// <summary>最近一次发送 Ctrl+Alt+Del 的时刻（用于状态提示）。</summary>
    private DateTime? _cadSentAt;

    /// <summary>最近一次 Ctrl+Alt+Del 是否发送失败。</summary>
    private bool _cadFailed;

    /// <summary>从什么时候开始采集不到画面（null = 有画面）。</summary>
    private DateTime? _noPictureSince;

    /// <summary>安全桌面上注入的按键计数（诊断用）。</summary>
    private int _secureInjectCount;

    /// <summary>键盘注入失败次数。</summary>
    private int _keyFailures;

    /// <summary>收到的按键事件数（诊断用）。</summary>
    private int _keyEventCount;

    /// <summary>上一次键盘注入用的方式。</summary>
    private string _lastKeyInjectMode = "";
    /// <summary>处理平板端回传的触摸事件。</summary>
    /// <summary>收到的触摸事件计数（诊断用）。</summary>
    private int _inputCount;

    private void OnInput(InputEvent ev)
    {
        // ★ 平板一有输入 → **立刻退出静止模式**（恢复全速采集/编码）。
        //   静止模式把循环降到 5 fps（省 CPU），但用户正在平板上操作时
        //   必须立刻跟手 —— 靠这条输入钩子做到"零延迟恢复"。
        if (_screenStatic)
        {
            _screenStatic = false;
            _staticModeLogged = false;
            _lastScreenChangeAt = DateTime.UtcNow;
        }

        if (!TouchReturn) return;

        // 平板端发送的是"视频内容区域"内的归一化坐标（0..1）。
        // 这里换算回桌面绝对坐标，再注入鼠标事件。
        var sp = _link.PendingStream;
        int regionX = sp?.OriginX ?? Target.X;
        int regionY = sp?.OriginY ?? Target.Y;
        int regionW = sp?.RegionWidth ?? Target.Width;
        int regionH = sp?.RegionHeight ?? Target.Height;

        if (regionW <= 0 || regionH <= 0) return;

        int desktopX = regionX + (int)(ev.X * regionW);
        int desktopY = regionY + (int)(ev.Y * regionH);

        // 诊断：Down/右键每次都记（数量很少），Move 每 20 条记一条。
        // 以前一律按 20 条节流 → 用户只点一下的话，日志里**什么都看不到**，
        // 排查"点不准"时根本没有数据。
        _inputCount++;
        bool isPress = ev.Kind == InputKind.Down || ev.Kind == InputKind.RightClick;
        if (isPress || _inputCount % 20 == 1)
        {
            Log?.Invoke($"触摸回传: {ev.Kind} 归一化({ev.X:F3},{ev.Y:F3}) → " +
                       $"桌面({desktopX},{desktopY})，区域 {regionX},{regionY} {regionW}×{regionH}" +
                       (ev.Kind == InputKind.Move ? "" : " ← 按下"));
        }

        switch (ev.Kind)
        {
            case InputKind.Down:
                ReportInjection(_injector.SendMouse(desktopX, desktopY, leftDown: true, leftUp: false), desktopX, desktopY);
                VerifyCursor(desktopX, desktopY);
                break;
            case InputKind.Move:
                ReportInjection(_injector.SendMouse(desktopX, desktopY, leftDown: false, leftUp: false), desktopX, desktopY);
                break;
            case InputKind.Up:
                ReportInjection(_injector.SendMouse(desktopX, desktopY, leftDown: false, leftUp: true), desktopX, desktopY);
                break;
            case InputKind.Cancel:
                ReportInjection(_injector.SendMouse(desktopX, desktopY, leftDown: false, leftUp: true), desktopX, desktopY);
                break;
            case InputKind.RightClick:
                // 平板上长按产生的右键：先移动过去，再按下+抬起右键
                ReportInjection(_injector.SendMouse(desktopX, desktopY,
                    leftDown: false, leftUp: false, rightDown: true, rightUp: true), desktopX, desktopY);
                VerifyCursor(desktopX, desktopY);
                break;
            case InputKind.Scroll:
                // ⚠️ 以前这里是 `InjectScroll((int)ev.Y)` —— 那个静态方法直接调
                //    Win32.SendInput，完全绕开 IInputInjector，选了 HID 后端也没用。
                //
                // 而且 ev.Y 以前是"每秒多少屏"（小数），被 (int) **截断** ——
                // 慢速滑动（0.6 屏/秒）直接变成 0 → **滚不动**。
                //
                // 现在协议里 ev.Y 的单位是**滚轮格数**（可以是小数）：
                // 零头在这里累积，攒够一格才发出去，一格都不丢。
                _scrollCarry += ev.Y;
                int notches = (int)Math.Truncate(_scrollCarry);
                if (notches != 0)
                {
                    _scrollCarry -= notches;
                    ReportInjection(_injector.SendScroll(notches), desktopX, desktopY);
                    _scrollEventCount++;
                    if (_scrollEventCount <= 6 || _scrollEventCount % 20 == 0)
                    {
                        Log?.Invoke($"滚轮: {notches} 格（累计零头 {_scrollCarry:F2} 格）");
                    }
                }
                break;
        }
    }

    /// <summary>
    /// 注入后立刻读回真实光标位置，与请求位置比对。
    ///
    /// SendInput 返回非 0 只代表事件进了输入队列，**不代表光标真的落在那**。
    /// 这一步能把"偏移"一分为二：
    ///   * 偏差 ≈ 0      → 注入没问题，偏移在上游（归一化 / 区域换算）；
    ///   * 偏差 ≈ 几十像素 → 注入这一环有问题（绝对坐标换算 / 多显示器原点）。
    /// </summary>
    private void VerifyCursor(int wantX, int wantY)
    {
        if (!Win32.GetCursorPos(out var p)) return;
        int dx = p.X - wantX;
        int dy = p.Y - wantY;
        if (dx == 0 && dy == 0)
        {
            _cursorMismatch = 0;
            return;
        }
        _cursorMismatch++;
        if (_cursorMismatch <= 5 || _cursorMismatch % 20 == 0)
        {
            Log?.Invoke($"注入校验: 请求({wantX},{wantY}) 实际({p.X},{p.Y}) " +
                       $"偏差({dx},{dy})（累计 {_cursorMismatch} 次）");
        }
    }

    /// <summary>注入位置与真实光标位置不一致的次数。</summary>
    private int _cursorMismatch;

    /// <summary>
    /// 滚轮零头累积。
    ///
    /// 平板端上报的滚动量是**小数格数**（一次甩动拆成 5 步发），
    /// 这里把零头攒起来，攒够一整格才发出去 —— 慢速滚动也不会丢。
    /// </summary>
    private double _scrollCarry;

    /// <summary>已注入的滚轮事件数（诊断用）。</summary>
    private int _scrollEventCount;

    /// <summary>注入失败时记日志（SendInput 返回 0 说明没注进去）。</summary>
    private void ReportInjection(int sent, int x, int y)
    {
        if (sent == 0)
        {
            _injectFailCount++;
            _inputFailures++;
            if (_inputFailures <= 3 || _inputFailures % 50 == 0)
            {
                Log?.Invoke($"触摸注入失败（SendInput 返回 0），坐标=({x},{y})，" +
                           $"累计 {_inputFailures} 次。{ScreenCapture.LastInjectError}");
            }
        }
        else
        {
            // ⚠️ 成功也要计数 —— 界面靠它判断"注入到底生效没有"，
            //    而不是靠"当前是不是安全桌面"这种推测（实测会误报"点不动"）。
            _injectOkCount++;
            if (_lastInjectMode != ScreenCapture.LastInjectMode)
            {
                // 记录切换到了哪种注入方式（SendInput 还是直接发窗口消息）
                _lastInjectMode = ScreenCapture.LastInjectMode;
                Log?.Invoke($"触摸注入方式：{_lastInjectMode}");
            }
        }
    }

    /// <summary>上一次成功注入用的方式。</summary>
    private string _lastInjectMode = "";

    /// <summary>注入失败次数。</summary>
    private int _inputFailures;

    public async ValueTask DisposeAsync()
    {
        // 幂等：界面「停止自动连接」会 StopAsync + DisposeAsync，
        // 关窗口时又可能再来一次（OnClosed 的兜底清理）——
        // 第二次进来如果还去 Dispose 同一个编码器/HID 句柄，会抛 ObjectDisposedException。
        if (_disposed) return;
        _disposed = true;

        // ⚠️ 每一步都单独 try：任何一步抛异常都不能让后面的释放被跳过
        //    （以前整段没有 try，StopAsync 一抛 → 采集线程、编码器、HID 句柄全泄漏，
        //      进程退不掉，或者下次启动抢不到设备）。
        try { await StopAsync(); } catch (Exception ex) { Log?.Invoke($"停止推流失败: {ex.Message}"); }

        // 静态事件必须摘掉，否则这个 runner（连同采集引擎/编码器）永远不会被回收
        if (_attachChangedHandler is not null)
        {
            try { Win32.AttachChanged -= _attachChangedHandler; } catch { }
            _attachChangedHandler = null;
        }

        try { _link.InputReceived -= OnInput; } catch { }
        try { await _link.DisposeAsync(); } catch (Exception ex) { Log?.Invoke($"释放链路失败: {ex.Message}"); }

        try { _encoder?.Dispose(); } catch (Exception ex) { Log?.Invoke($"释放编码器失败: {ex.Message}"); }
        _encoder = null;

        try { _capture.Dispose(); } catch (Exception ex) { Log?.Invoke($"释放采集引擎失败: {ex.Message}"); }

        // 输入后端可能持有虚拟 HID 设备句柄
        if (_injector is IDisposable d)
        {
            try { d.Dispose(); } catch { }
        }
    }

    /// <summary>是否已经释放（保证 <see cref="DisposeAsync"/> / <see cref="Start"/> 不会在释放后再动资源）。</summary>
    private bool _disposed;

    /// <summary>
    /// 挂在 <see cref="Win32.AttachChanged"/>（静态事件）上的委托。
    /// 必须存下来才能在 Dispose 时摘掉 —— 匿名 lambda 摘不掉。
    /// </summary>
    private Action<string>? _attachChangedHandler;
}
