using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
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

        /// <summary>本地路径（"发到电脑"的记录才有）。</summary>
        public string Path { get; init; } = "";

        /// <summary>
        /// 「打开」按钮是否显示 —— 只有"发到电脑"、**且文件还在**的记录才有。
        /// </summary>
        public Visibility OpenVisibility =>
            Direction == "in" && Path.Length > 0 && File.Exists(Path)
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    /// <summary>平板目录里的一个条目。</summary>
    public sealed class TabletEntry
    {
        /// <summary>相对路径（平板侧用它定位这个文件）。</summary>
        public string RelPath { get; init; } = "";
        public string Name { get; init; } = "";
        public string Icon { get; init; } = "";
        public bool IsDir { get; init; }
        public long Size { get; init; }
        public string SizeText => IsDir ? "" : FormatSize(Size);
    }

    /// <summary>
    /// 一个可选的发送目标（哪块平板）。
    /// </summary>
    public sealed class TargetItem
    {
        /// <summary>目标 id：空 = 主平板；"all" = 所有平板；否则是副屏的地址。</summary>
        public string Id { get; init; } = "";

        /// <summary>给用户看的名字。</summary>
        public string Label { get; init; } = "";

        public override string ToString() => Label;
    }

    private readonly ObservableCollection<QueueItem> _queue = new();
    private readonly ObservableCollection<HistoryRow> _history = new();
    private readonly ObservableCollection<TabletEntry> _tabletEntries = new();

    /// <summary>
    /// 平板上当前浏览的相对路径（"" = 根）。
    ///
    /// ⚠️ 只用相对路径 —— Windows 端不该知道平板的绝对路径
    ///    （Android 11+ 上也读不到绝对路径）。
    /// </summary>
    private string _tabletPath = "";

    /// <summary>当前请求的 id —— 用来判断回来的结果是不是自己这次问的。</summary>
    private string _tabletReqId = "";

    /// <summary>平板上可浏览的根（列根时拿到的）。</summary>
    private readonly List<BrowseRootInfo> _tabletRoots = new();

    /// <summary>上次下载的文件名（用来在界面上提示"正在下载"）。</summary>
    private string _tabletDownloading = "";

    /// <summary>
    /// 当前选中的发送目标 id（空 = 主平板，"all" = 所有平板）。
    /// </summary>
    private string _targetId = "";

    /// <summary>
    /// 目标列表上次刷新时的签名（变了才重建下拉框，免得每 500ms 重建）。
    /// null = 还没建过。
    /// </summary>
    private string? _targetSignature;

    private DispatcherTimer? _timer;

    /// <summary>上一次看到的「一批结束」状态，避免重复弹提示。</summary>
    private string _lastBatchState = "";

    public FileTransferWindow()
    {
        InitializeComponent();

        QueueList.ItemsSource = _queue;
        HistoryList.ItemsSource = _history;
        TabletList.ItemsSource = _tabletEntries;

        _queue.CollectionChanged += (_, _) => UpdateQueueUi();
        UpdateQueueUi();

        // 拖放
        DropZone.DragOver += OnDropZoneDragOver;
        DropZone.Drop += OnDropZoneDrop;

        // 底部那句用法提示（切语言时会重刷）
        if (HistoryHint is not null) HistoryHint.Text = Loc.Get("Files_History_Hint");

        Loc.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) => StopPolling();

        Loaded += (_, _) =>
        {
            StartPolling();
            RefreshFromStatus();
            RefreshLinkStatus();
            // 一进来就列一次平板的根目录
            RequestTabletList();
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

    private void OnTick(object? sender, EventArgs e)
    {
        RefreshFromStatus();
        RefreshLinkStatus();
        RefreshTargets();
        RefreshTabletResult();
        RefreshReceivePath();

        // 每 30 秒清一次过期文件（代理被杀 / 窗口先关了 → 会留下孤儿文件）
        long now = Environment.TickCount64;
        if (now - _lastCleanupAt > 30_000)
        {
            _lastCleanupAt = now;
            try { FileTransferChannel.CleanupBrowseFiles(TimeSpan.FromMinutes(5)); }
            catch (Exception ex) { Debug.WriteLine("清理浏览临时文件失败: " + ex.Message); }
        }
    }

    /// <summary>
    /// 刷新「接收目录」那一行的路径和文件数。
    ///
    /// ⚠️ 路径**必须用代理报上来的**（健康文件里的 ReceiveDirectory），
    ///    不能让界面自己算 —— 代理跑在 SYSTEM 身份下，
    ///    它那边的 UserProfile 是 systemprofile，界面这边是登录用户：
    ///    两边算的不一样，「打开接收目录」就会打开一个空目录。
    /// </summary>
    private void RefreshReceivePath()
    {
        string path = SessionCatalog.ReadHealth()?.ReceiveDirectory ?? "";
        if (path.Length == 0) path = FileTransferChannel.ReceiveDirectory;
        if (ReceiveDirText.Text != path) ReceiveDirText.Text = path;

        // 文件数：直接数目录（界面进程有读权限）。
        // 显示出来是为了让人知道"到底有没有东西收到"——
        // 空目录配一个"打开文件夹"按钮，用户只会以为功能坏了。
        int count = 0;
        try
        {
            if (Directory.Exists(path))
                count = Directory.GetFiles(path).Length;
        }
        catch { /* 读不到就当 0 */ }

        ReceiveCountText.Text = count > 0
            ? Loc.Get("Files_Receive_Count", count)
            : Loc.Get("Files_Receive_Empty");
    }

    /// <summary>上次清理过期浏览文件的时间。</summary>
    private long _lastCleanupAt = Environment.TickCount64;

    // ---------------- 链路状态 ----------------

    /// <summary>
    /// 显示"当前有没有连上平板"。
    ///
    /// 数据来自代理写的健康文件（agent-health.txt）——
    /// 界面进程不持有链路，只能这样看。
    /// </summary>
    private void RefreshLinkStatus()
    {
        var health = SessionCatalog.ReadHealth();
        bool connected = health?.LinkConnected == true;

        LinkDot.Fill = new System.Windows.Media.SolidColorBrush(
            connected
                ? System.Windows.Media.Color.FromRgb(0x4C, 0xC2, 0x7A)
                : System.Windows.Media.Color.FromRgb(0x61, 0x68, 0x7A));

        string name = health?.DeviceName ?? "";
        LinkStatusText.Text = connected
            ? (name.Length > 0 ? Loc.Get("Files_Link_Connected", name) : Loc.Get("Files_Link_ConnectedAnon"))
            : Loc.Get("Files_Link_Disconnected");
    }

    // ---------------- 发送目标（哪块平板） ----------------

    /// <summary>
    /// 刷新「发给谁」的下拉框。
    ///
    /// 目标来自代理写的健康文件（Peers 列表）—— 界面进程不持有链路，
    /// 只能这样看。列表没变就不重建（每 500ms 重建会把用户的选择冲掉）。
    /// </summary>
    private void RefreshTargets()
    {
        if (TargetCombo is null) return;

        var health = SessionCatalog.ReadHealth();
        var peers = health?.Peers ?? new List<ScreenLink.Windows.Core.Transport.PeerInfo>();

        // ⚠️ 签名必须把**主平板的名字**也算进去，而且不能拿空串当"初始值" ——
        //    没有副屏时签名就是空串，跟初值一样 → 永远提前 return →
        //    下拉框一直是空的（用户看到"发给"后面什么都没有）。
        //    所以用 null 当"还没建过"的标记。
        string signature = (health?.DeviceName ?? "") + "|" +
            string.Join("|", peers.Select(p => p.Id + ":" + p.Name + ":" + p.Connected));
        if (_targetSignature is not null && signature == _targetSignature) return;
        _targetSignature = signature;

        string prev = _targetId;

        TargetCombo.Items.Clear();
        string mainName = health?.DeviceName ?? "";
        TargetCombo.Items.Add(new TargetItem
        {
            Id = "",
            Label = mainName.Length > 0
                ? Loc.Get("Files_Target_PrimaryNamed", mainName)
                : Loc.Get("Files_Target_Primary"),
        });

        foreach (var p in peers)
        {
            TargetCombo.Items.Add(new TargetItem
            {
                Id = p.Id,
                Label = Loc.Get("Files_Target_Peer", p.Name.Length > 0 ? p.Name : p.Address,
                                p.Connected ? "" : Loc.Get("Files_Target_Offline")),
            });
        }

        // 广播模式下「发给所有」才有意义
        if (peers.Count > 0)
        {
            TargetCombo.Items.Add(new TargetItem
            {
                Id = "all",
                Label = Loc.Get("Files_Target_All"),
            });
        }

        // 尽量保住用户原来的选择
        int idx = TargetCombo.Items.Cast<TargetItem>()
            .ToList().FindIndex(t => t.Id == prev);
        TargetCombo.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private void OnTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TargetCombo?.SelectedItem is TargetItem item) _targetId = item.Id;
        UpdateTargetHint();
    }

    private void UpdateTargetHint()
    {
        if (TargetHint is null) return;
        TargetHint.Text = _targetId switch
        {
            "all" => Loc.Get("Files_Target_AllHint"),
            "" => Loc.Get("Files_Target_PrimaryHint"),
            _ => Loc.Get("Files_Target_PeerHint"),
        };
    }

    /// <summary>浏览用哪台平板：选了具体副屏就用它，否则用主平板。</summary>
    private string BrowseTargetId => _targetId == "all" ? "" : _targetId;

    // ---------------- 浏览平板文件 ----------------

    /// <summary>列平板的当前目录。</summary>
    private void RequestTabletList()
    {
        _tabletReqId = FileTransferChannel.RequestBrowseList(_tabletPath, BrowseTargetId);
        TabletEmpty.Text = Loc.Get("Files_Tablet_Hint");
        TabletEmpty.Visibility = Visibility.Visible;
    }

    /// <summary>读浏览结果（代理处理完会写同名文件，读完即删）。</summary>
    private void RefreshTabletResult()
    {
        if (_tabletReqId.Length == 0) return;

        var res = FileTransferChannel.ReadBrowseResult(_tabletReqId);
        if (res is null) return;
        FileTransferChannel.ClearBrowseResult(_tabletReqId);

        if (res.Kind == "get")
        {
            if (res.ErrorCode.Length > 0)
            {
                TabletEmpty.Text = TabletErrorText(res.ErrorCode);
                TabletEmpty.Visibility = Visibility.Visible;
            }
            else if (res.SavedPath.Length > 0)
            {
                TabletEmpty.Text = Loc.Get("Files_Tablet_Downloaded", res.SavedPath);
                TabletEmpty.Visibility = Visibility.Visible;
                _tabletReqId = "";
            }
            else if (_tabletDownloading.Length > 0)
            {
                // 还没落盘（代理正在搬）—— 保持"正在下载"的提示
                TabletEmpty.Text = Loc.Get("Files_Tablet_Downloading", _tabletDownloading);
                TabletEmpty.Visibility = Visibility.Visible;
            }
            _tabletDownloading = "";
            return;
        }

        // 列目录
        if (res.ErrorCode.Length > 0)
        {
            TabletEmpty.Text = TabletErrorText(res.ErrorCode);
            TabletEmpty.Visibility = Visibility.Visible;
            _tabletEntries.Clear();
            _tabletReqId = "";
            return;
        }

        _tabletRoots.Clear();
        _tabletRoots.AddRange(res.Roots);

        _tabletEntries.Clear();

        // ⚠️ 根目录这一层要显示**可浏览的根**（"接收目录" / "手机上的文件夹"），
        //    不然用户看到的就是一个空列表 —— 平板返回的 entries 在根层是空的
        //    （根不是某个目录的内容），根在 Roots 里。
        //    之前漏了这一段，PC 端根本点不进任何目录（浏览功能等于没法用）。
        if (_tabletPath.Length == 0)
        {
            foreach (var r in res.Roots)
            {
                _tabletEntries.Add(new TabletEntry
                {
                    RelPath = r.Id,
                    Name = r.Name,
                    Icon = "📁",
                    IsDir = true,
                });
            }
        }

        foreach (var e in res.Entries)
        {
            _tabletEntries.Add(new TabletEntry
            {
                RelPath = JoinRel(_tabletPath, e.Name),
                Name = e.Name,
                Icon = e.IsDir ? "📁" : "📄",
                IsDir = e.IsDir,
                Size = e.Size,
            });
        }

        TabletEmpty.Visibility = _tabletEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_tabletEntries.Count == 0)
        {
            // 根层空 = 平板一个根都没给（旧版 App 只有 recv，新版正常情况下
            // 至少有「全部文件」和「接收目录」）。说清楚缺什么，别只写"空的"。
            TabletEmpty.Text = _tabletPath.Length == 0
                ? Loc.Get("Files_Tablet_NoRoots")
                : Loc.Get("Files_Tablet_Empty");
        }

        UpdateTabletPathText();
        _tabletReqId = "";
    }

    private string TabletErrorText(string code) => code switch
    {
        "not_connected" => Loc.Get("Files_Tablet_NotConnected"),
        "timeout" => Loc.Get("Files_Tablet_Timeout"),
        _ => Loc.Get("Files_Tablet_Error"),
    };

    private void UpdateTabletPathText()
    {
        // 在根层时「上一级」没意义（不能再往上了）—— 置灰，
        // 别让用户点了发现什么也没发生。
        if (BtnTabletUp is not null) BtnTabletUp.IsEnabled = _tabletPath.Length > 0;

        // 相对路径的第一段是「根 id」（recv / saf），显示成根的名字更好看，
        // 后面的段就是普通的目录名。
        var segs = _tabletPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var parts = new List<string>();

        if (segs.Length > 0)
        {
            var root = _tabletRoots.FirstOrDefault(r => r.Id == segs[0]);
            parts.Add(root?.Name ?? Loc.Get("Files_Tablet_Root"));
            for (int i = 1; i < segs.Length; i++) parts.Add(segs[i]);
        }
        else
        {
            parts.Add(Loc.Get("Files_Tablet_Root"));
        }

        TabletPathText.Text = string.Join(" / ", parts);
    }

    private static string JoinRel(string parent, string name)
        => parent.Length == 0 ? name : parent.TrimEnd('/') + "/" + name;

    private void OnTabletUpClick(object sender, RoutedEventArgs e)
    {
        // 相对路径一层层往上退；到根了就停在根
        int idx = _tabletPath.LastIndexOf('/');
        _tabletPath = idx <= 0 ? "" : _tabletPath[..idx];
        RequestTabletList();
    }

    private void OnTabletRefreshClick(object sender, RoutedEventArgs e) => RequestTabletList();

    private void OnTabletItemClick(object sender, RoutedEventArgs e)
    {
        // 行是 Button，数据项在 Tag 里
        if (sender is FrameworkElement fe && fe.Tag is TabletEntry entry)
        {
            if (entry.IsDir)
            {
                _tabletPath = entry.RelPath;
                RequestTabletList();
            }
            else
            {
                _tabletReqId = FileTransferChannel.RequestBrowseDownload(entry.RelPath, BrowseTargetId);
                _tabletDownloading = entry.Name;
                TabletEmpty.Text = Loc.Get("Files_Tablet_Downloading", entry.Name);
                TabletEmpty.Visibility = Visibility.Visible;
            }
        }
    }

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
        // 先算个便宜的签名，内容没变就**什么都不做** ——
        // 每 500ms 重建一遍行还要挨个 File.Exists（100 条 = 每秒 200 次 stat）太浪费。
        string sig = string.Join("|", st.History.Select(r =>
            r.Direction + ":" + r.Name + ":" + r.Size + ":" + r.Path + ":" + r.At + ":" + r.Ok));
        if (sig == _historySignature) return;
        _historySignature = sig;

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
                Path = r.Direction == "in" ? r.Path : "",
            });
        }

        _history.Clear();
        foreach (var r in rows) _history.Add(r);
        HistoryEmpty.Visibility = _history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>历史记录上次的内容签名（变了才重建）。</summary>
    private string? _historySignature;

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

    /// <summary>
    /// 发送前**先确认链路已连接**。
    ///
    /// 为什么必须先确认：请求是写进 %ProgramData% 交给后台代理的，
    /// 代理每秒轮询一次 —— 平板没连上时它也会把文件"发"出去（发不出去），
    /// 用户看到的只是进度条停在 0%，然后几秒后弹一句"发送失败"，
    /// 完全不知道是"没连上"造成的。
    /// 现在没连上就直接告诉用户，不让请求进队列。
    /// </summary>
    private bool EnsureLinkConnected()
    {
        var health = SessionCatalog.ReadHealth();
        if (health?.LinkConnected == true) return true;

        MessageBox.Show(this,
            Loc.Get("Files_Tablet_NotConnected"),
            Loc.Get("Files_Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private void OnSendClick(object sender, RoutedEventArgs e)
    {
        if (_queue.Count == 0) return;
        if (!EnsureLinkConnected()) return;

        var paths = _queue.Select(x => x.Path).ToList();
        try
        {
            FileTransferChannel.RequestSend(paths, _targetId);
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
        // 用代理报上来的目录（见 RefreshReceivePath 的注释）
        string dir = SessionCatalog.ReadHealth()?.ReceiveDirectory ?? "";
        if (dir.Length == 0) dir = FileTransferChannel.ReceiveDirectory;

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

    /// <summary>历史记录里的「打开」：用默认程序打开那个文件。</summary>
    private void OnOpenHistoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: HistoryRow row } && row.Path.Length > 0)
            OpenLocalFile(row.Path);
    }

    /// <summary>双击历史记录：同样是打开文件（只对"发到电脑"的记录有效）。</summary>
    private void OnHistoryRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: HistoryRow row } ||
            row.Direction != "in" || row.Path.Length == 0)
            return;

        // 行现在是 Button（可聚焦、可 Invoke），但仍然没有"双击"这个语义 ——
        // 自己按两次点击的时间间隔判断（400ms 是系统默认值）。
        long now = Environment.TickCount64;
        if (now - _lastHistoryClick < 400)
        {
            _lastHistoryClick = 0;
            OpenLocalFile(row.Path);
            e.Handled = true;
        }
        else
        {
            _lastHistoryClick = now;
        }
    }

    /// <summary>上一次点击历史记录的时刻（用来判断双击）。</summary>
    private long _lastHistoryClick;

    /// <summary>
    /// 打开一个本地文件。
    ///
    /// 先用 explorer `/select,` —— 它会打开资源管理器并**选中这个文件**：
    /// 比直接启动文件更好，因为用户能顺便看到同目录还有什么、
    /// 以及文件的确切位置（这正是"收到的东西在哪"的问题）。
    /// 直接启动失败（没有关联程序）时再退回"打开所在文件夹"。
    /// </summary>
    private void OpenLocalFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                MessageBox.Show(this, Loc.Get("Files_Open_Missing", path), Loc.Get("Files_Title"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine("打开文件失败: " + ex.Message);
            // explorer /select 偶尔会被当成"用 explorer 打开这个文件"而报错 ——
            // 退一步：直接打开所在文件夹。
            try
            {
                string dir = Path.GetDirectoryName(path) ?? "";
                if (dir.Length > 0)
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
            catch { }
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

            // 浏览区：路径里的根名字、错误提示都是本地化的
            UpdateTabletPathText();
            RefreshLinkStatus();
            RefreshReceivePath();
            if (_tabletEntries.Count == 0)
                TabletEmpty.Text = Loc.Get("Files_Tablet_Empty");

            // 底部那句用法提示
            if (HistoryHint is not null) HistoryHint.Text = Loc.Get("Files_History_Hint");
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