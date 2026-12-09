using ScreenLink.Windows.Core.Configuration;

namespace ScreenLink.Windows.Core.Transport;

/// <summary>
/// 把「文件传递」的进度 / 历史写进 <see cref="FileTransferChannel.StatusPath"/>，
/// 供界面窗口轮询显示。
///
/// 为什么状态要落盘而不是直接给界面：界面进程和代理进程**不在同一个会话**，
/// 进程间没有任何管道 / 共享内存（见 docs/SERVICE-ARCHITECTURE.md）。整个项目
/// 一律用 <c>%ProgramData%\ScreenLink</c> 下的文件通信，这里沿用同一套做法。
///
/// 节流：进度是每 256KB 报一次，1GB 的文件会有 4000 次回调 ——
/// 不能每次都写盘，所以按时间（默认 200ms）合并。
/// </summary>
public sealed class FileTransferReporter
{
    private readonly object _lock = new();
    private readonly TransferStatus _status = new();
    private readonly int _minIntervalMs;

    private long _lastFlush;

    /// <summary>界面多久没读也不影响；这里只是限制自己的写盘频率。</summary>
    public FileTransferReporter(int minIntervalMs = 200)
    {
        _minIntervalMs = minIntervalMs;
        _status.State = "idle";
        _status.Stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // 启动时把上次留下（可能是上个进程写的）的历史读回来，界面上有点像样的记录
        var old = FileTransferChannel.ReadStatus();
        if (old?.History is { Count: > 0 })
            _status.History = old.History;
    }

    /// <summary>开始一批发送（界面点了「发送」）。</summary>
    public void BeginBatch(int total)
    {
        lock (_lock)
        {
            _status.State = "sending";
            _status.Message = "";
            _status.Total = total;
            _status.Done = 0;
            _status.CurrentFile = "";
            _status.CurrentBytes = 0;
            _status.CurrentTotalBytes = 0;
        }
        Flush(force: true);
    }

    /// <summary>开始发某一个文件。</summary>
    public void BeginFile(string name, long totalBytes)
    {
        lock (_lock)
        {
            _status.CurrentFile = name;
            _status.CurrentBytes = 0;
            _status.CurrentTotalBytes = totalBytes;
        }
        Flush(force: true);
    }

    /// <summary>某文件已发字节数（会被按时间节流）。</summary>
    public void Progress(long sent, long total)
    {
        lock (_lock)
        {
            _status.CurrentBytes = sent;
            _status.CurrentTotalBytes = total;
        }
        Flush(force: false);
    }

    /// <summary>一个文件发完（等平板回 Ack 之后再调，才代表真的落地了）。</summary>
    public void FileDone(string name, long size, string path)
    {
        lock (_lock)
        {
            _status.Done++;
            _status.CurrentFile = "";
            _status.CurrentBytes = 0;
            AddRecord(new TransferRecord
            {
                Direction = "out",
                Name = name,
                Size = size,
                Path = path,
                At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Ok = true,
            });
        }
        Flush(force: true);
    }

    /// <summary>一个文件失败。</summary>
    public void FileFailed(string name, string message)
    {
        lock (_lock)
        {
            _status.Message = message;
            AddRecord(new TransferRecord
            {
                Direction = "out",
                Name = name,
                At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Ok = false,
                Message = message,
            });
        }
        Flush(force: true);
    }

    /// <summary>一批结束。</summary>
    public void EndBatch(bool ok, string message = "")
    {
        lock (_lock)
        {
            _status.State = ok ? "done" : "failed";
            _status.Message = message;
            _status.CurrentFile = "";
            _status.CurrentBytes = 0;
            _status.CurrentTotalBytes = 0;
        }
        Flush(force: true);
    }

    /// <summary>平板发过来的文件已落盘（代理侧的 FileTransferReceived 里调）。</summary>
    public void RecordIncoming(string name, long size, string savedPath)
    {
        lock (_lock)
        {
            AddRecord(new TransferRecord
            {
                Direction = "in",
                Name = name,
                Size = size,
                Path = savedPath,
                At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Ok = true,
            });
        }
        Flush(force: true);
    }

    /// <summary>把状态刷到磁盘（<paramref name="force"/> = 忽略节流）。</summary>
    public void Flush(bool force)
    {
        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (!force && now - _lastFlush < _minIntervalMs) return;
            _lastFlush = now;
            _status.Stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            FileTransferChannel.WriteStatus(_status);
        }
    }

    /// <summary>调用方必须已持锁。</summary>
    private void AddRecord(TransferRecord rec)
    {
        _status.History.Insert(0, rec);
        if (_status.History.Count > FileTransferChannel.MaxRecords)
            _status.History.RemoveRange(FileTransferChannel.MaxRecords,
                _status.History.Count - FileTransferChannel.MaxRecords);
    }
}