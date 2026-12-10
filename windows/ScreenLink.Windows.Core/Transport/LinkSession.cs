using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Core.Transport;

/// <summary>
/// 与平板端的 TCP 链路。
///
/// 连接建立后负责：
///   * 发送握手（Hello / StreamConfig / VideoParams）；
///   * 发送视频帧（VideoFrame）；
///   * 接收平板端消息（Input / Pong / Stats / Bye）。
///
/// 断线后自动重连（指数退避），重连成功后重新握手并重发 StreamConfig。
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

    /// <summary>链路断开（会触发自动重连）。</summary>
    public event Action<string>? Disconnected;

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
    /// 接收文件时的临时落盘文件（流式写入，不在内存里攒）。
    ///
    /// 用临时文件而不是 MemoryStream：平板发个 1GB 视频，攒进内存就是 1GB 常驻。
    /// 临时文件放 `%TEMP%`，收完由调用方移到最终位置（同卷 rename 几乎零成本）。
    /// </summary>
    private FileStream? _fileTransferTemp;
    private string _fileTransferTempPath = "";
    private long _fileTransferBytesReceived;

    /// <summary>关掉并删掉接收用的临时文件（异常路径 / 断线 / 对端发新的 Begin 时都要调）。</summary>
    private void DiscardReceiveTemp()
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
        client.NoDelay = true; // 实时投屏必须关闭 Nagle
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

        // ⚠️ 必须先作废上一条连接的接收循环。
        //
        // 旧循环读的是**字段** `_stream`，不是它自己那条流的副本 ——
        // 新连接一把 `_stream` 换掉，旧循环就会去读新连接的字节，
        // 解析出错后抛异常并把状态置成 Disconnected，
        // 于是刚建立的连接被"上一条连接的尸体"掐掉。
        // （2026-12-04 实测：平板手动连接后立刻掉线，就是这个原因。）
        int epoch = Interlocked.Increment(ref _connectionEpoch);

        _client = client;
        _stream = client.GetStream();

        SetState(LinkState.Connected);

        // 握手
        await SendHelloAsync(cancellationToken);
        if (PendingStream is not null)
            await SendStreamConfigAsync(PendingStream, cancellationToken);
        if (PendingParams is not null)
            await SendVideoParamsAsync(PendingParams, cancellationToken);

        _receiveLoop = Task.Run(() => ReceiveLoopAsync(epoch, cancellationToken));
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

                HandleMessage(type, payload);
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
            Disconnected?.Invoke(ex.Message);
        }
    }

    private void HandleMessage(MessageType type, byte[] payload)
    {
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
                    if (payload.Length >= 6)
                    {
                        int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4));
                        int nameStart = 6;
                        int nameEnd = nameStart + nameLen;
                        if (nameEnd <= payload.Length)
                        {
                            DeviceName = Encoding.UTF8.GetString(payload, nameStart, nameLen);

                            if (payload.Length >= nameEnd + 8)
                            {
                                DeviceScreenWidth = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(nameEnd));
                                DeviceScreenHeight = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(nameEnd + 4));
                            }
                        }
                    }

                    DeviceInfoReceived?.Invoke(DeviceName, DeviceScreenWidth, DeviceScreenHeight);
                    Trace($"[链路] 平板端就绪: {DeviceName} " +
                                      $"{DeviceScreenWidth}x{DeviceScreenHeight}");
                }
                catch (Exception ex)
                {
                    Trace($"[链路] 解析 Ready 失败: {ex.Message}");
                }
                break;

            case MessageType.HelloAck:
                Trace("[链路] 平板端已确认握手");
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
                Disconnected?.Invoke("平板端主动断开");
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
                    if (_fileTransferLocalInitiated)
                    {
                        // 我们正在发一个文件，对端同时也开始发了 —— 协议不支持并发传输，
                        // 以对端这次为准（我们的发送状态作废），至少别把对面的文件弄丢。
                        Trace("[链路] 对端开始传文件（与我们正在发的文件重叠，以对端为准）");
                        _fileTransferLocalInitiated = false;
                    }
                    _fileTransferActive = false;   // 上一轮（如果有）作废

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
                        Trace($"[链路] 创建接收临时文件失败: {ex.Message}");
                        _fileTransferTemp = null;
                        _fileTransferTempPath = "";
                    }

                    _fileTransferActive = true;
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
                            _fileTransferActive = false;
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
                            _fileTransferActive = false;
                        }
                    }
                }
                break;

            case MessageType.FileEnd:
                if (_fileTransferActive && !_fileTransferLocalInitiated)
                {
                    // 接收方收尾：关流 → 把临时文件路径交给调用方，由它移动 + 回 Ack
                    string name = _fileTransferName;
                    long size = _fileTransferSize;
                    long received = _fileTransferBytesReceived;
                    string tempPath = _fileTransferTempPath;
                    string reqId = _fileTransferReqId;

                    var fs = _fileTransferTemp;
                    _fileTransferTemp = null;
                    _fileTransferTempPath = "";
                    _fileTransferBytesReceived = 0;
                    _fileTransferActive = false;
                    _fileTransferReqId = "";

                    if (fs is not null)
                    {
                        try { fs.Dispose(); } catch { }
                    }

                    if (tempPath.Length > 0)
                    {
                        Trace($"[链路] 文件接收完成: {name}（{received} 字节）");
                        FileTransferReceived?.Invoke(name, received > 0 ? received : size, tempPath, reqId);
                    }
                    else
                    {
                        Trace($"[链路] 文件接收失败（没有可用的临时文件）: {name}");
                    }
                }
                break;

            case MessageType.FileAck:
                if (_fileTransferLocalInitiated && _fileTransferActive)
                {
                    // 发起方收到了对端的 FileAck -> 传输完成
                    if (ProtocolCodec.TryParseFileAck(payload, out string savedPath, out string ackReqId))
                    {
                        _fileTransferActive = false;
                        // 复位发起方标志 —— 不复位的话，下一次收到对端的 FileBegin
                        // 会被误判成"我们还在发"，对面的文件就被静默丢掉了。
                        _fileTransferLocalInitiated = false;
                        FileTransferAcked?.Invoke(savedPath, ackReqId);
                    }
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

    /// <summary>发送握手。</summary>
    public Task SendHelloAsync(CancellationToken ct = default)
    {
        uint flags = TouchReturnEnabled ? ProtocolCodec.FlagTouchReturn : 0u;
        return SendMessageAsync(MessageType.Hello, ProtocolCodec.BuildHello(flags), ct);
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

        _fileTransferLocalInitiated = true;
        _fileTransferActive = true;
        _fileTransferName = fileName;
        _fileTransferSize = fileSize;
        _fileTransferReqId = reqId ?? "";
        _fileTransferBytesReceived = 0;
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
    private async Task SendMessageAsync(MessageType type, byte[] payload, CancellationToken ct)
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

        // 传输状态也一并复位（重连后不能还留着上一条连接的"我在发起"标志）
        _fileTransferActive = false;
        _fileTransferLocalInitiated = false;
        _fileTransferReqId = "";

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

/// <summary>链路状态。</summary>
public enum LinkState
{
    Disconnected,
    Connecting,
    Connected,
}
