using System.Text;

namespace ScreenLink.Windows.Core.Diagnostics;

/// <summary>
/// 按天滚动的日志文件写入器（服务 / 代理 / 界面共用）。
///
/// 解决三个历史问题：
///   1. **按天滚动**：旧实现只在进程启动那一刻按日期建一个文件，
///      进程跑一周就一直往那一份里追加 —— 单个文件可以长到几百 MB。
///      现在每次写入前比一下日期，跨天就关掉旧的、开新的。
///   2. **自动淘汰**：启动 / 跨天 / 每 6 小时跑一次
///      <see cref="LogRetention"/>，把过期和超量的历史文件删掉。
///   3. **重复打开**：服务的 <c>ExecuteAsync</c> 和 <c>RunAsync</c> 各调一次
///      `SetupFileLog()`，第二次把第一次的 <see cref="FileStream"/> 直接丢了
///      （没 Dispose）→ 每启动一次丢一个句柄。<see cref="Open"/> 是幂等的。
///
/// 线程安全：<see cref="Write"/> 内部加锁（服务主循环 + 演示窗口线程会并发写）。
/// </summary>
public sealed class LogFileWriter : IDisposable
{
    private readonly string _directory;
    private readonly string _prefix;
    private readonly string[] _purgePrefixes;
    private readonly TimeSpan _maxAge;
    private readonly long _maxTotalBytes;

    private readonly object _lock = new();
    private StreamWriter? _writer;
    private string? _path;
    private DateTime _day;
    private DateTime _lastPurge = DateTime.MinValue;
    private bool _disposed;

    /// <param name="directory">日志目录（可直接用 <see cref="LogPaths.Directory"/>）。</param>
    /// <param name="prefix">文件名前缀，如 <c>agent</c> / <c>screenlink</c> / <c>ui</c>。</param>
    /// <param name="purgePrefixes">一起参与淘汰的其它前缀（默认 = 只淘汰自己的）。</param>
    /// <param name="maxAge">保留天数。</param>
    /// <param name="maxTotalBytes">目录总量上限。</param>
    public LogFileWriter(
        string directory,
        string prefix,
        IEnumerable<string>? purgePrefixes = null,
        TimeSpan? maxAge = null,
        long maxTotalBytes = LogRetention.DefaultMaxTotalBytes)
    {
        _directory = directory;
        _prefix = prefix;
        _purgePrefixes = purgePrefixes is null
            ? new[] { prefix }
            : purgePrefixes.Concat(new[] { prefix }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _maxAge = maxAge ?? TimeSpan.FromDays(LogRetention.DefaultRetentionDays);
        _maxTotalBytes = maxTotalBytes;
    }

    /// <summary>当前正在写的文件（绝对路径）；没打开成功时为 null。</summary>
    public string? CurrentPath
    {
        get { lock (_lock) return _path; }
    }

    /// <summary>打开（或重新打开）当天的文件。可重复调用 —— 已打开就什么都不做。</summary>
    /// <param name="force">true = 强制关掉旧的重开（换目录时用）。</param>
    /// <param name="diagnostics">诊断回调（打开失败时用，**不要**回调到本写入器）。</param>
    public void Open(bool force = false, Action<string>? diagnostics = null)
    {
        lock (_lock)
        {
            if (_disposed) return;

            DateTime today = DateTime.Today;
            if (!force && _writer is not null && today == _day) return;

            CloseInner();

            try
            {
                Directory.CreateDirectory(_directory);
                _day = today;
                _path = Path.Combine(_directory, $"{_prefix}-{today:yyyyMMdd}.log");
                _writer = new StreamWriter(
                    new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                {
                    AutoFlush = true,
                };

                // ⚠️ PurgeInner 会往 _writer 里写淘汰记录（见那里的注释），
                //    所以必须放在 _writer 就绪之后。
                PurgeInner(diagnostics);
            }
            catch (Exception ex)
            {
                _writer = null;
                _path = null;
                diagnostics?.Invoke($"建立日志文件失败: {ex.Message}");
            }
        }
    }

    /// <summary>写一行（自动带换行；跨天会自动滚动）。</summary>
    public void Write(string line)
    {
        lock (_lock)
        {
            if (_disposed) return;

            // 跨天滚动：DateTime.Today 是结构体比较，不分配内存。
            if (DateTime.Today != _day) Open();

            if (_writer is null) return;
            try { _writer.WriteLine(line); }
            catch { /* 写日志绝不能抛 */ }
        }
    }

    /// <summary>关掉文件（进程退出前调用；之后 <see cref="Write"/> 变成空操作）。</summary>
    public void Close()
    {
        lock (_lock)
        {
            _disposed = true;
            CloseInner();
        }
    }

    public void Dispose() => Close();

    private void CloseInner()
    {
        try { _writer?.Flush(); } catch { }
        try { _writer?.Dispose(); } catch { }
        _writer = null;
        _path = null;
    }

    /// <summary>调用方必须已持有 <see cref="_lock"/>。</summary>
    private void PurgeInner(Action<string>? diagnostics)
    {
        // 每 6 小时最多跑一次（目录扫描是 I/O，别每写一行都扫）。
        if (_lastPurge != DateTime.MinValue && DateTime.Now - _lastPurge < TimeSpan.FromHours(6)) return;
        _lastPurge = DateTime.Now;

        try
        {
            LogRetention.Purge(
                _directory,
                _purgePrefixes,
                _maxAge,
                _maxTotalBytes,
                keepPath: _path,
                log: msg =>
                {
                    // 淘汰结果**必须写进日志**：否则用户某天发现"日志少了几份"，
                    // 而日志里一条说明都没有（正是这类"静默删除"最难排查）。
                    // 这里已经持有 _lock 且 _writer 已就绪，直接写即可；
                    // 写不进文件时才退回 diagnostics（避免同一句话记两遍）。
                    bool wrote = false;
                    try { _writer?.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}"); wrote = _writer is not null; }
                    catch { }
                    if (!wrote) diagnostics?.Invoke(msg);
                });
        }
        catch (Exception ex)
        {
            // 淘汰失败不影响写日志
            diagnostics?.Invoke($"日志淘汰失败: {ex.Message}");
        }
    }
}
