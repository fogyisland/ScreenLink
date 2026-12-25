# ScreenLink 传输协议 v2

> ⚠️ **v2 是一次强制升级**：v1 没有任何身份认证（局域网里任意主机连上就能注入
> 键盘鼠标、读凭据、传文件），所以 v2 把认证做进了握手，并且**硬拒 v1**。
> 两端必须同时升级；`Hello.version != 2` 一律回 `AuthFail(BAD_VERSION)` 并断开，
> 没有能力协商、也没有静默降级 —— 放行 v1 等于"降级即可绕过认证"。

Windows 端 = **客户端 (Client)**，Android 端 = **服务端 (Server)**。

USB 通道：Windows 通过 `adb forward tcp:<hostPort> tcp:50000` 建立 USB 隧道，
再以 TCP 客户端连接 `127.0.0.1:<hostPort>`，流量被 ADB 转发到平板上的 `5000` 端口。
Android 端是纯服务端，启动后立即 `bind()` 并 `listen()`，**绑定地址随连接方式变**：

| 连接方式 | 绑定地址 | 说明 |
|---|---|---|
| USB（默认） | `127.0.0.1:50000` | 局域网里**没有任何设备能连进来**，只有 `adb forward` 能进 |
| 网络（WiFi） | `0.0.0.0:50000` | Windows 可以直接从 WiFi 连过来，不用插线 |

Windows 端连上即自动开始推流 —— 满足"安卓端启动后自动接受 Windows 连接"。

## 帧格式

所有消息都是同一条 TCP 连接上的二进制帧：

```
+--------+------------------+------------------+
| type   | length (u32 LE)  | payload          |
| 1 byte | 4 bytes          | length bytes     |
+--------+------------------+------------------+
```

* `type`：消息类型（见下表）
* `length`：payload 字节数（u32，小端）
* `payload`：消息体

payload 内部的多字节整数一律 **小端**；浮点为 IEEE754 小端；字符串为 UTF-8（长度前缀 u16）。

## 消息类型

| 值    | 名称           | 方向(W→A / A→W) | payload                                                     |
|-------|----------------|------------------|-------------------------------------------------------------|
| 0x01  | Hello          | W→A              | version:u32(=2), flags:u32（bit0 = 平板请求触摸回传）, deviceId:16B, mac:32B |
| 0x02  | StreamConfig   | W→A              | width:u32, height:u32, fps:u32, sourceKind:u8, originX:i32, originY:i32, regionW:u32, regionH:u32, titleLen:u16, title:utf8 |
| 0x03  | VideoFrame     | W→A              | H.264 **Annex-B** 访问单元（含 SPS/PPS），整帧一包            |
| 0x04  | VideoParams    | W→A              | bitrate:u32(bps), fps:u32, gopSeconds:u32                    |
| 0x05  | Ping           | W→A              | id:u32                                                      |
| 0x06  | Bye            | W→A              | 无                                                           |
| 0x11  | Ready          | A→W              | version:u32(=2), nameLen:u16, name:utf8, screenW:u32, screenH:u32, auth:u8, nonce:16B |
| 0x12  | Input          | A→W              | kind:u8, x:f32, y:f32, pressure:f32                           |
| 0x13  | Pong           | A→W              | id:u32                                                      |
| 0x14  | Stats          | A→W              | fps:u32, decodeMs:f32, pendingFrames:u32（在途帧数）           |
| 0x15  | HelloAck       | A→W              | version:u32(=2), result:u8, mac:32B                          |
| 0x16  | SetOptions     | A→W              | flags:u32（bit0 = 平板请求开启触摸回传）                       |
| 0x17  | SessionList    | W→A              | current:u32（当前投屏的会话 id）, count:u32, 每项 { id:u32, kind:u8, userLen:u16, user:utf8 } |
| 0x18  | SelectSession  | A→W              | sessionId:u32（平板请求切换到哪个 Windows 会话）                |
| 0x19  | Status         | W→A              | flags:u32（见下表）                                            |
| 0x1A  | KeyEvent       | A→W              | vkCode:i32, unicodeChar:i32, down:u8, modifiers:u8            |
| 0x1B  | CtrlAltDel     | A→W              | 无（发送安全注意序列 SAS）                                      |
| 0x1C  | RemoteLogon    | A→W              | userLen:u16, user:utf8, pwdLen:u16, pwd:utf8                 |
| 0x1D  | DisplayList    | W→A              | count:u32, 每项 { index:u32, left:i32, top:i32, width:u32, height:u32, flags:u8(bit0=isPrimary), nameLen:u16, name:utf8 } |
| 0x1E  | SelectDisplay  | A→W              | index:u32（平板选中的显示器；0xFFFFFFFF = 整个虚拟桌面）        |

| 0x1F  | FileBegin     | W→A / A→W       | nameLen:u16, name:utf8, totalSize:u32（**发起方**发；接收方写盘后回 FileAck） |
| 0x20  | FileChunk     | W→A / A→W       | 原始文件字节（分块；单块 ≤ 256KB，`FileChunkSize = 256 * 1024`）      |
| 0x21  | FileEnd       | W→A / A→W       | 无（接收方写盘后回 FileAck）                                            |
| 0x22  | FileAck       | A→W / W→A       | savedPathLen:u16, savedPath:utf8（接收方保存成功后回，携带保存路径）     |
| 0x27  | AuthFail      | **双向**         | result:u8, msgLen:u16, msg:utf8（认证失败，见「配对认证」一节）        |

> ⚠️ `HelloAck` 的方向是 **A→W**，所以 **Windows 无法用它回"认证失败"** ——
> 平板在等 A→W 的 `HelloAck`，电脑发不了那条消息（方向反了）。
> 电脑验不过时改发 `AuthFail`（双向），让平板立刻知道"是被拒了，不是网络慢"，
> 而不是干等 5 秒超时。

### DisplayList(0x1D) / SelectDisplay(0x1E)

Windows 端把**可投屏的显示器列表**（主屏 / 副屏）告诉平板端，
平板端据此显示"投屏源"选择器（顶栏的「副屏」按钮 + 设置面板里的下拉框）。

| 字段 | 类型 | 说明 |
|---|---|---|
| `index` | u32 | 显示器序号（`EnumDisplayDevices` 的 iDevNum），也是 `SelectDisplay` 里用的值 |
| `left` / `top` | i32 | 该显示器在**虚拟桌面**上的位置（**有符号**，副屏可能在主屏左边/上边，是负数） |
| `width` / `height` | u32 | 分辨率 |
| `flags` | u8 | bit0 = 是否主显示器（Windows 的"主屏"，任务栏在它上面） |
| `name` | utf8 | 设备名，如 `\\.\DISPLAY1` |

`SelectDisplay` 的 `index`：

* `0xFFFFFFFF` = 整个虚拟桌面（所有屏幕拼在一起，等于镜像模式）
* 其它 = `DisplayList` 里的序号

Windows 端收到后会**换采集目标**并重发 `StreamConfig`（`sourceKind` 变成
`1 = Monitor`），平板端据此重建解码器。

### RequestDisplayList(0x26)

平板 -> Windows，**无 payload**。请求重新枚举显示器（用户插拔了显示器 /
改了 Windows 的扩展屏设置）。Windows 重新枚举后再回一个 `DisplayList`。

| 项目 | 说明 |
|---|---|
| 触发时机 | 用户点平板端的「扫描」按钮（设置面板「投屏源」卡片）；Windows 界面点「扫描」则走 `rescan-displays.flag` 文件 |
| Windows 侧处理 | `LinkSessionRunner.RefreshDisplaysAsync(targetId)` —— 重新枚举后 `DisplaysChanged` 事件更新 Agent 的缓存，作为健康文件里的 `Displays`；同时把新的 `DisplayList` 回给发起方 |
| 兼容性 | 老版本 Windows 收到会走 `default` 分支忽略 —— 不破坏兼容 |

⚠️ **显示器列表必须来自代理会话**（`agent-health.txt` 的 `Displays`），
不能在界面进程里自己枚举 —— 采集发生在代理进程，它通常跑在与界面不同的会话
（服务用 SYSTEM 令牌拉进控制台会话，界面可能在 RDP 会话）。界面自己列出来的是
**本会话**的屏，选了以后代理找不到那块屏 → 不生效（这条 P1 缺陷已修）。

⚠️ 两端的编解码必须逐字节对齐 —— 这条链路跨进程跨语言，
两端分开开发、编译时互相看不见。Android 端有
`DisplayListCrossLangTest`，用 **C# 端真实输出的字节**做断言
（用 `MfTest.exe displayhex` 导出）。

### CtrlAltDel(0x1B)

平板端请求在 Windows 上触发 `Ctrl+Alt+Del`。

**不能靠 `SendInput` 拼按键** —— 这个序列被内核的 SAS 过滤器拦着，
普通注入根本送不进去。必须走 `sas.dll!SendSAS`：

| 调用方 | 参数 | 效果 |
|---|---|---|
| 代理（会话内） | `SendSAS(TRUE)` | SAS 送到**代理自己所在会话**的当前桌面（锁屏时是安全桌面 → 弹出安全选项界面） |
| 服务（Session 0，SYSTEM） | `SendSAS(FALSE)` | SAS 送到**物理控制台会话** —— **只有 Session 0 的 SYSTEM 进程能这么用** |

代理先试本会话；失败（例如控制台会话没有登录用户时返回
`ERROR_NO_SUCH_LOGON_SESSION (1753)`）就写一个请求文件，
由服务用 `SendSAS(FALSE)` 发到物理控制台会话。
TigerVNC 的服务模式也是这个套路（`VNCServerService` 收到 CAD 请求后调 `SendSAS(FALSE)`）。

> Windows 11 24H2 起有 `SoftwareSASGeneration` 策略，
> 策略禁止时软件生成的 SAS 会被忽略（`SendSAS` 仍返回 true）。

### Status(0x19) 标志位

| 位 | 名称 | 含义 |
|---|---|---|
| bit0 (0x1) | `InputUnavailable` | 当前 Windows 会话断开/非活动，**触摸回传注入不了**（RDP 断开后输入桌面交给安全桌面，`SendInput` 被拒）。平板据此提示用户 |
| bit1 (0x2) | `NoPicture` | Windows 端**采集不到画面**（控制台会话没人登录 → 该会话不渲染）。链路是通的但没有帧可发 |
| bit2 (0x4) | `CtrlAltDelSent` | 刚刚发送了 Ctrl+Alt+Del（一次性提示，下一次状态同步就清掉） |
| bit3 (0x8) | `CtrlAltDelFailed` | Ctrl+Alt+Del **没能送达**（目标会话没有登录用户，`SendSAS` 返回 1753） |
| bit4 (0x10) | `SecureDesktop` | Windows 停在**登录界面**（安全桌面）。这时 Windows 禁止注入输入，平板上的点击/键盘都**不会生效** |

> ⚠️ **触摸回传开关不是 Status 标志位** —— 它走 `SetOptions(0x16)` 的 `flags` bit0
> （`OptionFlags.TouchReturn = 0x1`），以及 `Hello(0x01)` 的 `flags` bit0。
> Status 里**没有** `TouchReturnOff` 这一位。

> `SecureDesktop` 的判据是**输入桌面的名字**（`Default` = 正常桌面，`Winlogon` = 安全桌面），
> 与调用线程在哪个桌面无关。早期版本用"前台窗口标题里有没有'登录'"来判，
> 会被普通应用的登录框误伤，状态在"正常桌面/登录界面"之间反复乱翻。

### RemoteLogon(0x1C)

平板上输入 Windows 的账号密码，让 Windows **自己**完成登录。

为什么需要它：物理控制台停在登录界面时，那是在 **Winlogon 的安全桌面**上，
用户态的任何注入 API（`SendInput` / `keybd_event` / `PostMessage` / UIA）
**都进不去** —— 内核只接受物理键盘和安全注意序列。

所以走另一条路：Windows 端收到本消息后

1. 把账号密码写进 `HKLM\...\Winlogon\AutoAdminLogon`（临时）；
2. 注销当前控制台会话 → Windows 自己弹出登录界面并自动填入、自动登录；
3. 登录成功后**立刻删掉**注册表里的明文密码。

> ⚠️ 这是目前**唯一**能在安全桌面上完成登录的办法（不用内核驱动、不用签名）。
> 代价是注册表里会短暂出现明文密码 —— 必须确保第 3 步一定执行到。

### KeyEvent(0x1A)

平板端把按键转成 Windows 虚拟键码后发过来：

* `unicodeChar != 0` → **优先用字符通道**注入（`KEYEVENTF_UNICODE`），
  不依赖键盘布局，中文/符号都能正确输入；
* `unicodeChar == 0` → 用 `vkCode` 注入（功能键、方向键、退格等）。

`modifiers` 位：`1=Ctrl 2=Alt 4=Shift 8=Win`。

> **退格是个特例**：软键盘的退格**不产生按键事件**，
> 它走 `InputConnection.deleteSurroundingText()`。
> 所以平板端用自定义 `InputConnection`（`ConsoleInputView.kt`）把 IME 的删除动作
> 转成 `VK_BACK(0x08)` 再发过来。
>
> Android 的 `KEYCODE_DEL`（67）本身就是退格，
> **向前删除**是单独的 `KEYCODE_FORWARD_DEL` → 映射到 `VK_DELETE(0x2E)`。
>
> 字母/数字必须显式查表：Android 的 keycode 不是 ASCII
> （`KEYCODE_A`=29，而 `'A'`=0x41；`KEYCODE_0`=7，而 `'0'`=0x30），
> 直接相加会得到完全错误的虚拟键码。

## 分辨率自适应

平板端在 `Ready` 里报告自己的**原生分辨率**（screenW / screenH）。

Windows 端据此调整推流尺寸，让平板的缩放系数接近 1（1:1 像素，不发虚）：
平板按视频宽高比等比缩放显示（letterbox），所以

* 视频比屏幕"更宽" → 平板按宽度铺满 → 视频**宽度**取平板宽度；
* 视频比屏幕"更高" → 平板按高度铺满 → 视频**高度**取平板高度。

最终尺寸还要受配置的 `MaxWidth` / `MaxHeight` 上限约束（见 `screenlink.json`）。

## 会话选择（投屏哪个 Windows 会话）

Windows 端可能同时存在多个交互式会话（物理控制台 + RDP）。
服务（Session 0）是唯一能枚举全部会话的进程，它把会话列表写进共享文件，
代理连上平板后通过 `SessionList`(0x17) 把列表转给平板端。

平板端在设置浮层里点选某个会话 → 发送 `SelectSession`(0x18) →

1. 代理收到后把请求写进共享文件并退出；
2. 服务发现请求后杀掉当前代理，在目标会话里重新拉起代理；
3. 新代理重新建链、重新握手、继续推流。

`kind` 取值：`0` = 物理控制台会话，`1` = RDP / 网络会话。

## 副屏选择（投 Windows 的哪块屏幕）

Windows 端可能有多块显示器。**连接建立后**，代理通过 `DisplayList`(0x1D)
把「可投的显示器」列表转给平板端，平板端在设置面板的「投屏源」卡片里
**勾选**（整个桌面 / 主屏 / 副屏 ...）→ 发送 `SelectDisplay`(0x1E)。

⚠️ **列表来自代理会话**（采集发生地），不是界面进程自己枚举的 —— 详见
上面 `RequestDisplayList`(0x26) 那节。

**插拔显示器后**列表会过期，两种方式刷新：

| 在哪点「扫描」 | 走的路径 |
|---|---|
| 平板设置面板 | 发 `RequestDisplayList`(0x26) → Windows 重新枚举 → 回 `DisplayList` |
| Windows 界面 | 写 `%ProgramData%\ScreenLink\rescan-displays.flag` → Agent 下一轮（≤10s）取走即删 → 重新枚举 → 更新 `agent-health.txt` 的 `Displays` + 推 `DisplayList` 给已连的平板 |

Windows 端收到 `SelectDisplay` 后：

1. 采集目标换成该显示器（`sourceKind` 变成 `1 = Monitor`，
   采集区域是它在虚拟桌面上的 `left/top/width/height`）；
2. 赋 `Target` 会置 `_targetChanged`，推流循环看到后**重建编码器并重发
   `StreamConfig`** —— 分辨率变了，平板端必须重建解码器；
3. 触摸坐标照旧按 `origin` 反算回桌面，所以点在副屏上就是点副屏。

⚠️ **代理只能看到自己所在会话的显示器**。代理跑在物理控制台会话时，
RDP 会话里插的显示器它看不见 —— 这时候要么把平板切到那个会话
（见上面的「会话选择」），要么把显示器接到控制台会话。

**没有副屏时**：Windows 只报一块显示器，平板端的「副屏」按钮置灰，
点一下会提示"Windows 只有一块屏幕"。想立刻试副屏效果，
接一个副显示器，或者用 **HDMI 欺骗器**（十几块钱的假 HDMI 头，
Windows 会认为有第二块屏，分辨率由欺骗器决定）。

## 文件传输（电脑 ↔ 平板）

投屏之余的"传文件"：PC → 平板（把电脑上的文件发出去）和
平板 → PC（把平板上的文件发出去），复用同一套消息类型，
靠**谁先发 `FileBegin` 谁就是发起方**（对端收到 `FileBegin` 后就是接收方）。

### 消息类型

| 值    | 名称        | 方向           | payload                                                     |
|-------|-------------|----------------|-------------------------------------------------------------|
| 0x1F  | FileBegin   | 发起方 → 接收方 | nameLen:u16, name:utf8, totalSize:u32 [, reqIdLen:u16, reqId:utf8] |
| 0x20  | FileChunk   | 发起方 → 接收方 | 原始文件字节（分块；单块 ≤ 256KB）                          |
| 0x21  | FileEnd     | 发起方 → 接收方 | 无                                                            |
| 0x22  | FileAck     | 接收方 → 发起方 | savedPathLen:u16, savedPath:utf8 [, reqIdLen:u16, reqId:utf8] |
| 0x23  | FileListReq | 双向            | reqIdLen:u16, reqId:utf8, relPathLen:u16, relPath:utf8       |
| 0x24  | FileListResp| 双向            | 见下                                                         |
| 0x25  | FileGetReq  | 双向            | reqIdLen:u16, reqId:utf8, relPathLen:u16, relPath:utf8       |

⚠️ **0x23 / 0x24 / 0x25 是双向的**（2026-12-10 起）：
谁发 `FileListReq` 谁就是在**浏览对方**的文件，应答走 `FileListResp`。
早先只有「PC 浏览平板」这个方向（PC 发请求），平板端收到 `FileListResp` 直接丢弃 ——
现在平板也会发请求去看电脑上的共享目录，两端都必须**既会发也会收**。


### 字节布局（必须两端逐字节对齐）

* `FileBegin` payload：`nameLen:u16`（UTF-8 字节数）+ `name:utf8` + `totalSize:u32`
  （小端）—— **无填充**（和 `RemoteLogon` 同款"无填充"约定）。
  末尾可选再跟 `reqIdLen:u16` + `reqId:utf8`（见「请求 id」一节）。
* `FileChunk` payload：就是原始文件字节。
* `FileEnd` payload：空。
* `FileAck` payload：`savedPathLen:u16` + `savedPath:utf8`（无填充），
  末尾可选再跟 `reqIdLen:u16` + `reqId:utf8`。

⚠️ **`savedPath` 为空串 = 接收方明确回了「没保存成功」**（磁盘满 / 写盘失败 /
名字被拒 / 空目录不可用）。协议里没有单独的 NACK 消息，用空路径表示失败 ——
老版本对端收到空路径只会多记一行日志，不会崩，所以不需要新的消息类型。

发起方**必须**把空路径判为失败并复位移传输状态：
* C#：`LinkSession.WaitFileAckAsync` 返回空串，`LinkSessionRunner` 据此抛 `IOException`
  （Agent 的 `FileTransferActive` 才会复位，否则后续发送全被 "正在进行中" 拒掉）；
  Ack 等待上限 120 秒，超时 / 断开同样抛 `IOException`。
* 平板：`Listener.onFileSendFailed`，复位移 `fileTransferActive`。
接收方**无论成败都必须回一条 `FileAck`**（失败回空路径）——
以前失败路径直接跳过收尾，发起方要干等 120 秒，两边状态都会永久卡死。

⚠️ **`reqId` 必须放在 payload 的尾部**，不能插在前面：
老版本平板按 `savedPathLen:u16 + savedPath:utf8` 解析，
`reqId` 一旦放前面，它会把 reqId 的长度当成路径长度 —— 解析出乱码路径。
放尾部时老解析器读完路径就停，多出来的字节自然忽略，完全兼容。

### 请求 id（reqId）

`reqId` 用来把「一次请求」和「它对应的应答」配对起来。

* 用户自己在平板上点的发送 → **空串**（不带这一段，字节数与老格式完全一样）；
* PC 端「浏览平板文件」请求下载某个文件 → PC 生成一个 id，
  平板在 `FileBegin` 里**原样带回**，PC 收到文件时就知道「这个是我请求的那个」，
  不会和用户手动发的文件混在一起。

没有 reqId 时行为与从前完全一致 —— 老版本平板/PC 不带这一段也能互通。

### 状态机

```
发起方: FileBegin(name, totalSize[, reqId]) -> FileChunk* -> FileEnd
接收方: FileBegin -> FileChunk* -> FileEnd -> FileAck(savedPath[, reqId]) -> 完成
```

* 发起方等收到 `FileAck` 后（C#：`LinkSession.FileTransferAcked`；
  平板：`Listener.onFileSent`）认为传输成功，拿到对方保存的路径 `savedPath`。
* 接收方收到 `FileEnd` 后把收到的数据写到**临时文件**（C#：`LinkSession` 边收边写
  `%TEMP%\screenlink-recv-*.part`；平板：写 `getExternalFilesDir(null)/.recv-*.part`），
  再把它移到最终位置 / 改名，然后回 `FileAck(savedPath)` 完成握手。
* **不要用内存缓冲整文件**：平板发个 1GB 视频，攒进 `MemoryStream` 就是 1GB 常驻，
  x86 进程直接 OOM。两端的接收路径都必须是流式的。
* 目标文件已存在时两端都自动改名 `<名> (1).<扩展名>`，不覆盖用户已有文件。
* ⚠️ **收到 `FileBegin` 一定意味着「对端是发起方」**。
  早先 C# 端用「我是不是发起方」的标志来判断方向，而那个标志从不复位 ——
  于是「电脑发过一次文件之后，平板再发过来的文件会被静默丢弃」
  （不建临时文件 → 不触发事件 → 文件没了，日志里也看不出异常）。
  现在收到 `FileBegin` 一律按接收方处理，`MfTest.exe ftloop` 有回归用例守着这条。
* ⚠️ **同一时刻只允许一个文件传输**。协议没有传输 id，两个方向的传输一旦交叉，
  两边的 `FileChunk` 会互相串到对方的文件里 —— 两个坏文件，而且双方都以为成功了。
  两端都在发起前检查「有没有传输在进行」。
  万一真的交叉了（一边点击发送的同时对端也开始发），两端都以**收到的
  `FileBegin` 为准**：本机那一轮作废，发起方那边会收到「传输已被作废」的失败
  （C# `WaitFileAckAsync` 抛 `IOException`；平板停止继续发 Chunk），
  不会静默把两个方向的数据混在一起。

### 浏览文件（两个方向通用）

```
发起方 -> 对端: FileListReq(reqId, relPath)
对端 -> 发起方: FileListResp(reqId, relPath, roots[], entries[])
发起方 -> 对端: FileGetReq(reqId, relPath)
对端 -> 发起方: FileBegin(name, size, reqId) -> FileChunk* -> FileEnd
发起方 -> 对端: FileAck(savedPath, reqId)
```

`relPath` 一律是**相对路径**（用 `/` 分隔，`""` 表示根），第一段是「根」的 id。
两端的根各自定义：

| 端 | 根 id | 含义 |
|---|---|---|
| 平板 | `sdcard` | 整个内置存储（`/storage/emulated/0`），需要「所有文件访问」（`MANAGE_EXTERNAL_STORAGE`）；没授权时这个根不出现 |
| 平板 | `recv` | App 自己的接收目录（`getExternalFilesDir(null)`），普通 `File` 就能读 |
| 平板 | `saf` | 用户在「手机上的」页签里选的文件夹（SAF 树），覆盖相册 / 下载 / U 盘 |
| PC | `share0` / `share1` / … | Windows 设置里「共享目录」卡片配的每个文件夹，按顺序编号 |

⚠️ **不要传绝对路径**（`/storage/emulated/0/...` 或 `C:\Users\...`）：
Android 11+ 上读不到，而且对端不该依赖另一台机器的存储布局。
另外 PC 端的 `shareN` 编号让平板**看不到盘符**，也爬不出共享目录之外。

* `FileListResp` payload：
  `reqIdLen:u16, reqId:utf8, relPathLen:u16, relPath:utf8` +
  `rootCount:u8` + `{ rootIdLen:u16, rootId:utf8, rootNameLen:u16, rootName:utf8 }*` +
  `count:u32` + `{ nameLen:u16, name:utf8, size:u32, flags:u8, mtime:u64 }*`
  （`flags` bit0 = 是目录；`rootCount` 只在列根时有内容）。
  任何长度对不上（截断 / 老版本格式）解析方一律当「读不到」处理，**不许抛异常**
  （抛异常会把接收线程打死）。
* 下载 / 上传走的是**已有的** `FileBegin/Chunk/End`，只是 `FileBegin` 里带上了 reqId ——
  不需要新的传输类型。

### 安全边界（两端都要做，不能只靠协议层）

协议层「`..` / 含斜杠 / 空段一律拒掉」只是**第一道**。真正拦住越界的是
**规范化路径前缀比对**：

* PC 端 `SharedFolderBrowser.Resolve()`：拼出 `root + 相对路径` 后用
  `Path.GetFullPath` 规范化，再比 `startswith(rootFullPath + separator)`。
  只靠字符串拒 `..` 挡不住符号链接 / 大小写差异 / `C:\a\..\..\b` 这类写法。
* 平板端 `BrowsePath` / `resolveExternal()`：`..` 逐段拒，再 `canonicalFile` 比前缀
  （双保险）。
* **越界和「不存在」返回同一个结果**（null / 空），不区分 ——
  否则对端能靠「报错 vs 空」探测路径是否存在。


### 触发方式

* **PC → 平板**：Windows 托盘图标右键 →「文件传递…」打开独立窗口
  （`FileTransferWindow`）——选文件 / 拖拽进队列 → 点「发送到平板」。
  界面进程**不持有链路**（服务模式下链路在代理进程里，且两者可能在不同会话），
  所以走 `%ProgramData%\ScreenLink\` 下的文件：
  * `file-send-request.json`（界面写、代理读）：`{ id, paths[] }`，一次性取走即删；
  * `file-transfer.json`（代理写、界面每 500ms 读）：当前进度 + 最近 100 条传输记录。
  代理用 `FileTransferReporter` 写这个文件（进度按 200ms 节流，先写 `.tmp` 再改名，
  免得界面读到半截 JSON）。
  旧的 `send-file.flag`（写一行路径）**仍然兼容**，但不再有进度回传。
* **平板 → PC**：顶栏「文件」按钮 → 文件传递面板，**三个页签**：
  「电脑发来的」（App 接收目录，点一条发回电脑）、
  「手机上的」（先选一个库内文件夹后浏览，`ACTION_OPEN_DOCUMENT_TREE` +
  `takePersistableUriPermission`；有「所有文件访问」时也能看整个存储）、
  「电脑上的」（**反向浏览**：发 `FileListReq` 看电脑设置里的共享目录，
  点文件 = 下载到平板）。发送走 `ScreenLinkService.sendLocalFileToWindows`
  或 `sendFileToWindows`（Begin → Chunk → End → 等 Ack），**边读边发**不整文件进内存，
  且用 `sendFrameBlocking` —— 普通 `sendFrame` 队列满会丢帧，对视频只是闪一下，
  对文件就是坏文件。
* **PC 浏览平板文件**：同一个「文件传递」窗口里的「平板上的文件」区域。
  界面写 `%ProgramData%\ScreenLink\file-browse-request-<id>.json`，
  代理取走后发协议消息，再把结果写回 `file-browse-result-<id>.json`，界面轮询读。
  * **每个请求一个文件**（不是共用一个）：用户可能连点两个文件，
    共用一个文件会互相覆盖；代理处理请求要时间（列目录 1~2 秒、下载几十 MB 更久），
    这期间界面可能又发了新请求 —— 共用一个文件的话新请求会被旧的清掉。
  * 结果里的 `ErrorCode` 是**机器可读的**（`not_connected` / `timeout` / `io_error`），
    界面据此选本地化文案，不去依赖 `Error` 的措辞。
* **平板浏览电脑文件（反向）**：Windows 设置页 →「共享目录」卡片里配若干文件夹
  （拒绝整盘根，避免把 C:\ 全摊出去），存进 `screenlink.json` 的 `SharedFolders`。
  Agent 检测到配置变化就重建 `SharedFolderBrowser`（实时生效，不用重启服务/平板）：
  * 平板发 `FileListReq` → Agent 回 `FileListResp`（Agent 日志「平板浏览电脑: share0（N 项）」）；
  * 平板发 `FileGetReq` → Agent 用 `SendFileFromStreamAsync` **流式**回传，带 reqId，
    落盘复用 `FileBegin/Chunk/End` → 平板接收目录；
  * 平板端用 `filesPcReqId` 丢弃过期回包（连点两次「上一级」会并发两个请求）。

### 发送前先确认链路

界面点「发送」和代理真正发送**都要确认链路已连接**：

* 界面看代理写的健康文件（`agent-health.txt`）里的 `LinkConnected`；
* 代理在 `SendFilesAsync` 里再确认一次（`LinkSessionRunner.IsLinkConnected`）。

两边隔了最多 1 秒（代理轮询周期），平板可能刚好在这一秒掉线 ——
不确认的话就是「把文件发给空气」：文件被标记成已发，平板其实什么都没收到。
`LinkConnected` 字段是为此专门加的（光看 `Transport` 不行 ——
代理在等设备接入时常驻着，那时 `Transport` 也是空串）。

## 触摸回传的双向控制

触摸回传开关在 **两端都可控制**，以平板端（Android）为准：

* 平板端切换开关时，发送 `SetOptions`(0x16) 通知 Windows 端；
* Windows 端收到后更新自身的开关状态；
* Windows 端在 `Hello` 的 flags bit0 中携带当前状态，平板端据此初始化开关。

这样用户在平板上关掉回传，Windows 端也会立即停止注入鼠标事件。

## Input 事件

`kind` 取值：

| 值 | 含义      | 说明                                                          |
|----|-----------|---------------------------------------------------------------|
| 0  | Down      | 手指按下                                                       |
| 1  | Move      | 拖动中（pressure 可为 0）                                    |
| 2  | Up        | 抬起                                                           |
| 3  | Cancel    | 取消（系统手势打断）                                          |
| 4  | Scroll    | 滚轮，`y` 字段承载滚动量（**滚轮格数**，正数向上，可以是小数）|

> ⚠️ **Scroll 的 `y` 是"滚轮格数"（notch），不是"每秒多少屏"**。
> 早期版本用的是"屏/秒"，Windows 侧用 `(int)` 截断 → 慢速滑动直接变成 0（滚不动），
> 快速滑动又一下子跳好几屏。现在：
>   * 平板端：一次甩动按惯性（0.25 秒）换算成格数，并**拆成 5 步、每步隔 40ms** 发出去
>     → Windows 上是平滑滚动；
>   * Windows 侧：把小数零头**累积**起来，攒够一整格才发 → 一格都不丢。
> 一格滚轮 = `WHEEL_DELTA(120)`，与 Windows 物理滚轮一致。

`x` / `y` 是 **归一化到 [0,1] 的视频内容坐标**（不是屏幕像素）。
Android 端用 `StreamConfig` 里的 `regionW/regionH` 做比例，Windows 端再用
`originX/originY` 把归一化坐标映射回桌面绝对坐标，再做鼠标注入。

## 握手时序

### v2：带配对认证（当前）

```
Windows                                              Android
  |                    accept()                        |
  |<-- Ready (version=2, 设备名, 分辨率, auth, nonce) ---|  ← 平板**先**发，nonce 在这里
  |---- Hello (version=2, deviceId, macW) ------------->|  ① 验版本
  |                                                    |  ② 验 macW（要认证时）
  |<--- HelloAck (version=2, result=0, macA) -----------|  ③ 回平板方向的 macA
  |---- 验 macA（证明双方拿着同一把 K） --------------->|
  |<-- StreamConfig ------------------------------------|
  |<-- VideoParams -------------------------------------|
  |<-- SessionList -------------------------------------|
  |<-- VideoFrame ... --------------------------------->|  解码显示
  |<-- Stats (每 1s) -----------------------------------|
  |<-- Input (触摸回传) ---------------------------------|
  |<-- SelectSession (平板请求切换会话) ------------------|
```

**关键顺序**：

1. **平板先发 `Ready`** —— 里面带 16 字节 `nonce`。电脑**等 `Ready` 到了才发 `Hello`**，
   因为它需要这个 nonce 才能算 MAC。这样就把 nonce 塞进了已有的往返里，
   **零额外往返**（不需要单独的"挑战"消息）。
2. 电脑发 `Hello`（带 `deviceId` + `macW`）。
3. 平板验 `macW` 通过 → 回 `HelloAck`（带 `result=0` + `macA`）。
4. 电脑验 `macA` 通过 → 握手完成，开始推流。
5. 之后 `StreamConfig` / `VideoParams` / `SessionList` / `VideoFrame` 依次下发。

### 认证失败的路径

```
Windows                                              Android
  |<-- Ready (auth=1, nonce) ---------------------------|
  |---- Hello (deviceId, macW) ------------------------>|
  |                                  验不过 → 关连接    |
  |<--- AuthFail (result=1/2/3/4, msg) -----------------|  ④ 平板拒：直接发这句
  |                   （平板关 socket，电脑 1~5s 后重连）
```

或者反方向：

```
  |<-- Ready (auth=1, nonce) ---------------------------|
  |---- Hello (deviceId, macW) ------------------------>|
  |                                  macW 过了，等 macA |
  |<--- HelloAck (result=0, macA) -----------------------|
  |   验 macA 不过 → 电脑发 AuthFail                    |
  |---- AuthFail (result=1, msg) ---------------------->|  ⑤ 电脑拒
```

* Android 端 **必须** 在 `HelloAck` 之后才发送 `Input`。
* ⚠️ **认证通过之前，除 `Hello` / `AuthFail` 以外的一切消息都必须丢弃**。
  否则认证形同虚设：对端不用发对 `Hello`，直接推 `StreamConfig` + `VideoFrame`
  就能把画面送上平板，甚至能发 `FileBegin` / `SessionList`。
  两端都实现了这个闸门（`helloAckSent` / `Authenticated`），
  握手前的业务消息**缓存或丢弃**，不是"先处理再验"。
* Windows 端收到 `VideoFrame` 之外的消息时不得打断推流。

## 配对认证（v2 新增）

完整设计见 `docs/PAIRING-PLAN.md`。这里只记协议层面的约定。

### 谁需要认证：只看对端地址，不看配置

| 情形 | 对端地址 | 要不要认证 |
|---|---|---|
| USB（`adb forward`） | 回环（`127.0.0.1` / `::1` / `localhost`）且**是电脑连进来的** | **不需要** |
| WiFi（电脑拨号） | 平板的局域网 IP | 需要 |
| WiFi（平板主动连进电脑） | 电脑的局域网 IP | 需要 |

平板端判据（`needsAuth`）：`port != 0`（平板自己拨出去的）→ 一定是网络 → 要认证；
`port == 0`（电脑连进来的）→ 看对端地址是不是回环。

⚠️ **不能靠配置里的 `LinkMode` 判断**：`auto` 时插着线走 USB、拔了线走 WiFi，
而监听口一直开着（任何模式都会 `accept`）。按配置判会出现"用户以为是 USB、
实际是网络"这种放行。Windows 端同理 —— 只有 adb 拨号那一处把
`IsUsbTransport = true`，别处一律 false。

### payload 布局（必须两端逐字节对齐）

```
Hello (0x01, W→A), 56 字节:
  version:u32=2 | flags:u32 | deviceId:16B | mac:32B

Ready (0x11, A→W):
  version:u32=2 | nameLen:u16 + name:utf8 | screenW:u32 | screenH:u32
  | auth:u8 | nonce:16B

HelloAck (0x15, A→W), 37 字节:
  version:u32=2 | result:u8 | mac:32B

AuthFail (0x27, 双向):
  result:u8 | msgLen:u16 + msg:utf8
```

`auth` 取值：`0` = 不需要认证（USB），`1` = 需要认证（网络）。
不需要认证时 `nonce` 仍然填 16 字节（全 0），让布局固定、解析不分支。

`result` 取值：

| 值 | 含义 | 谁发 |
|---|---|---|
| 0 | OK | 平板（`HelloAck`） |
| 1 | `KEY_MISMATCH` —— 配对码/密钥对不上（电脑可能重新生成过配对码） | 双方 |
| 2 | `NOT_PAIRED` —— 平板还没配过这台电脑，需要输入配对码 | 平板 |
| 3 | `BAD_VERSION` —— 协议版本不匹配，请两端一起升级 | 平板 |
| 4 | `THROTTLED` —— 尝试次数太多，被临时限速 | 平板 |

### 密钥与 MAC

```
K    = PBKDF2-HMAC-SHA256(配对码, salt = deviceId ‖ "ScreenLink-Pair-v1", 600_000 轮, 32B)
macW = HMAC-SHA256(K, "SCREENLINK-AUTH/W" ‖ deviceId ‖ nonce)   ← 电脑→平板
macA = HMAC-SHA256(K, "SCREENLINK-AUTH/A" ‖ deviceId ‖ nonce)   ← 平板→电脑
```

* 前缀 `SCREENLINK-AUTH/W` 与 `/W`、`/A` **两端必须逐字节一致**，否则 MAC 永远对不上。
* **PBKDF2 只在首次配对时跑一次**（≈200~400ms）。之后双方只存派生的 `K`，
  日常重连只做 HMAC（微秒级）。
* **nonce 每条连接都换** → 录下来的 MAC 重放无效（重放的下一条连接 nonce 不同）。
* `macW` 和 `macA` **方向不同**（前缀不同），防止把对端发的 MAC 原样反射回来冒充通过。

### 首配 / 重连 / 重新生成

| 场景 | 平板状态 | 结果 |
|---|---|---|
| 首次 WiFi 连接 | 没有这台电脑的 `K` | `NOT_PAIRED` → 弹窗输码 → 记住 `K` |
| 日常重连 | 有 `K` | 直接 HMAC 验过，**静默**（不弹窗） |
| 电脑点了「重新生成」 | 还是旧 `K` | `KEY_MISMATCH` → 弹窗输新码 → 覆盖旧记录 |
| USB 连接 | — | `auth=0`，整个认证跳过 |

> ⚠️ **"对不上"不等于"有人在猜码"**。上面第二种 `KEY_MISMATCH` 是用户主动换码
> 的正常结果，平板只是在用旧密钥重试，它没有任何猜测能力。
> 所以**两端都只在"用户刚输入的码被验错"时计数限速**；库里那把旧密钥对不上
> **不计数**。否则电脑每 1~5 秒自动重连，40 秒就攒满 8 次失败 → 硬锁 15 分钟，
> 用户还没输完新码就被锁在外面（2026-12-12 实测踩到并修复）。
> 详见 `docs/PAIRING-PLAN.md` 第五节。

### 上线自测

`MfTest.exe auth` 会用固定的 `code / deviceId / nonce` 打印跨语言测试向量，
Android 端 `LinkAuthTest.kt` 断言同一批字节。改任何一处 crypto 都必须重跑这个，
否则两端会"各自自洽但互相验不过"。

## 拥塞控制（在途帧数）

平板端每秒发一次 `Stats`，其中 `pendingFrames` 是**在途帧数**：
已经喂给解码器、但还没显示出来的帧数。

Windows 端据此调整发送节奏：

* `pendingFrames > 2` → 说明我们发太快了 → **暂停**一小会儿让平板把队列消化掉；
* `pendingFrames == 0` → 解码器饿着了 → 立刻恢复发送。

**为什么用"在途帧数"而不是"延迟毫秒数"？**

延迟（`decodeMs`）在解码器空闲时是**陈旧值**（不会更新），
两端会互相等待：我们等延迟下降，它等我们发帧 → 死锁。
在途帧数是实时的，没有这个问题。

另外，**单纯降低发送速率并不能减少延迟** ——
解码队列深度是固定的（MediaCodec 内部缓存十几帧），
帧率越低，同样的队列深度换算成的时间越长。
所以控制手段是"暂停"而不是"降速"。

> ⚠️ `pendingFrames` 必须是**真实在途数**（喂进去 +1、输出 -1 的计数器）。
> 早期版本用"入队时间戳队列的长度"来算，而那个队列被限制成最多 16 个元素 ——
> 真的积压超过 16 帧时读数被**卡在 16**（Windows 端以为严重积压 → 一直放慢），
> 解码器重建时队列被清零 → 读数瞬间归零（Windows 端以为你饿着了 → 猛发）。
> 两头都不准，表现为帧率上不去（18 fps 而不是 30 fps）。

## 平板端解码的看门狗

| 看门狗 | 触发条件 | 动作 |
|---|---|---|
| 解码器无输出 | 喂了帧但 3 秒内一个输出都没有 | **重建 MediaCodec**（CSD 保留，等下一个 IDR） |
| 解码线程卡死 | 解码线程 3 秒没有任何进展 | **整个重建解码器**（新实例 + 重新绑 Surface） |
| 丢帧自愈 | 连续丢帧超过 10 帧 | 改为**照常显示**（宁可画面旧，也不能没有画面） |

第二个看门狗针对的是这个坑：`releaseOutputBuffer(index, true)` 在 Surface 的
BufferQueue 满了时会**阻塞**。平板息屏 / 应用退到后台时 SurfaceView 可能停止消费缓冲区，
解码线程就永久卡在那里 —— 画面定格、fps 变 0，而 Windows 端看起来一切正常。

卡住的线程没法自己恢复（它正阻塞在那个调用里），
也不敢从别的线程去动它的 MediaCodec（非线程安全），
所以只能**整个重建解码器**。

## H.264 细节

* **Annex-B**（`00 00 00 01` 起始码）格式，一个访问单元一包（不含长度前缀）。
* **每个 IDR 帧前必须带 SPS + PPS**（NAL 类型 7 / 8），保证中途接入也能立即解码。
* Android 端解码器初始化：
  1. 从码流中扫出 SPS（type 7）与 PPS（type 8）；
  2. `csd-0` = SPS（带 4 字节起始码），`csd-1` = PPS（带 4 字节起始码）；
  3. 之后按 Annex-B 访问单元喂给 `MediaCodec`（`video/avc`）。
* 分辨率必须与 `StreamConfig` 一致；变更分辨率时 Windows 端会重发 `StreamConfig`
  并重置解码器（Android 端收到与当前不同的分辨率即重建 MediaCodec）。
* 色彩：BT.601 limited range，NV12 输入 / 解码器输出为标准 YUV420。

## 错误处理

* Android 端 `accept()` 后若 **20 秒**内没有收到 `Hello`，主动断开并回到 `accept()`
  （`HELLO_TIMEOUT_MS = 20_000`）。
* Windows 端断线后自动重连（指数退避 0.5s → 5s），重连后重新发送
  `Hello` / `StreamConfig` / `VideoParams`。
* 视频流使用 TCP，**15 秒**未收到数据视为异常（`STREAM_TIMEOUT_MS = 15_000`）。
  ⚠️ 原来写的是 5 秒 —— 太短了：Windows 端在"采集目标没有画面"时一帧都发不出来
  （只能靠 2 秒一次的心跳保活），5 秒就会超时断开，变成"连上→断开→重连"的死循环。
