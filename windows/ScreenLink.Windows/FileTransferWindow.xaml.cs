using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using ScreenLink.Windows.Core.Configuration;
using ScreenLink.Windows.Localization;

// ⚠️ 本项目 UseWindowsForms=true，System.Windows.Forms 进了隐式 using ——
//    MessageBox / OpenFileDialog / DataFormats / DragDropEffects 全都有两份。
//    这里显式起别名，免得每处都写全名（也防止以后有人手滑用了 WinForms 的弹窗）。
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;

namespace ScreenLink.Windows;

/// <summary>
/// 「文件传递」窗口（托盘右键 → 文件传递）。
///
/// 这个窗口**不持有链路** —— 服务模式下链路在代理进程里（另一个会话）。
/// 它只做三件事：
///   1. 选文件 / 拖文件进队列，点「发送」→ 写 <see cref="FileTransferChannel.RequestPath"/>；
///   2. 每 500ms 读 <see cref="FileTransferChannel.StatusPath"/>，显示进度与历史；
///   3. 「打开接收目录」= 平板发过来的文件（%USERPROFILE%\Downloads\ScreenLink）。
///
/// ⚠️ 界面上所有文案都走 <see cref="Loc"/>：XAML 里用 loc:Loc 标记扩展会自动刷新，
///    代码里赋值的（队列行、历史行）必须在 <see cref="OnLanguageChanged"/> 里重建。
/// </summary>
public partial class FileTransferWindow : Window
{
    /// <summary>队列里的一个文件。</summary>
    public sealed class QueueItem
    {
        public string Path { get; init; } = "";
        public string Name { get; init; } = "";
        public long Size { get; init; }
        public string SizeText => FormatSize(Size);
    }

    /// <summary>历史记录的一行（把模型转成可直接绑定的文字）。</summary>
    public sealed class HistoryRow
    {
        public string Direction { get; init; } = "out";
        public string DirText { get; init; } = "";
        public string Name { get; init; } = "";
        public string SizeText { get; init; } = "";
        public string TimeText { get; init; } = "";
        public bool Ok { get; init; } = true;
    }

    private readonly ObservableCollection<QueueItem> _queue = new();
    private readonly ObservableCollection<HistoryRow> _history = new();

    private DispatcherTimer? _timer;

    /// <summary>上一次看到的「一批结束」状态，避免重复弹提示。</summary>
    private string _lastBatchState = "";

    public FileTransferWindow()
    {
        InitializeComponent();

        QueueList.ItemsSource = _queue;
        HistoryList.ItemsSource = _history;

        _queue.CollectionChanged += (_, _) => UpdateQueueUi();
        UpdateQueueUi();

        ReceivePathText.Text = FileTransferChannel.ReceiveDirectory;

        // 拖放
        DropZone.DragOver += OnDropZoneDragOver;
        DropZone.Drop += OnDropZoneDrop;

        Loc.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) => StopPolling();

        Loaded += (_, _) =>
        {
            StartPolling();
            RefreshFromStatus();
        };
    }

    // ---------------- 轮询 ----------------

    private void StartPolling()
    {
        _timer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick -= OnTick;
        _timer.Tick += OnTick;
        _timer.Start();
    }

    private void StopPolling() => _timer?.Stop();

    private void OnTick(object? sender, EventArgs e) => RefreshFromStatus();

    /// <summary>读一次代理写的状态（进度 + 历史）。</summary>
    private void RefreshFromStatus()
    {
        var st = FileTransferChannel.ReadStatus();
        if (st is null) return;   // 代理没在写（没连上 / 老版本），保持现状

        bool sending = st.State == "sending";
        ProgressCard.Visibility = sending ? Visibility.Visible : Visibility.Collapsed;

        if (sending)
        {
            // 总进度 = 已完成文件数 + 当前文件的百分比
            double filePart = st.CurrentTotalBytes > 0
                ? (double)st.CurrentBytes / st.CurrentTotalBytes
                : 0;
            double overall = st.Total > 0
                ? (st.Done + filePart) / st.Total * 100.0
                : filePart * 100.0;

            ProgressBar.Value = Math.Clamp(overall, 0, 100);
            ProgressPercent.Text = $"{overall:F0}%";
            ProgressTitle.Text = Loc.Get("Files_Progress_Title");
            ProgressDetail.Text = st.CurrentFile.Length > 0
                ? Loc.Get("Files_Progress_File",
                          st.CurrentFile,
                          FormatSize(st.CurrentBytes) + " / " + FormatSize(st.CurrentTotalBytes),
                          $"{st.Done + 1}/{st.Total}")
                : Loc.Get("Files_Progress_Waiting", $"{st.Done}/{st.Total}");
        }

        // 一批刚结束 → 给个结论（Stamp 在 EndBatch 时固定，所以只认一次）
        string batchKey = st.State + "@" + st.Stamp;
        if (st.State is "done" or "failed" && _lastBatchState != batchKey)
        {
            _lastBatchState = batchKey;
            if (st.State == "failed")
            {
                MessageBox.Show(this,
                    string.IsNullOrEmpty(st.Message) ? Loc.Get("Files_Send_Failed") : st.Message,
                    Loc.Get("Files_Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                // 成功就不弹窗打扰，直接把队列清空（用户不会再想发第二遍）
                _queue.Clear();
            }
        }

        RebuildHistory(st);
    }

    private void RebuildHistory(TransferStatus st)
    {
        var rows = new List<HistoryRow>(st.History.Count);
        foreach (var r in st.History)
        {
            rows.Add(new HistoryRow
            {
                Direction = r.Direction,
                DirText = Loc.Get(r.Direction == "in" ? "Files_History_In" : "Files_History_Out"),
                Name = r.Name,
                SizeText = r.Size > 0 ? FormatSize(r.Size) : "",
                TimeText = FormatTime(r.At),
                Ok = r.Ok,
            });
        }

        // 内容没变就别动集合（每 500ms 重建会让滚动条一直跳）
        if (rows.Count == _history.Count &&
            rows.Select(x => x.Name + x.Direction + x.TimeText + x.SizeText + x.Ok)
                .SequenceEqual(_history.Select(x => x.Name + x.Direction + x.TimeText + x.SizeText + x.Ok)))
            return;

        _history.Clear();
        foreach (var r in rows) _history.Add(r);
        HistoryEmpty.Visibility = _history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------- 队列操作 ----------------

    private void OnPickClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.Get("Files_Pick_Title"),
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) == true) AddFiles(dlg.FileNames);
    }

    private void OnClearClick(object sender, RoutedEventArgs e) => _queue.Clear();

    private void OnRemoveItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QueueItem item }) _queue.Remove(item);
    }

    private void OnDropZoneDragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDropZoneDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddFiles(paths);
    }

    /// <summary>把文件加进队列（目录会被展开成里面的文件）。</summary>
    private void AddFiles(IEnumerable<string> paths)
    {
        var added = new List<QueueItem>();
        foreach (string p in paths)
        {
            try
            {
                if (Directory.Exists(p))
                {
                    foreach (string f in Directory.EnumerateFiles(p))
                        added.Add(MakeItem(f));
                }
                else if (File.Exists(p))
                {
                    added.Add(MakeItem(p));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"添加文件失败 {p}: {ex.Message}");
            }
        }

        // 去重（同一个文件拖两次不该发两遍）
        foreach (var item in added)
        {
            if (_queue.Any(q => string.Equals(q.Path, item.Path, StringComparison.OrdinalIgnoreCase)))
                continue;
            _queue.Add(item);
        }
    }

    private static QueueItem MakeItem(string path)
    {
        long size = 0;
        try { size = new FileInfo(path).Length; } catch { }
        return new QueueItem { Path = path, Name = Path.GetFileName(path), Size = size };
    }

    private void UpdateQueueUi()
    {
        bool empty = _queue.Count == 0;
        DropHintText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        QueueCountText.Text = empty ? "" : Loc.Get("Files_Queue_Count", _queue.Count);
        BtnSend.IsEnabled = !empty;
        BtnClear.IsEnabled = !empty;
    }

    // ---------------- 发送 ----------------

    private void OnSendClick(object sender, RoutedEventArgs e)
    {
        if (_queue.Count == 0) return;

        var paths = _queue.Select(x => x.Path).ToList();
        try
        {
            FileTransferChannel.RequestSend(paths);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Loc.Get("Files_Title"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        ProgressCard.Visibility = Visibility.Visible;
        ProgressBar.Value = 0;
        ProgressPercent.Text = "0%";
        ProgressDetail.Text = Loc.Get("Files_Progress_WaitingForAgent");
        _lastBatchState = "";

        // 队列先留着：等状态文件回 "done" 再清空。
        // 代理 1 秒轮询一次，所以这里最多等 1 秒才开始动。
    }

    private void OnOpenReceiveClick(object sender, RoutedEventArgs e)
    {
        string dir = FileTransferChannel.ReceiveDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Loc.Get("Files_Title"),
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ---------------- 多语言 ----------------

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        try
        {
            // XAML 里的 loc:Loc 会自动刷新；这里只补代码里拼的那些
            QueueCountText.Text = _queue.Count == 0 ? "" : Loc.Get("Files_Queue_Count", _queue.Count);

            // 历史行的时间/大小不是本地化文案，但空提示是
            HistoryEmpty.Visibility = _history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            // 进度卡正在显示的话，文案也要换
            if (ProgressCard.Visibility == Visibility.Visible)
                RefreshFromStatus();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("文件传递窗口切换语言失败: " + ex.Message);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Loc.LanguageChanged -= OnLanguageChanged;
        StopPolling();
        base.OnClosed(e);
    }

    // ---------------- 格式化 ----------------

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    private static string FormatTime(long unixMs)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime().ToString("MM-dd HH:mm");
        }
        catch { return ""; }
    }
}