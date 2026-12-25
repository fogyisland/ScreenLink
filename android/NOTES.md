# 设计决策与协议偏离说明（NOTES）

本文件记录 Android 端的实现取舍。协议契约见 [`../docs/PROTOCOL.md`](../docs/PROTOCOL.md)。
该文件**已经随实现一起更新过**（加了 `SessionList(0x17)` / `SelectSession(0x18)` /
`KeyEvent(0x1A)` / `CtrlAltDel(0x1B)` / `RemoteLogon(0x1C)` /
`DisplayList(0x1D)` / `SelectDisplay(0x1E)` 以及 `Status(0x19)` 的标志位表）。
下面按"重要程度"列出所有与文档字面描述不完全一致、或文档没写清楚的地方。

---

## A. 必须知道的"偏离 / 补充"

### A1. `Ready(0x11)` 的发送时机与内容

* 协议文档的握手时序图里**没有画 `Ready`**，只在消息表里定义了它。
* 任务要求是"服务端连接建立后主动发送 `Ready`"，因此实现为：
  **TCP accept 成功后立刻发 `Ready`**（在收到 `Hello` 之前），内容为
  `version:u32(1) + nameLen:u16 + name:utf8(设备名) + screenW:u32 + screenH:u32`。
  末尾的 `screenW/screenH` 是**平板原生分辨率**（`resources.displayMetrics`），
  Windows 端据此把推流尺寸调到接近 1:1 像素，避免拉伸发虚
  （见 PROTOCOL.md「分辨率自适应」）。早期版本只有 `version + name`，
  Windows 端拿不到平板分辨率。
  （实现见 `ScreenLinkService.LinkSession.sendReady`，`ScreenLinkService.kt:1276`）
* 影响：Windows 端如果在收到 `HelloAck` 之前严格拒绝其它消息，需要放宽一点；
  但由于 `Ready` 在协议表里是 A→W 的合法消息，正常实现都会忽略/缓存它。

### A2. 监听地址：USB 模式 `127.0.0.1` / 网络模式 `0.0.0.0`

* 早期版本一律 `bind(0.0.0.0:50000)`（协议文档也是这么写的），现在**按连接方式分两种**
  （`ScreenLinkService.acceptLoop`，`ScreenLinkService.kt:733`）：

  | 连接方式 | bind 地址 | 理由 |
  |---|---|---|
  | USB（默认） | `127.0.0.1:50000` | `adb forward` 走的就是设备本机回环；局域网里**没有任何设备能连进来** —— 把一个能远程操控 Windows 的端口暴露在公共 WiFi 上是实打实的安全隐患 |
  | 网络（WiFi） | `0.0.0.0:5000` | Windows 可以从 WiFi 直连，不用插线；同时开启 UDP 50001 自动发现 |

* 协议本身完全一样，切换模式不需要重新握手，也不会丢配置
  （切换时会 close 监听 socket + 当前会话，让 accept 循环按新模式重新 bind）。

### A3. `Hello.flags` 的 bit0 = Windows 端当前的触摸回传状态（已实现双向同步）

* 协议里 `Hello.flags` 的 bit0 描述为"平板请求触摸回传"，但该字段在 **Windows→Android** 的
  `Hello` 里，语义上应是"Windows 是否需要触摸回传"。
* **现在的实现**（`ScreenLinkService.kt:843`，配 `MsgType.OPTION_TOUCH_RETURN = 0x1`）：
  1. 收到 `Hello` 后读 `flags` bit0 = Windows 端当前的触摸回传状态；
  2. **以平板端为准**：只有"Windows 想开 **且** 平板已关"这一种情况才动作 ——
     保持平板的关闭状态，并**回一条 `SetOptions(0x16)`** 告诉 Windows 端关掉；
  3. 平板端的开关（`touchReturnEnabled`）会**真正门控** `sendInput()` / `sendKey()`，
     关掉后触摸和按键都不再回传（早期版本是"始终回传、只把 flags 打到日志里"）。
* 平板端主动切换开关时发 `SetOptions(0x16)`（`ScreenLinkService.setTouchReturn`）。

### A4. 5 秒"无数据超时"的分段口径（实际已放宽）

协议只说"视频流使用 TCP，超时 5 秒未收到数据视为异常"。实现细化为
（`ScreenLinkService.kt:824` 的 `socket.soTimeout` 分支 + 常量 `HELLO_TIMEOUT_MS` /
`STREAM_TIMEOUT_MS`，`ScreenLinkService.kt:1389`/`1405`）：

| 阶段 | 超时 | 依据 |
|------|------|------|
| accept 后、还没收到 `Hello` | **20 秒** | 协议要求"10 秒内没收到 Hello 就断开"，这里留了一倍余量 |
| 已收到 `Hello`、还没收到第一帧 | **30 秒**（`STREAM_TIMEOUT_MS * 2`） | 编码器出第一帧可能要一会儿，避免误杀 |
| 已经收到过 `VideoFrame`（推流中） | **15 秒** | 原来是 5 秒 —— 太短：Windows 端"采集目标没有画面"时一帧都发不出来（只能靠 2 秒一次的心跳保活），5 秒就会超时断开，变成连上→断开→重连的死循环 |

超时后主动断开并回到 `accept()`，Windows 端按协议自带的指数退避（0.5s→5s）重连。

> ⚠️ 协议**没有约定 `Ping` 的 payload 长度**（只写了 `id:u32`）。Windows 端现在总是发 4 字节，
> 但平板端不能假设这一点：`Ping` 的 payload 不足 4 字节时**不回抛异常**，
> 而是回一个 `id=0` 的 `Pong` 并记一条警告日志
> （`Protocol.parsePingId`，`Protocol.kt`）。
> 否则 `PayloadReader` 的越界 `IOException` 会被会话的兜底 `catch (e: Exception)`
> 捕获 → **整条会话直接断开**。

### A5. letterbox 的宽高比来源

* 协议说"Android 端用 `StreamConfig` 里的 `regionW/regionH` 做比例"。
* 实现：**显示与归一化都以"解码器实际输出尺寸"为准**（即真正画在屏幕上的视频内容矩形）。
  理由：触摸坐标必须相对**看到的画面**归一化，否则画面与坐标不一致；
  而 Windows 端用 `originX/originY + regionW/regionH` 把归一化坐标映射回桌面，
  只要 `region` 与编码画面的宽高比一致（Windows 端缩放时保持比例，正常情况都成立），
  两种取值的归一化结果完全相同。
* `regionW/regionH` 仍然在服务端被完整解析并记录（`ScreenLinkService.handleStreamConfig`），
  便于后续需要时切换；只是没有用它决定 letterbox 比例。

### A6. "延迟"指标的定义

协议没有规定客户端↔服务端的 RTT 测量方式（`Ping` 是单向的，Windows 端不回 `Ping`）。
界面上的"延迟"= **Android 侧一帧从收到数据到 `releaseOutputBuffer` 渲染完成**的耗时，
包含排队 + 解码 + 渲染。它反映本端流水线延迟，不包含 USB 隧道和 Windows 端编码耗时。

---

## B. 协议没写、由实现自行决定的部分

| 项 | 决定 | 理由 |
|----|------|------|
| `VideoFrame` 队列深度 | 4 帧，满了**丢最旧**的 | 实时投屏优先低延迟，避免延迟无限累积 |
| 解码输出 | `releaseOutputBuffer(index, true)` 直接渲染 | 不做额外拷贝，延迟最低 |
| 画面比例不符时 | `SurfaceView` 尺寸 = 等比居中后的内容矩形（黑边在容器背景上） | 保证视频不被拉伸变形，且触摸映射与画面严格一致；不依赖不同 ROM 的 Surface 缩放行为 |
| Surface 被销毁（旋转） | 释放 `MediaCodec`，用缓存的 SPS/PPS 在新 Surface 上重建 | 往已失效的 Surface 提交 buffer 会让 `MediaCodec` 进入 ERROR 状态；重建后画面在下一个 IDR 恢复 |
| Surface 仅换尺寸 | `MediaCodec.setOutputSurface()`（API 23+）热切换 | 不用重建解码器，画面恢复更快 |
| `Stats` 频率 | 1 次/秒（协议要求） | — |
| `Stats.decodeMs` | 最近一帧的"收到→渲染完成"耗时 | 协议未定义具体口径，取最有信息量的值 |
| `Scroll` 事件的 `y` | 单位 = "每秒滚动多少屏"，正数向上 | 协议只说"正数向上"，需要一个可解释的量纲 |
| 多点触控 | 只跟踪第 0 号指针 | 协议只定义了单点 Down/Move/Up/Cancel |
| 前台服务类型 | `dataSync` | 纯数据投屏；Android 14+ 已声明 `FOREGROUND_SERVICE_DATA_SYNC` 权限 |
| Activity 重建时 | 服务不停止（`isChangingConfigurations` 判断） | 旋转屏幕不应该中断推流 |
| `regionW/regionH` | 解析并记录 | 供 Windows 端做坐标映射（协议规定由 Windows 端使用） |

---

## C. 已知风险 / 需要 Windows 端配合的点

1. **Annex-B 是硬要求。**
   Windows Media Foundation 的 H.264 编码器默认输出 **AVCC（长度前缀）**，
   而协议要求 **Annex-B（`00 00 00 01` 起始码）**，且"每个 IDR 前必须带 SPS + PPS"。
   如果 Windows 端直接透传 MF 的输出，Android 端将：
   * 扫不到 NAL type 7/8 → 拿不到 `csd-0/csd-1` → **无法解码**（日志里会看到 "尺寸未知，等待 StreamConfig"）；
   * 触摸归一化仍然正确（不依赖码流）。
   → Windows 端必须把码流转换成 Annex-B（Media Foundation 侧可用
   `MFTEnumEx` + `H264 码流转换` 或在 `VideoFrame` 打包时自行加起始码），
   并保证每个 IDR 前带 SPS+PPS。

2. **解码器重建后的画面恢复。**
   分辨率变化 / Surface 重建后，解码器要等下一个 IDR 才能完全正确，
   在此之前可能出现短暂花屏或黑屏（取决于 Windows 端的 GOP 大小，`VideoParams.gopSeconds`）。

3. **视频色彩空间。**
   协议写的是 "BT.601 limited range，NV12 输入 / 解码器输出为标准 YUV420"。
   MediaCodec 解码输出到 Surface 时由系统合成器按 Surface 的默认色彩空间处理，
   Android 端**没有**额外设置 `COLOR_Transfer`/`COLOR_Standard`。
   如果实测偏色，需要 Windows 端改成 BT.709 编码，或在 Android 端用
   `MediaFormat.KEY_COLOR_STANDARD` 等键显式声明（协议未定义这些键，故未擅自添加）。

4. **延迟不是端到端延迟。** 见 A6。

5. **多设备同时连接。**
   协议里 Windows 端是单客户端，Android 端实现为"一次只处理一条连接"
   （新连接要等旧连接断开），与协议"accept() 后…回到 accept()"的语义一致。

---

## D. 开发过程中实际修掉的坑（留档）

* **SPS 解析的 NAL 头偏移错误**：最初 `unescapeRbsp()` 已经剥掉 NAL 头，
  解析器又 `skip(8)` 了一次，导致 `profile_idc` 读成了 constraint 字节
  （高 profile 下会误判、baseline 下直接解析失败）。
  现在 RBSP 保留 NAL 头、由解析器统一跳过，`AnnexBTest` 里有回归用例
  （分别构造 constraint=0x00/0x42/0x64 的 SPS 验证结果一致）。
* **`MediaCodec.setOutputSurface()` 不接受 null**：Surface 失效时改为
  "释放解码器 + 保留 SPS/PPS"，等新 Surface 到达后重建。
* **Kotlin SAM 转换的 lambda 里不能用 `return`**：`startStatsTimer()` 改成
  显式 `Runnable` + `break`。
* **`java.util.ArrayDeque` 没有 `removeFirstOrNull()`**：改用 `pollFirst()`。
* **`local.properties` 的反斜杠**：写入 `sdk.dir=D:\\Screen\\tools\\android-sdk`
  （properties 格式里 `\\` 表示一个反斜杠）。
* **`android.suppressUnsupportedCompileSdk=35`**：AGP 8.5 官方支持到 compileSdk 34，
  用 35 时需要压制提示（已加到 `gradle.properties`）。
