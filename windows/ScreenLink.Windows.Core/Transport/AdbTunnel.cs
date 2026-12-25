using System.Diagnostics;
using System.Text;

namespace ScreenLink.Windows.Core.Transport;

/// <summary>
/// ADB 隧道管理器。
///
/// 工作方式：
///   1. 找到 adb.exe（优先随程序附带，其次 Android SDK，最后 PATH）；
///   2. 执行 <c>adb devices</c> 列出已连接的设备；
///   3. 对目标设备执行 <c>adb forward tcp:&lt;本地端口&gt; tcp:&lt;设备端口&gt;</c>，
///      建立一条从本机 localhost 到平板 50000 端口的 USB 隧道；
///   4. 本机作为 TCP 客户端连上 <c>127.0.0.1:&lt;本地端口&gt;</c>，
///      流量经 ADB 转发到平板，平板端的 TCP 服务端即可收到连接。
///
/// 这样平板端启动后只要在 50000 端口 listen，Windows 端连上即自动开始推流，
/// 无需平板端做任何额外操作。
/// </summary>
public sealed class AdbTunnel : IDisposable
{
    /// <summary>平板端固定监听的端口（与 docs/PROTOCOL.md 一致）。</summary>
    public const int DevicePort = 50000;

    private readonly string _adbPath;
    private readonly List<string> _forwardedPorts = new();
    private bool _disposed;

    /// <summary>已建立的隧道信息。</summary>
    public sealed record TunnelInfo(string Serial, int LocalPort);

    /// <summary>在 ADB 上建立的转发（本地端口 → 设备端口）。</summary>
    public IReadOnlyList<TunnelInfo> ActiveTunnels => _forwardedPorts
        // ⚠️ 同 Dispose()：serial 可能带冒号（"192.168.1.5:5555"），
        //    必须用 LastIndexOf 切分，否则取到的是 serial 里的那一段。
        //    而且 int.Parse 遇到脏数据会抛 —— 用 TryParse 静默跳过。
        .Select(p =>
        {
            int sep = p.LastIndexOf(':');
            string serial = sep > 0 ? p[..sep] : "";
            int port = 0;
            if (sep <= 0 || !int.TryParse(p.AsSpan(sep + 1), out port)) port = 0;
            return new TunnelInfo(serial, port);
        })
        .ToList();

    public AdbTunnel(string? adbPath = null)
    {
        _adbPath = adbPath ?? FindAdb() ?? throw new FileNotFoundException(
            "找不到 adb.exe。请安装 Android SDK Platform-Tools，或把 adb.exe 放到程序目录的 tools\\platform-tools\\ 下。");
    }

    /// <summary>adb.exe 的完整路径。</summary>
    public string AdbPath => _adbPath;

    /// <summary>
    /// 查找 adb.exe。查找顺序：
    ///   1. 环境变量 SCREENLINK_ADB 指定的路径；
    ///   2. 程序目录下的 tools\platform-tools\adb.exe（随程序附带）；
    ///   3. 上溯若干层找项目内的 tools\platform-tools\adb.exe（开发期）；
    ///   4. ANDROID_HOME / ANDROID_SDK_ROOT 下的 platform-tools；
    ///   5. PATH 中的 adb.exe。
    /// </summary>
    public static string? FindAdb()
    {
        string exeName = "adb.exe";

        string? env = Environment.GetEnvironmentVariable("SCREENLINK_ADB");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;

        string appDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(appDir, "tools", "platform-tools", exeName),
            Path.Combine(appDir, "platform-tools", exeName),
        };

        // 开发期：从程序目录上溯查找项目根的 tools\platform-tools
        var dir = new DirectoryInfo(appDir);
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, "tools", "platform-tools", exeName));
            dir = dir.Parent;
        }

        foreach (string varName in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            string? root = Environment.GetEnvironmentVariable(varName);
            if (!string.IsNullOrEmpty(root))
                candidates.Add(Path.Combine(root, "platform-tools", exeName));
        }

        foreach (string c in candidates)
            if (File.Exists(c)) return Path.GetFullPath(c);

        // PATH
        string? pathVar = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathVar))
        {
            foreach (string p in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string full = Path.Combine(p.Trim(), exeName);
                    if (File.Exists(full)) return Path.GetFullPath(full);
                }
                catch { /* 忽略非法 PATH 项 */ }
            }
        }

        return null;
    }

    /// <summary>
    /// 列出已连接的设备（只返回状态为 device 的，排除 unauthorized/offline）。
    /// </summary>
    public async Task<List<string>> ListDevicesAsync()
    {
        var devices = new List<string>();
        (int exitCode, string stdout, string stderr) = await RunAdbAsync("devices", "-l");
        if (exitCode != 0) return devices;

        foreach (string line in stdout.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)) continue;
            if (trimmed.StartsWith("*")) continue; // adb server 启动提示

            string[] parts = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            string serial = parts[0];
            string state = parts[1];
            if (!state.Equals("device", StringComparison.OrdinalIgnoreCase)) continue;
            devices.Add(serial);
        }

        return devices;
    }

    /// <summary>
    /// 列出已连接的设备，**带上人看得懂的名称**。
    ///
    /// 为什么需要：<c>adb devices</c> 只给序列号（"30481af8"），
    /// 一台机器上插了两台平板就分不清是哪台。要看名字得问设备自己：
    ///
    /// | 来源 | 例子 | 说明 |
    /// |---|---|---|
    /// | `settings get global device_name` | "小米平板 6S Pro" | 用户在系统里改过的设备名（最准） |
    /// | `getprop ro.product.marketname` | "Xiaomi Pad 6S Pro 12.4" | 出厂商品名（MIUI 上一般和上面一致） |
    /// | `getprop ro.product.model` | "24018RPACC" | 型号代码（最差，但总比序列号强） |
    ///
    /// 三个属性用**一次** adb shell 拿完（一次往返，别慢吞吞地查三次）。
    /// </summary>
    public async Task<List<AdbDeviceInfo>> ListDevicesWithNamesAsync()
    {
        var result = new List<AdbDeviceInfo>();
        List<string> serials = await ListDevicesAsync();
        if (serials.Count == 0) return result;

        foreach (string serial in serials)
        {
            var info = new AdbDeviceInfo { Serial = serial };

            try
            {
                // 一次 shell 拿三个值：用 ; 分隔，输出三行
                (int exitCode, string stdout, _) = await RunAdbAsync(
                    "-s", serial, "shell",
                    "getprop ro.product.marketname; getprop ro.product.model; settings get global device_name");

                if (exitCode == 0)
                {
                    string[] lines = stdout.Split('\n');
                    string market = lines.Length > 0 ? lines[0].Trim() : "";
                    string model = lines.Length > 1 ? lines[1].Trim() : "";
                    string userName = lines.Length > 2 ? lines[2].Trim() : "";

                    if (userName.Equals("null", StringComparison.OrdinalIgnoreCase)) userName = "";
                    if (market.Equals("null", StringComparison.OrdinalIgnoreCase)) market = "";

                    info.Model = model;
                    info.MarketName = market;
                    info.UserName = userName;
                }
            }
            catch
            {
                // 查不到名字不影响用 —— 退回显示序列号
            }

            result.Add(info);
        }

        return result;
    }

    /// <summary>
    /// 一个已连接的安卓设备（含可读名称）。
    /// </summary>
    public sealed class AdbDeviceInfo
    {
        /// <summary>adb 序列号（例如 "30481af8"）。</summary>
        public string Serial { get; init; } = "";

        /// <summary>用户在系统里设置的设备名（"设置 → 关于本机 → 设备名称"）。</summary>
        public string UserName { get; set; } = "";

        /// <summary>出厂商品名（ro.product.marketname）。</summary>
        public string MarketName { get; set; } = "";

        /// <summary>型号代码（ro.product.model），例如 "24018RPACC"。</summary>
        public string Model { get; set; } = "";

        /// <summary>
        /// 显示用的名称：用户命名 → 出厂商品名 → 型号 → 序列号。
        /// </summary>
        public string DisplayName
        {
            get
            {
                if (UserName.Length > 0) return UserName;
                if (MarketName.Length > 0) return MarketName;
                if (Model.Length > 0) return Model;
                return Serial;
            }
        }

        /// <summary>副标题：型号 + 序列号（序列号只在需要核对时用）。</summary>
        public string Detail
        {
            get
            {
                var parts = new List<string>();
                if (Model.Length > 0 && Model != DisplayName) parts.Add(Model);
                if (Serial.Length > 0) parts.Add("序列号 " + Serial);
                return string.Join(" · ", parts);
            }
        }
    }

    /// <summary>
    /// 为指定设备建立 TCP 隧道，返回本地端口。
    /// 本地端口取 0 让系统自动分配空闲端口，避免与其它程序冲突。
    /// </summary>
    public async Task<int> CreateForwardAsync(string serial, int devicePort = DevicePort)
    {
        // 先清掉这个设备上**属于我们**的旧转发。
        //
        // 每次 Agent 重启都会新建一条转发，而旧的只在 Agent 正常退出时才会删。
        // Agent 被服务杀掉（会话切换、崩溃）时转发就留下了 —— 实测会攒下好几条僵尸转发
        // （adb forward --list 里能看到 tcp:57434/tcp:57543/... 一堆）。
        // 它们指向同一个设备端口，端口号越堆越多，最终 adb 分配不到端口 → 整个链路建不起来。
        await RemoveStaleForwardsAsync(serial, devicePort);

        // tcp:0 表示由 adb 分配空闲端口，adb 会把实际端口打印到 stdout
        (int exitCode, string stdout, string stderr) = await RunAdbAsync("-s", serial, "forward", "tcp:0", $"tcp:{devicePort}");
        if (exitCode != 0)
            throw new IOException($"adb forward 失败: {stderr.Trim()}");

        int localPort = ParseForwardedPort(stdout);
        if (localPort <= 0)
            throw new IOException($"无法解析 adb forward 分配的本地端口，输出: '{stdout.Trim()}'");

        _forwardedPorts.Add($"{serial}:{localPort}");
        return localPort;
    }

    /// <summary>
    /// 清理某个设备上指向同一设备端口的**僵尸转发**（Agent 被强杀时留下的）。
    ///
    /// 只删"同一 serial + 同一 remote 端口"的，别的设备/别的端口不动。
    /// </summary>
    public async Task RemoveStaleForwardsAsync(string serial, int devicePort = DevicePort)
    {
        try
        {
            (int exitCode, string stdout, _) = await RunAdbAsync("forward", "--list");
            if (exitCode != 0) return;

            string remote = $"tcp:{devicePort}";
            foreach (string line in stdout.Split('\n'))
            {
                string t = line.Trim();
                if (t.Length == 0) continue;

                // 格式：<serial> <local> <remote>
                string[] parts = t.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) continue;
                if (!parts[0].Equals(serial, StringComparison.OrdinalIgnoreCase)) continue;
                if (!parts[2].Equals(remote, StringComparison.OrdinalIgnoreCase)) continue;

                await RunAdbAsync("forward", "--remove", parts[1]);
            }
        }
        catch { /* 清理失败不影响建隧道 */ }
    }

    /// <summary>从 adb 输出中解析被分配的本地端口。</summary>
    private static int ParseForwardedPort(string stdout)
    {
        foreach (string line in stdout.Split('\n'))
        {
            string t = line.Trim();
            if (t.Length == 0) continue;
            if (int.TryParse(t, out int port) && port > 0) return port;
        }
        return 0;
    }

    /// <summary>移除某个本地端口的转发。</summary>
    public async Task RemoveForwardAsync(int localPort)
    {
        await RunAdbAsync("forward", "--remove", $"tcp:{localPort}");
        _forwardedPorts.RemoveAll(p => p.EndsWith($":{localPort}", StringComparison.Ordinal));
    }

    /// <summary>
    /// 清掉平板端的「用户手动退出」标记。
    ///
    /// 场景：用户拔了 USB 再插上 —— 这是"我又要看投屏了"的明确信号，
    /// 比之前的退出请求更重要，所以清掉标记、恢复自动拉起。
    /// </summary>
    public async Task ClearAndroidQuitMarkerAsync(string serial)
    {
        const string path = "/sdcard/Android/data/com.screenlink.android/files/quit.flag";
        try
        {
            await RunAdbAsync("-s", serial, "shell", "rm", "-f", path);
        }
        catch
        {
            // 删不掉也没关系：标记有有效期，而且用户手动打开 App 时也会清
        }
    }

    /// <summary>
    /// 启动平板端的 ScreenLink 应用（如果没在运行）。
    /// 这样用户插上 USB 就能全自动完成连接。
    /// </summary>
    public async Task<bool> LaunchAndroidAppAsync(string serial, string packageName = "com.screenlink.android",
                                string activityName = "com.screenlink.android.MainActivity")
    {
        (int exitCode, string stdout, string stderr) =
            await RunAdbAsync("-s", serial, "shell", "am", "start", "-n", $"{packageName}/{activityName}");
        if (exitCode != 0)
        {
            // 应用可能已在运行，或包名不同；这不算致命错误。
            // ⚠️ 别用 Console.WriteLine —— Agent 是 WinExe、Service 是 Windows 服务，都没有控制台，
            //    这条诊断在生产环境会彻底消失。
            Log?.Invoke($"[ADB] 启动应用返回非零: {stderr.Trim()}");
            return false;
        }
        return true;
    }

    /// <summary>ADB 层的诊断日志（由调用方转发到自己的日志通道）。</summary>
    public event Action<string>? Log;

    /// <summary>
    /// 平板上的 App 是不是被用户**手动退出**了？
    ///
    /// 背景：Windows 端每次重连前都会 `am start` 拉起平板 App（"插上就自动投屏"）。
    /// 但用户在平板上点了「完全退出」之后，这会把 App 又拉起来 —— 用户很烦。
    ///
    /// 所以退出时平板会在自己的外部专属目录写一个带时间戳的标记文件，
    /// 这里在拉起之前先问一句。标记过期（默认 6 小时）就当没有，
    /// 免得用户清了应用数据之后永远拉不起来。
    /// </summary>
    /// <param name="serial">设备序列号。</param>
    /// <param name="validMs">标记有效期（毫秒）。</param>
    public async Task<bool> IsAndroidAppQuitRequestedAsync(string serial, long validMs = 6L * 60 * 60 * 1000)
    {
        const string path = "/sdcard/Android/data/com.screenlink.android/files/quit.flag";

        try
        {
            (int exitCode, string stdout, string _) =
                await RunAdbAsync("-s", serial, "shell", "cat", path);
            if (exitCode != 0) return false;

            string text = stdout.Trim();
            if (!long.TryParse(text, out long ts)) return false;

            long age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts;
            if (age < 0) age = 0;      // 设备时间比本机快
            return age < validMs;
        }
        catch
        {
            return false;   // 读不到就当没有标记，保持原来的"自动拉起"行为
        }
    }

    /// <summary>
    /// 查询平板的原生屏幕分辨率。
    ///
    /// 用于在没有新版本平板端（Ready 消息里没带分辨率）时，
    /// 依然能把推流尺寸调到 1:1 像素，避免画面被平板拉伸发虚。
    /// </summary>
    /// <returns>(宽, 高)；查询失败时返回 (0, 0)。</returns>
    public async Task<(int Width, int Height)> GetScreenSizeAsync(string serial)
    {
        try
        {
            (int exitCode, string stdout, string _) =
                await RunAdbAsync("-s", serial, "shell", "wm", "size");

            if (exitCode != 0) return (0, 0);

            // 输出形如 "Physical size: 2032x3048"（可能还有 "Override size:" 一行）
            foreach (string line in stdout.Split('\n'))
            {
                int idx = line.IndexOf(':');
                if (idx < 0) continue;

                string value = line[(idx + 1)..].Trim();
                int x = value.IndexOf('x');
                if (x <= 0) continue;

                if (int.TryParse(value[..x].Trim(), out int w) &&
                    int.TryParse(value[(x + 1)..].Trim(), out int h) &&
                    w > 0 && h > 0)
                {
                    return (w, h);
                }
            }
        }
        catch { /* 忽略 */ }

        return (0, 0);
    }

    /// <summary>执行 adb 命令并返回退出码与输出。</summary>
    private async Task<(int ExitCode, string StdOut, string StdErr)> RunAdbAsync(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _adbPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);

        // 先确保 adb server 已启动
        EnsureAdbServer();

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            throw new IOException($"启动 adb 失败: {ex.Message}", ex);
        }

        // 异步读取输出，避免管道缓冲满时死锁
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        // 超时保护：adb forward 在设备不存在时会一直等待，必须自行终止。
        if (!proc.WaitForExit(20_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { await proc.WaitForExitAsync(); } catch { }
            return (-1, "", "adb 命令超时（20 秒），设备可能未连接或未授权");
        }

        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        return (proc.ExitCode, stdout, stderr);
    }

    private bool _adbServerChecked;

    private void EnsureAdbServer()
    {
        if (_adbServerChecked) return;
        _adbServerChecked = true;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _adbPath,
                Arguments = "start-server",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi)!;
            proc.WaitForExit(15_000);
        }
        catch { /* 忽略：后续命令会再次尝试启动 server */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (string p in _forwardedPorts.ToList())
        {
            // ⚠️ 必须用 **LastIndexOf(':')** 切，不能用 Split(':')。
            //
            // 存的是 $"{serial}:{localPort}"，而 serial **可能自己带冒号** ——
            // `adb connect` 的网络设备序列号就是 "192.168.1.5:5555" 这种形式。
            // Split(':') 会得到 3 段 → parts.Length == 2 不成立 →
            // **转发永远不会被清理**（僵尸转发，正是 RemoveStaleForwardsAsync
            // 想避免的那种：端口越堆越多，最终 adb 分配不到端口）。
            int sep = p.LastIndexOf(':');
            if (sep > 0 && int.TryParse(p.AsSpan(sep + 1), out int port))
            {
                try { RemoveForwardAsync(port).Wait(5000); } catch { /* 忽略 */ }
            }
        }
        _forwardedPorts.Clear();
    }
}
