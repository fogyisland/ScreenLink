using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Core.Transport;

/// <summary>
/// 配对认证的上下文：**本机**的 deviceId + 由配对码派生出来的密钥（K）。
///
/// 由 <see cref="LinkSessionRunner"/> 从 <c>ServiceOptions</c> 填进来。
/// 派生 K 要 600k 轮 PBKDF2（约 200~400ms），所以 runner 里做了缓存
/// （见 <c>PairingKeyCache</c>）—— 每次连接都重算的话，WiFi 重连会明显变慢。
/// </summary>
public sealed record PairingContext(byte[] DeviceId, byte[] Key)
{
    /// <summary>deviceId 的十六进制形式 —— 退避表按它做 key。</summary>
    public string DeviceIdHex => Convert.ToHexString(DeviceId);
}

/// <summary>
/// 与平板端的 TCP 链路。
///
/// 连接建立后负责：
///   * 握手（等 Ready → 认证 → 发 Hello / StreamConfig / VideoParams）；
///   * 发送视频帧（VideoFrame）；
///   * 接收平板端消息（Input / Pong / Stats / Bye）。
///
/// 断线后自动重连（指数退避），重连成功后重新握手并重发 StreamConfig。
///
/// ## 握手时序（协议 v2，docs/PAIRING-PLAN.md §3.1）
///
/// ```
/// 平板                                        Windows
///   |--- Ready{version, name, screen, auth, nonce} -->|   nonce 永远由平板给
///   |<-- Hello{version, flags, deviceId, mac_W} ------|
///   |--- HelloAck{version, result, mac_A} ----------->|
///   |  result != 0 → 关连接                              |
/// ```
///
/// ⚠️ 所以**必须先起接收循环、等到 Ready 才发 Hello**。以前是连上就发 Hello，
///    那样拿不到 nonce，认证无从谈起。
/// </summary>
public sealed class LinkSession : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private TcpClient? _client;
    private NetworkStream? _stream;
    private Task? _receiveLoop;

    /// <summary>链路状态变化。</summary>
    public event Action<LinkState>? StateChanged;

    /// <summary>
    /// 链路级诊断日志。
    ///
    /// ⚠️ 以前这些诊断全是 <c>Console.WriteLine</c> —— 而 Agent 是 WinExe、
    ///    Service 是 Windows 服务，**两者都没有控制台**，于是这 12 条链路级诊断
    ///    （"平板端请求切换到会话 N"、"解析 RemoteLogon 失败"…）在生产环境**全部丢失**。
    ///    这就直接导致远程登录的解析错误无人知晓、会话切换链路无法排障。
    ///    现在由调用方（<see cref="LinkSessionRunner"/>）转发到它自己的日志通道。
    /// </summary>
    public event Action<string>? Log;

    /// <summary>写一条链路级诊断。没人订阅就什么都不做（绝不往控制台喷）。</summary>
    private void Trace(string message)
    {
        try { Log?.Invoke(message); }
        catch { /* 日志失败不能影响链路 */ }
    }

    /// <summary>收到平板端触摸事件。</summary>
    public event Action<InputEvent>? InputReceived;

    /// <summary>收到平板端统计信息（fps / 解码耗时）。</summary>
    public event Action<int, float>? StatsReceived;

    /// <summary>平板端更新了触摸回传开关。</summary>
    public event Action<bool>? OptionsChanged;

    /// <summary>
    /// 链路断开（会触发自动重连）。
    ///
    /// 参数 = 断开类别 + 细节（原始异常消息 / 平板端给的原因）。
    ///
    /// ⚠️ **为什么要分类**：以前只传一个字符串，而它直接是 .NET 的异常消息 ——
    ///    界面把它原样上屏就成了
    ///    「Unable to read data from the transport connection: 远程主机强迫关闭了一个现有的连接。」，
    ///    中文/英文混杂、用户完全看不懂。分类之后界面能按语言显示
    ///    「网络中断（Wi-Fi 断开 / 平板离开局域网）」，细节只在需要时附在后面。
    /// </summary>
    public event Action<DisconnectKind, string>? Disconnected;

    /// <summary>平板端信息就绪（设备名 + 原生屏幕分辨率）。</summary>
    public event Action<string, int, int>? DeviceInfoReceived;

    /// <summary>平板端请求切换到某个 Windows 会话。</summary>
    public event Action<int>? SelectSessionReceived;

    /// <summary>
    /// 平板端请求投**哪个显示器**（主屏 / 副屏）。
    ///
    /// 参数是显示器在列表里的序号；-1 表示"整个虚拟桌面"。
    /// </summary>
    public event Action<int>? SelectDisplayReceived;

    /// <summary>
    /// 平板端要求**重新扫描**显示器（插拔了显示器 / 改了扩展屏设置）。
    ///
    /// 收到后要重新枚举一遍并把新的列表推回去（<c>DisplayList</c>）。
    /// </summary>
    public event Action? DisplayListRefreshRequested;

    /// <summary>平板端发来的键盘事件（vk, 字符码点, 按下/抬起, 修饰键）。</summary>
    public event Action<int, int, bool, Protocol.KeyModifiers>? KeyEventReceived;

    /// <summary>平板端请求发送 Ctrl+Alt+Del。</summary>
    public event Action? CtrlAltDelReceived;

    /// <summary>平板端发来远程登录的凭据（用户名、密码）。</summary>
    public event Action<string, string>? RemoteLogonReceived;

    /// <summary>测到往返延迟（毫秒）时触发。</summary>
    public event Action<double>? RttMeasured;

    /// <summary>平板端上报了在途帧数（已提交未显示）。</summary>
    public event Action<int>? PendingFramesReceived;

    /// <summary>
    /// 文件传输：对端（接收方）开始传文件，参数是文件名 + 总大小。
    ///
    /// 只在**我们是接收方**（对端是发起方）时触发。
    /// </summary>
    public event Action<string, long>? FileTransferStarted;

    /// <summary>
    /// 文件传输：收到完整文件，参数是文件名、大小、**临时文件路径**、reqId。
    ///
    /// ⚠️ 传的是磁盘上的临时文件**路径**，不是 byte[] —— 平板发个 1GB 视频，
    ///    整文件塞进内存会直接吃掉 1GB（x86 进程直接就 OOM 了）。
    /// 调用方负责把临时文件移到最终位置（同卷是 rename，跨卷是复制），
    /// 处理完要删掉临时文件；落盘后再回 <see cref="SendFileAckAsync"/>。
    ///
    /// <c>reqId</c> 为空 = 用户自己在平板上点的发送；
    /// 非空 = 我们在 <see cref="RequestRemoteFileAsync"/> 里请求的下载
    /// （那种情况不会走这个事件，见那里的注释）。
    /// </summary>
    public event Action<string, long, string, string>? FileTransferReceived;

    /// <summary>
    /// 文件传输：我们发起的传输完成，对端确认把文件保存到了 [savedPath]。
    ///
    /// 第二个参数是这轮传输的 reqId（我们用 <see cref="SendFileBeginAsync"/> 带出去的）。
    /// </summary>
    public event Action<string, string>? FileTransferAcked;

    /// <summary>
    /// 收到平板的目录列表（回复 <see cref="RequestRemoteListAsync"/>）。
    /// 参数：reqId、列的是哪个相对路径、可浏览的根（只有列根时非空）、条目。
    /// </summary>
    public event Action<string, string, List<FileRoot>, List<FileEntry>>? RemoteListReceived;

    /// <summary>
    /// **平板要浏览我们（电脑）的文件**：它发来 FileListReq / FileGetReq。
    ///
    /// 参数：reqId、相对路径、是不是下载请求（true = FileGetReq）。
    /// 处理完必须调 <see cref="SendFileListRespAsync"/>（列目录）或
    /// <see cref="SendFileBeginAsync"/> + Chunk + End（下载）回应。
    ///
    /// ⚠️ 这两条消息是**双向**的：以前只有 PC → 平板的用法（PC 浏览平板），
    ///    所以收到它们时 PC 端什么都没做。现在平板也会发过来，
    ///    于是要在这里把它分发给共享目录的实现（见 <c>SharedFolderBrowser</c>）。
    /// </summary>
    public event Action<string, string, bool>? RemoteBrowseRequested;

    /// <summary>最近一次测到的链路往返延迟（毫秒）。-1 = 还没测过。</summary>
    public double RttMs { get; private set; } = -1;

    // ------------------------------------------------------------------
    // 配对认证（协议 v2）
    // ------------------------------------------------------------------

    /// <summary>
    /// **这条链路是不是 adb/USB 隧道**（免认证）。
    ///
    /// ⚠️ 只有"Windows 通过 adb forward 连 127.0.0.1"这一条路能置 true。
    ///    **不能**根据 <c>ActiveTransport</c> 或 <c>LinkMode</c> 推出来：
    ///      * 平板主动连入时 <c>ActiveTransport</c> 一律是 "wifi"（哪怕用户选的是 usb 模式）；
    ///      * `LinkMode=auto` 时实际走哪条路配置里看不出来。
    ///    所以由拨号点显式赋值，其余路径保持 false（默认值 = 要认证，保守）。
    /// </summary>
    public bool IsUsbTransport { get; set; }

    /// <summary>
    /// 本机的配对上下文（deviceId + 派生的密钥 K）。
    ///
    /// 为 null 表示"本机还没初始化配对码"—— 这时所有网络链路都会认证失败
    /// （明确报错，不会静默放行）。
    /// </summary>
    public PairingContext? Pairing { get; set; }

    /// <summary>
    /// 这条链路**是否已通过配对认证**。
    ///
    /// ⚠️ 这是"能不能推流"的**唯一判据**（<see cref="LinkState.Connected"/> 不够 ——
    ///    那个状态在 Hello 发出去之前就已经置上了）。
    ///    USB 链路认证是"跳过"而非"通过"，所以同样是 true。
    /// </summary>
    public bool IsAuthenticated { get; private set; }

    /// <summary>
    /// 配对认证失败（链路即将关闭）。
    ///
    /// 参数是**给用户看的中文说明**（带可操作的建议）—— 平板那侧也会收到
    /// 同一条 <see cref="MessageType.AuthFail"/>。界面上直接显示这条。
    /// </summary>
    public event Action<string>? AuthFailed;

    /// <summary>认证失败时上报的机器可读分类（给界面选文案 / 日志筛选用）。</summary>
    public enum AuthFailureKind
    {
        /// <summary>不是认证问题（等不到 Ready / 平台不支持）。</summary>
        None = 0,
        /// <summary>还没配对：需要在平板上输入电脑显示的 6 位配对码。</summary>
        NotPaired = 1,
        /// <summary>密钥不匹配：配对码错了，或者电脑重新生成过配对码。</summary>
        KeyMismatch = 2,
        /// <summary>尝试太频繁（被退避 / 硬锁）。</summary>
        TooManyAttempts = 3,
        /// <summary>本机配置里没有配对码 / deviceId（不该发生，兜底）。</summary>
        NotConfigured = 4,
    }

    /// <summary>最近一次认证失败的分类。<see cref="AuthFailureKind.None"/> = 没失败过。</summary>
    public AuthFailureKind LastAuthFailure { get; private set; } = AuthFailureKind.None;

    /// <summary>
    /// 等平板 Ready 的超时。
    ///
    /// 平板连上后**第一件事**就是发 Ready（`handleSession` 开头），正常情况下是毫秒级。
    /// 5 秒还没到说明对面不是我们的平板（端口被别的程序占着 / 老版本 / 假服务）。
    /// 不能无限等：原来的流程是"连上就立刻推流"，等下去会把监督循环卡死。
    /// </summary>
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 等 HelloAck 的超时。
    ///
    /// 平板收到 Hello 会立刻回 HelloAck；它要算一次 HMAC（微秒级）+ 读一次 prefs。
    /// 给 5 秒足够 —— 超时就当认证失败（**绝不**当成功）。
    /// </summary>
    private static readonly TimeSpan HelloAckTimeout = TimeSpan.FromSeconds(5);

    /// <summary>等 Ready 的等待点（接收循环里收到 Ready 就完成它）。</summary>
    private TaskCompletionSource<ReadyInfo>? _readyTcs;

    /// <summary>等 HelloAck 的等待点。</summary>
    private TaskCompletionSource<(uint Version, byte Result, byte[] Mac)>? _helloAckTcs;

    /// <summary>
    /// 等「平板主动上报认证失败」（<see cref="MessageType.AuthFail"/> 帧）的等待点。
    ///
    /// ⚠️ 平板验不过电脑的 <c>mac_W</c> 时**不会回 HelloAck**，而是回一条
    /// <c>AuthFail</c> 然后关连接（协议规定 HelloAck 只能 A→W）。
    /// 以前这条帧在 <see cref="HandleMessage"/> 里只被记了一行日志，
    /// 等 HelloAck 的任务**永远等不到** —— 每次被拒都要白等满 5 秒超时，
    /// 而且超时报的是错的原因（"平板端没有响应 HelloAck（可能版本不匹配）"），
    /// 还会顺手给平板回一条 AuthFail（那条可能落到**下一条连接**上，把刚连上的
    /// 新连接掐掉并让平板再弹一次配对框 —— 用户看到的就是"输了码还一直弹"）。
    /// </summary>
    private TaskCompletionSource<(byte Result, string Message)>? _peerAuthFailTcs;

    /// <summary>
    /// 作废所有握手等待点（断开 / 新连接顶上来时调）。
    ///
    /// ⚠️ 以前 <see cref="Disconnect"/> 只是把它们置 null：正在等的那一方
    /// 于是**继续挂着等满超时**，超时后又走 <see cref="FailAuth"/> 往**当前**的
    /// 流上发帧 —— 那时流早就换成新连接的了。
    /// </summary>
    private void CancelHandshakeWaiters(string reason)
    {
        FailWaiter(_readyTcs, reason);
        FailWaiter(_helloAckTcs, reason);
        FailWaiter(_peerAuthFailTcs, reason);
        _readyTcs = null;
        _helloAckTcs = null;
        _peerAuthFailTcs = null;
    }

    /// <summary>让一个等待点以"连接没了"结束；没人等它也不会变成未观察到的异常。</summary>
    private static void FailWaiter<T>(TaskCompletionSource<T>? tcs, string reason)
    {
        if (tcs is null) return;
        if (!tcs.TrySetException(new IOException(reason))) return;

        // 等待点可能已经没人 await 了（比如发起方早就从另一条路返回了）——
        // 不挂一个空的延续，异常会变成"未观察到的任务异常"。
        _ = tcs.Task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// 认证未完成期间先把业务消息**攒着**（而不是丢掉、也不是阻塞等）。
    ///
    /// 为什么需要它：接收循环**在等 Ready 之前**就起来了（协议 v2 时序要求），
    /// 所以"连上 → 认证有结论"之间有一段窗口，字节已经在往 <see cref="HandleMessage"/> 灌。
    /// 这段窗口里的业务消息有两种来源：
    ///
    /// * **真实平板**：它发完 `HelloAck` 会立刻发 `Input`（用户正在点屏幕）——
    ///   这些必须**一条不丢**地处理，否则变成"连上了但怎么点都没反应"。
    /// * **攻击者**：连上就灌 `Input` / `RemoteLogon` / `FileBegin` ——
    ///   这些必须在认证失败时**整批丢掉**（认证没通过就一点也不能生效）。
    ///
    /// 所以既不丢也不阻塞：先攒着，认证通过就按原顺序补发，认证失败就清空。
    ///
    /// ⚠️ **绝不能在这里阻塞等认证结论**：接收循环阻塞时读不到下一帧，
    ///    包括 `HelloAck` 本身 —— 对端只要在 HelloAck 前塞几条消息，
    ///    就能把握手饿死（实测：5 条 Input × 2s 等待 > HelloAck 的 5s 超时）。
    /// </summary>
    private readonly List<(MessageType Type, byte[] Payload)> _pendingBusiness = new();

    /// <summary>攒下的业务消息总字节数（防止对手灌爆内存）。</summary>
    private long _pendingBusinessBytes;

    /// <summary>这批暂存的上限。超了就整批丢弃 —— 正常的早期消息只有几条 Input，远不到这里。</summary>
    private const long MaxPendingBusinessBytes = 4 * 1024 * 1024;

    /// <summary>暂存 / 补发 / 清空 之间的互斥（补发在认证线程上，攒在接收循环上）。</summary>
    private readonly object _pendingBusinessLock = new();

    /// <summary>这条连接是否已经被判定为"认证失败"（之后到来的业务消息直接丢，不再攒）。</summary>
    private bool _authDenied;
    /// <summary>Ready 解析出来的内容（认证要用 nonce / authKind）。</summary>
    private readonly record struct ReadyInfo(string Name, int Width, int Height, byte AuthKind, byte[] Nonce);

    /// <summary>在途的 Ping 请求（id → 发出时刻）。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, long> _pendingPings = new();

    /// <summary>文件传输状态：是否在传输 / 自己是不是发起方。</summary>
    private bool _fileTransferActive;
    private bool _fileTransferLocalInitiated;
    private string _fileTransferName = "";
    private long _fileTransferSize;

    /// <summary>当前这轮文件传输的请求 id（空 = 用户手动发起）。</summary>
    private string _fileTransferReqId = "";

    /// <summary>
    /// 发起方等对端 FileAck 的等待点。
    ///
    /// 结果：<c>(Path, Error)</c>。Path 非空 = 对端落盘路径；Path 为空且 Error 为空
    /// = 对端明确回「没保存成功」；Error 非空 = 传输被中断（原因在 Error 里）。
    ///
    /// ⚠️ 收到 Ack 时**不**把它置 null —— 发起方是"边发边收"的，
    ///    Ack 完全可能在我们调 <see cref="WaitFileAckAsync"/> 之前就到了
    ///    （End 刚写出去，平板那边立刻回）。置空的话发起方会读不到结果、
    ///    把成功的传输误判成失败。由等待方（或下一轮 Begin / Disconnect）负责清。
    ///
    /// ⚠️ 错误串**挂在每个等待点自己身上**，不放在字段里 ——
    ///    否则上一轮被作废时写的原因会被下一轮读到（说错原因）。
    /// </summary>
    private TaskCompletionSource<(string Path, string Error)>? _ackTcs;

    /// <summary>创建一个新的等待点（调用方持锁）。</summary>
    private static TaskCompletionSource<(string Path, string Error)> NewAckWait()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 发起方等 FileAck 的上限。
    ///
    /// ⚠️ 以前**完全没有**这个超时：平板不回 Ack（存储满 / 老版本 / 收到 End 但
    ///    落盘失败）时 `_fileTransferActive` 永远是 true，
    ///    Agent 那边 `if (runner.FileTransferActive) → 放弃本次发送`
    ///    就再也发不出任何文件，只能重启代理。这和 Android 侧那个
    ///    「文件面板永久卡在传输中」是同一个 bug 的两端。
    /// </summary>
    private static readonly TimeSpan FileAckTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// 接收文件时的临时落盘文件（流式写入，不在内存里攒）。
    ///
    /// 用临时文件而不是 MemoryStream：平板发个 1GB 视频，攒进内存就是 1GB 常驻。
    /// 临时文件放 `%TEMP%`，收完由调用方移到最终位置（同卷 rename 几乎零成本）。
    /// </summary>
    private FileStream? _fileTransferTemp;
    private string _fileTransferTempPath = "";
    private long _fileTransferBytesReceived;

    /// <summary>
    /// 文件传输状态（发送方的 Ack 等待点 / 接收方的临时文件 / 失败标记）的互斥。
    ///
    /// 接收侧的改动全在接收循环线程上，但**发送侧**在任意线程
    /// （代理的发送任务、界面触发的下载），两边会同时读写这几个字段 ——
    /// 以前没有锁，靠"恰好不会同时发生"过日子。
    /// </summary>
    private readonly object _fileTransferLock = new();

    /// <summary>
    /// 这一轮接收**已经失败**（临时文件已丢弃，但还没收到 FileEnd）。
    ///
    /// 为什么要单独记：早先失败路径直接 `_fileTransferActive = false`，
    /// 于是随后到达的 FileEnd 因为 `if (_fileTransferActive …)` 为假被整个跳过 ——
    /// 既不给对端回执、也不复位任何状态，发起方只能等到 120 秒超时。
    /// </summary>
    private bool _receiveFailed;

    /// <summary>失败那一轮的 reqId（回执要带回去，对端靠它配对）。</summary>
    private string _receiveFailReqId = "";

    /// <summary>关掉并删掉接收用的临时文件（异常路径 / 断线 / 对端发新的 Begin 时都要调）。</summary>
    private void DiscardReceiveTemp()
    {
        // Monitor 可重入 —— 从 HandleMessage 里持锁调用也安全。
        lock (_fileTransferLock)
        {
            var fs = _fileTransferTemp;
            _fileTransferTemp = null;
            if (fs is not null)
            {
                try { fs.Dispose(); } catch { }
            }
            string path = _fileTransferTempPath;
            _fileTransferTempPath = "";
            if (path.Length > 0)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }
    }

    /// <summary>
    /// 复位整条传输的状态（调用方必须已持 <see cref="_fileTransferLock"/>）。
    /// </summary>
    private void ResetTransferStateLocked()
    {
        _fileTransferActive = false;
        _fileTransferLocalInitiated = false;
        _fileTransferReqId = "";
        _fileTransferName = "";
        _fileTransferSize = 0;
        _fileTransferBytesReceived = 0;
        _receiveFailed = false;
        _receiveFailReqId = "";
    }

    /// <summary>
    /// 接收失败时给对方回一条**空路径**的 FileAck。
    ///
    /// 协议里没有专门的 NACK —— `savedPath` 为空就是"我没收下"
    /// （磁盘满 / 存储不可用 / 超限中止 / 改名失败）。
    /// 不回的话发起方要等满 120 秒超时才知道失败（期间它发不了别的文件）。
    /// </summary>
    private void SendReceiveFailureAck(string reqId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                Trace($"[链路] 回失败确认（空路径）: reqId={reqId}");
                await SendFileAckAsync("", reqId, _cts.Token);
            }
            catch (Exception ex)
            {
                Trace($"[链路] 回失败确认失败: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// 发起方的收尾：等对端的 FileAck（最多 <see cref="FileAckTimeout"/>）。
    ///
    /// 返回值：非空 = 对端落盘的路径；空串 = 对端明确回「没保存成功」。
    /// **超时 / 链路断开抛 IOException** —— 这样调用方（代理）能把这次发送
    /// 记成失败并在界面上说出来，而且传输状态已经被复位（不会卡住后续发送）。
    /// </summary>
    public async Task<string> WaitFileAckAsync(CancellationToken ct = default)
    {
        TaskCompletionSource<(string Path, string Error)>? tcs;
        lock (_fileTransferLock)
        {
            tcs = _ackTcs;
            // 已经收到过结果（Ack 在 End 之后立刻到达，早于这里）→ 直接取
            if (tcs is not null && tcs.Task.IsCompleted)
            {
                (string Path, string Error) done = tcs.Task.Result;
                _ackTcs = null;
                if (done.Error.Length > 0) throw new IOException(done.Error);
                return done.Path;
            }
        }
        if (tcs is null)
        {
            // 没有等待点 = 这一轮已经被作废：对端开始了新的传输（收到 FileBegin 时
            // 我们会把 _ackTcs 让给对面并在这里置 null），或者链路已经断开。
            // ⚠️ 不能返回 ""，那会被上层误认为"对端明确回了没保存成功"——
            //    真实原因完全不同（用户该看到的是"传输被打断"，不是"存储空间不足"）。
            throw new IOException("文件传输已作废（对端开始了新的传输，或链路已断开）");
        }

        try
        {
            (string Path, string Error) result = await tcs.Task.WaitAsync(FileAckTimeout, ct);
            lock (_fileTransferLock)
            {
                if (_ackTcs == tcs) _ackTcs = null;
            }
            if (result.Error.Length > 0) throw new IOException(result.Error);
            return result.Path;
        }
        catch (TimeoutException)
        {
            lock (_fileTransferLock)
            {
                if (_ackTcs == tcs)
                {
                    _ackTcs = null;
                    ResetTransferStateLocked();
                }
            }
            throw new IOException($"等待对端确认超时（{FileAckTimeout.TotalSeconds:0} 秒）");
        }
    }

    /// <summary>发送一个 Ping，用于测量链路往返延迟。</summary>
    public async Task SendPingAsync(uint id, CancellationToken ct = default)
    {
        // 清理过期条目：断线时 Pong 不会回来，不清理的话字典会一直涨
        if (_pendingPings.Count > 32)
        {
            long cutoff = Stopwatch.GetTimestamp() - 30 * Stopwatch.Frequency;
            foreach (var kv in _pendingPings)
                if (kv.Value < cutoff)
                    _pendingPings.TryRemove(kv.Key, out _);
        }

        _pendingPings[id] = Stopwatch.GetTimestamp();
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, id);
        await SendMessageAsync(MessageType.Ping, payload, ct);
    }

    /// <summary>平板端设备名。</summary>
    public string DeviceName { get; private set; } = "";

    /// <summary>平板端原生屏幕宽度（像素）。0 = 未知。</summary>
    public int DeviceScreenWidth { get; private set; }

    /// <summary>平板端原生屏幕高度（像素）。0 = 未知。</summary>
    public int DeviceScreenHeight { get; private set; }

    public LinkState State { get; private set; } = LinkState.Disconnected;

    /// <summary>当前使用的流参数，断线重连后需重发。</summary>
    public Protocol.StreamParams? PendingStream { get; set; }

    /// <summary>当前使用的编码参数，断线重连后需重发。</summary>
    public Protocol.VideoParamSettings? PendingParams { get; set; }

    /// <summary>是否请求平板回传触摸。</summary>
    public bool TouchReturnEnabled { get; set; } = true;

    /// <summary>已发送的帧数（用于统计）。</summary>
    public long FramesSent { get; private set; }

    /// <summary>已发送的字节数（视频负载，用于实测码率）。</summary>
    public long BytesSent { get; private set; }

    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <summary>连接到平板（经 ADB 隧道），失败会抛异常由调用方重试。</summary>
    public Task ConnectAsync(int localPort, CancellationToken cancellationToken = default)
        => ConnectAsync(IPAddress.Loopback, localPort, cancellationToken);

    /// <summary>
    /// 连接到指定的平板地址。
    ///
    /// USB 模式走 <see cref="IPAddress.Loopback"/>（adb forward 分出来的本地端口）；
    /// WiFi 模式直接填平板的局域网 IP。
    /// </summary>
    public async Task ConnectAsync(IPAddress address, int port, CancellationToken cancellationToken = default)
    {
        SetState(LinkState.Connecting);

        var client = new TcpClient();
        client.NoDelay = true;
        try
        {
            client.SendBufferSize = 512 * 1024;
            client.ReceiveBufferSize = 256 * 1024;
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch { } // 实时投屏必须关闭 Nagle
        await client.ConnectAsync(address, port, cancellationToken);

        await AttachClientAsync(client, cancellationToken);
    }

    /// <summary>
    /// 接上一条**已经建立**的连接（平板主动连进来的那条）。
    ///
    /// 平板端「手动连接」是平板当客户端、Windows 当服务端 ——
    /// 这条路在路由器禁广播 / 平板不可被访问时最可靠（平板往外拨号，
    /// 防火墙和 NAT 对出站远比入站宽松）。
    /// 握手与推流跟主动拨号完全一样，所以这里只是把 socket 挂上来。
    /// </summary>
    public async Task AttachClientAsync(TcpClient client, CancellationToken cancellationToken = default)
    {
        client.NoDelay = true;
        try
        {
            client.SendBufferSize = 512 * 1024;
            client.ReceiveBufferSize = 256 * 1024;
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch { }

        // ⚠️ 必须先作废上一条连接的接收循环。
        //
        // 旧循环读的是**字段** `_stream`，不是它自己那条流的副本 ——
        // 新连接一把 `_stream` 换掉，旧循环就会去读新连接的字节，
        // 解析出错后抛异常并把状态置成 Disconnected，
        // 于是刚建立的连接被"上一条连接的尸体"掐掉。
        // （2026-12-04 实测：平板手动连接后立刻掉线，就是这个原因。）
        int epoch = Interlocked.Increment(ref _connectionEpoch);

        // 上一条连接还在等 Ready / HelloAck 的握手**必须立刻作废**：
        // 否则它会挂满 5 秒超时，然后往下面刚挂上的这条**新**流上发 AuthFail。
        CancelHandshakeWaiters("连接已被新连接取代");

        _client = client;
        _stream = client.GetStream();

        IsAuthenticated = false;
        LastAuthFailure = AuthFailureKind.None;

        // 新连接的暂存区要干净（上一条连接攒的绝不能补发到这条上）
        lock (_pendingBusinessLock)
        {
            _pendingBusiness.Clear();
            _pendingBusinessBytes = 0;
            _authDenied = false;
        }

        SetState(LinkState.Connecting);

        // 等待点要在**起接收循环之前**建好 —— 反过来的话（先起循环再建等待点）
        // 存在一个窗口：Ready 已经到了、HandleMessage 发现 _readyTcs 是 null 直接丢掉，
        // 然后我们才开始等 → 白等 5 秒超时。局域网里这个窗口很短但真的会踩到。
        var readyTcs = new TaskCompletionSource<ReadyInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        _readyTcs = readyTcs;

        // ⚠️ **先起接收循环，再等 Ready**（协议 v2 的时序：nonce 由平板给）。
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(epoch, cancellationToken));

        // 从这里到认证结束都是 Authenticating：**不能推流**（见 LinkState 的注释）
        SetState(LinkState.Authenticating);

        // 认证判定：**只看 IsUsbTransport**（不能从 LinkMode / ActiveTransport 推，
        // 那两者在"auto 模式拔线"和"平板主动连入"时会撒谎）。
        bool needAuth = !IsUsbTransport;

        ReadyInfo ready;
        if (needAuth)
        {
            // 网络链路：认证要 nonce（在 Ready 里）→ 必须等 Ready 到了才能算 MAC。
            try
            {
                ready = await readyTcs.Task.WaitAsync(ReadyTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                FailAuth(AuthFailureKind.None, "平板端没有响应（等不到 Ready）", sendAuthFail: false, epoch);
                throw new IOException("平板端没有响应（等不到 Ready）");
            }

            await AuthenticateAsync(ready, epoch, cancellationToken);
        }
        else
        {
            // USB（adb forward）链路：**免认证**。
            //
            // 但先看一眼平板的 Ready 里怎么声明（docs/PAIRING-PLAN.md §2：
            // "两边各自判断、必须一致；不一致 → 握手失败并给出明确文案，不会静默放行"）。
            // 平板连上后立刻发 Ready，所以这一步在生产环境是毫秒级；
            // 老版本平板 / 测试用的假对端不发 Ready 时，短等一下就按"免认证"继续。
            ReadyInfo? peerReady = await TryProbeReadyAsync(readyTcs, cancellationToken);
            if (peerReady?.AuthKind == ProtocolCodec.AuthKindRequired)
            {
                // 两端判定打架：本端认为是 USB 隧道，平板却要求认证。
                // 明确失败（而不是"照样认证"或"静默放行"）——
                // 硬走认证的话平板那侧根本不知道本端在干什么，只会卡到超时；
                // 静默放行则等于把认证口子留在"配置不一致"上。
                FailAuthOnEpoch(epoch, AuthFailureKind.None,
                         "两端对这条链路是否需要认证的判断不一致（本端按 USB 免认证，" +
                         "平板要求认证）：请两端一起升级到同一版本");
                throw new IOException("USB 链路与平板声明的认证要求不一致");
            }

            // USB 免认证：Hello **照样发**，只是 mac 全 0。
            //
            // 为什么免认证也要发 Hello：Hello 里的 deviceId 是平板"这是哪台电脑"的
            // 唯一依据（配对记录按它存、多电脑切换按它区分）。不发的话 USB 连上的平板
            // 就不知道自己在跟谁说话。
            //
            // ⚠️ 这里**不等 HelloAck**：USB 是可信路径（127.0.0.1），等它只会让
            //    老版本平板（回 4 字节 HelloAck）白白卡 5 秒然后失败。
            await SendHelloAsync(new byte[LinkAuth.MacSize], epoch, cancellationToken);
            Trace($"[链路] USB 链路：免配对认证，已发送 Hello（含 deviceId，mac 全 0）" +
                  $"（平板声明 {(peerReady is null ? "未声明" : peerReady.Value.AuthKind == 0 ? "免认证" : "要认证")}）");
        }

        IsAuthenticated = true;
        SetState(LinkState.Connected);

        // 认证期间攒下的业务消息现在都合法了 —— 按原顺序补发。
        //
        // ⚠️ 必须在 `IsAuthenticated = true` 之后调（FlushPendingBusiness 会重新走
        //    HandleMessage，这次要能过认证检查），也必须在 SetState(Connected) 之后：
        //    补发的第一条 Input 就可能触发注入，那时"已连接"的状态应当已经可见。
        FlushPendingBusiness();

        // ⚠️ 握手（认证）成功之后才发 StreamConfig / VideoParams。
        //    以前这两条紧跟在 Hello 后面发 —— 认证失败时平板会先收到一堆
        //    流参数再被断开，而且**没通过认证的对端本来就不该拿到任何画面参数**。
        if (PendingStream is not null)
            await SendStreamConfigAsync(PendingStream, cancellationToken);
        if (PendingParams is not null)
            await SendVideoParamsAsync(PendingParams, cancellationToken);
    }

    /// <summary>
    /// USB 链路上短等一下 Ready，看平板**自己怎么声明**（要不要认证）。
    ///
    /// 为什么需要这一步：免认证的唯一依据是"Windows 自己走的 adb 隧道"。
    /// 协议要求两端判定一致（docs/PAIRING-PLAN.md §2）；不一致时应当**明确失败**，
    /// 而不是靠单方面判断静默放行 —— 那等于把认证口子开在"配置不一致"上。
    ///
    /// ⚠️ 只等 <see cref="UsbAuthProbeTimeout"/>（几百毫秒）。平板连上后**立刻**发 Ready，
    ///    生产环境是毫秒级；老版本平板 / 不回 Ready 的对端不该把 USB 连接拖到 5 秒。
    ///    等不到（返回 null）就按"未声明"处理，继续免认证。
    /// </summary>
    private async Task<ReadyInfo?> TryProbeReadyAsync(
        TaskCompletionSource<ReadyInfo> readyTcs, CancellationToken ct)
    {
        try
        {
            return await readyTcs.Task.WaitAsync(UsbAuthProbeTimeout, ct);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>USB 链路上"要不要认证"的探测窗口（见 <see cref="TryProbeReadyAsync"/>）。</summary>
    private static readonly TimeSpan UsbAuthProbeTimeout = TimeSpan.FromMilliseconds(600);

    /// <summary>
    /// 攒下一条"认证还没结论时"到来的业务消息（见 <see cref="_pendingBusiness"/>）。
    ///
    /// 攒满了就**整批丢弃并标记拒绝**：正常的早期消息只有几条 Input（几十字节），
    /// 攒到这里说明对端在灌垃圾，那它的业务消息本来也不该被处理。
    /// </summary>
    private void BufferBusinessMessage(MessageType type, byte[] payload)
    {
        lock (_pendingBusinessLock)
        {
            if (_authDenied) return;   // 已经判失败了，后面的直接丢

            _pendingBusinessBytes += payload.Length;
            if (_pendingBusinessBytes > MaxPendingBusinessBytes)
            {
                Trace($"[链路] 认证前收到过多业务消息（{_pendingBusinessBytes} 字节），整批丢弃");
                _pendingBusiness.Clear();
                _pendingBusinessBytes = 0;
                _authDenied = true;
                return;
            }

            _pendingBusiness.Add((type, payload));
        }
    }

    /// <summary>
    /// 认证通过后，把攒下的业务消息**按原顺序**补发一遍。
    ///
    /// 由 <c>AttachClientAsync</c> 在置完 <see cref="IsAuthenticated"/> 之后调用 ——
    /// 这时它们都是合法的了（真的是那台通过认证的平板发来的）。
    /// </summary>
    private void FlushPendingBusiness()
    {
        List<(MessageType Type, byte[] Payload)> pending;
        lock (_pendingBusinessLock)
        {
            if (_pendingBusiness.Count == 0) return;
            pending = new List<(MessageType, byte[] )>(_pendingBusiness);
            _pendingBusiness.Clear();
            _pendingBusinessBytes = 0;
        }

        Trace($"[链路] 认证通过，补发认证期间收到的 {pending.Count} 条消息");
        foreach (var (type, payload) in pending)
        {
            try { HandleMessage(type, payload, Volatile.Read(ref _connectionEpoch)); }
            catch (Exception ex) { Trace($"[链路] 补发 {type} 失败: {ex.Message}"); }
        }
    }

    /// <summary>认证失败 / 断开：攒下的业务消息整批丢弃（一条都不许生效）。</summary>
    private void DropPendingBusiness()
    {
        lock (_pendingBusinessLock)
        {
            if (_pendingBusiness.Count > 0)
                Trace($"[链路] 认证未通过，丢弃认证期间收到的 {_pendingBusiness.Count} 条消息");
            _pendingBusiness.Clear();
            _pendingBusinessBytes = 0;
            _authDenied = true;
        }
    }

    /// <summary>
    /// 发 Hello 并校验 HelloAck 里的 mac_A。
    ///
    /// 失败时：给平板发一条 <see cref="MessageType.AuthFail"/>（让它立刻知道原因，
    /// 而不是干等超时）、置 <see cref="LastAuthFailure"/>、触发 <see cref="AuthFailed"/>、
    /// 然后抛异常（调用方的 catch 会断开链路）。
    ///
    /// ⚠️ <paramref name="epoch"/> 是**这条连接**的代数。认证过程中连接随时可能被
    /// 新连接顶掉（平板重连 / 监督循环重拨），过期的那次握手**绝不能**再发帧、
    /// 也不能改 <see cref="LastAuthFailure"/> 或触发事件 ——
    /// 否则它会把刚连上的新连接掐掉（平板收到一条莫名其妙的 AuthFail 就关连接，
    /// 并再弹一次配对框，用户看到的就是「输了配对码还是一直弹」）。
    /// </summary>
    private async Task AuthenticateAsync(ReadyInfo ready, int epoch, CancellationToken ct)
    {
        PairingContext? pairing = Pairing;
        if (pairing is null || pairing.Key.Length != LinkAuth.KeySize)
        {
            // 本机没有配对码 / deviceId —— 配置没初始化好。
            // 明确失败（而不是"跳过认证"）：跳过等于给所有网络连接开绿灯。
            FailAuth(AuthFailureKind.NotConfigured,
                     "本机还没生成配对码（配置文件里的 PairingCode / DeviceId 为空）",
                     epoch: epoch);
            throw new IOException("本机还没有配对码，无法认证网络链路");
        }

        string deviceIdHex = pairing.DeviceIdHex;

        // 退避 / 硬锁：**在算 HMAC 之前**就拒掉，省得给对手一个"每次都能算一次"的 oracle。
        // （HMAC 本身很快，但 PBKDF2 只在首次配对时跑，这里省的是日志与连接开销。）
        if (_throttle.IsLocked(deviceIdHex))
        {
            TimeSpan wait = _throttle.DelayFor(deviceIdHex);
            FailAuth(AuthFailureKind.TooManyAttempts,
                     $"尝试次数过多，请 {(int)Math.Ceiling(wait.TotalMinutes)} 分钟后再试",
                     epoch: epoch);
            throw new IOException("配对尝试次数过多（已锁定）");
        }

        // 算 mac_W 并连同 deviceId 一起发出去
        byte[] macW = LinkAuth.ComputeWindowsMac(pairing.Key, pairing.DeviceId, ready.Nonce);

        var ackTcs = new TaskCompletionSource<(uint Version, byte Result, byte[] Mac)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var peerFailTcs = new TaskCompletionSource<(byte Result, string Message)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _helloAckTcs = ackTcs;
        _peerAuthFailTcs = peerFailTcs;

        try
        {
            await SendHelloAsync(macW, epoch, ct);
            Trace("[链路] 已发送 Hello（带 deviceId + mac），等待 HelloAck…");

            // 等两个结果之一：
            //   * HelloAck —— 正常流程（平板验过了 mac_W 才会回这个）；
            //   * AuthFail —— 平板**验不过** mac_W 时的回执（协议规定它不能发 HelloAck）。
            //
            // ⚠️ 后者必须**立刻**结束等待：以前这条帧在 HandleMessage 里只被记了一行日志，
            //    等 HelloAck 的任务永远等不到 → 每次被拒都要白等满 5 秒，
            //    而且超时报的是错的原因（"可能版本不匹配"），还会顺手给平板回一条 AuthFail。
            Task finished;
            try
            {
                finished = await Task.WhenAny(ackTcs.Task, peerFailTcs.Task)
                                     .WaitAsync(HelloAckTimeout, ct);
            }
            catch (TimeoutException)
            {
                FailAuth(AuthFailureKind.KeyMismatch,
                         "平板端没有响应 HelloAck（可能版本不匹配）", epoch: epoch);
                throw new IOException("平板端没有响应 HelloAck");
            }

            if (ReferenceEquals(finished, peerFailTcs.Task))
            {
                (byte peerResult, string peerMessage) = await peerFailTcs.Task;

                // ⚠️ **不要再给平板回 AuthFail**：它已经知道原因、并且已经把连接关了。
                //    回的那一条走的是"当前 `_stream`"，很可能落到**下一条连接**上，
                //    把刚连上的新连接掐掉，平板还会再弹一次配对框。
                AuthFailureKind kind = peerResult == ProtocolCodec.AuthResultNotPaired
                    ? AuthFailureKind.NotPaired
                    : AuthFailureKind.KeyMismatch;
                string message = peerResult == ProtocolCodec.AuthResultNotPaired
                    ? "平板还没有配对：请在平板上输入电脑显示的 6 位配对码"
                    : "配对码不匹配（平板上的配对码已过期？请在平板上输入电脑显示的新配对码）";
                if (peerMessage.Length > 0)
                    Trace($"[链路] 平板给出的原因: {peerMessage}");

                // ⚠️ 和下面 HelloAck 的两条同理：**不记失败**（平板没有"猜码"能力）。
                FailAuth(kind, message, sendAuthFail: false, epoch: epoch);
                throw new IOException(kind == AuthFailureKind.NotPaired
                    ? "平板还没有配对（需要输入配对码）"
                    : "配对码不匹配");
            }

            (uint Version, byte Result, byte[] Mac) ack = await ackTcs.Task;

            if (ack.Version != ProtocolCodec.Version)
            {
                FailAuth(AuthFailureKind.KeyMismatch,
                         $"协议版本不匹配（平板 {ack.Version}，电脑 {ProtocolCodec.Version}）：请两端一起升级",
                         epoch: epoch);
                throw new IOException($"协议版本不匹配: 平板 {ack.Version}");
            }

            switch (ack.Result)
            {
                case ProtocolCodec.AuthResultOk:
                {
                    // 验平板的 mac_A：它得证明"它也拿着同一把 K"
                    byte[] expected = LinkAuth.ComputeTabletMac(pairing.Key, pairing.DeviceId, ready.Nonce);
                    if (!LinkAuth.FixedTimeEquals(expected, ack.Mac))
                    {
                        _throttle.RecordFailure(deviceIdHex);
                        FailAuth(AuthFailureKind.KeyMismatch, "平板端认证码不对", epoch: epoch);
                        throw new IOException("平板端认证码不对");
                    }

                    _throttle.RecordSuccess(deviceIdHex);
                    Trace("[链路] 双向配对认证通过");
                    return;
                }

                case ProtocolCodec.AuthResultNotPaired:
                    // ⚠️ 这里**故意不记失败**（和 `RecordFailure` 的其它分支不同）：
                    //    "平板还没配对"不是"有人猜错码" —— 平板手上干脆没有码，
                    //    它没有任何猜测能力。记失败的话，用户在 Windows 界面上看到配对码、
                    //    去平板上输码的这半分钟里，Windows 每秒重连一次会把自己硬锁 15 分钟，
                    //    然后用户输对了码也连不上（提示变成"尝试次数过多"）。
                    FailAuth(AuthFailureKind.NotPaired,
                             "平板还没有配对：请在平板上输入电脑显示的 6 位配对码",
                             epoch: epoch);
                    throw new IOException("平板还没有配对（需要输入配对码）");

                case ProtocolCodec.AuthResultKeyMismatch:
                default:
                    // ⚠️ 和 NotPaired 同理：**平板说"对不上"不等于"有人在猜码"**。
                    //
                    //    这条最常见的原因就是用户在电脑上点了「重新生成」—— 平板手里
                    //    还拿着上一把 K，它手上没有能猜的东西，只是在用旧密钥重试。
                    //    记失败的话，用户在电脑上看着新码、切回平板输码的这十几秒里，
                    //    Windows 每 1~5 秒重连一次，40 秒就攒满 8 次 → 硬锁 15 分钟，
                    //    然后用户输对新码也连不上。
                    //
                    //    真正的猜码面在平板那侧（`submitPairingCode`），它自己按 deviceId
                    //    限速就够了；电脑这边再记一次是**重复计数**。
                    FailAuth(AuthFailureKind.KeyMismatch,
                             "配对码不匹配（平板上的配对码已过期？请在平板上输入电脑显示的新配对码）",
                             epoch: epoch);
                    throw new IOException("配对码不匹配");
            }
        }
        finally
        {
            // 只清**自己这一轮**的等待点：连接被顶掉时，字段可能已经属于下一条连接了
            if (ReferenceEquals(_helloAckTcs, ackTcs)) _helloAckTcs = null;
            if (ReferenceEquals(_peerAuthFailTcs, peerFailTcs)) _peerAuthFailTcs = null;
        }
    }

    /// <summary>
    /// 认证失败的统一出口：发 AuthFail、记分类、触发事件、记日志。
    ///
    /// 不在这里关连接 —— 由调用方（<c>AttachClientAsync</c> 的 throw 之后，
    /// 监督循环的 catch）负责断开，这样"失败原因"能一路传到界面上。
    ///
    /// ⚠️ <paramref name="epoch"/> = 这条失败属于**哪一条连接**（-1 = 不校验）。
    /// 过期连接的失败必须**整条忽略**：既不能往当前流上发帧（会把新连接掐掉），
    /// 也不能改 <see cref="LastAuthFailure"/> / 触发 <see cref="AuthFailed"/>
    /// （界面会把上一条连接的原因当成这一条的）。
    /// </summary>
    private void FailAuth(AuthFailureKind kind, string message, bool sendAuthFail = true, int epoch = -1)
    {
        if (epoch >= 0 && Volatile.Read(ref _connectionEpoch) != epoch)
        {
            Trace($"[链路] 忽略过期连接的认证失败: {message}");
            return;
        }

        LastAuthFailure = kind;

        // 认证期间攒下的业务消息整批丢弃（认证没通过，一条都不许生效）
        DropPendingBusiness();

        if (sendAuthFail)
        {
            // ⚠️ 发不出去（连接已死）也必须继续走下面的通知，不能吞掉异常：
            //    否则界面上什么都看不到，只剩"连不上"。
            try
            {
                byte result = kind switch
                {
                    AuthFailureKind.NotPaired => ProtocolCodec.AuthResultNotPaired,
                    _ => ProtocolCodec.AuthResultKeyMismatch,
                };
                _ = SendMessageAsync(MessageType.AuthFail,
                                     ProtocolCodec.BuildAuthFail(result, message),
                                     CancellationToken.None, epoch);
            }
            catch { /* 连接已经断了就算了 */ }
        }

        Trace($"[链路] 配对认证失败: {message}");

        try { AuthFailed?.Invoke(message); }
        catch { /* 订阅方异常不能影响链路 */ }
    }

    /// <summary>
    /// 绑定到某一条连接的认证失败（握手路径里的调用都该走这个）。
    ///
    /// 单独给一个入口是为了**不漏传 epoch**：漏了的话，上一条连接的失败会写到
    /// 新连接上 —— 平板收到一条莫名其妙的 AuthFail 就关连接并再弹一次配对框。
    /// </summary>
    private void FailAuthOnEpoch(int epoch, AuthFailureKind kind, string message)
        => FailAuth(kind, message, sendAuthFail: true, epoch: epoch);

    /// <summary>
    /// 尝试次数限制表。
    ///
    /// ⚠️ 用**静态**实例（和 Android 侧一样，两端各限各的）：
    ///    每次连接都新建一个的话，对手只要断开重连就能把退避清零。
    /// </summary>
    private static readonly LinkAuthThrottle _throttle = new();

    /// <summary>清掉配对尝试计数（用户重新生成配对码 / 手动重连时调）。</summary>
    public static void ResetAuthThrottle() => _throttle.Clear();

    /// <summary>发 Hello（协议 v2：version + flags + deviceId + mac）。</summary>
    private Task SendHelloAsync(byte[] mac, int epoch, CancellationToken ct)
    {
        uint flags = TouchReturnEnabled ? ProtocolCodec.FlagTouchReturn : 0u;
        byte[] deviceId = Pairing?.DeviceId ?? new byte[LinkAuth.DeviceIdSize];
        return SendMessageAsync(MessageType.Hello,
                                ProtocolCodec.BuildHello(flags, deviceId, mac), ct, epoch);
    }

    /// <summary>
    /// 连接代数：每建立/断开一条连接就 +1。
    /// 接收循环拿着自己那一代的编号，编号对不上就说明它已经过期，直接退出。
    /// </summary>
    private int _connectionEpoch;

    private async Task ReceiveLoopAsync(int epoch, CancellationToken cancellationToken)
    {
        // ⚠️ **必须用本地快照，不能读 _stream 字段**。
        //
        // 以前循环里每次都读字段 `_stream`：
        //   while (... && _stream is not null)
        //       ReadExactlyAsync(_stream, ...)
        // epoch 检查与"读字段"之间不是原子的 —— 若在这两步之间被抢占，
        // 新连接把 _stream 换掉了，旧循环就会去读**新连接**的字节，
        // 吃掉新连接的第一个帧 → 新连接解析错乱。
        // （epoch 只保证"旧连接的异常不会把新连接标记成断开"，不保证"不偷新连接的数据"。）
        var stream = _stream;
        if (stream is null) return;

        byte[] header = new byte[ProtocolCodec.HeaderSize];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // 已被新连接取代 → 一字节都不要读（否则会抢新连接的数据）
                if (Volatile.Read(ref _connectionEpoch) != epoch) return;

                // 读取帧头
                if (!await ReadExactlyAsync(stream, header, cancellationToken))
                    throw new IOException("连接已关闭");

                MessageType type = (MessageType)header[0];
                int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1));

                if (length < 0 || length > 64 * 1024 * 1024)
                    throw new IOException($"帧长度非法: {length}");

                byte[] payload = length > 0 ? new byte[length] : Array.Empty<byte>();
                if (length > 0 && !await ReadExactlyAsync(stream, payload, cancellationToken))
                    throw new IOException("负载读取中断");

                HandleMessage(type, payload, epoch);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception ex)
        {
            // 过期连接的异常不能影响当前连接 ——
            // 否则"上一条连接断了"会把刚建立的新连接也标成断开。
            if (Volatile.Read(ref _connectionEpoch) != epoch) return;

            // 连接断开（拔线 / 平板端退出 / 网络异常）：
            // 必须把状态置为 Disconnected，否则界面会一直显示"已连接"。
            SetState(LinkState.Disconnected);
            Disconnected?.Invoke(ClassifyException(ex), ex.Message);
        }
    }

    /// <summary>
    /// 把接收循环抛的异常归类成 <see cref="DisconnectKind"/>。
    ///
    /// ⚠️ 这里的判断**只看异常本身**，不猜网络环境：
    ///    "远程主机强迫关闭了一个现有的连接" 既可能是平板退出，也可能是 Wi-Fi 掉了，
    ///    也可能只是 App 重启 —— 没法分辨，那就统一归成"对端断开"，
    ///    文案写清"平板关闭了 ScreenLink，或网络中断"，这两种都是真的。
    /// </summary>
    private static DisconnectKind ClassifyException(Exception ex)
    {
        // 协议层自己抛的这些是我们**已经知道原因**的（帧长度非法 / 负载读到一半）
        if (ex is IOException)
        {
            string m = ex.Message ?? "";
            if (m.StartsWith("帧长度非法", StringComparison.Ordinal)) return DisconnectKind.ProtocolError;
            if (m.StartsWith("负载读取中断", StringComparison.Ordinal)) return DisconnectKind.PeerClosed;
            if (m.StartsWith("流已在读取", StringComparison.Ordinal)) return DisconnectKind.ProtocolError;
            return DisconnectKind.PeerClosed;
        }

        if (ex is System.IO.EndOfStreamException) return DisconnectKind.PeerClosed;
        if (ex is System.Net.Sockets.SocketException) return DisconnectKind.NetworkError;
        if (ex is ObjectDisposedException) return DisconnectKind.LocalShutdown;
        return DisconnectKind.Unknown;
    }

    private void HandleMessage(MessageType type, byte[] payload, int epoch)
    {
        // ⚠️ **过期连接的帧一律丢弃**：这条帧属于上一条连接，绝不能拿去完成
        //    新连接的握手等待点（Ready / HelloAck / AuthFail）——
        //    否则"上一条连接的尸体"会把刚连上的新连接掐掉。
        if (Volatile.Read(ref _connectionEpoch) != epoch) return;

        // ⚠️ **认证通过之前，业务消息一律不处理**。
        //
        // 接收循环是在等 Ready **之前**就起来的（协议 v2 时序要求），
        // 所以从"连上"到"认证通过"之间有一个窗口：这时字节已经在往这里灌了。
        // 不挡的话，局域网里任何主机连上就能立刻发 `Input` / `KeyEvent` /
        // `RemoteLogon` / `FileBegin` —— 认证形同虚设
        // （认证只在 AttachClientAsync 里做一次判定，挡不住已经进循环的消息）。
        //
        // 放行的只有握手相关 + Bye：前者是认证的前提，后者是"对端主动断开"，
        // 越早处理越好（否则要等超时）。
        //
        // ⚠️ **不能阻塞在这里等认证结论**：接收循环阻塞时读不到下一帧，
        //    包括 `HelloAck` 本身 —— 对端只要在 HelloAck 前塞几条消息，
        //    就能把握手饿死（实测：5 条 × 2s 等待 > HelloAck 的 5s 超时）。
        //    所以先**攒着**（见 BufferBusinessMessage），认证通过后按原顺序补发。
        if (type is not (MessageType.Ready or MessageType.HelloAck or
                         MessageType.AuthFail or MessageType.Bye)
            && !IsAuthenticated)
        {
            BufferBusinessMessage(type, payload);
            return;
        }

        switch (type)
        {
            case MessageType.Input:
                try
                {
                    InputEvent ev = ProtocolCodec.ParseInput(payload);
                    InputReceived?.Invoke(ev);
                }
                catch (Exception ex)
                {
                    Trace($"[链路] 解析 Input 失败: {ex.Message}");
                }
                break;

            case MessageType.Stats:
                if (payload.Length >= 8)
                {
                    int fps = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload);
                    float decodeMs = BinaryPrimitives.ReadSingleLittleEndian(payload.AsSpan(4));

                    // 追加字段：在途帧数（已喂给解码器但还没显示的帧数）
                    int pending = payload.Length >= 12
                        ? (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(8))
                        : -1;

                    StatsReceived?.Invoke(fps, decodeMs);
                    if (pending >= 0) PendingFramesReceived?.Invoke(pending);
                }
                break;

            case MessageType.Pong:
                // 回显延迟：用来测量 USB 隧道 + TCP 的往返时间
                if (payload.Length >= 4)
                {
                    uint id = BinaryPrimitives.ReadUInt32LittleEndian(payload);
                    if (_pendingPings.TryRemove(id, out long sentTicks))
                    {
                        double rtt = (Stopwatch.GetTimestamp() - sentTicks) * 1000.0 / Stopwatch.Frequency;
                        RttMs = rtt;
                        RttMeasured?.Invoke(rtt);
                    }
                }
                break;

            case MessageType.Ready:
                try
                {
                    // Ready: version:u32, nameLen:u16, name:utf8, screenW:u32, screenH:u32
                    //        [, auth:u8, nonce:16]  ← v2 尾巴，老平板没有
                    if (ProtocolCodec.TryParseReady(payload, out _, out string readyName,
                                                    out int readyW, out int readyH,
                                                    out byte authKind, out byte[] nonce))
                    {
                        DeviceName = readyName;
                        if (readyW > 0) DeviceScreenWidth = readyW;
                        if (readyH > 0) DeviceScreenHeight = readyH;

                        // 唤醒 AttachClientAsync 的等待点（它拿到 nonce 才能算 MAC）
                        _readyTcs?.TrySetResult(
                            new ReadyInfo(readyName, readyW, readyH, authKind, nonce));
                    }
                    else
                    {
                        // 解析不了就明确失败（而不是让 AttachClient 白等 5 秒）
                        Trace("[链路] 解析 Ready 失败（payload 太短或名字长度越界）");
                        _readyTcs?.TrySetException(new IOException("Ready 解析失败"));
                        break;
                    }

                    DeviceInfoReceived?.Invoke(DeviceName, DeviceScreenWidth, DeviceScreenHeight);
                    Trace($"[链路] 平板端就绪: {DeviceName} " +
                                      $"{DeviceScreenWidth}x{DeviceScreenHeight}" +
                                      $"（认证={(authKind == ProtocolCodec.AuthKindRequired ? "需要" : "免")}）");
                }
                catch (Exception ex)
                {
                    Trace($"[链路] 解析 Ready 失败: {ex.Message}");
                    _readyTcs?.TrySetException(ex);
                }
                break;

            case MessageType.HelloAck:
                if (ProtocolCodec.TryParseHelloAck(payload, out uint ackVersion,
                                                   out byte ackResult, out byte[] ackMac))
                {
                    Trace($"[链路] 收到 HelloAck: version={ackVersion} result={ackResult}");
                    _helloAckTcs?.TrySetResult((ackVersion, ackResult, ackMac));
                }
                else
                {
                    Trace("[链路] 解析 HelloAck 失败（payload 太短）");
                    _helloAckTcs?.TrySetException(new IOException("HelloAck 解析失败"));
                }
                break;

            case MessageType.AuthFail:
                if (ProtocolCodec.TryParseAuthFail(payload, out byte failResult, out string failMsg))
                {
                    Trace($"[链路] 平板上报认证失败: result={failResult} {failMsg}");

                    // ⚠️ 必须**立刻**结束等 HelloAck 的等待：平板验不过 mac_W 时
                    //    不会回 HelloAck（协议规定它不能发），它发的是这条帧然后关连接。
                    //    不完成等待点的话，握手要白等满 5 秒、报成"可能版本不匹配"，
                    //    还会给平板回一条 AuthFail —— 那条很可能落到下一条连接上。
                    _peerAuthFailTcs?.TrySetResult((failResult, failMsg));
                }
                break;

            case MessageType.SetOptions:
                try
                {
                    OptionFlags opts = ProtocolCodec.ParseOptions(payload);
                    TouchReturnEnabled = (opts & OptionFlags.TouchReturn) != 0;
                    OptionsChanged?.Invoke(TouchReturnEnabled);
                    Trace($"[链路] 平板端更新选项: 触摸回传={TouchReturnEnabled}");
                }
                catch (Exception ex)
                {
                    Trace($"[链路] 解析 SetOptions 失败: {ex.Message}");
                }
                break;

            case MessageType.Bye:
                Disconnected?.Invoke(DisconnectKind.PeerBye, "");
                break;

            case MessageType.SelectSession:
                try
                {
                    int sessionId = ProtocolCodec.ParseSelectSession(payload);
                    SelectSessionReceived?.Invoke(sessionId);
                    Trace($"[链路] 平板端请求切换到会话 {sessionId}");
                }
                catch (Exception ex)
                {
                    Trace($"[链路] 解析 SelectSession 失败: {ex.Message}");
                }
                break;

            case MessageType.SelectDisplay:
                try
                {
                    int displayIndex = ProtocolCodec.ParseSelectDisplay(payload);
                    SelectDisplayReceived?.Invoke(displayIndex);
                    Trace($"[链路] 平板端请求切换到显示器 {displayIndex}");
                }
                catch (Exception ex)
                {
                    Trace($"[链路] 解析 SelectDisplay 失败: {ex.Message}");
                }
                break;

            case MessageType.RequestDisplayList:
                // 平板端点了「扫描」→ 重新枚举显示器再推一份列表给它
                Trace("[链路] 平板端请求重新扫描显示器");
                DisplayListRefreshRequested?.Invoke();
                break;

            case MessageType.KeyEvent:
                try
                {
                    var (vk, ch, down, mods) = ProtocolCodec.ParseKeyEvent(payload);
                    KeyEventReceived?.Invoke(vk, ch, down, mods);
                }
                catch (Exception ex)
                {
                    Trace($"[链路] 解析 KeyEvent 失败: {ex.Message}");
                }
                break;

            case MessageType.CtrlAltDel:
                CtrlAltDelReceived?.Invoke();
                break;

            case MessageType.RemoteLogon:
                try
                {
                    var (u, p) = ProtocolCodec.ParseRemoteLogon(payload);
                    RemoteLogonReceived?.Invoke(u, p);
                }
                catch (Exception ex)
                {
                    Trace($"[链路] 解析 RemoteLogon 失败: {ex.Message}");
                }
                break;

            // ------------------------------------------------------------------
            // 文件传输（FileBegin / FileChunk / FileEnd / FileAck）
            // ------------------------------------------------------------------

            case MessageType.FileBegin:
                if (ProtocolCodec.TryParseFileBegin(payload, out string fileName, out uint totalSize,
                                                    out string incomingReqId))
                {
                    // ⚠️⚠️ 收到 FileBegin = **对端是发起方，我们一定是接收方**。
                    //
                    // 以前这里是 `if (_fileTransferLocalInitiated)` —— 靠"我们是不是发起方"
                    // 的标志来判断方向。但那个标志只在发送时置 true、**从来没有复位过**，
                    // 于是"电脑发过一次文件之后，平板再发过来的文件会被静默丢掉**：
                    //   FileBegin → 以为还是自己在发 → 不建临时文件
                    //   FileChunk → 条件不满足，丢弃
                    //   FileEnd   → 条件不满足，什么都不做
                    // 文件就这么没了，日志里也看不出异常（2026-12-09 发现）。
                    //
                    // 协议上"谁先发 Begin 谁是发起方"是确定的，没有歧义。
                    TaskCompletionSource<(string Path, string Error)>? abandonedAck;
                    lock (_fileTransferLock)
                    {
                        if (_fileTransferLocalInitiated)
                        {
                            // 我们正在发一个文件，对端同时也开始发了 —— 协议不支持并发传输，
                            // 以对端这次为准（我们的发送状态作废），至少别把对面的文件弄丢。
                            Trace("[链路] 对端开始传文件（与我们正在发的文件重叠，以对端为准）");
                        }
                        // 上一轮的 Ack 等待点（如果有）一并作废，别让发送方一直等下去
                        abandonedAck = _ackTcs;
                        ResetTransferStateLocked();
                        _ackTcs = null;

                        _fileTransferName = fileName;
                        _fileTransferSize = totalSize;
                        _fileTransferBytesReceived = 0;
                        _fileTransferReqId = incomingReqId;

                        // 接收方：开一个临时文件流式写（不在内存里攒）
                        DiscardReceiveTemp();
                        try
                        {
                            _fileTransferTempPath = Path.Combine(
                                Path.GetTempPath(),
                                $"screenlink-recv-{Guid.NewGuid():N}.part");
                            _fileTransferTemp = new FileStream(
                                _fileTransferTempPath, FileMode.CreateNew, FileAccess.Write,
                                FileShare.None, 4096, FileOptions.SequentialScan);
                        }
                        catch (Exception ex)
                        {
                            // ⚠️ 建不了临时文件**不能**当作"正常接收"往下走：
                            //    Chunk 会被静默丢弃，FileEnd 时又没有临时文件回执 —— 对方白等。
                            //    这里直接标记失败，等 FileEnd 时回一条空路径的 Ack。
                            Trace($"[链路] 创建接收临时文件失败: {ex.Message}");
                            _fileTransferTemp = null;
                            _fileTransferTempPath = "";
                            _receiveFailed = true;
                            _receiveFailReqId = incomingReqId;
                        }

                        _fileTransferActive = true;
                    }
                    abandonedAck?.TrySetResult(("", "文件传输被对端的新传输打断"));
                    FileTransferStarted?.Invoke(fileName, totalSize);
                    Trace($"[链路] 对端开始传文件: {fileName} ({totalSize})");
                }
                break;

            case MessageType.FileChunk:
                if (_fileTransferActive && !_fileTransferLocalInitiated)
                {
                    // 接收方：**边收边写磁盘**（以前是攒进 MemoryStream，大文件直接吃满内存）
                    var fs = _fileTransferTemp;
                    if (fs is not null)
                    {
                        // ⚠️ 必须有大小上限。
                        //   以前 _fileTransferSize（对端声明的总大小）只存不用，
                        //   累计字节也从不校验 —— 对端声明 1 字节然后一直发，
                        //   就能把系统盘写满（服务不可用）。
                        long total = _fileTransferSize;
                        long now = _fileTransferBytesReceived;

                        bool overDeclared = total > 0 && now + payload.Length > total;
                        bool overLimit = now + payload.Length > MaxReceiveBytes;

                        if (overDeclared || overLimit)
                        {
                            Trace($"[链路] 接收中止：{(overDeclared ? $"超出对端声明的大小（{total} 字节）" : $"超出单次上限（{MaxReceiveBytes} 字节）")}");
                            DiscardReceiveTemp();
                            lock (_fileTransferLock)
                            {
                                // ⚠️ 不能只把 _fileTransferActive 置 false：
                                //    那样随后到达的 FileEnd 会被整个跳过，对端永远收不到回执。
                                _receiveFailed = true;
                                _receiveFailReqId = _fileTransferReqId;
                                _fileTransferBytesReceived = 0;
                            }
                            break;
                        }

                        try
                        {
                            fs.Write(payload, 0, payload.Length);
                            _fileTransferBytesReceived += payload.Length;
                        }
                        catch (Exception ex)
                        {
                            // 写盘失败（磁盘满 / 临时文件被删）→ 放弃这次传输，
                            // 别让后面的 FileEnd 拿一个残文件去回 Ack
                            Trace($"[链路] 写接收临时文件失败: {ex.Message}");
                            DiscardReceiveTemp();
                            lock (_fileTransferLock)
                            {
                                _receiveFailed = true;
                                _receiveFailReqId = _fileTransferReqId;
                            }
                        }
                    }
                }
                break;

            case MessageType.FileEnd:
                if (_fileTransferLocalInitiated)
                {
                    // 我们自己正在发文件，却收到对端的 FileEnd —— 状态串了（并发传输）。
                    // 只管记一笔：真正的收尾由我们发出去的那条 FileEnd 的 Ack 负责。
                    Trace("[链路] 收到 FileEnd，但我们是发起方（忽略）");
                    break;
                }

                {
                    FileStream? fs;
                    string name, reqId, tempPath;
                    long size, received;
                    bool endFailed, hadTransfer;
                    lock (_fileTransferLock)
                    {
                        // ⚠️ 失败路径也必须走到这里：`_receiveFailed` 时不再看
                        //    `_fileTransferActive`（它在失败时已被清掉），
                        //    否则随后到达的 FileEnd 会被整个跳过，对端永远收不到回执。
                        endFailed = _receiveFailed;
                        hadTransfer = _fileTransferActive || _receiveFailed;
                        fs = _fileTransferTemp;
                        name = _fileTransferName;
                        size = _fileTransferSize;
                        received = _fileTransferBytesReceived;
                        tempPath = _fileTransferTempPath;
                        reqId = _receiveFailed ? _receiveFailReqId : _fileTransferReqId;

                        _fileTransferTemp = null;
                        _fileTransferTempPath = "";
                        _fileTransferBytesReceived = 0;
                        ResetTransferStateLocked();
                    }

                    if (!hadTransfer)
                    {
                        Trace("[链路] 收到 FileEnd 但没有进行中的接收（忽略）");
                        break;
                    }

                    if (fs is not null)
                    {
                        try { fs.Dispose(); } catch { }
                    }

                    if (endFailed || tempPath.Length == 0 || !File.Exists(tempPath))
                    {
                        Trace($"[链路] 文件接收失败: {name}");
                        SendReceiveFailureAck(reqId);
                        break;
                    }

                    Trace($"[链路] 文件接收完成: {name}（{received} 字节）");
                    FileTransferReceived?.Invoke(name, received > 0 ? received : size, tempPath, reqId);
                }
                break;

            case MessageType.FileAck:
                if (ProtocolCodec.TryParseFileAck(payload, out string savedPath, out string ackReqId))
                {
                    TaskCompletionSource<(string Path, string Error)>? ackTcs = null;
                    bool ours = false;
                    lock (_fileTransferLock)
                    {
                        // ⚠️ 只认「本端正在发文件」时的 Ack。
                        //    没有这个闸门的话，一条过期 / 乱序的 Ack 会把**正在接收**的
                        //    状态一并清掉（ResetTransferStateLocked），对端的文件就被静默丢了。
                        if (_fileTransferLocalInitiated)
                        {
                            ours = true;
                            // ⚠️ 这里**不**把 _ackTcs 置 null：
                            //    Ack 常在发起方调 WaitFileAckAsync **之前**就到
                            //    （End 刚写出去，对端立刻回）。置空的话等待方读不到结果，
                            //    会把成功的传输误判成失败。由等待方（或下一轮 Begin / Disconnect）清。
                            ackTcs = _ackTcs;
                            // 复位发起方标志 —— 不复位的话，下一次收到对端的 FileBegin
                            // 会被误判成"我们还在发"，对面的文件就被静默丢掉了。
                            ResetTransferStateLocked();
                        }
                    }

                    if (!ours)
                    {
                        Trace("[链路] 收到 FileAck，但本端没有在发文件（忽略）");
                        break;
                    }

                    // 空路径 = 对端明确表示"没收下"（磁盘满 / 写失败 / 名字被拒）
                    ackTcs?.TrySetResult((savedPath ?? "", ""));
                    FileTransferAcked?.Invoke(savedPath ?? "", ackReqId);
                }
                break;

            // ------------------------------------------------------------------
            // 平板文件浏览
            // ------------------------------------------------------------------

            case MessageType.FileListResp:
                if (ProtocolCodec.TryParseFileListResp(payload, out string listReqId, out string listPath,
                                                       out List<FileRoot> listRoots, out List<FileEntry> listEntries))
                {
                    Trace($"[链路] 平板目录 {listPath}: {listEntries.Count} 项");
                    RemoteListReceived?.Invoke(listReqId, listPath, listRoots, listEntries);
                }
                break;

            // ⚠️ 这两条以前没人处理 —— 因为只有「PC 浏览平板」这个方向，
            //    平板永远不会发 FileListReq 过来。现在平板也能浏览电脑了，
            //    收到就是平板在问「给我看看你那儿有什么」。
            case MessageType.FileListReq:
            case MessageType.FileGetReq:
                if (ProtocolCodec.TryParseFileBrowseRequest(payload, out string browseReqId,
                                                            out string browsePath))
                {
                    bool isDownload = type == MessageType.FileGetReq;
                    Trace($"[链路] 平板请求浏览: {browsePath}（{(isDownload ? "下载" : "列目录")}）");
                    RemoteBrowseRequested?.Invoke(browseReqId, browsePath, isDownload);
                }
                break;
        }
    }

    /// <summary>发送可投屏的会话列表给平板端。</summary>
    public Task SendSessionListAsync(int currentSessionId, IReadOnlyList<Protocol.SessionInfo> sessions,
                                      CancellationToken ct = default)
        => SendMessageAsync(MessageType.SessionList, ProtocolCodec.BuildSessionList(currentSessionId, sessions), ct);

    /// <summary>发送可投屏的**显示器列表**给平板端（主屏 / 副屏选择器用）。</summary>
    public Task SendDisplayListAsync(IReadOnlyList<Protocol.DisplayEntry> displays, CancellationToken ct = default)
        => SendMessageAsync(MessageType.DisplayList, ProtocolCodec.BuildDisplayList(displays), ct);

    /// <summary>发送运行状态（如"会话已断开，无法注入输入"）。</summary>
    public Task SendStatusAsync(Protocol.StatusFlags flags, CancellationToken ct = default)
        => SendMessageAsync(MessageType.Status, ProtocolCodec.BuildStatus(flags), ct);

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset), ct);
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }

    /// <summary>
    /// 发送握手（协议 v2）。
    ///
    /// 公开版**不带 MAC**（走 <see cref="ProtocolCodec.BuildHelloPlain"/>）——
    /// 它只给测试 / 诊断工具用。真实链路走内部的
    /// <see cref="SendHelloAsync(byte[], int, CancellationToken)"/>，那里的 MAC 由
    /// <c>AuthenticateAsync</c> 算出来。
    ///
    /// ⚠️ 以前这个方法是握手的主路径。现在它**不再是**了：
    ///    认证必须先拿到平板 Ready 里的 nonce，光调这个是发不出有效握手的。
    /// </summary>
    public Task SendHelloAsync(CancellationToken ct = default)
    {
        uint flags = TouchReturnEnabled ? ProtocolCodec.FlagTouchReturn : 0u;
        byte[] deviceId = Pairing?.DeviceId ?? new byte[LinkAuth.DeviceIdSize];
        return SendMessageAsync(MessageType.Hello,
                                ProtocolCodec.BuildHelloPlain(flags, deviceId), ct);
    }

    /// <summary>发送流参数。</summary>
    public Task SendStreamConfigAsync(Protocol.StreamParams p, CancellationToken ct = default)
    {
        byte[] payload = ProtocolCodec.BuildStreamConfig(
            p.Width, p.Height, p.Fps, p.SourceKind,
            p.OriginX, p.OriginY, p.RegionWidth, p.RegionHeight, p.Title, p.DisplayIndex);
        return SendMessageAsync(MessageType.StreamConfig, payload, ct);
    }

    /// <summary>发送编码参数。</summary>
    public Task SendVideoParamsAsync(Protocol.VideoParamSettings p, CancellationToken ct = default)
    {
        byte[] payload = ProtocolCodec.BuildVideoParams(p.Bitrate, p.Fps, p.GopSeconds);
        return SendMessageAsync(MessageType.VideoParams, payload, ct);
    }

    /// <summary>发送一个 H.264 访问单元。</summary>
    public async Task SendVideoFrameAsync(byte[] annexB, CancellationToken ct = default)
    {
        await SendMessageAsync(MessageType.VideoFrame, annexB, ct);
        FramesSent++;
        BytesSent += annexB.Length;
    }

    // ------------------------------------------------------------------
    // 文件传输（FileBegin / FileChunk / FileEnd / FileAck）
    // ------------------------------------------------------------------

    /// <summary>
    /// 开始一次文件传输：通知接收方「我要发一个文件」。
    /// 之后逐块调 <see cref="SendFileChunkAsync"/>，最后调 <see cref="SendFileEndAsync"/>。
    ///
    /// <paramref name="reqId"/> 只在「这是我们请求别人发的」时用（见
    /// <see cref="RequestRemoteFileAsync"/>），用户手动发送留空。
    /// </summary>
    public Task SendFileBeginAsync(string fileName, long fileSize, CancellationToken ct = default)
        => SendFileBeginAsync(fileName, fileSize, "", ct);

    /// <summary>带 reqId 的 <see cref="SendFileBeginAsync(string, long, string, CancellationToken)"/>。</summary>
    public Task SendFileBeginAsync(string fileName, long fileSize, string reqId,
                                   CancellationToken ct = default)
    {
        // ⚠️ 协议里的 totalSize 是 **u32**（协议字段宽度，不能随便改 ——
        //    改了两端就对不上了）。超过 4GB 的文件强转会把大小**静默截断**成
        //    一个完全不同的数（实测 5GB → 1852400174），对端会以为自己
        //    收到了一个 1.7GB 的文件 → 数据错乱。
        //
        // 所以这里**明确拒绝**而不是截断。
        if (fileSize < 0 || fileSize > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(fileSize),
                $"文件超过协议上限（4GB）: {fileSize} 字节");

        TaskCompletionSource<(string Path, string Error)>? abandonedAck;
        lock (_fileTransferLock)
        {
            // 上一轮如果还在等 Ack，先让它失败（同一时刻只允许一个传输，
            // 旧的那轮永远等不到正确的 Ack —— 不能让调用方挂 120 秒）
            abandonedAck = _ackTcs;

            _fileTransferLocalInitiated = true;
            _fileTransferActive = true;
            _fileTransferName = fileName;
            _fileTransferSize = fileSize;
            _fileTransferReqId = reqId ?? "";
            _fileTransferBytesReceived = 0;
            _receiveFailed = false;
            _receiveFailReqId = "";

            // 这一轮的 Ack 等待点：由 SendFileChunkedAsync / SendFileFromStreamAsync
            // 在 SendFileEndAsync 之后 await（见 WaitFileAckAsync）。
            _ackTcs = NewAckWait();
        }
        abandonedAck?.TrySetResult(("", "文件传输被对端的新传输打断"));

        // 我们变成发起方了，之前残留的接收临时文件作废
        DiscardReceiveTemp();
        return SendMessageAsync(MessageType.FileBegin,
                                ProtocolCodec.BuildFileBegin(fileName, (uint)fileSize, reqId), ct);
    }

    /// <summary>发送一个文件数据块（payload = 原始字节）。</summary>
    public Task SendFileChunkAsync(byte[] chunk, CancellationToken ct = default)
        => SendMessageAsync(MessageType.FileChunk, chunk, ct);

    /// <summary>结束文件传输（接收方写盘后会回 FileAck）。</summary>
    public Task SendFileEndAsync(CancellationToken ct = default)
    {
        // 发完 End 后不再等自己，由对端的 FileAck 来收尾（见 SendFileAckAsync）。
        return SendMessageAsync(MessageType.FileEnd, ProtocolCodec.BuildFileEnd(), ct);
    }

    /// <summary>
    /// 发送文件传输的结束确认（FileAck）：表示「对端已经把文件落盘到 [savedPath]」。
    ///
    /// 只在**我们是接收方**收到对端的 FileEnd 之后由调用方（UI/服务层）用来回复；
    /// 发起方收到这条消息后通过 <see cref="FileTransferAcked"/> 事件拿到 savedPath。
    ///
    /// <paramref name="reqId"/> 要原样带回对端 FileBegin 里的那个（对端用它配对）。
    /// </summary>
    public Task SendFileAckAsync(string savedPath, CancellationToken ct = default)
        => SendFileAckAsync(savedPath, "", ct);

    /// <summary>带 reqId 的 <see cref="SendFileAckAsync(string, CancellationToken)"/>。</summary>
    public Task SendFileAckAsync(string savedPath, string reqId, CancellationToken ct = default)
        => SendMessageAsync(MessageType.FileAck, ProtocolCodec.BuildFileAck(savedPath, reqId), ct);

    // ------------------------------------------------------------------
    // 平板文件浏览（我们要看平板上有哪些文件）
    // ------------------------------------------------------------------

    /// <summary>
    /// 请平板列一个目录（<paramref name="relPath"/> 为空 = 列可浏览的根）。
    ///
    /// 结果通过 <see cref="RemoteListReceived"/> 回来。
    /// </summary>
    public Task RequestRemoteListAsync(string reqId, string relPath, CancellationToken ct = default)
        => SendMessageAsync(MessageType.FileListReq,
                            ProtocolCodec.BuildFileBrowseRequest(reqId, relPath), ct);

    /// <summary>
    /// 请平板把某个文件发给我（平板会用 FileBegin/Chunk/End 回传）。
    ///
    /// ⚠️ 平板回传时会在 FileBegin 里带回同一个 <paramref name="reqId"/>，
    ///    所以结果走的是 <see cref="FileTransferReceived"/>（它的 reqId 非空）；
    ///    调用方靠 reqId 区分「用户主动下载」和「平板主动发来的文件」，
    ///    两者落盘位置 / 界面提示可以不同。
    /// </summary>
    public Task RequestRemoteFileAsync(string reqId, string relPath, CancellationToken ct = default)
        => SendMessageAsync(MessageType.FileGetReq,
                            ProtocolCodec.BuildFileBrowseRequest(reqId, relPath), ct);

    /// <summary>
    /// 回复平板的 FileListReq：把这个目录的内容发过去。
    ///
    /// <paramref name="roots"/> 只在 <paramref name="relPath"/> 是空串（列根）时给，
    /// 其它情况传 null。
    /// </summary>
    public Task SendFileListRespAsync(string reqId, string relPath,
                                      IReadOnlyList<FileRoot>? roots,
                                      IReadOnlyList<FileEntry> entries,
                                      CancellationToken ct = default)
        => SendMessageAsync(MessageType.FileListResp,
                            ProtocolCodec.BuildFileListResp(reqId, relPath, roots, entries), ct);

    /// <summary>
    /// 当前文件传输是否在进行（发起方等待对端确认 / 接收方等待数据）。
    /// </summary>
    public bool FileTransferActive => _fileTransferActive;

    /// <summary>
    /// 单次接收的大小上限（字节）。
    ///
    /// ⚠️ 以前接收端**完全不限制**大小：对端声明 1 字节然后一直发，
    ///    就能把系统盘写满（服务不可用）。
    /// 4GB 足够传任何视频/文档了。
    /// </summary>
    private const long MaxReceiveBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>发送一条消息（帧头 + 负载）。</summary>
    private async Task SendMessageAsync(MessageType type, byte[] payload, CancellationToken ct,
                                        int epoch = -1)
    {
        // ⚠️ 取流必须在**锁内**，而且要确认还是同一条连接。
        //
        // 以前 `Stream? stream = _stream;` 在 WaitAsync **之前**执行 →
        // 等待期间连接可能已被 Disconnect() 处置（流被 Dispose），
        // 于是往已释放的流上写 → ObjectDisposedException。
        // 而且那可能还是**上一条连接**的流（_stream 已被换成新的）。
        await _writeLock.WaitAsync(ct);
        try
        {
            // ⚠️ 握手期的帧（Hello / AuthFail）必须带上 epoch：
            //    过期的那次握手绝不能往**新连接**的流上写东西 ——
            //    一条迟到的 AuthFail 落到新连接上，平板会关掉它并再弹一次配对框。
            if (epoch >= 0 && Volatile.Read(ref _connectionEpoch) != epoch)
                throw new IOException("连接已被新连接取代");

            var stream = _stream;
            if (stream is null) throw new IOException("链路未连接");

            byte[] header = ProtocolCodec.BuildHeader(type, payload.Length);

            await stream.WriteAsync(header, ct);
            if (payload.Length > 0)
                await stream.WriteAsync(payload, ct);
            await stream.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void SetState(LinkState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    /// <summary>主动断开。</summary>
    public void Disconnect()
    {
        // 让在途的接收循环作废：它随后读到的异常不该再改状态
        Interlocked.Increment(ref _connectionEpoch);

        // 传到一半断线：临时文件作废（否则 %TEMP% 里会积一堆 .part）
        DiscardReceiveTemp();

        // 传输状态也一并复位（重连后不能还留着上一条连接的"我在发起"标志），
        // 并把在等 Ack 的调用方唤醒（否则它在 120 秒超时之前一直挂着）
        TaskCompletionSource<(string Path, string Error)>? ackTcs;
        lock (_fileTransferLock)
        {
            ackTcs = _ackTcs;
            _ackTcs = null;
            ResetTransferStateLocked();
        }
        // 唤醒在等 Ack 的调用方（否则它要干等满 120 秒超时）
        ackTcs?.TrySetResult(("", "链路已断开"));

        // 认证状态随连接失效：重连要重新握手 + 重新认证
        IsAuthenticated = false;
        // 攒下的业务消息丢掉（这条连接已经没了，补发等于把输入注入到新连接上）
        DropPendingBusiness();
        // 握手等待点要**作废**（不是置 null）：正在等的那一方必须立刻醒来，
        // 否则它会挂满超时，然后往"当前"的流上发 AuthFail —— 那时流已经是新连接的了。
        CancelHandshakeWaiters("链路已断开");

        try { _stream?.Dispose(); } catch { }
        try { _client?.Dispose(); } catch { }
        _stream = null;
        _client = null;

        // 平板信息随连接失效，重连后由新的 Ready 覆盖
        DeviceName = "";
        DeviceScreenWidth = 0;
        DeviceScreenHeight = 0;

        SetState(LinkState.Disconnected);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        Disconnect();
        try { if (_receiveLoop is not null) await _receiveLoop; } catch { }
        _cts.Dispose();
        _writeLock.Dispose();
    }
}

/// <summary>
/// 链路断开的类别（界面据此选本地化文案）。
///
/// ⚠️ 不要把这些变成"给人看的字符串"再传出来 —— Core 没有多语言，
///    传出去的中文会在英文界面下露出来（和 `CaptureTarget.VirtualScreen().Title`
///    是同一类问题）。Core 只给**类别**，界面自己翻译。
/// </summary>
public enum DisconnectKind
{
    /// <summary>没分类（理论上不该出现）。</summary>
    Unknown = 0,

    /// <summary>对端主动 Bye（平板上点了退出 / 切后台）。</summary>
    PeerBye,

    /// <summary>对端关掉了连接（App 被系统杀 / 平板上点退出 / Wi-Fi 掉了）。</summary>
    PeerClosed,

    /// <summary>本机的 socket 层报错（网络不可达 / 连接被重置）。</summary>
    NetworkError,

    /// <summary>协议数据非法（帧长度离谱）—— 通常是对端版本不匹配或字节流串了。</summary>
    ProtocolError,

    /// <summary>本机主动关的连接（服务停止 / 窗口关闭），不是故障。</summary>
    LocalShutdown,
}

/// <summary>链路状态。</summary>
public enum LinkState
{
    Disconnected,
    Connecting,
    /// <summary>
    /// TCP 已建立、**正在握手 / 认证**。
    ///
    /// ⚠️ 这个状态**不能推流**（平板还没证明自己是谁）。
    ///    以前没有这个状态：`Connected` 在 Hello 发出之前就置上了，
    ///    于是一条"随便连上来的 TCP"也能收到视频帧。
    /// </summary>
    Authenticating,
    /// <summary>握手 + 认证都通过，可以推流。</summary>
    Connected,
}
