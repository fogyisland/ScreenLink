using System.Runtime.InteropServices;

namespace ScreenLink.Windows.Core.Capture;

/// <summary>
/// Windows 显示拓扑类型（对应 Win+P 的四种模式）。
/// </summary>
public enum DisplayTopologyMode
{
    /// <summary>只检测到单块显示输出。</summary>
    Single = 0,

    /// <summary>仅电脑屏幕（存在多块显示器但副屏未启用）。</summary>
    InternalOnly = 1,

    /// <summary>复制 / 镜像模式（多块屏显示同一画面，不是独立副屏）。</summary>
    Clone = 2,

    /// <summary>扩展模式（真正的多屏独立副屏，窗口可拖到副屏）。</summary>
    Extend = 3,
}

/// <summary>
/// 当前会话的副屏 / 显示拓扑状态快照。
/// </summary>
public sealed record DisplayTopologyStatus(
    DisplayTopologyMode Mode,
    int AttachedCount,
    int TotalDeviceCount,
    bool HasSecondary,
    bool HasInactiveDisplay,
    bool HasVirtualDisplayDriver,
    string VirtualDisplayName,
    DisplayInfo? SecondaryDisplay);

/// <summary>
/// 扩展副屏拓扑管理器。
///
/// 解决「为什么打开程序后只能镜像主屏、实现不了副屏效果」：
/// <list type="number">
/// <item>
///   Windows 装了第二块屏 / 虚拟显示器驱动（IddCx）后，系统默认可能处于
///   「仅电脑屏幕」或「复制（镜像）」模式 —— 此时 <see cref="ScreenCapture.ListDisplays"/>
///   要么只看到一块已附着屏幕，要么两块屏坐标重合在 (0,0)。
///   通过 Win32 <c>SetDisplayConfig(SDC_TOPOLOGY_EXTEND | SDC_APPLY)</c>
///   可一键把系统切到**扩展模式**（IddCx 虚拟屏也只能由这套 CCD API 点亮，
///   <c>ChangeDisplaySettingsEx</c> 对其返回失败）。
/// </item>
/// <item>
///   探测系统里是否已装虚拟显示器驱动（Virtual Display Driver / Parsec VDD /
///   spacedesk / IddSampleDriver / SudoMaker / Amyuni 等 IddCx 间接显示驱动），
///   让界面能准确告知用户当前是可以「一键扩展副屏」还是「需要先装虚拟显示器驱动」。
/// </item>
/// </list>
/// </summary>
public static class DisplayTopologyManager
{
    // ---- Win32 CCD (Connecting and Configuring Displays) 常量 ----
    private const uint QDC_ALL_PATHS = 0x00000001;
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint QDC_DATABASE_CURRENT = 0x00000004;

    private const uint SDC_TOPOLOGY_INTERNAL = 0x00000001;
    private const uint SDC_TOPOLOGY_CLONE = 0x00000002;
    private const uint SDC_TOPOLOGY_EXTEND = 0x00000004;
    private const uint SDC_TOPOLOGY_EXTERNAL = 0x00000008;
    private const uint SDC_APPLY = 0x00000080;

    private const uint DISPLAYCONFIG_TOPOLOGY_INTERNAL = 0x00000001;
    private const uint DISPLAYCONFIG_TOPOLOGY_CLONE = 0x00000002;
    private const uint DISPLAYCONFIG_TOPOLOGY_EXTEND = 0x00000004;
    private const uint DISPLAYCONFIG_TOPOLOGY_EXTERNAL = 0x00000008;

    /// <summary>已知虚拟显示器驱动（IddCx / 间接显示适配器）的识别关键词。</summary>
    private static readonly string[] VirtualDisplayKeywords =
    {
        "virtual display",
        "indirect display",
        "iddcx",
        "iddsample",
        "mttvdd",
        "sudomaker",
        "parsec",
        "spacedesk",
        "amyuni",
        "luminon",
        "usb mobile monitor",
        "screenlink virtual display",
        "虚拟显示",
    };

    /// <summary>查询当前会话的显示拓扑与副屏/虚拟显示器状态。</summary>
    public static DisplayTopologyStatus GetStatus()
    {
        var displays = ScreenCapture.ListDisplays();
        var attached = displays
            .Where(d => d.IsAttached && d.Width > 0 && d.Height > 0)
            .ToList();

        // 识别虚拟显示器适配器（包括尚未附着到桌面的虚拟输出）
        string virtualName = "";
        bool hasVirtual = false;
        foreach (var d in displays)
        {
            if (IsVirtualDisplayDevice(d))
            {
                hasVirtual = true;
                if (string.IsNullOrEmpty(virtualName) || d.IsAttached)
                    virtualName = d.DeviceString;
            }
        }

        // 查 CCD 拓扑数据库
        uint ccdTopology = QueryCurrentTopologyId();

        // 找真正的独立副屏：非主屏且已附着、尺寸有效。
        //
        // ⚠️ 优先挑"那块虚拟屏"（见 PickVirtualDisplay 的说明）：
        //    虚拟屏在多路显卡上会各留一个节点（DeviceId 相同、名字是适配器的名字），
        //    按"第一个非主屏"去挑会挑到那些旧节点 —— 副屏位置/分辨率全不对。
        DisplayInfo? secondary = PickVirtualDisplay(attached, null)
                               ?? attached.FirstOrDefault(d => !d.IsPrimary);

        // 统计是否处于镜像/复制模式（CCD 报 CLONE，或两块已附着屏位置完全重合）
        bool isClone = ccdTopology == DISPLAYCONFIG_TOPOLOGY_CLONE
                       || (attached.Count >= 2 && attached.All(d => d.Left == attached[0].Left && d.Top == attached[0].Top));

        bool hasAllPathsMulti = HasMultipleDisplayTargets();
        bool hasInactive = displays.Any(d => !d.IsAttached && IsVirtualDisplayDevice(d))
                           || (attached.Count < 2 && hasAllPathsMulti);

        DisplayTopologyMode mode;
        if (secondary is not null && !isClone)
        {
            mode = DisplayTopologyMode.Extend;
        }
        else if (isClone)
        {
            mode = DisplayTopologyMode.Clone;
        }
        else if (ccdTopology == DISPLAYCONFIG_TOPOLOGY_INTERNAL && (hasAllPathsMulti || hasVirtual))
        {
            mode = DisplayTopologyMode.InternalOnly;
        }
        else if (hasInactive)
        {
            mode = DisplayTopologyMode.InternalOnly;
        }
        else
        {
            mode = DisplayTopologyMode.Single;
        }

        return new DisplayTopologyStatus(
            Mode: mode,
            AttachedCount: attached.Count,
            TotalDeviceCount: displays.Count,
            HasSecondary: secondary is not null && !isClone,
            HasInactiveDisplay: hasInactive,
            HasVirtualDisplayDriver: hasVirtual,
            VirtualDisplayName: virtualName,
            SecondaryDisplay: isClone ? null : secondary);
    }

    /// <summary>
    /// 切换 Windows 显示模式为「扩展（Extend）」—— 把第二块物理屏或虚拟显示器点亮为独立副屏。
    ///
    /// ⚠️ 必须在交互式会话（控制台会话 / 代理进程）里调用；Session 0 服务里调用会失败。
    /// </summary>
    public static bool SwitchToExtend(out string detail)
    {
        int rc = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SDC_TOPOLOGY_EXTEND | SDC_APPLY);
        if (rc == 0)
        {
            detail = "已切换到扩展显示模式（SDC_TOPOLOGY_EXTEND）";
            return true;
        }

        detail = FormatSetDisplayConfigError(rc);
        return false;
    }

    /// <summary>切换 Windows 显示模式为「复制（镜像）」。</summary>
    public static bool SwitchToClone(out string detail)
    {
        int rc = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SDC_TOPOLOGY_CLONE | SDC_APPLY);
        if (rc == 0)
        {
            detail = "已切换到复制显示模式（SDC_TOPOLOGY_CLONE）";
            return true;
        }

        detail = FormatSetDisplayConfigError(rc);
        return false;
    }

    /// <summary>切换 Windows 显示模式为「仅主屏」。</summary>
    public static bool SwitchToInternal(out string detail)
    {
        int rc = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SDC_TOPOLOGY_INTERNAL | SDC_APPLY);
        if (rc == 0)
        {
            detail = "已切换到仅主屏模式（SDC_TOPOLOGY_INTERNAL）";
            return true;
        }

        detail = FormatSetDisplayConfigError(rc);
        return false;
    }

    /// <summary>
    /// 一键确保「扩展副屏」就绪：
    ///   1. 若系统当前已经有独立副屏，直接返回它；
    ///   2. 否则调用 <see cref="SwitchToExtend"/> 点亮第二块屏 / 虚拟显示器；
    ///   3. 等待 Windows 完成显示拓扑重排（最多 3 秒），重新枚举并返回副屏。
    /// </summary>
    public static bool EnsureExtendedSecondaryDisplay(out DisplayInfo? secondary, out string detail)
    {
        secondary = null;

        var before = GetStatus();
        if (before.HasSecondary && before.SecondaryDisplay is not null)
        {
            secondary = before.SecondaryDisplay;
            detail = $"当前已处于扩展模式，副屏：{secondary.DeviceString} ({secondary.Width}×{secondary.Height})";
            return true;
        }

        bool switched = SwitchToExtend(out string switchDetail);
        if (!switched)
        {
            detail = $"无法切换到扩展模式：{switchDetail}（系统可能只有一块物理屏，请先安装虚拟显示器驱动或接入副显示器）";
            return false;
        }

        // 等待系统完成显示拓扑切换与分辨率生效
        for (int i = 0; i < 15; i++)
        {
            Thread.Sleep(200);
            var now = GetStatus();
            if (now.HasSecondary && now.SecondaryDisplay is not null)
            {
                secondary = now.SecondaryDisplay;
                detail = $"已启用扩展副屏：{secondary.DeviceString} ({secondary.Width}×{secondary.Height} @ {secondary.Left},{secondary.Top})";
                return true;
            }
        }

        detail = "已请求扩展模式，但 Windows 仍只检测到 1 块可用屏幕（请先安装虚拟显示器驱动，或接入第二块显示器 / HDMI 欺骗器）";
        return false;
    }

    /// <summary>
    /// 在一堆显示设备里挑出"那块虚拟副屏"。
    ///
    /// ⚠️ 为什么需要专门的函数（2026-12-24 实测踩坑）：
    /// 虚拟显示器会留下**多个**显示节点 —— 每次重启设备节点就多一个
    /// （DISPLAY11 → DISPLAY16 → … → DISPLAY40），而且它们的 **DeviceId 全是
    /// `Root\MttVDD`**（DeviceString 却是各路适配器的名字，比如
    /// "NVIDIA GeForce RTX 4060 Laptop GPU"）。
    /// 所以"按 DeviceId 找副屏"会**认错**：取到的可能是某个旧的、分辨率也不对的节点
    /// → 于是"当前分辨率 ≠ 配置" → 无限重启设备。
    ///
    /// 认的顺序：
    /// 1. DeviceId 匹配（认驱动）+ **设备名里带 "Virtual Display"**（认那块真正的虚拟屏）；
    /// 2. DeviceId 匹配 + 是**软件设备节点**（`ROOT\…`，物理显卡输出是 `PCI\…`）；
    /// 3. 只按 DeviceId 匹配。
    /// 每一步都只保留**已接桌面**的，并取**面积最大**的（最新接上的那个）。
    /// </summary>
    public static DisplayInfo? PickVirtualDisplay(IEnumerable<DisplayInfo> displays, string? deviceIdHint)
    {
        List<DisplayInfo> all = displays.ToList();

        // ① **先认名字里带 "Virtual Display" 的那块** ——
        //    虚拟屏在多路显卡上会各留一个节点，它们的 DeviceId 全是同一个
        //    （Root\MttVDD），DeviceString 却是各路适配器的名字，
        //    只有这块的 DeviceString 是驱动自己的名字。
        List<DisplayInfo> named = all.Where(d =>
            d.DeviceString.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count > 0)
        {
            DisplayInfo? pick = PickBest(named);
            if (pick is not null) return pick;
        }

        // ② 再按 DeviceId 提示（认驱动）
        List<DisplayInfo> byId = string.IsNullOrWhiteSpace(deviceIdHint)
            ? new List<DisplayInfo>()
            : all.Where(d => d.DeviceId.Contains(deviceIdHint, StringComparison.OrdinalIgnoreCase)).ToList();

        if (byId.Count == 0)
            byId = all.Where(IsVirtualDisplayDevice).ToList();

        if (byId.Count == 0) return null;

        // ③ 软件设备节点（ROOT\…，物理显卡输出是 PCI\…）
        DisplayInfo? software = PickBest(byId.Where(d =>
            d.DeviceId.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase) ||
            d.DeviceId.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase)));
        if (software is not null) return software;

        // ④ 兜底
        return PickBest(byId);
    }

    /// <summary>只保留已接桌面的，并取面积最大的那个。</summary>
    private static DisplayInfo? PickBest(IEnumerable<DisplayInfo> candidates)
    {
        List<DisplayInfo> list = candidates.ToList();
        if (list.Count == 0) return null;

        List<DisplayInfo> active = list
            .Where(d => d.IsAttached && d.Width > 0 && d.Height > 0)
            .ToList();

        if (active.Count > 0)
            return active.OrderByDescending(d => (long)d.Width * d.Height).First();

        return list[0];
    }

    /// <summary>判断一块显示设备是否是虚拟显示器（IddCx / 间接显示驱动）。</summary>
    public static bool IsVirtualDisplayDevice(DisplayInfo d)
    {
        string combined = $"{d.DeviceString} {d.DeviceId}".ToLowerInvariant();
        if (combined.Contains("microsoft remote display") || combined.Contains("rdp"))
            return false;

        foreach (string kw in VirtualDisplayKeywords)
        {
            if (combined.Contains(kw, StringComparison.Ordinal))
                return true;
        }

        return d.DeviceId.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase)
            || d.DeviceId.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 查询系统当前是否至少有 2 条物理/虚拟显示目标路径（即使其中一块目前未点亮）。
    /// </summary>
    private static bool HasMultipleDisplayTargets()
    {
        try
        {
            int rc = GetDisplayConfigBufferSizes(QDC_ALL_PATHS, out uint pathCount, out uint modeCount);
            if (rc != 0 || pathCount < 2) return false;

            // DISPLAYCONFIG_PATH_INFO = 72 字节；目标信息 targetInfo 在偏移 20 处，
            // 其中 targetInfo.id (uint) 在偏移 28，targetInfo.targetAvailable (BOOL) 在偏移 44。
            const int PathSize = 72;
            const int ModeSize = 64;
            var pathBuf = new byte[pathCount * PathSize];
            var modeBuf = new byte[Math.Max(1u, modeCount) * ModeSize];

            int qrc = QueryDisplayConfig(QDC_ALL_PATHS, ref pathCount, pathBuf, ref modeCount, modeBuf, IntPtr.Zero);
            if (qrc != 0) return false;

            var availableTargets = new HashSet<long>();
            for (int i = 0; i < pathCount; i++)
            {
                int off = i * PathSize;
                if (off + PathSize > pathBuf.Length) break;

                // targetInfo.adapterId (LUID, 8B) @ +20, targetInfo.id (4B) @ +28, targetAvailable (4B) @ +44
                int targetAvailable = BitConverter.ToInt32(pathBuf, off + 44);
                if (targetAvailable == 0) continue;

                long adapterLuid = BitConverter.ToInt64(pathBuf, off + 20);
                uint targetId = BitConverter.ToUInt32(pathBuf, off + 28);
                availableTargets.Add(adapterLuid ^ ((long)targetId << 32));
            }
            return availableTargets.Count >= 2;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>查询当前 Win+P 显示拓扑 ID（失败返回 0）。</summary>
    private static uint QueryCurrentTopologyId()
    {
        try
        {
            int rc = GetDisplayConfigBufferSizes(QDC_DATABASE_CURRENT, out uint pathCount, out uint modeCount);
            if (rc != 0 || pathCount == 0) return 0;

            const int PathSize = 72;
            const int ModeSize = 64;
            var pathBuf = new byte[pathCount * PathSize];
            var modeBuf = new byte[Math.Max(1u, modeCount) * ModeSize];

            int qrc = QueryDisplayConfig(QDC_DATABASE_CURRENT, ref pathCount, pathBuf, ref modeCount, modeBuf, out uint topologyId);
            return qrc == 0 ? topologyId : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string FormatSetDisplayConfigError(int rc) => rc switch
    {
        5 => "权限不足（ERROR_ACCESS_DENIED，当前桌面可能处于安全桌面或非交互会话）",
        31 => "系统未检测到可切换的第二块显示器（ERROR_GEN_FAILURE）",
        50 => "当前显示驱动不支持该拓扑切换（ERROR_NOT_SUPPORTED）",
        87 => "参数无效或当前没有足够的显示目标（ERROR_INVALID_PARAMETER）",
        _ => $"SetDisplayConfig 返回错误码 {rc}",
    };

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] byte[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] byte[] modeInfoArray,
        out uint currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] byte[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] byte[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(
        uint numPathArrayElements,
        IntPtr pathArray,
        uint numModeInfoArrayElements,
        IntPtr modeInfoArray,
        uint flags);
}
