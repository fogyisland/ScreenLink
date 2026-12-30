using System.Text;
using ScreenLink.Windows.Core;
using ScreenLink.Windows.Core.Capture;
using ScreenLink.Windows.Core.Configuration;
using ScreenLink.Windows.Core.Diagnostics;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Agent;

/// <summary>
/// ScreenLink 代理进程 —— 真正干活的那个。
///
/// 它由服务（Session 0）在**交互式会话**中拉起，因为只有那里才能访问桌面：
///   - Session 0 的窗口站是 Service-0x0-xxx$，看不到用户桌面；
///   - 抓不到屏幕、枚举不到窗口（已实测）。
///
/// 代理职责：采集 → H.264 编码 → 经 ADB 隧道推给安卓平板，
/// 并把平板回传的触摸注入到 Windows。
/// </summary>
internal static partial class Program
{
    private static LogFileWriter? _logWriter;

    /// <summary>
    /// 代理会话里枚举到的显示器（由 runner.DisplaysChanged 更新）。
    /// 健康上报时写进 agent-health.txt，Windows 界面靠它列出"真正可用"的屏。
    /// </summary>
    private static List<SessionCatalog.HealthDisplay> _agentDisplays = new();

    private static async Task<int> Main(string[] args)
    {
        // 最早期就把日志建起来：Agent 可能在初始化阶段就退出，
        // 有了这个文件才能定位问题。
        string configPath = GetArg(args, "--config") ?? OptionsStore.ConfigPath;
        SetupLoggingEarly(configPath);

        string sessionId = GetArg(args, "--session") ?? "-1";

        Log($"ScreenLink Agent 启动 (PID {Environment.ProcessId}, Session {GetCurrentSessionId()}"
            + (sessionId != "-" ? $", 由服务拉起于 Session {sessionId}" : "") + ")");
        Log($"配置文件: {configPath}");

        // 编码器的诊断信息（协商结果、色彩属性是否被接受）写进日志。
        // 没这条的话，"画面偏色"这种问题在日志里完全看不出来。
        ScreenLink.Windows.Core.Media.H264Encoder.Diagnostic += Log;

        // 设置环境变量，让 Core 里的 OptionsStore 用同一个配置目录
        if (!string.IsNullOrEmpty(Path.GetDirectoryName(configPath)))
            Environment.SetEnvironmentVariable("SCREENLINK_CONFIG_DIR", Path.GetDirectoryName(configPath)!);

        // 接收目录（服务启动时传的 = 交互式用户的 Downloads\ScreenLink）
        //
        // ⚠️ 必须用服务给的路径：代理跑在 SYSTEM 身份下，
        //    它自己算出来的 UserProfile 是 systemprofile —— 用户根本找不到那地方。
        string? receiveDir = GetArg(args, "--receive-dir");
        if (!string.IsNullOrEmpty(receiveDir))
        {
            FileTransferChannel.ReceiveDirectoryOverride = receiveDir;
            Log($"接收目录: {receiveDir}");
        }

        ServiceOptions options;
        try
        {
            // 锁启用时配置是**加密**的 —— 代理（SYSTEM）用服务侧保存的
            // 「机器包装密钥」解开（代理拿不到用户的密码，见 ServiceKeyStore）。
            OptionsStore.SetSessionKey(ScreenLink.Windows.Core.Configuration.ServiceKeyStore.TryLoadKey());
            options = OptionsStore.Load();
        }
        catch (Exception ex)
        {
            Log($"读取配置失败: {ex.Message}");
            return 1;
        }

        // 配置损坏被恢复时留痕（详见 ServiceOptions.Load 的注释）
        if (OptionsStore.LoadWarning.Length > 0)
            Log(OptionsStore.LoadWarning);

        if (!options.Enabled)
        {
            Log("配置 Enabled=false，Agent 退出。");
            return 0;
        }

        // 采集路径基准测试（--capbench 或 %ProgramData%\ScreenLink\capbench.flag）——
        // 必须在**真正采集的那个会话里**跑（代理所在会话），否则量的不是同一块桌面。
        if (HasArg(args, "--capbench") || File.Exists(CapBenchFlag))
        {
            Log("=== 采集路径基准测试 ===");
            try
            {
                Log(ScreenLink.Windows.Core.Capture.ScreenCapture.BenchmarkCapture());
            }
            catch (Exception ex)
            {
                Log("基准测试失败: " + ex.Message);
            }

            // 再跑一下"各种读屏路径"的对比
            try
            {
                Log("=== 各种读屏路径对比 ===");
                Log(ScreenLink.Windows.Core.Capture.DcBench.Run());
            }
            catch (Exception ex)
            {
                Log("读屏路径对比失败: " + ex.Message);
            }

            try { if (File.Exists(CapBenchFlag)) File.Delete(CapBenchFlag); } catch { }
            if (HasArg(args, "--capbench")) return 0;
        }

        // 采集线程必须挂在交互式桌面上（服务启动代理时继承的是服务进程的桌面，
        // 那样 GetDC(NULL) 无效，抓不到整个屏幕）。在创建任何窗口之前做。
        //
        // 桌面选择：
        //   input   = 输入桌面 —— 物理屏幕当前正在显示的内容
        //             （控制台被锁定时就是 Winlogon 锁屏，和 TigerVNC 一致）
        //   default = 会话默认桌面 WinSta0\Default
        //             （控制台被锁定时是用户桌面最后一帧画面）
        bool wantDefaultDesktop =
            options.CaptureDesktop.Equals("default", StringComparison.OrdinalIgnoreCase);

        if (wantDefaultDesktop)
        {
            if (Win32.AttachThreadToSessionDesktop("WinSta0", "Default", out string dDetail))
                Log($"桌面: {dDetail}");
            else
                Log($"切到会话默认桌面失败: {dDetail}");
        }
        else if (Win32.AttachThreadToDefaultDesktop(out string detail))
        {
            Log($"桌面: {detail}");
        }
        else
        {
            Log($"切到交互式桌面失败: {detail}");
            // 兜底：输入桌面打不开（会话锁定/断开）时，退回会话默认桌面
            if (Win32.AttachThreadToSessionDesktop("WinSta0", "Default", out string d2))
                Log($"已退回会话默认桌面: {d2}");
            else
                Log($"退回会话默认桌面也失败: {d2}");
        }

        // 自检：确认自己确实在交互式会话里、能看到桌面。
        // 服务在 Session 0 启动本进程时，如果窗口站/桌面不对，这里会立刻暴露。
        try { SelfCheck(); }
        catch (Exception ex) { Log($"自检失败: {ex.Message}"); }

        // 显示分辨率：配置里指定了就在**控制台会话**里把物理屏切过去。
        // 必须在代理里做 —— 我们自己的 RDP 会话切的是远程显示适配器，跟物理屏无关。
        try { ApplyDisplayMode(options.DisplayMode); }
        catch (Exception ex) { Log($"切换显示分辨率失败: {ex.Message}"); }

        try
        {
            var disp = ReadDisplayInfo();
            if (disp.Modes.Count > 0)
                Log($"物理屏当前模式: {disp.Mode}；可用模式: {string.Join(", ", disp.Modes)}");
            else
                Log("不在控制台会话里，不报告物理屏模式（设置窗口里会显示「—」）");
        }
        catch { }

        // 查找 adb（USB 模式必需；WiFi 模式可以没有）
        string? adbPath = AdbTunnel.FindAdb();
        if (adbPath is null)
        {
            bool wifiOnly = (options.LinkMode ?? "auto").Trim().ToLowerInvariant()
                is "wifi" or "lan" or "network";

            if (wifiOnly)
            {
                Log("没找到 adb.exe —— WiFi 模式不需要，继续。");
            }
            else
            {
                // ⚠️⚠️ **没有 adb ≠ 不能工作**。
                //
                // 以前这里直接 return 2 → 代理退出 → 服务 5 秒后重启 → 再退出 →
                // 无限重启循环，用户看到的现象是"装完就坏，服务一直闪退"。
                //
                // 「auto」的语义本来就是"USB 优先，没有 USB 就走 WiFi" ——
                // 平板主动连电脑（电脑监听 50000 端口）根本不需要 adb。
                // → 现在明确落到 WiFi，并把原因记下来。
                Log("找不到 adb.exe，无法建立 USB 隧道 —— 改用 WiFi。" +
                    "（把 platform-tools 放到程序目录 tools\\platform-tools 下即可启用 USB 模式；" +
                    "或在设置里把链路模式显式改成「WiFi」以免每次都提示）");
                options.LinkMode = "wifi";
            }
        }
        else
        {
            Log($"使用 adb: {adbPath}");
        }

        // AdbTunnel 的构造函数要求路径非空；WiFi 模式下用一个不存在的路径占位，
        // 只要不调它的方法就不会有问题（监督循环在 WiFi 分支里完全不走 adb）。
        using var adb = new AdbTunnel(adbPath ?? "adb.exe");

        // ⚠️ AdbTunnel 里的诊断以前是 Console.WriteLine —— Agent 是 WinExe，没有控制台，
        //    这条诊断在生产环境会彻底消失。转发到 Agent 自己的日志通道。
        adb.Log += Log;

        var runner = new LinkSessionRunner(adb)
        {
            Fps = options.Fps,
            Bitrate = options.Bitrate,
            Sharpen = options.Sharpen,
            MaxWidth = options.MaxWidth,
            MaxHeight = options.MaxHeight,
            TouchReturn = options.TouchReturn,
            AutoWakeConsole = options.AutoWakeConsole,
            EncoderPreference = ParseEncoderPreference(options.Encoder),
            RateControl = options.RateControl,
            EncoderQuality = options.EncoderQuality,
            GopLength = options.GopLength,
            CaptureThreads = options.CaptureThreads,
            LinkMode = options.LinkMode,
            WifiHost = options.WifiHost,
            // ⚠️ 协议端口**一个值管三个方向**：平板 listen、电脑 listen、电脑拨号。
            //    少传一个方向就会出现"连得上但没画面"（隧道还指着老端口）。
            WifiPort = options.Port,
            IncomingPort = options.Port,
            DevicePort = options.Port,
            DiscoveryPort = options.DiscoveryPort,
            DiscoveryTimeoutMs = options.DiscoveryTimeoutMs,
            BroadcastMode = options.BroadcastMode,
            BroadcastMaxPeers = options.BroadcastMaxPeers,
            AndroidPackage = options.AndroidPackage,
            AndroidActivity = options.AndroidActivity,
            Serial = options.AndroidSerial,

            // 配对认证（协议 v2）：runner 需要 deviceId + 配对码才能算握手 MAC。
            // 这两个值由 OptionsStore.Load() 保证非空（缺了就生成并写回磁盘）。
            PairingCode = options.PairingCode,
            DeviceIdHex = options.DeviceId,
        };

        runner.Log += Log;

        // 平板上换了投屏源 → **落盘**。
        //
        // ⚠️ 不落盘的后果（2026-12-24 实测）：看门狗每 3 秒查一次
        //    "采集目标是不是过期了"，过期就**按配置重新解析** ——
        //    而配置里还写着旧的那块屏 → 用户刚选的主屏被弹回副屏。
        //    配置是唯一数据源（服务 / 代理 / 设置窗口读的都是同一个文件），
        //    所以平板上的选择必须也写进去。
                runner.SelectDisplayRequested += index =>
                {
                    try
                    {
                        string sourceKind;
                        string pickedName;
                        int pickedIndex;

                        if (index < 0)
                        {
                            // 整个虚拟桌面
                            sourceKind = "screen";
                            pickedIndex = -1;
                            pickedName = "";
                        }
                        else
                        {
                            // ⚠️ 必须按**我们发给平板的那份列表**解析序号，**不能重新枚举**：
                            //
                            //    平板回的是"我看到的第 N 块屏"；虚拟屏的设备节点每次重启都会改名
                            //    （\\.\DISPLAY53 → 57 → …，见 AGENTS.md 第十节），重新枚举后
                            //    同样的序号可能指向另一块屏 —— 平板"没动"的选择会被悄悄改成主屏
                            //    （实测：13:26 平板没操作，配置里的副屏却变成了 DISPLAY1。）
                            //
                            //    列表还没发出去过（刚启动）时才退回本地枚举。
                            var d = _agentDisplays.FirstOrDefault(x => x.Index == index);
                            if (d is null && _agentDisplays.Count == 0)
                            {
                                var local = ScreenCapture.ListDisplays().FirstOrDefault(x => x.Index == index);
                                if (local is null)
                                {
                                    Log($"平板要切换的显示器（序号 {index}）不存在，忽略");
                                    return;
                                }
                                pickedName = local.DeviceName;
                                pickedIndex = local.Index;
                            }
                            else if (d is null)
                            {
                                Log($"平板要切换的显示器（序号 {index}）不在我们发出的列表里，忽略");
                                return;
                            }
                            else
                            {
                                pickedName = d.DeviceName;
                                pickedIndex = d.Index;
                            }
                            sourceKind = "display";
                        }

                        // 写前先确认密钥是最新的（服务侧可能刚换过密钥）
                        RefreshConfigKey();

                        // ⭐ 用 TryUpdate：在**跨进程锁内**重新读盘再改再存 ——
                        //    否则这一份内存里的旧值会把用户刚改的设置盖回去。
                        OptionsStore.TryUpdate(cfg =>
                        {
                            cfg.Source = sourceKind;
                            cfg.DisplayIndex = pickedIndex;
                            cfg.DisplayName = pickedName;
                        }, out _);
                        if (OptionsStore.LastSaveWarning.Length > 0)
                        {
                            Log("保存配置失败：" + OptionsStore.LastSaveWarning);
                        }

                        Log($"平板切换了投屏源，已保存：{sourceKind}（{pickedName}）");

                        // 同步"上一次的值" —— 否则下一轮 ApplyConfigChanges 会把采集目标重建一遍
                        options.Source = sourceKind;
                        options.DisplayIndex = pickedIndex;
                        options.DisplayName = pickedName;
                    }
                    catch (Exception ex)
                    {
                Log($"保存平板选择的投屏源失败: {ex.Message}");
            }
        };

        // ⚠️ 显示器列表必须由**代理自己**枚举 —— 采集就发生在代理的会话里。
        //    Windows 设置窗口在别的会话（常见是 RDP），它自己枚举到的是
        //    RDP 的远程显示适配器，选了不生效（P1）。
        //    这里把列表缓存下来，健康上报时写进 agent-health.txt 给界面用。
        runner.DisplaysChanged += list => _agentDisplays = list.Select(d => new SessionCatalog.HealthDisplay
        {
            Index = d.Index,
            DeviceName = d.DeviceName,
            DeviceString = d.DeviceString,
            Left = d.Left,
            Top = d.Top,
            Width = d.Width,
            Height = d.Height,
            IsPrimary = d.IsPrimary,
        }).ToList();

        // 启动时先扫一遍 —— 否则健康文件里的 Displays 一直是空的，
        // 界面刚打开时下拉框会是空的，要等 10 秒才有数据。
        _ = runner.RefreshDisplaysAsync();

        // ------------------------------------------------------------------
        // 平板浏览电脑文件（PC → 平板方向）
        //
        // 平板发 FileListReq / FileGetReq 过来 → 这里用共享目录回应。
        // 共享目录由用户在设置里指定（options.SharedFolders），没配 = 功能关闭。
        //
        // ⚠️ 必须**起后台线程**：列目录 / 读文件都要碰磁盘（几千个文件要几百毫秒），
        //    直接在这条接收消息的线程上做会把视频流卡住。
        // ------------------------------------------------------------------
        runner.SharedFolders = new SharedFolderBrowser(options.SharedFolders);
        if (runner.SharedFolders.HasShares)
            Log($"共享目录: {string.Join(", ", options.SharedFolders)}");
        else
            Log("共享目录: 未配置（平板看不到电脑上的文件）");

        runner.RemoteBrowseRequested += (reqId, relPath, isDownload, sourceId) =>
        {
            var browser = runner.SharedFolders;
            if (browser is null) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    if (isDownload)
                    {
                        // 下载：打开文件 → 流式回传（带 reqId，平板靠它配对）
                        var stream = browser.Open(relPath);
                        if (stream is null)
                        {
                            Log($"平板要的文件打不开: {relPath}");
                            // 不能干等：回一条「列目录」形式的空列表当"没有"，
                            // 平板那边就不会一直转圈（它按 reqId 配对）。
                            await runner.SendFileListRespAsync(reqId, relPath, null,
                                                               new List<FileEntry>(),
                                                               sourceId);
                            return;
                        }

                        await using (stream)
                        {
                            string name = Path.GetFileName(relPath);
                            await runner.SendFileFromStreamAsync(
                                name, stream.Length, stream, reqId, sourceId);
                        }
                        Log($"已回传平板请求的文件: {relPath}");
                        return;
                    }

                    // 列目录：根层（relPath 空）返回共享目录列表
                    var segs = SharedFolderBrowser.SplitPath(relPath);
                    if (segs is null)
                    {
                        await runner.SendFileListRespAsync(reqId, relPath, null,
                                                           new List<FileEntry>(), sourceId);
                        return;
                    }

                    if (segs.Count == 0)
                    {
                        await runner.SendFileListRespAsync(
                            reqId, relPath, browser.Roots(),
                            new List<FileEntry>(), sourceId);
                        return;
                    }

                    var entries = browser.List(relPath) ?? new List<FileEntry>();
                    Log($"平板浏览电脑: {relPath}（{entries.Count} 项）");
                    await runner.SendFileListRespAsync(reqId, relPath, null, entries, sourceId);
                }
                catch (Exception ex)
                {
                    Log($"平板浏览电脑失败（{relPath}）: {ex.Message}");
                }
            });
        };

        // 选输入注入后端：默认 SendInput（现有方式）；
        // 装了虚拟 HID 驱动的话可以切过去（能在安全桌面上打字）。
        runner.UseInputMethod(options.InputMethod);
        runner.StateChanged += state =>
            Log($"链路状态: {state}");
        runner.StatsReceived += (fps, ms) =>
            Log($"平板端: {fps} fps, 延迟 {ms:F1} ms");

        // 退出信号（平板端请求切换会话时也会触发）
        var exitEvent = new ManualResetEventSlim(false);

        // ------------------------------------------------------------------
        // 托盘图标：由**服务**负责拉起设置窗口
        // ------------------------------------------------------------------
        //
        // ⚠️ 不要在这里拉！代理守的是**物理控制台会话**，
        //    而那个会话常常停在**登录界面**（没有 explorer → 没有通知区）
        //    → 图标建出来也显示不出来。
        //    真正有人登录的会话（用户实际在用的那个）才有任务栏，
        //    所以由服务把设置窗口放到那个会话里 —— 见 SessionAgentManager.EnsureControlPanel。

        // 采集一直失败（比如物理控制台会话被重建了，我们待在一个失效的会话里）→
        // 退出自己，让服务在**当前**的控制台会话里重新拉起。
        runner.CaptureStalled += reason =>
        {
            Log($"采集停滞，退出代理等待服务重新拉起：{reason}");
            exitEvent.Set();
        };

        // 会话列表：平板端可以选择投哪个 Windows 会话。
        // 列表由服务（Session 0，唯一能枚举全部会话的进程）写到共享文件里。
        runner.SessionCatalogProvider = () => SessionCatalog.ReadSessions();

        // 平板端点了某个会话 → 记下来交给服务处理，然后自己退出，
        // 服务会在目标会话里重新拉起代理。
        runner.SelectSessionRequested += sessionId =>
        {
            Log($"平板端请求切换到会话 {sessionId}");
            SessionCatalog.RequestSession(sessionId);
            Log("已通知服务，正在切换会话…");
            exitEvent.Set();
        };

        // 文件传输：PC -> 平板 + 平板 -> PC 的进度与历史。
        // 界面进程不持有链路，所以进度写进 %ProgramData%\ScreenLink\file-transfer.json，
        // 由「文件传递」窗口轮询显示（见 FileTransferChannel 的注释）。
        var fileReporter = new FileTransferReporter();

        // 文件传输：平板 -> PC（平板是发起方，我们是接收方）。
        // 收到完整文件后落到用户目录的「ScreenLink」子文件夹，再回 FileAck。
        //
        // ⚠️ 参数 dataPath 是 Core 流式写得来的**临时文件**（不在内存里攒整文件），
        //    这里只做一次移动（同卷 rename 几乎零成本）。
        //
        // ⚠️ reqId 非空 = 这是我们自己在「浏览平板」里请求的下载，
        //    那边（HandleBrowseAsync）会自己落盘并回 Ack —— 这里必须跳过，
        //    否则同一个文件会被落两次、还会多回一条 Ack。
        //
        // ⚠️ sourceId 标明是**哪台**平板发来的（广播模式下有多台）：
        //    回 Ack 必须回给它自己那条链路，回给主平板的话它永远收不到确认。
        runner.FileTransferReceived += (name, size, dataPath, reqId, sourceId) =>
        {
            if (reqId.Length > 0) return;   // 浏览下载，交给 HandleBrowseAsync 处理

            _ = Task.Run(async () =>
            {
                string? finalPath = null;
                try
                {
                    string recvDir = FileTransferChannel.ReceiveDirectory;
                    Directory.CreateDirectory(recvDir);
                    // ⚠️ 必须净化：对端给的名字可能是 ".."（Path.GetFileName 挡不住，
                    //    会落到接收目录的上一层）、"NUL"（写进空设备 → 磁盘上没文件
                    //    但照样回 Ack）、含控制字符（伪造日志/UI）等。
                    //    实测见 MfTest.exe fname / fname4。
                    finalPath = UniquePath(Path.Combine(recvDir, SafeFileName.Sanitize(name)));

                    try
                    {
                        // 同卷就是 rename；%TEMP% 与 Downloads 不同卷时 File.Move 会抛
                        // IOException，退回复制 + 删源。
                        File.Move(dataPath, finalPath, overwrite: false);
                    }
                    catch (IOException)
                    {
                        File.Copy(dataPath, finalPath, overwrite: false);
                        try { File.Delete(dataPath); } catch { }
                    }

                    long actual = 0;
                    try { actual = new FileInfo(finalPath).Length; } catch { }
                    Log($"已从平板接收文件: {finalPath}（{actual} 字节）");
                    fileReporter.RecordIncoming(Path.GetFileName(finalPath), actual, finalPath);

                    // 回 FileAck（携带我们保存的路径），让平板那边的发送流程收尾
                    await runner.SendFileAckAsync(finalPath, "", sourceId);
                }
                catch (Exception ex)
                {
                    Log($"落盘从平板收到的文件失败: {ex.Message}");
                    // 落盘失败也要清掉临时文件，别在 %TEMP% 里积 .part
                    try { if (File.Exists(dataPath)) File.Delete(dataPath); } catch { }
                    // ⚠️ 还必须回一条**空路径**的 FileAck。
                    //    协议里 savedPath 为空 = 没保存成功。不回的话平板那边要等到
                    //    120 秒超时才复位传输状态（期间它发不了任何文件）。
                    try { await runner.SendFileAckAsync("", "", sourceId); }
                    catch (Exception ackEx)
                    {
                        // 不回 Ack 的话平板要等 120 秒超时才能再发文件 —— 这一步失败必须留痕
                        Log($"回「未保存」FileAck 也失败了（平板会等到 120 秒超时）: {ackEx.Message}");
                    }
                }
            });
        };

        runner.FileTransferAcked += (savedPath, reqId, targetId) =>
        {
            // reqId 非空 = 我们请求的下载（平板回 Ack），那边自己记日志
            if (reqId.Length > 0) return;
            // 空路径 = 平板明确回了「没保存成功」（磁盘满 / 存储不可用 / 超限）
            if (savedPath.Length == 0)
                Log("平板未能保存文件（对端回了空路径的确认）");
            else
                Log($"平板已把文件保存: {savedPath}");
        };

        // 采集目标：按配置解析（窗口标题可能还没打开，需要重试）
        runner.Target = CaptureTargetFactory.Create(options, Log);

        Log("开始自动连接（等待 USB 设备接入）…");
        runner.Start();

        // ------------------------------------------------------------------
        // 文件传输：PC -> 平板
        //
        // 界面进程不持有链路（服务模式下链路在代理这边），所以「把电脑上的文件
        // 发出去」走文件队列：
        //   * 「文件传递」窗口写 %ProgramData%\ScreenLink\file-send-request.json
        //   * 这里轮询，取走请求 -> 逐个发送 -> 进度写 file-transfer.json
        //   * 兼容旧的 send-file.flag（一行路径），外部脚本可能还在用
        // ------------------------------------------------------------------
        _ = Task.Run(async () =>
        {
            var legacyFlag = Path.Combine(OptionsStore.ConfigDirectory, "send-file.flag");
            while (!exitEvent.IsSet)
            {
                try
                {
                    // 界面控制信号（每 1 秒响应一次，不必干等 10 秒统计周期）：
                    //   rescan-displays.flag  → 重新扫描显示器并立刻刷健康文件
                    //   extend-display.flag   → 一键切换到扩展副屏模式并自动选中副屏
                    //   internal-display.flag → 反过来：收回扩展，只用主屏
                    if (await TryRescanDisplays(runner))
                        WriteAgentHealth(runner);

                    if (await TryExtendDisplayAsync(runner, options))
                        WriteAgentHealth(runner);

                    if (TrySwitchToInternalDisplay())
                    {
                        // 收回扩展后采集目标要跟着回到主屏，
                        // 否则目标还指着那块已经不存在的虚拟屏 → 画面会一直黑。
                        ApplyConfigChanges(runner, options);
                        WriteAgentHealth(runner);
                    }

                    if (await TryWatchDisplaysAsync(runner, options))
                        WriteAgentHealth(runner);

                    // 托盘「连接到」：界面已经把选择写进配置，这里立刻套用并重连
                    // （不等 10 秒那一轮），顺便把结果刷进健康文件。
                    // 副屏分辨率（可能要重启虚拟屏设备节点 → 那几秒会短暂采不到画面）
                    if (await TryApplySecondaryResolutionAsync(runner, options))
                    {
                        ApplyConfigChanges(runner, options);
                    }

                    // 保持副屏分辨率与配置一致（auto = 跟随平板；固定值 = 配置里的那个）
                    if (await TrySyncSecondaryResolutionAsync(runner, options))
                    {
                        ApplyConfigChanges(runner, options);
                        WriteAgentHealth(runner);
                    }

                    if (await TryConnectNowAsync(options, adb))
                    {
                        ApplyConfigChanges(runner, options);
                        runner.RestartLink();
                        WriteAgentHealth(runner);
                    }

                    // 链路真的连上了（USB 免认证 / 网络已过配对）才记进"已配对 / 连过的平板"
                    TryRecordPairedTablet(runner);

                    // 浏览平板文件（列目录 / 下载）：也要在这里轮询，
                    // 因为只有代理持有链路。
                    // 每个请求一个文件，全取走（用户可能同时点了几个）。
                    var (browseReqs, browseInvalid) = FileTransferChannel.ReadBrowseRequests();
                    if (browseInvalid > 0)
                        Log($"浏览请求格式不对（JSON 解析失败），已丢弃 {browseInvalid} 个");
                    foreach (var browse in browseReqs)
                    {
                        FileTransferChannel.ClearBrowseRequest(browse.Id);
                        await HandleBrowseAsync(runner, fileReporter, browse, Log);
                    }

                    // 新通道：一次可以发多个文件，且有进度回传
                    var req = FileTransferChannel.ReadRequest();
                    if (req is not null)
                    {
                        FileTransferChannel.ClearRequest();
                        if (req.Paths.Count > 0)
                            await SendFilesAsync(runner, fileReporter, req.Paths, Log, req.Target);
                    }
                    else if (File.Exists(FileTransferChannel.RequestPath))
                    {
                        // ⚠️ 文件在，但读不出内容 —— 多半是 JSON 坏了
                        //    （手写请求时 Windows 路径里的反斜杠没转义就会这样）。
                        //    不删掉的话，这个坏文件会被每秒读一次、永远读不出来，
                        //    而且**日志里一条痕迹都没有**（用户只看到"点了没反应"）。
                        Log("文件发送请求格式不对（JSON 解析失败），已丢弃");
                        FileTransferChannel.ClearRequest();
                    }

                    // 旧通道：一行 Windows 本地路径（无进度，只记日志）
                    if (File.Exists(legacyFlag))
                    {
                        string? target = (File.ReadAllText(legacyFlag) ?? "").Trim();
                        File.Delete(legacyFlag);
                        if (!string.IsNullOrEmpty(target) && File.Exists(target))
                        {
                            Log($"文件发送（send-file.flag）: {target} -> 平板");
                            await runner.SendFileAsync(target);
                            Log("文件发送完成");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log($"文件发送任务异常: {ex.Message}");
                }
                try { await Task.Delay(1000); }
                catch (OperationCanceledException) { break; }
            }
        });

        // 周期检查目标窗口是否还在（窗口可能被关闭/重开），必要时重新解析
        using var cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                try { await Task.Delay(15_000, cts.Token); }
                catch (OperationCanceledException) { break; }

                try
                {
                    if (runner.Target.Kind != SourceKind.Window) continue;

                    bool alive = Win32.IsWindow(runner.Target.WindowHandle);
                    if (!alive)
                    {
                        Log("目标窗口已关闭，重新解析采集目标…");
                        runner.Target = CaptureTargetFactory.Create(options, Log);
                    }
                }
                catch (Exception ex)
                {
                    Log($"检查采集目标失败: {ex.Message}");
                }
            }
        }, cts.Token);

        // 周期性能统计：看清时间花在采集 / 编码 / 发送哪一段
        long lastStatBytes = 0;
        long lastStatFrames = 0;
        var lastStatAt = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                try { await Task.Delay(10_000, cts.Token); }
                catch (OperationCanceledException) { break; }

                // ⚠️ 以前这里是一个"吞掉一切"的最外层 `catch { }`，
                //    把下面每一步都罩住了 —— 任何一处持续抛异常都会：
                //      * 用户改画质**毫无反应且日志无痕**（ApplyConfigChanges 被跳过）；
                //      * health 文件停更 → 服务的 CheckConsoleFallback 拿不到心跳
                //        → 可能误判"控制台没画面"而退回 RDP 会话（违反 LockSession 承诺）。
                //    所以改成 **per-step try/catch，每一步失败都记一条日志**，
                //    互不拖累；正常路径的行为完全不变。

                // ⓪ Windows 界面点「扫描」后会写这个 flag —— 先处理它，
                //    这样同一轮健康上报就能把新列表带出去（不用再等 10 秒）。
                try { await TryRescanDisplays(runner); }
                catch (Exception ex) { Log($"扫描显示器失败: {ex.Message}"); }

                // ① 性能统计：纯读 + 打日志，失败不影响任何东西。
                try
                {
                    if (runner.VideoSize.Width > 0)
                    {
                        // 实测码率：编码器**不一定**真的按配置的码率输出，
                        // 只看配置值会误判"码率够高"。这里统计真实字节数。
                        long bytesNow = runner.BytesSent;
                        long framesNow = runner.FramesSent;
                        double secs = (DateTime.UtcNow - lastStatAt).TotalSeconds;
                        double mbps = secs > 0.5 ? (bytesNow - lastStatBytes) * 8.0 / secs / 1_000_000 : 0;
                        double avgFrameKB = framesNow > lastStatFrames
                            ? (bytesNow - lastStatBytes) / (double)(framesNow - lastStatFrames) / 1024.0
                            : 0;
                        lastStatBytes = bytesNow;
                        lastStatFrames = framesNow;
                        lastStatAt = DateTime.UtcNow;

                        Log($"统计: {runner.MeasuredFps:F1} fps @ {runner.VideoSize.Width}x{runner.VideoSize.Height}"
                            + $" | 采集 {runner.LastCaptureMs:F1} ms, 编码 {runner.LastEncodeMs:F1} ms, 发送 {runner.LastSendMs:F1} ms"
                            + $" | 链路往返(RTT) {runner.LinkRttMs:F1} ms"
                            + $" | 已发 {runner.FramesSent} 帧"
                            + $" | 实测码率 {mbps:F1} Mbps (设定 {runner.Bitrate / 1_000_000:F1} Mbps, 均帧 {avgFrameKB:F0} KB)"
                            + $"| 画面未变 {runner.FrameUnchangedCount} / 实编码 {runner.FrameEncodeCount}"
                            + (runner.ScreenStatic ? " | 静止降速中" : "")
                            + (runner.StaticFps > 0 ? $" | 静止时 {runner.StaticFps} fps" : ""));

                        if (!string.IsNullOrEmpty(runner.LastCaptureTimings))
                        {
                            Log($"      采集拆解: {runner.LastCaptureTimings}");
                        }
                    }
                }
                catch (Exception ex) { Log($"统计信息失败: {ex.Message}"); }

                // ② 汇报健康状态：服务据此判断"这个会话到底有没有画面"。
                //    控制台没人登录、也没接显示器时采集一直是黑的，
                //    服务会自动退回交互式会话（而不是让平板一直黑屏）。
                //
                //    顺便把推流统计也写进去 —— 设置窗口靠它显示实时数据
                //   （推流由代理做的时候，窗口里不能是一排"—"）。
                //
                //    ⚠️ **必须独立成一步**：心跳上报不能被别的事拖累
                //    （health 停更 → 服务可能误判"控制台没画面" → 退回 RDP 会话）。
                try
                {
                    WriteAgentHealth(runner);
                }
                catch (Exception ex) { Log($"上报健康状态失败: {ex.Message}"); }

                // ③ 调试：放一个 save-frame.flag 文件 → 把当前采集到的帧存成 PNG，
                //    方便和"平板上看到的"逐像素对比。
                try { TrySaveFrame(runner); }
                catch (Exception ex) { Log($"保存调试帧失败: {ex.Message}"); }

                // ④ 调试：放 simulate-blank.flag → 假装屏幕采集返回全黑；
                //      再放 simulate-nonsecure.flag → 假装不在安全桌面上。
                //    用来复现/验证"屏幕黑 → 改抓窗口 → 抓到登录界面 → 链路断掉"这条链路。
                try { TrySimulateFlags(runner); }
                catch (Exception ex) { Log($"应用调试开关失败: {ex.Message}"); }

                // ⑤ 驱动可能是在服务运行期间才装上的 —— 定期探一下，
                //    装上了就自动切到虚拟 HID 注入（能在安全桌面上打字）。
                try { runner.RefreshInputMethod(); }
                catch (Exception ex) { Log($"刷新输入注入方式失败: {ex.Message}"); }

                // ⑥ 重新读配置：设置窗口改的是**同一个文件**，
                //    这里读到了就立刻生效（不用重启服务）。
                //    ⚠️ 这一步以前被最外层 catch 吞掉 → 用户改画质毫无反应且日志无痕。
                try { ApplyConfigChanges(runner, options); }
                catch (Exception ex) { Log($"应用配置变化失败: {ex.Message}"); }
            }
        }, cts.Token);

        /// <summary>
        /// 定期读配置文件，把改过的设置套到正在跑的会话上。
        ///
        /// 配置文件是**唯一数据源**：服务、代理、设置窗口读的都是
        /// %ProgramData%\ScreenLink\screenlink.json。
        /// 用户在设置窗口里改一下 → 写回同一个文件 → 这里读到 → 立刻生效。
        /// </summary>
        static void ApplyConfigChanges(LinkSessionRunner runner, ServiceOptions last)
        {
            // ⚠️ 锁启用时，配置是**加密**的 —— 代理（SYSTEM）得用服务侧保存的
            //    「机器包装密钥」才能解开。服务每 5 秒捡一次界面交接的密钥，
            //    所以代理刚起来时可能**还没有**密钥（用户刚设完锁的那几秒）。
            //    每轮都试一次，拿到就换上。
            RefreshConfigKey();

            var now = OptionsStore.Load();

            // ⚠️⚠️ 读不到配置时返回的是一份**空默认值**（不是真实配置）——
            //    绝不能拿它跟"上一份配置"比差异：那会把默认值当成用户的修改
            //    应用下去（实测症状：采集源被从 screen 改回默认的 session0）。
            if (!OptionsStore.LastLoadSucceeded)
            {
                return;
            }

            if (now.Fps != last.Fps)
            {
                runner.Fps = now.Fps;
                runner.RequestEncoderRebuild();
                Log($"配置变化：帧率 → {now.Fps}");
            }
            if (now.Bitrate != last.Bitrate)
            {
                runner.Bitrate = now.Bitrate;
                runner.RequestEncoderRebuild();
                Log($"配置变化：码率 → {now.Bitrate / 1_000_000.0:F0} Mbps");
            }
            if (now.MaxWidth != last.MaxWidth || now.MaxHeight != last.MaxHeight)
            {
                runner.MaxWidth = now.MaxWidth;
                runner.MaxHeight = now.MaxHeight;
                Log($"配置变化：分辨率上限 → {now.MaxWidth}×{now.MaxHeight}");
            }

            // 选了副屏分辨率 → **锁住自适应缩放**。
            //
            // ⚠️ 必须由**配置**驱动（而不是"执行切换时"才锁）：分辨率本来就对得上时
            //    不会触发切换，自适应缩放就会为了凑帧率把分辨率降回去
            //    （实测 2880×1800 被压到 2304×1440 = 80%，清晰度白提）。
            runner.AdaptiveScaleEnabled = string.IsNullOrWhiteSpace(now.SecondaryResolution);
            if (Math.Abs(now.Sharpen - last.Sharpen) > 0.001)
            {
                runner.Sharpen = now.Sharpen;
                Log($"配置变化：预锐化 → {now.Sharpen:F2}");
            }
            if (now.TouchReturn != last.TouchReturn)
            {
                runner.TouchReturn = now.TouchReturn;
                Log($"配置变化：触摸回传 → {(now.TouchReturn ? "开" : "关")}");
            }
            if (now.BroadcastMode != last.BroadcastMode)
            {
                runner.BroadcastMode = now.BroadcastMode;
                Log($"配置变化：广播模式 → {(now.BroadcastMode ? "开（局域网所有平板）" : "关（只连一台）")}");
            }
            if (now.BroadcastMaxPeers != last.BroadcastMaxPeers)
            {
                runner.BroadcastMaxPeers = now.BroadcastMaxPeers;
                Log($"配置变化：广播最多副屏数 → {now.BroadcastMaxPeers}");
            }
            // 共享目录（平板浏览电脑文件）—— 只比较内容，不看引用
            if (!(now.SharedFolders ?? new List<string>())
                    .SequenceEqual(last.SharedFolders ?? new List<string>(), StringComparer.OrdinalIgnoreCase))
            {
                runner.SharedFolders = new SharedFolderBrowser(now.SharedFolders);
                int n = now.SharedFolders?.Count ?? 0;
                Log(n > 0
                    ? $"配置变化：共享目录 → {string.Join(", ", now.SharedFolders ?? new List<string>())}"
                    : "配置变化：共享目录 → 已清空（平板看不到电脑上的文件）");
            }
            if (!string.Equals(now.Encoder, last.Encoder, StringComparison.OrdinalIgnoreCase))
            {
                runner.EncoderPreference = ParseEncoderPreference(now.Encoder);
                runner.RequestEncoderRebuild();
                Log($"配置变化：编码器 → {now.Encoder}");
            }
            if (!string.Equals(now.RateControl, last.RateControl, StringComparison.OrdinalIgnoreCase) ||
                now.EncoderQuality != last.EncoderQuality || now.GopLength != last.GopLength)
            {
                runner.RateControl = now.RateControl;
                runner.EncoderQuality = now.EncoderQuality;
                runner.GopLength = now.GopLength;
                runner.RequestEncoderRebuild();
                Log($"配置变化：码率控制 → {now.RateControl}，质量 {now.EncoderQuality}，GOP {now.GopLength}");
            }
            if (now.CaptureThreads != last.CaptureThreads)
            {
                runner.CaptureThreads = now.CaptureThreads;
                Log($"配置变化：采集线程 → {now.CaptureThreads}");
            }
            // 采集源或目标参数变化（以前只比对 Source，导致同在 display 模式下切主屏/副屏、
            // 或同在 window/region 模式下改窗口/区域完全不生效！）
            bool targetChanged =
                !string.Equals(now.Source, last.Source, StringComparison.OrdinalIgnoreCase) ||
                now.DisplayIndex != last.DisplayIndex ||
                !string.Equals(now.DisplayName, last.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(now.WindowTitle, last.WindowTitle, StringComparison.OrdinalIgnoreCase) ||
                now.Region.X != last.Region.X ||
                now.Region.Y != last.Region.Y ||
                now.Region.Width != last.Region.Width ||
                now.Region.Height != last.Region.Height;

            if (targetChanged)
            {
                runner.Target = CaptureTargetFactory.Create(now, Log);
                Log($"配置变化：采集目标 → {now.Source}（{runner.Target.Title}）");
            }

            if (!string.Equals(now.InputMethod, last.InputMethod, StringComparison.OrdinalIgnoreCase))
            {
                runner.UseInputMethod(now.InputMethod);
                Log($"配置变化：输入注入方式 → {now.InputMethod}");
            }

            // 链路模式 / 平板地址
            //
            // ⚠️ 改这两项要**主动断开当前连接**，否则监督循环不会重新选路：
            // 它正卡在 `await _streamTask` 上，链路模式变了它也不知道。
            // 断开后监督循环走到下一轮，就会按新模式重连。
            bool linkChanged =
                !string.Equals(now.LinkMode, last.LinkMode, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(now.WifiHost, last.WifiHost, StringComparison.OrdinalIgnoreCase) ||
                now.Port != last.Port;

            if (linkChanged)
            {
                runner.LinkMode = now.LinkMode;
                runner.WifiHost = now.WifiHost;
                runner.WifiPort = now.Port;
                runner.IncomingPort = now.Port;
                runner.DevicePort = now.Port;
                runner.DiscoveryPort = now.DiscoveryPort;
                runner.DiscoveryTimeoutMs = now.DiscoveryTimeoutMs;
                Log($"配置变化：连接方式 → {now.LinkMode}" +
                    (string.IsNullOrWhiteSpace(now.WifiHost) ? "（自动发现）" : $"（{now.WifiHost}）") +
                    $"（端口 {now.Port}）");
                runner.RestartLink();
            }

            // 显示分辨率（物理屏模式）
            if (!string.Equals(now.DisplayMode, last.DisplayMode, StringComparison.OrdinalIgnoreCase))
            {
                Log($"配置变化：显示分辨率 → {(string.IsNullOrWhiteSpace(now.DisplayMode) ? "（不接管）" : now.DisplayMode)}");
                try { ApplyDisplayMode(now.DisplayMode); }
                catch (Exception ex) { Log($"切换显示分辨率失败: {ex.Message}"); }
            }

            // 配对码 / 电脑标识（协议 v2）
            //
            // ⚠️ 改了配对码**不主动断开**现有链路 —— 那条链路已经认证过了，
            //    断掉只会让用户"点一下重新生成，画面就没了"。新配对码从**下一次**
            //    握手开始生效（平板那侧还拿着旧 K，所以重连时会明确报
            //    「配对码不匹配」，用户必须重新输码 —— 这是设计要求）。
            if (!string.Equals(now.PairingCode, last.PairingCode, StringComparison.Ordinal))
            {
                runner.PairingCode = now.PairingCode;
                // 旧配对码的失败计数没有意义了，清掉 —— 否则用户刚输对就要等 30 秒退避
                LinkSession.ResetAuthThrottle();
                Log($"配置变化：配对码 → {LinkAuth.FormatCode(now.PairingCode)}（已连接的平板不受影响，" +
                    "但重新连接时需要在平板上输入新码）");
            }
            if (!string.Equals(now.DeviceId, last.DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                runner.DeviceIdHex = now.DeviceId;
                LinkSession.ResetAuthThrottle();
                Log("配置变化：电脑标识 → 已更新（所有已配对的平板都需要重新输入配对码）");
            }

            // 把"当前生效值"记下来，下一轮好比较
            // USB 设备序列号（托盘「连接到」里点了某台 USB 平板会写它）
            if (!string.Equals(now.AndroidSerial, last.AndroidSerial, StringComparison.OrdinalIgnoreCase))
            {
                runner.Serial = now.AndroidSerial;
                Log($"配置变化：USB 设备 → " +
                    (string.IsNullOrWhiteSpace(now.AndroidSerial) ? "（自动选第一台）" : now.AndroidSerial));
                last.AndroidSerial = now.AndroidSerial;

                // 监督循环每轮都读 runner.Serial，但**正在连着的时候**它卡在推流上，
                // 必须主动掐一下才会换设备重连。
                runner.RestartLink();
            }

            last.Fps = now.Fps;
            last.Bitrate = now.Bitrate;
            last.MaxWidth = now.MaxWidth;
            last.MaxHeight = now.MaxHeight;
            last.Sharpen = now.Sharpen;
            last.TouchReturn = now.TouchReturn;
            last.BroadcastMode = now.BroadcastMode;
            last.BroadcastMaxPeers = now.BroadcastMaxPeers;
            last.Source = now.Source;
            last.DisplayIndex = now.DisplayIndex;
            last.DisplayName = now.DisplayName;
            last.WindowTitle = now.WindowTitle;
            last.Region = new RegionOptions
            {
                X = now.Region.X,
                Y = now.Region.Y,
                Width = now.Region.Width,
                Height = now.Region.Height,
            };
            last.InputMethod = now.InputMethod;
            last.Encoder = now.Encoder;
            last.RateControl = now.RateControl;
            last.EncoderQuality = now.EncoderQuality;
            last.GopLength = now.GopLength;
            last.CaptureThreads = now.CaptureThreads;
            last.LinkMode = now.LinkMode;
            last.WifiHost = now.WifiHost;
            last.Port = now.Port;
            last.DiscoveryPort = now.DiscoveryPort;
            last.DiscoveryTimeoutMs = now.DiscoveryTimeoutMs;
            last.DisplayMode = now.DisplayMode;

            // ⚠️ 配对凭据的**回写**特别重要：`OptionsStore.Load()` 会在配对码 /
            //    deviceId 缺失时生成新的并写回磁盘。如果这里不把生成后的值搬进
            //    `last`，下一轮仍会认为"变了"，于是反复触发上面那段日志、
            //    不停调用 ResetAuthThrottle()（用户输错码后每次都被"宽恕"，
            //    退避形同虚设）。
            last.PairingCode = now.PairingCode;
            last.DeviceId = now.DeviceId;

            // ⚠️ 共享目录要**深拷贝**：last 是同一份加载出来的对象，
            //    直接赋引用的话下一轮比较永远是"相等"，配置改了也发现不了。
            last.SharedFolders = (now.SharedFolders ?? new List<string>()).ToList();
        }

        // 等待退出信号
        // （WinExe 没有控制台，Ctrl+C 不会来；这条只是保险，包在 try 里）
        try { Console.CancelKeyPress += (_, e) => { e.Cancel = true; exitEvent.Set(); }; } catch { }
        AppDomain.CurrentDomain.ProcessExit += (_, _) => exitEvent.Set();

        exitEvent.Wait();
        Log("Agent 退出。");

        try { await runner.StopAsync(); } catch { }
        CloseLogging();
        return 0;
    }

    // ---------- 显示分辨率 ----------

    /// <summary>
    /// 把控制台会话（物理屏）切到配置里指定的模式。
    ///
    /// ⚠️ 只有**控制台会话**能改物理屏的模式：
    ///   * RDP 会话里的显示器是"远程显示适配器"，切它没意义；
    ///   * Session 0 里没有桌面，也切不了。
    /// 所以不在控制台会话时直接跳过（不报错，免得日志里一堆误导）。
    /// </summary>
    private static void ApplyDisplayMode(string mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            Log("显示分辨率：配置未指定，保持系统当前模式");
            return;
        }

        if (!TryParseDisplayMode(mode, out int w, out int h, out int hz))
        {
            Log($"显示分辨率：无法解析「{mode}」（应该是 2560x1440@30 这种格式）");
            return;
        }

        if (GetCurrentSessionId() != (int)Win32.WTSGetActiveConsoleSessionId())
        {
            Log($"显示分辨率：当前不在控制台会话（Session {GetCurrentSessionId()}），" +
                $"跳过切换 {w}x{h}@{hz} —— 只有控制台会话能改物理屏的模式");
            return;
        }

        string before = DisplayModes.Current();
        var (ok, message) = DisplayModes.Set(w, h, hz);
        Log($"显示分辨率：{before} → {w}x{h}" + (hz > 0 ? $"@{hz}" : "") +
            $" —— {(ok ? "成功" : "失败")}（{message}）");

        if (ok) Log($"显示分辨率：切换后当前模式 {DisplayModes.Current()}");
    }

    /// <summary>解析 "2560x1440@30" / "2560x1440" / "2560×1440@60Hz"。</summary>
    private static bool TryParseDisplayMode(string text, out int width, out int height, out int hz)
    {
        width = height = hz = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string s = text.Trim().ToLowerInvariant().Replace("×", "x").Replace(" ", "");
        int at = s.IndexOf('@');
        string sizePart = at >= 0 ? s[..at] : s;
        if (at >= 0)
        {
            string hzPart = s[(at + 1)..].Replace("hz", "");
            if (!int.TryParse(hzPart, out hz)) hz = 0;
        }

        string[] parts = sizePart.Split('x');
        if (parts.Length != 2) return false;
        return int.TryParse(parts[0], out width) && int.TryParse(parts[1], out height);
    }

    /// <summary>
    /// 物理屏当前模式 + 可用模式列表（写进 health 给设置窗口填下拉框）。
    /// 不在控制台会话时返回空 —— 那个会话枚举到的不是物理屏。
    /// </summary>
    private static (string Mode, List<string> Modes) ReadDisplayInfo()
    {
        try
        {
            if (GetCurrentSessionId() != (int)Win32.WTSGetActiveConsoleSessionId())
                return ("", new List<string>());
            return (DisplayModes.Current(), DisplayModes.List());
        }
        catch
        {
            return ("", new List<string>());
        }
    }

    // ---------- 设置窗口 / 日志 ----------

    /// <summary>采集基准测试的开关文件（存在就跑一次基准测试）。</summary>
    private static string CapBenchFlag =>
        Path.Combine(OptionsStore.ConfigDirectory, "capbench.flag");

    /// <summary>把配置里的编码器名字翻译成偏好。</summary>
    private static ScreenLink.Windows.Core.Media.H264Encoder.Preference ParseEncoderPreference(string name) =>
        (name ?? "").ToLowerInvariant() switch
        {
            "hardware" => ScreenLink.Windows.Core.Media.H264Encoder.Preference.HardwareFirst,
            "hardwareonly" => ScreenLink.Windows.Core.Media.H264Encoder.Preference.HardwareOnly,
            _ => ScreenLink.Windows.Core.Media.H264Encoder.Preference.SoftwareFirst,
        };

    /// <summary>
    /// 拉起「设置 + 日志」窗口（ScreenLink.exe）。
    ///
    /// 带 <c>--tray</c> = **只缩在通知区，不弹窗**。
    /// 代理启动时用这个：任务栏上立刻有一个常驻图标（用户双击就能打开设置），
    /// 但不会在用户面前突然闪出一个窗口。
    ///
    /// 找不到界面程序时退而求其次：直接打开日志目录。
    /// </summary>
    private static void LaunchControlPanel(ServiceOptions options, bool trayOnly = true)
    {
        string? exe = null;

        if (!string.IsNullOrEmpty(options.ControlPanelPath) &&
            File.Exists(options.ControlPanelPath))
        {
            exe = options.ControlPanelPath;
        }
        else
        {
            // 单文件发布时 AppContext.BaseDirectory 就是 exe 所在目录
            // （界面程序的程序集名是 ScreenLink，发布出来是 ScreenLink.exe）
            foreach (string name in new[] { "ScreenLink.exe", "ScreenLink.Windows.exe" })
            {
                string candidate = Path.Combine(AppContext.BaseDirectory, name);
                if (File.Exists(candidate)) { exe = candidate; break; }
            }
        }

        if (exe is null)
        {
            Log("找不到 ScreenLink.exe（设置窗口），任务栏图标将不可用");
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                Arguments = trayOnly ? "--tray" : "",
                UseShellExecute = true,
            });
            Log($"已拉起设置窗口（{(trayOnly ? "缩到通知区" : "显示窗口")}）: {exe}");
        }
        catch (Exception ex)
        {
            Log("打开设置窗口失败: " + ex.Message);
        }
    }

    /// <summary>用资源管理器打开日志目录。</summary>
    private static void OpenLogFolder(ServiceOptions options)
    {
        string dir = LogPaths.Directory;

        try
        {
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + dir + "\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log("打开日志目录失败: " + ex.Message);
        }
    }


    // ---------- 自检 ----------

    /// <summary>
    /// 桌面访问自检：打印会话号、窗口站、可枚举窗口数，并做一次屏幕抓取亮度测试。
    /// 如果这些正常，说明 Agent 真的拿到了交互式桌面（而不是 Session 0 的隔离窗口站）。
    /// </summary>
    private static void SelfCheck()
    {
        Log($"自检: SessionId={GetCurrentSessionId()}, UserInteractive={Environment.UserInteractive}");
        Log($"自检: 窗口站 = {Win32.GetProcessWindowStationName()}, 桌面 = {Win32.GetThreadDesktopName()}");

        // 显示设备列表 —— 装了虚拟显示器驱动的话，这里能看到那块虚拟屏
        try
        {
            var displays = ScreenCapture.ListDisplays();
            Log($"自检: 显示设备 {displays.Count} 个");
            foreach (var d in displays)
                Log($"  · [{d.Index}] {d.DeviceString} ({d.DeviceName}) " +
                    $"{d.Width}×{d.Height} @ ({d.Left},{d.Top})" +
                    $"{(d.IsPrimary ? " [主]" : "")}{(d.IsAttached ? "" : " [未连接]")}" +
                    $" id={d.DeviceId}");
        }
        catch (Exception ex) { Log($"自检: 枚举显示设备失败 - {ex.Message}"); }

        List<WindowInfo> windows = ScreenCapture.ListWindows();
        Log($"自检: 可枚举窗口 {windows.Count} 个");
        foreach (var w in windows.Take(5))
            Log($"  · {w.Title} ({w.ProcessName}) {w.Width}×{w.Height}" +
                (ScreenCapture.IsLogonWindow(w) ? "  ← 登录界面窗口（不能作为采集目标）" : ""));

        // 安全桌面 / 登录界面状态 —— 这决定了输入能不能注入
        Log($"自检: 安全桌面 = {Win32.IsSecureDesktop()}" +
            $"，前台进程 = {Win32.GetForegroundProcessName()}" +
            $"，停在登录界面 = {ScreenCapture.IsOnSecureDesktop()}");

        try
        {
            using var cap = new ScreenCapture();

            // 屏幕 DC 诊断：逐环节看是哪一步失败
            IntPtr dc = Win32.GetDC(IntPtr.Zero);
            Log($"自检: GetDC(NULL) = {dc}");
            if (dc != IntPtr.Zero)
            {
                IntPtr mem = Win32.CreateCompatibleDC(dc);
                IntPtr bmp = Win32.CreateCompatibleBitmap(dc, 64, 64);
                IntPtr old = Win32.SelectObject(mem, bmp);
                bool blt = Win32.BitBlt(mem, 0, 0, 64, 64, dc, 0, 0, Win32.SRCCOPY | Win32.CAPTUREBLT);
                Log($"自检: BitBlt = {blt}, err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");

                var info = new Win32.BITMAPINFO
                {
                    biSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAPINFO>(),
                    biWidth = 64,
                    biHeight = -64,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0,
                };
                var buf = new byte[64 * 64 * 4];
                int lines = Win32.GetDIBits(mem, bmp, 0, 64, buf, ref info, Win32.DIB_RGB_COLORS);
                Log($"自检: GetDIBits 行数 = {lines}");
                if (lines > 0)
                {
                    int sum = 0;
                    for (int i = 0; i < buf.Length; i += 4) sum += buf[i] + buf[i + 1] + buf[i + 2];
                    Log($"自检: 左上角 64x64 平均亮度 = {sum / (64 * 64 * 3):F1}");
                }

                Win32.SelectObject(mem, old);
                Win32.DeleteObject(bmp);
                Win32.DeleteDC(mem);
                Win32.ReleaseDC(IntPtr.Zero, dc);
            }

            byte[]? nv12 = cap.CaptureRegion(0, 0, 64, 64, out int w, out int h);
            if (nv12 is null)
            {
                Log("自检: 屏幕抓取返回空");
            }
            else
            {
                double avg = 0;
                for (int i = 0; i < nv12.Length; i++) avg += nv12[i];
                avg = nv12.Length > 0 ? avg / nv12.Length : 0;
                Log($"自检: 屏幕抓取 OK（{w}×{h}, Y 平均 {avg:F1}）");
            }
        }
        catch (Exception ex)
        {
            Log($"自检: 屏幕抓取失败 - {ex.Message}");
        }
    }

    // ---------- 日志 ----------

    /// <summary>
    /// 刷新本进程的**配置密钥**（锁启用时配置是加密的）。
    ///
    /// <para>代理跑在 SYSTEM 身份下，密钥在服务侧的 <c>svc\key.dat</c>
    /// （只有 SYSTEM 能读）。服务每几秒捡一次界面交接过来的密钥 ——
    /// 所以代理启动时可能还没有（用户刚设完锁的那几秒）。</para>
    ///
    /// <para>⇒ 每轮都试一次，拿到就换上；换不上就继续用旧的
    /// （旧密钥总比没有强：至少配置还能读）。</para>
    /// </summary>
    static void RefreshConfigKey()
    {
        try
        {
            byte[]? key = ScreenLink.Windows.Core.Configuration.ServiceKeyStore.TryLoadKey();
            if (key is null || key.Length == 0) return;

            byte[]? current = OptionsStore.SessionKey;
            if (current is not null && current.AsSpan().SequenceEqual(key)) return;   // 没变

            // ⚠️⚠️ **必须每次都更新**（不能"有密钥就不管"）：
            //    服务侧换密钥（用户改密码）后，`svc\key.dat` 里就是**新**密钥了，
            //    而代理还攥着**旧**密钥 → 两边用不同的钥匙读写同一个配置文件
            //    → 谁后写谁赢 → 服务读不懂代理写的配置（AuthenticationTagMismatch），
            //    反过来也一样 → **配置彻底对不上**。
            //    （2026-12-25 实测踩过：表现是"设锁后配置谁也读不懂"。）
            OptionsStore.SetSessionKey(key);
            Log("配置密钥已更新（服务侧换过密钥）。");
        }
        catch (Exception ex)
        {
            Log($"取得配置密钥失败：{ex.Message}");
        }
    }


    /// <summary>
    /// 尽早建立日志文件。日志目录从 --config 路径推导，
    /// 这样即使 OptionsStore 还没初始化完，日志也已经落盘。
    /// </summary>
    private static void SetupLoggingEarly(string configPath)
    {
        try
        {
            string dir = LogPaths.Resolve(configPath);

            // 服务 / 代理的日志都写同一个目录，所以淘汰时两个前缀一起算
            // —— 否则各删各的，目录总量仍然是两倍。
            _logWriter = new LogFileWriter(dir, "agent", new[] { "agent", "screenlink" });
            _logWriter.Open(diagnostics: msg => Console.Error.WriteLine(msg));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"建立日志文件失败: {ex.Message}");
        }
    }

    private static void Log(string message)
    {
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
        _logWriter?.Write(line);
        // 代理是 WinExe（没有控制台），这里写不出去也无妨 —— 日志以文件为准。
        try { Console.WriteLine(line); } catch { }
    }

    private static void CloseLogging()
    {
        _logWriter?.Close();
        _logWriter = null;
    }

    // ---------- 辅助 ----------

    /// <summary>
    /// 调试用：把当前采集到的帧存成 PNG。
    /// 放一个 %ProgramData%\ScreenLink\save-frame.flag 就会触发。
    /// </summary>
    private static void TrySaveFrame(LinkSessionRunner runner)
    {
        string flag = Path.Combine(OptionsStore.ConfigDirectory, "save-frame.flag");
        if (!File.Exists(flag)) return;

        try { File.Delete(flag); } catch { }

        try
        {
            // 流水线采集默认不留副本 → 先让它留一份
            // （下一帧抓完就有了，等一小会儿）
            runner.RequestFrameSnapshot();
            System.Threading.Thread.Sleep(400);

            byte[]? bgra = runner.CaptureLastFrameBgra();
            if (bgra is null) { Log("保存帧失败：还没有采到画面"); return; }

            var (w, h) = runner.LastFrameSize;
            if (w <= 0 || h <= 0) { Log("保存帧失败：尺寸无效"); return; }

            string outPath = Path.Combine(OptionsStore.ConfigDirectory,
                $"frame-{DateTime.Now:HHmmss}-{w}x{h}.png");

            using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.WriteOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            System.Runtime.InteropServices.Marshal.Copy(bgra, 0, data.Scan0, bgra.Length);
            bmp.UnlockBits(data);
            bmp.Save(outPath, System.Drawing.Imaging.ImageFormat.Png);

            Log($"已保存当前帧: {outPath}");
        }
        catch (Exception ex)
        {
            Log($"保存帧失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 调试用开关（**开关式**：文件存在 = 开，删掉文件 = 关）：
    ///   %ProgramData%\ScreenLink\simulate-blank.flag      → 假装屏幕采集全黑
    ///   %ProgramData%\ScreenLink\simulate-nonsecure.flag  → 假装不在安全桌面上
    ///
    /// 用来复现 2026-12-02 的断链：屏幕黑 → 改抓窗口 → 切到「Windows 登录」窗口
    /// → 那个窗口在安全桌面上抓不到画面 → 一帧都发不出去 → 平板画面永久冻结。
    ///
    /// 验证方法：把两个 flag 都放上，**平板画面应该继续流畅**（而不是冻结），
    /// 而且日志里应该只出现一次"不切换采集目标"（因为登录界面窗口被拒绝了）。
    /// </summary>
    private static void TrySimulateFlags(LinkSessionRunner runner)
    {
        string dir = OptionsStore.ConfigDirectory;

        bool blank = File.Exists(Path.Combine(dir, "simulate-blank.flag"));
        bool nonSecure = File.Exists(Path.Combine(dir, "simulate-nonsecure.flag"));

        if (blank != runner.SimulateBlankCapture)
        {
            runner.SimulateBlankCapture = blank;
            Log($"调试: 「假装屏幕采集全黑」已{(blank ? "开启" : "关闭")}");
        }
        if (nonSecure != runner.SimulateNonSecureDesktop)
        {
            runner.SimulateNonSecureDesktop = nonSecure;
            Log($"调试: 「假装不在安全桌面上」已{(nonSecure ? "开启" : "关闭")}");
        }
    }

    /// <summary>把代理当前的健康状态和显示拓扑写入 agent-health.txt。</summary>
    private static void WriteAgentHealth(LinkSessionRunner runner)
    {
        var size = runner.VideoSize;
        var disp = ReadDisplayInfo();
        var topo = DisplayTopologyManager.GetStatus();
        SessionCatalog.WriteHealth(
            GetCurrentSessionId(),
            runner.FramesSent > 0,
            runner.FramesSent > 0 ? "" : "尚未采到任何画面",
            fps: runner.MeasuredFps,
            width: size.Width,
            height: size.Height,
            encoder: runner.EncoderName,
            framesSent: runner.FramesSent,
            deviceName: runner.TabletDisplayName,
            onSecureDesktop: ScreenLink.Windows.Core.Capture.ScreenCapture.IsOnSecureDesktop(),
            hidAvailable: runner.IsHidAvailable,
            injectionTried: runner.InputInjectionTried,
            injectionWorks: runner.InputInjectionWorks,
            transport: runner.ActiveTransport,
            displayMode: disp.Mode,
            displayModes: disp.Modes,
            encoderHardware: runner.EncoderIsHardware,
            linkConnected: runner.IsLinkConnected,
            // ⚠️ 平板端「手动退出」时，断线类别用它（2026-12-30）——
            //    界面据此提示"平板端已退出投屏，请重新打开 App"，
            //    否则用户只看到"连不上"，完全不知道原因。
            disconnectKind: runner.TabletQuitRequested
                ? "TabletQuit"
                : runner.LastDisconnectKind.ToString(),
            disconnectReason: runner.TabletQuitRequested
                ? "平板端已退出投屏（平板上点了「完全退出」或返回键到底）"
                : runner.LastDisconnectReason,
            peers: runner.BroadcastPeers,
            broadcastMode: runner.BroadcastMode,
            receiveDirectory: FileTransferChannel.ReceiveDirectory,
            displays: _agentDisplays,
            displayTopology: topo.Mode.ToString(),
            hasVirtualDisplay: topo.HasVirtualDisplayDriver,
            hasInactiveDisplay: topo.HasInactiveDisplay,
            virtualDisplayName: topo.VirtualDisplayName);
    }

    /// <summary>
    /// 处理 Windows 界面写下来的「重新扫描显示器」请求。
    ///
    /// 界面自己枚举不到代理会话的屏（P1），所以它只能写个 flag 请代理来做。
    /// 代理做完会：①把新列表推给平板（协议 DisplayList）；
    /// ②通过 DisplaysChanged 事件更新缓存，下一轮健康上报就把新列表带给界面。
    /// </summary>
    private static async Task<bool> TryRescanDisplays(LinkSessionRunner runner)
    {
        string flag = Path.Combine(OptionsStore.ConfigDirectory, "rescan-displays.flag");
        try
        {
            if (!File.Exists(flag)) return false;
            File.Delete(flag);        // 一次性请求，先删再干（干失败了也不重复触发）
            Log("收到界面请求：重新扫描显示器");
            // ⚠️ 以前是 .GetAwaiter().GetResult()：现在跑在无线程上下文的轮询线程上不死锁，
            //    但只要哪天有人从 UI 线程调到这儿就会卡死；改成 await 不花任何代价。
            await runner.RefreshDisplaysAsync();
            return true;
        }
        catch (Exception ex)
        {
            Log($"处理扫描显示器请求失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 处理 Windows 界面写下来的「一键切换扩展副屏」请求。
    /// 必须在代理（交互式会话）里执行 <c>SetDisplayConfig(SDC_TOPOLOGY_EXTEND)</c>，
    /// 成功后自动将采集源切到副屏并持久化到 screenlink.json。
    /// </summary>
    private static async Task<bool> TryExtendDisplayAsync(LinkSessionRunner runner, ServiceOptions lastOptions)
    {
        string flag = Path.Combine(OptionsStore.ConfigDirectory, "extend-display.flag");
        try
        {
            if (!File.Exists(flag)) return false;
            File.Delete(flag);
            Log("收到界面请求：一键启用扩展副屏模式");

            // 先按配置把副屏分辨率调好（改分辨率可能要重启虚拟屏设备节点）——
            // 顺序很重要：先定分辨率 → 再切扩展模式 → 最后把采集源指向副屏。
            await ApplySecondaryResolutionAsync(runner, lastOptions);

            var (ok, secondary, detail) = await runner.EnableExtendedSecondaryDisplayAsync();
            if (ok && secondary is not null)
            {
                // 写前先确认密钥是最新的（服务侧可能刚换过密钥）
                RefreshConfigKey();
                string sourceKind = "display";
                OptionsStore.TryUpdate(cfg =>
                    {
                    cfg.Source = "display";
                    cfg.DisplayIndex = secondary.Index;
                    cfg.DisplayName = secondary.DeviceName;
                    cfg.DisplayId = secondary.DeviceId;
                }, out _);
                if (OptionsStore.LastSaveWarning.Length > 0)
                {
                    Log("保存配置失败：" + OptionsStore.LastSaveWarning);
                }

                // 同步更新 lastOptions，避免下一轮 ApplyConfigChanges 重复重建目标
                lastOptions.Source = "display";
                lastOptions.DisplayIndex = secondary.Index;
                lastOptions.DisplayName = secondary.DeviceName;
                lastOptions.DisplayId = secondary.DeviceId;
                Log($"扩展副屏配置已保存：{secondary.DeviceName} ({secondary.Width}×{secondary.Height})");
            }
            else
            {
                Log($"启用扩展副屏未成功：{detail}");
            }
            return true;
        }
        catch (Exception ex)
        {
            Log($"处理扩展副屏请求失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>命令行里有没有这个开关（无值的开关）。</summary>
    private static bool HasArg(string[] args, string name)
    {
        foreach (string a in args)
            if (a == name) return true;
        return false;
    }
    private static string? GetArg(string[] args, string name)    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }

    /// <summary>
    /// 把一批本地文件逐个发到平板，并把进度写进共享状态文件。
    ///
    /// 界面上的进度条 / 历史都来自这里写的 <c>file-transfer.json</c>。
    /// 单个文件失败不影响后面的（用户一次选了 5 个文件，坏了 1 个不该全军覆没）。
    /// </summary>
    private static async Task SendFilesAsync(
        LinkSessionRunner runner,
        FileTransferReporter reporter,
        IReadOnlyList<string> paths,
        Action<string> log,
        string target = "")
    {
        var existing = paths.Where(p => File.Exists(p)).ToList();
        if (existing.Count == 0)
        {
            // Message 留空 —— 界面会用本地化的「文件发送失败」兜底显示
            reporter.EndBatch(false, "");
            log("文件发送: 请求里的文件都不存在");
            return;
        }

        // ⚠️ 发送前先确认链路真的连着。
        //
        // 界面那边也会查一遍（健康文件里的 LinkConnected），但两边的判断
        // 隔了最多 1 秒（代理轮询周期）—— 平板可能刚好在这一秒掉线。
        // 这里再确认一次，避免"把文件发给空气"：文件会被标记成已发，
        // 平板那边其实什么都没收到。
        if (!runner.IsLinkConnected)
        {
            reporter.EndBatch(false, "");
            log("文件发送: 链路未连接，放弃发送");
            return;
        }

        // 同一时刻只允许一个文件传输（协议没有传输 id，两个方向交叉会互相串数据）
        if (runner.FileTransferActive)
        {
            reporter.EndBatch(false, "");
            log("文件发送: 已有传输在进行中，放弃本次发送");
            return;
        }

        reporter.BeginBatch(existing.Count);

        // 目标："" = 主平板，"all" = 所有平板，否则是某台副屏的地址
        List<string> targets = ResolveTargets(runner, target);
        if (targets.Count == 0)
        {
            reporter.EndBatch(false, "");
            log("文件发送: 找不到目标平板");
            return;
        }

        string targetName = target switch
        {
            "all" => $"所有平板（{targets.Count} 台）",
            "" => "主平板",
            _ => target,
        };
        log($"文件发送: 共 {existing.Count} 个文件 -> {targetName}");

        bool allOk = true;
        foreach (string path in existing)
        {
            string name = Path.GetFileName(path);
            long size = 0;
            try { size = new FileInfo(path).Length; } catch { }

            reporter.BeginFile(name, size);
            try
            {
                // 进度回调用 ValueTuple 命名成员，别写成匿名类型（IProgress 是泛型，得对上类型）
                var progress = new Progress<(long Sent, long Total)>(
                    p => reporter.Progress(p.Sent, p.Total));

                // 逐个目标发：同一时刻只允许一个传输（协议没有传输 id），
                // 所以这里是串行的 —— 5 台平板传一个 100MB 的文件要 5 倍时间，
                // 但绝不会把数据搅在一起。
                foreach (string t in targets)
                {
                    await runner.SendFileAsync(path, progress, default, t);
                }

                reporter.FileDone(name, size, path);
                log($"文件发送完成: {name}（{size} 字节）");
            }
            catch (Exception ex)
            {
                allOk = false;
                // Message 只放异常原文（技术细节），界面标题自己本地化
                reporter.FileFailed(name, ex.Message);
                log($"文件发送失败: {name} -> {ex.Message}");
            }
        }

        // 批次失败的提示**不在 Core 里拼中文**（Core 无多语言，英文界面会露出中文）——
        // 留空 Message，界面用本地化的「发送失败」兜底；具体哪个文件失败看历史列表。
        reporter.EndBatch(allOk, "");
    }

    /// <summary>
    /// 把界面上选的"目标"解析成实际要发的链路 id 列表。
    ///
    /// * ""   → 主平板（一条）
    /// * "all" → 主平板 + 所有已连上的副屏
    /// * 其它  → 那台副屏（地址）
    /// </summary>
    private static List<string> ResolveTargets(LinkSessionRunner runner, string target)
    {
        if (target == "all")
        {
            var list = new List<string> { "" };
            list.AddRange(runner.BroadcastPeers
                .Where(p => p.Connected)
                .Select(p => p.Id));
            return list;
        }

        if (target.Length == 0) return new List<string> { "" };

        // 具体某台副屏：得确认它还连着
        bool exists = runner.BroadcastPeers.Any(p =>
            p.Id == target && p.Connected);
        return exists ? new List<string> { target } : new List<string>();
    }

    /// <summary>
    /// 处理界面发来的「浏览平板文件」请求（列目录 / 下载单个文件）。
    ///
    /// 界面进程不持有链路，所以它只写一个 JSON 请求；这里发协议消息，
    /// 拿到结果后再写一个 JSON 回执。界面每 0.5s 轮询读回执。
    /// </summary>
    private static async Task HandleBrowseAsync(
        LinkSessionRunner runner,
        FileTransferReporter reporter,
        BrowseRequest req,
        Action<string> log)
    {
        var result = new BrowseResult
        {
            Id = req.Id,
            Kind = req.Kind,
            RelPath = req.RelPath,
            Stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        // 发送前先确认链路 —— 没连上就明确回「未连接」，别让界面一直转圈。
        if (!runner.IsLinkConnected)
        {
            result.ErrorCode = "not_connected";
            FileTransferChannel.WriteBrowseResult(result);
            log("浏览平板文件失败: 链路未连接");
            return;
        }

        try
        {
            if (req.Kind == "get")
            {
                await BrowseDownloadAsync(runner, reporter, req, result, log);
            }
            else
            {
                await BrowseListAsync(runner, req, result, log);
            }
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
            result.ErrorCode = "io_error";
            log($"浏览平板文件失败: {ex.Message}");
        }

        result.Stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        FileTransferChannel.WriteBrowseResult(result);
    }

    /// <summary>列平板的某个目录（等平板回 FileListResp）。</summary>
    private static async Task BrowseListAsync(LinkSessionRunner runner, BrowseRequest req,
                                              BrowseResult result, Action<string> log)
    {
        var tcs = new TaskCompletionSource<(List<FileRoot>, List<FileEntry>)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnList(string reqId, string relPath, List<FileRoot> roots,
                    List<FileEntry> entries, string sourceId)
        {
            if (reqId != req.Id) return;   // 不是这次的回复（可能有并发的旧请求）
            tcs.TrySetResult((roots, entries));
        }

        runner.RemoteListReceived += OnList;
        try
        {
            await runner.RequestRemoteListAsync(req.Id, req.RelPath, req.Target);
            var (roots, entries) = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));

            result.Roots = roots.Select(r => new BrowseRootInfo { Id = r.Id, Name = r.Name }).ToList();
            result.Entries = entries.Select(e => new BrowseEntryInfo
            {
                Name = e.Name,
                Size = e.Size,
                IsDir = e.IsDir,
                ModifiedUnixMs = e.ModifiedUnixMs,
            }).ToList();
            log($"浏览平板目录 {req.RelPath}: {result.Entries.Count} 项");
        }
        catch (TimeoutException)
        {
            result.ErrorCode = "timeout";
            log($"浏览平板目录超时: {req.RelPath}");
        }
        finally
        {
            runner.RemoteListReceived -= OnList;
        }
    }

    /// <summary>
    /// 下载平板上的一个文件到本机接收目录。
    ///
    /// 平板会用 FileBegin/Chunk/End 把文件回传（FileBegin 里带同一个 reqId），
    /// 所以这里等的是 <see cref="LinkSessionRunner.FileTransferReceived"/>。
    /// </summary>
    private static async Task BrowseDownloadAsync(LinkSessionRunner runner,
                                                  FileTransferReporter reporter,
                                                  BrowseRequest req, BrowseResult result,
                                                  Action<string> log)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnReceived(string name, long size, string tempPath, string reqId, string sourceId)
        {
            if (reqId != req.Id) return;   // 不是这次请求的回传（别的传输）

            // 落到本机接收目录（和「平板发来的文件」同一个地方，用户好找）
            _ = Task.Run(async () =>
            {
                string? finalPath = null;
                try
                {
                    string recvDir = FileTransferChannel.ReceiveDirectory;
                    Directory.CreateDirectory(recvDir);
                    // ⚠️ 必须净化：对端给的名字可能是 ".."（Path.GetFileName 挡不住，
                    //    会落到接收目录的上一层）、"NUL"（写进空设备 → 磁盘上没文件
                    //    但照样回 Ack）、含控制字符（伪造日志/UI）等。
                    //    实测见 MfTest.exe fname / fname4。
                    finalPath = UniquePath(Path.Combine(recvDir, SafeFileName.Sanitize(name)));
                    try
                    {
                        File.Move(tempPath, finalPath, overwrite: false);
                    }
                    catch (IOException)
                    {
                        File.Copy(tempPath, finalPath, overwrite: false);
                        try { File.Delete(tempPath); } catch { }
                    }

                    long actual = 0;
                    try { actual = new FileInfo(finalPath).Length; } catch { }
                    reporter.RecordIncoming(Path.GetFileName(finalPath), actual, finalPath);
                    log($"已下载平板文件: {finalPath}（{actual} 字节）");

                    // 回 FileAck（带 reqId），平板的发送流程才会收尾。
                    // ⚠️ 必须回给**它自己那条链路**（sourceId）——
                    //    广播模式下有多台平板，回错就等于没回。
                    await runner.SendFileAckAsync(finalPath, reqId, sourceId);
                    tcs.TrySetResult(finalPath);
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    log($"保存下载文件失败: {ex.Message}");
                    tcs.TrySetException(ex);
                }
            });
        }

        runner.FileTransferReceived += OnReceived;
        try
        {
            await runner.RequestRemoteFileAsync(req.Id, req.RelPath, req.Target);
            // 大文件下载得慢，给足时间（5 分钟）
            result.SavedPath = await tcs.Task.WaitAsync(TimeSpan.FromMinutes(5));
        }
        catch (TimeoutException)
        {
            result.ErrorCode = "timeout";
            log($"下载平板文件超时: {req.RelPath}");
        }
        finally
        {
            runner.FileTransferReceived -= OnReceived;
        }
    }

    /// <summary>目标文件已存在时自动加 (1)(2)… —— 别悄悄覆盖用户已有的文件。</summary>
    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? "";
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; i < 1000; i++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return path;
    }


    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint ProcessIdToSessionId(uint pid, out uint sid);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    private static int GetCurrentSessionId()
    {
        uint sid;
        return ProcessIdToSessionId(GetCurrentProcessId(), out sid) == 0 ? -1 : (int)sid;
    }
}
