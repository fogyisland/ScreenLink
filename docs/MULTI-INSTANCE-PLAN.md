# 平板多实例方案（一台平板同时投 N 台 Windows）

> 状态：**方案（未开工）**　最后更新：2026-12-10
> 目标场景：一台平板（Xiaomi Pad 6S Pro）同时看 **4 台不同 Windows 机器**的画面。

## 0. 先说结论

| 问题 | 回答 |
|---|---|
| 现状能直接开 4 个实例吗？ | **不能**。Android 是**单例服务 + 全局单链路**，第二个连接会被主动关掉（见 §1.1）。 |
| HyperOS「应用分身」能曲线救国吗？ | **不能**。分身是另一个 Android 用户，后台用户进程会被冻结；端口也仍冲突。 |
| 4 路全速同时解码行吗？ | **硬件扛得住，带宽不一定**。解码器并发上限 16（够），但 WiFi 要 4×6 Mbps（见 §6）。 |
| 推荐形态 | **四宫格缩略（低频）+ 点开放大（全速）** |
| **Windows 端要改吗？** | **一行都不用改。**（这点和直觉相反，见下） |
| 要改协议吗？ | **不必须。** 只有想省带宽才加一个可选标志位（§2.4），不加也能用。 |

### 为什么 Windows 端不用改（核实过的事实）

本需求是 **1 台平板 → N 台 Windows**，每台 Windows 只服务这一路。而 Windows 端
**本来就支持平板主动连进来**：

| 事实 | 位置 | 含义 |
|---|---|---|
| `AcceptIncoming = true`（默认开） | `LinkSessionRunner.cs:133` | 不需要任何配置开关 |
| `EnsureListener()` 在 `IPAddress.Any` 上监听 | `LinkSessionRunner.cs:156` | 局域网任何机器都能连进来 |
| WiFi 模式下每轮都先 `EnsureListener()` | `LinkSessionRunner.cs:1490` | 监听是常态，不是特殊路径 |
| 已在 `host:port` 里解析了端口 | `LinkSessionRunner.cs:1508`（本轮刚做） | 连非 5000 端口也行 |

所以平板侧只要"**主动拨号连第 N 台**"，Windows 就自然会把画面推过来。
`connectToWindows(host, port)` 这条路径**平板侧也是现成的**（`ScreenLinkService.kt:950`）。

> ⚠️ 这和「多平板广播」是**两件不同的事**，别混。
> - 已有的「广播」= **1 台 Windows → N 台平板**，所有平板看**同一画面**（`_peers`）。
> - 本方案 = **1 台平板 → N 台 Windows**，平板上同时看**不同画面**。

---

## 1. 现状为什么不行（读代码得出的事实）

### 1.1 Android 侧的单例

| 位置 | 事实 | 后果 |
|---|---|---|
| `ScreenLinkService.session`（`LinkSession?`，181 行） | `handleSession()` 用 `sessionLock` 占位，**已有连接就 `socket.close()` 拒绝**（1153-1166 行） | 第二个 Windows 连不进来 |
| 无 `accept` 多实例 | 只有一个 accept 循环 | 一次只服务一条连接 |
| **一切状态字段都是服务级的** | `streamWidth/streamHeight/sourceTitle/availableDisplays/selectedDisplayIndex/decoder/currentSurface/imageReady/...` | 多路会互相覆盖 |
| `MainActivity` | 单个 `SurfaceView videoView`、单个 `service` 绑定 | 只能显示一路 |
| `publishState(...)`（1739 行） | 直接把 `LinkState` 推给唯一的 `listener` | 界面分不清是哪一路 |

### 1.2 发现：Android 只会"答"，不会"问"

`LanDiscoveryResponder`（Android）只做应答：Windows 广播 `SCREENLINK-DISCOVER/1`，平板回
`SCREENLINK-HERE/1`。**Windows 是发起方**。

所以"平板主动找 4 台 Windows"**不能复用**这个，得在 Android 侧新写一个扫描器（§3.4）。
好消息：报文格式两边都已经有（Windows 的 `LanDiscovery.ParseReply` 能解析同一套文本）。

---

## 2. 核心设计

### 2.1 不引入端口池 —— 用「一条连接一个 Session 对象」

第一版草稿里我设计了"每路一个端口（5000/5010/5020/5030）"，**这是多余的**。核实后发现：

- **平板是拨号方**（`connectToWindows`），目标端口由 Windows 决定，与平板自己监听哪个端口无关。
- 平板自己的监听端口（5000）只在「Windows 主动连平板」时才用得上；多实例下这条路
  本来就不需要（我们要的是平板连别人）。
- 所以「端口池」解决的是**一个不存在的问题**。

✅ **正确设计**：平板侧只加「多个 `TabletSession` 对象」，不改端口分配。

```kotlin
class TabletSession(
    val id: Int,                // 1..4，只用于界面/日志
    val host: String,           // 连的是哪台 Windows（显示用）
    val port: Int,
    val socket: Socket,
) {
    // 从 ScreenLinkService 搬过来的、真正属于"一条链路"的状态：
    var streamWidth = 0
    var streamHeight = 0
    var sourceTitle = ""
    var selectedDisplayIndex = -1
    var availableDisplays: List<DisplayEntry> = emptyList()
    var availableSessions: List<SessionEntry> = emptyList()
    var phase = LinkState.Phase.IDLE
    var fpsEstimate = 0
    var videoBitrate = 0
    var inputUnavailable = false
    var noPictureState = false
    var secureDesktopState = false
    var fileTransferActive = false

    val decoder = H264Decoder(...)   // 每路一个解码器（并发上限 16，够 4 路）
    var surface: Surface? = null     // 每路一个 Surface
}
```

`ScreenLinkService` 只保留**全局**的东西：`deviceName`、`networkMode`、语言、通知、`sessions` 列表。

### 2.2 触达"多实例"的最小改动顺序（重要）

不要一把梭重写 1879 行。分三步，**每步都能编译 + 真机可用**：

1. **先搬状态**：把上面那些字段从 `ScreenLinkService` 搬到 `TabletSession`，
   但 `sessions` 里**始终只有 1 个**。行为 100% 不变 → 这一步是纯重构，可以放心测。
2. **再放第二个**：去掉 `handleSession()` 里的"已有连接就拒绝"，改成
   "满了才拒（上限 4）"。界面暂时只显示第 1 路，第 2 路静默跑着 → 只验证服务层。
3. **最后做界面**（§3.2）。

### 2.3 连接方式：平板拨号 + 手动列表

因为平板是拨号方，最自然的交互是**地址列表**：

```
┌ 「连接的电脑」 ────────────────────┐
│ ● 书房主机   192.168.31.193   [断开] │
│ ● 办公机     192.168.31.210   [断开] │
│ ○ 客厅 HTPC  192.168.31.88    [连接] │
│ ○ 笔记本     192.168.31.55    [连接] │
│ + 添加地址（支持 host:port）          │
└──────────────────────────────────┘
```

- 已连接的锁在 4 台上限内。每行一个 `host:port`，复用现有的 `net/HostPort.kt` 解析。
- 每条连接 = 调 `connectToWindows(host, port)`，但**不再要求"当前没有连接"**。

### 2.4 可选：`Thumbnail` 标志位（想省带宽才需要）

不加协议也能跑：Windows 全速推，平板在缩略图上只解 5fps（丢帧）。
**但带宽还是 24 Mbps** —— 而 WiFi 带宽才是真瓶颈，所以建议加：

```
OptionFlags.Thumbnail = 0x2   // 平板请求：这条链路只要低频缩略图
```

Windows 收到后把该链路 `Fps` 降到 5、尺寸降到 480p；点开放大时发 `SetOptions(0x0)` 恢复。

- **兼容**：老 Windows 不认识 `0x2` 直接忽略 → 退化成"平板丢帧"，功能正常。
- 改动量：`LinkSession.OptionsChanged` → 调 `runner.Fps` / 重发 `StreamParams`，约 30 行。

> ⚠️ 这里有个**结构性前提**：`LinkSessionRunner` 现在"一个 runner 一条链路、
> 一个编码器"。多台 Windows 各自独立，所以每台 Windows 仍只有 1 条链路，现状成立。
> **不需要**把它改成多链路。

---

## 3. Android 侧改造清单

### 3.1 `ScreenLinkService.kt`（1879 行）

| 改动 | 说明 |
|---|---|
| 新增 `TabletSession`（新文件 `session/TabletSession.kt`） | 见 §2.1 |
| `session: LinkSession?` → `sessions: MutableList<TabletSession>` | 加锁；上限 4 |
| `handleSession()` 去掉"已有连接就拒" | 满了才拒，并回 `Bye`（让对端知道是被拒，不是网络问题） |
| `connectToWindows()` 去掉"已有连接就 return false" | 改成一个 session 槽位 |
| 所有 `publishState(...)` → `publishSessionState(session, phase, ...)` | 状态带 session id |
| `Listener` 接口加 `sessionId` | `onLinkState(sessionId, state)`、`onDisplaysChanged(sessionId, list)`、`onDisplaySelectionChanged(sessionId, index)` … |
| `attachSurface(surface)` → `attachSurface(sessionId, surface)` | 每路一个 Surface |
| `fileTransferActive` → per-session | 协议没有传输 id，**每路独立**才不串 |
| `discovery`（应答器）保留 | 单实例场景仍在用 |
| 通知文案 | "已连接 N 台"（当前只有一条通知） |

### 3.2 `MainActivity.kt`（3052 行）—— 最大工作量

```
┌──────────────────────────────────────┐
│ 顶栏（连接/设置/文件/键盘）            │
├─────────┬────────────────────────────┤
│ 缩略 1 ●│                            │
│ 缩略 2 ○│   放大区（全速解码）        │
│ 缩略 3 ○│                            │
│ 缩略 4 ○│                            │
└─────────┴────────────────────────────┘
```

- 左列 4 个缩略 `SurfaceView`（约 180dp），点一下 = 放大那一路。
- **触摸回传只打到"放大区"那一路**；缩略图禁止注入（避免误操作到别的机器）。
- 全屏模式只显示放大区，滑出边缘时露出缩略条。

⚠️ **`SurfaceView` 在 View 树里移动会重建 Surface**（`surfaceDestroyed`→`surfaceCreated`）。
所以**不要**把同一个 `SurfaceView` 在缩略位和放大位之间搬。准备 5 个（4 缩略 + 1 放大），
切换时只改"哪个 session 的解码器绑到哪个 Surface"，并让解码器等下一个 IDR。

### 3.3 设置面板

- 「连接的电脑」改成多行列表（§2.3）。
- 加「同时连接台数」1~4（默认 2，避免用户无意间开 4 路）。
- 保留 `host:port`（`net/HostPort.kt`）。

### 3.4 自动发现（新文件 `net/LanDiscoveryScanner.kt`）

```
广播 SCREENLINK-DISCOVER/1 到 255.255.255.255:50001 + 每块网卡的定向广播
收集 2 秒窗口内所有 SCREENLINK-HERE/1 应答，按地址去重
→ List<FoundHost>(address, port, name)
```

报文与 Windows 的 `LanDiscovery.DiscoverAllAsync` **完全一样**，只是发起方反过来。
Windows 侧现有的应答逻辑在 `LanDiscoveryResponder.kt`（Android 那份）可以照抄格式。

> ⚠️ **Windows 侧目前没有应答器**（只有发起器）。要支持"平板扫描发现电脑"，
> 需要给 Windows 加一个约 100 行的 responder。但如果只做**手动填地址**（§2.3），
> 这一项可以整个跳过 —— **建议先做手动，发现留到 M4**。

---

## 4. Windows 侧改造清单

| 项 | 需要吗 | 说明 |
|---|---|---|
| 多链路支持 | **不需要** | 每台 Windows 仍只服务一台平板，`_link` 单链路够用 |
| 被动监听 | **不需要** | `AcceptIncoming=true` + `IPAddress.Any` 已默认开启 |
| 端口参数化 | **不需要** | 平板是拨号方，端口由 Windows 侧决定；本轮已支持 `host:port` |
| `Thumbnail` 选项 | 可选（省带宽） | 约 30 行，见 §2.4 |
| 发现应答器 | 可选（要做自动发现才需要） | 约 100 行，见 §3.4；只做手动连接则跳过 |

---

## 5. 兼容性

| 场景 | 结果 |
|---|---|
| 新平板 + 老 Windows | 完全可用。不认 `Thumbnail` 就全速推，平板自己丢帧（费带宽但能看）。 |
| 老平板 + 新 Windows | 完全不受影响。 |
| 平板只连 1 台 | 行为和现在**一模一样**（默认只开 1 路）。 |

---

## 6. 实测数据（平板 30481af8，2026-12-10）

| 项 | 值 | 含义 |
|---|---|---|
| 平板内存 | 7642 MB（可用 2558 MB） | 4 个解码器实例没问题 |
| CPU | 8 核 | 4 路**软解**会吃满 → 必须走硬解 |
| `c2.qti.avc.decoder.low_latency` 并发上限 | **16** | 4 路远低于上限 |
| 当前单路实测 | ~20-26 fps @ 1080p（USB） | — |
| 4 路全速带宽 | 4 × 6 Mbps = **24 Mbps** | WiFi 拥塞时会抖，这是推荐缩略图模式的根本原因 |

---

## 7. 里程碑（每步都能编译 + 真机可用）

### M1：服务层搬状态（纯重构，行为不变）
- 抽 `TabletSession`；状态字段搬过去；`sessions` 里始终 1 个。
- ✅ 验收：编译过 + 真机投屏一切正常（帧率/触摸/文件传输/显示器切换全回归一遍）。

### M2：服务层支持第 2 路
- 去掉"已有连接就拒"；界面暂时只显示第 1 路。
- ✅ 验收：平板同时连 2 台 Windows，日志里两路状态各自独立、互不覆盖；
  第 1 路画面正常（第 2 路静默跑）。

### M3：界面四宫格 + 点开放大
- 5 个 `SurfaceView`；点选切换；触摸只投向放大那一路。
- ✅ 验收：4 路都在动；点缩略能切换；触摸落在**正确的那台** Windows 上（用
  `MfTest` 或看 Agent 日志的"触摸回传"确认）。

> **2026-12-11 已实现（与原计划略有出入）：**
>
> - **不是 5 个 SurfaceView，是 4 个固定格子 + 1 个单画面视图**。
>   格子**位置永远不动**（连了几台就显示几格），切换单画面/四宫格时
>   改的是"哪个解码器绑到哪块 Surface"，SurfaceView 本身不搬家 ——
>   搬家会重建 Surface（surfaceDestroyed → surfaceCreated），画面会黑一下。
> - **1 路 = 单画面，2~4 路 = 四宫格**（自动切换，用户不用管）。
> - **每格独立触摸**：在 A 那格点一下就打到 A，不会误打到"当前焦点那一路"。
>   实测：点左格只有假 Windows A 收到 Input，点右格只有 B 收到。
> - 每格按**自己那一路**的分辨率做 letterbox（16:9 的画面不会被拉变形）。
>
> ### M3 附带做的（用户明确要求）：
>
> - **左侧滑出的「连接」抽屉**（顶栏最左的 ☰ 按钮）：
>   当前连接 / 连过的电脑（历史）/ 手动加地址 / 清空历史。
> - **连接历史持久化**（`ConnectionHistory`，独立 prefs 文件 `screenlink_history`）：
>   只记**平板主动拨出去**且**握手成功**的地址（连不上的不记，
>   否则用户下次点了又连不上，反而以为程序坏了）。
>   存主机名 + 端口 + 时间；同一 host:port 只留一条，最近用的排最前，最多 30 条。
>
> ### M3 续：放大单路 + 顶栏切换（2026-12-11）
>
> 用户要的两件事：**「显示过程里能把单一那路放大」** + **「顶部有个按钮切 4 屏」**。
>
> - **每格标题条右侧有 ⛶**：点它 = 把**这一格**放大成全屏。
>   它和「点画面」是两件事 —— 点画面是「操作这台电脑」，⛶ 是「看这台电脑」。
>   点 ⛶ 会同时把焦点切到那一路（键盘/功能键跟着走），并置 `gridModeUserSet = true`
>   （否则 `applyDisplayMode` 会按「≥2 路自动四宫格」又切回四宫格，用户点了像没反应）。
> - **顶栏有 ▦**：手动切 四宫格 ↔ 单画面。只有 ≥2 路时可用（1 路时置灰，切了也没区别）。
>   切到单画面时**清掉 `focusSessionId`** —— 那个变量是「⛶ 锁定了某一路」，
>   用户主动按 ▦ 应该跟当前焦点走，而不是还锁着上一次放大的那一路。
> - **单画面时格子缩成 1px，不是 GONE/INVISIBLE**（关键）：
>   SurfaceView 一旦不可见，Surface 就销毁 → 正在解码的那几路当场报
>   `rendering to non-initialized(obsolete) surface`，画面全黑，切回来还得等下一个 IDR。
>   缩成 1px 时 View 仍是 VISIBLE、Surface 活着、解码器继续跑 → **切换是瞬时的**。
>   实测：▦ 来回切、⛶ 进出，都没有黑帧。
> - **`singleModeSessionId` 记着「大图现在画的是哪一路」**，大画面的触摸按它路由
>   （`sendInputTo(singleModeSessionId, ...)`）。不能按「当前焦点」路由 ——
>   看着 A 的画面却操控了 B 是最难察觉的错位。
> - **大图那一路断开时自动退回**：`applyDisplayMode` 重算 `bigId`
>   （锁定的那路不在了 → 跟焦点 → 再不行取第一路）。实测杀掉放大中的假 A，
>   画面几秒内换成剩下的那一路，不黑屏。
> - 格子布局按连接数算（`applyGridLayout`）：1 路满屏 / 2 路左右各半 /
>   3 路上排两格 + 下排整格 / 4 路 2×2（3 路以上留 6dp 缝，一眼能看出是几路）。
>   只改 `layoutParams`（宽高 + 边距 + gravity），**绝不 removeView/addView**。
>   途中断开一路会立刻按新的路数重排（实测：4 路 → 杀掉一路 → 自动变 3 路布局）。
> - 每格的 letterbox 也是逐格算（`applyGridCellLayout`）——
>   同一屏里 1920×1088 和 1280×720 混着也不变形。

### M4：缩略图降载 + 发现/手动列表
- `Thumbnail` 选项（Windows + Android）；设置面板多行地址；可选自动发现。
- ✅ 验收：4 路在线时总带宽 < 10 Mbps；点开放大 1 秒内全速。
- **手动列表已由 M3 的「连接」抽屉覆盖**（历史 + 手动添加）。
- 剩下的：每格降码率（协议标志位）、自动发现（Windows 端要加应答器）。

---

## 8. 风险与对策

| 风险 | 影响 | 对策 |
|---|---|---|
| `ScreenLinkService` 重构面大（1879 行、100+ 处引用） | 改崩主功能 | **M1 只搬字段、不改行为**，测过再进 M2 |
| `SurfaceView` 移动会重建 Surface | 切换时黑屏 | 固定 5 个 `SurfaceView` 不动，只改解码器绑定的 Surface；切换时等 IDR |
| WiFi 带宽不够 | 4 路都卡 | 缩略图模式；或把上限降到 2 路 |
| 触摸投错机器 | 误操作 | 缩略图禁止注入；界面明确显示"当前操作的是哪台" |
| 文件传输串台 | 坏文件 | 现在是"全局只允许一个传输"，多实例下**按 session 隔离**（每路独立 `fileTransferActive` + 独立临时文件） |
| 用户不知道连了几台 | 困惑 | 通知写"已连接 N 台"；顶栏显示连接数 |

---

## 9. 明确不做的事

- **不做** 4 路全速 + 自由触摸切换（带宽/发热不划算）。
- **不做** Windows 一机多平板（那是已有的「广播」功能，拓扑不同）。
- **不做** 平板侧自绘四宫格（一个 Surface 画 4 路）—— 4 个 `SurfaceView` 更省事，
  且能让系统按需合成。
- **不做** 端口池（§2.1 已说明它解决的是不存在的问题）。
