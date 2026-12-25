# ScreenLink — Windows → 安卓平板 副屏投屏

**中文** | [English](README.en.md)

把 Windows 上的窗口/桌面实时投到安卓平板，平板可当副屏使用；平板上的触摸会回传到 Windows，
在平板上点一下就等于在 Windows 上点一下。

```
Windows 端 (服务 + 会话代理)                USB (ADB 隧道)              Android 端 (Kotlin)
┌──────────────────────────────┐          ┌─────────────────┐        ┌────────────────────┐
│ ScreenLink.Service (Session 0)│          │                 │        │  TCP 服务端 :5000  │
│  · 守护进程 / 日志 / 自动拉起   │          │                 │        │   ↓                │
│   ↓ CreateProcessAsUser      │          │                 │        │ MediaCodec H.264  │
│ ScreenLink.Agent (交互式会话)  │          │                 │        │   ↓                │
│  · 采集 GDI/PrintWindow       │  ──TCP──▶ │  adb forward    │ ──TCP──▶ │  SurfaceView 显示  │
│  · BGRA→NV12                 │          │                 │        │   ↓                │
│  · Media Foundation H.264     │          │                 │        │ 触摸 → 回传 Windows│
└──────────────────────────────┘          └─────────────────┘        └────────────────────┘
```

## 为什么是「服务 + 代理」两个进程

Windows 服务跑在 **Session 0**（服务会话），与用户的交互式桌面是隔离的。实测：

| 环境 | 窗口站 | 屏幕 DC 抓取 | 枚举窗口 |
|---|---|---|---|
| 交互式会话（Session 1+） | `WinSta0` | ✅ | ✅ |
| Session 0（服务） | `Service-0x0-xxxx$` | ❌ 失败 | ❌ 0 个 |

所以架构拆成两层：

- **ScreenLink.Service**（Session 0，SYSTEM 身份，常驻）
  加载配置、写日志、监视用户登录状态、用 `CreateProcessAsUser` 把代理拉进交互式会话；
  代理崩溃后自动退避重启。
- **ScreenLink.Agent**（交互式会话，用户身份，无界面）
  真正干活：采集 → 编码 → 经 ADB 隧道推流，并注入平板回传的触摸。

> 跨会话启动时 `STARTUPINFO.lpDesktop` **必须留空**。指定任何桌面名都会让进程以
> `0xC0000142 (STATUS_DLL_INIT_FAILED)` 秒退；留空时系统会自动把进程放到该会话
> 自带的 `WinSta0\Default`，正是我们要的。

## 目录结构

```
docs/
  PROTOCOL.md            两端通信协议（唯一契约，v2）
  PAIRING-PLAN.md        WiFi 配对认证：威胁模型 / 密钥 / 限速 / 验收
  MULTI-INSTANCE-PLAN.md 平板同时接多台 Windows（四宫格）
  GENERALIZATION-PLAN.md 通用化路线（去机器依赖 / 安装器 / 驱动签名）
  MF-ENCODER-NOTES.md    Media Foundation 编码器踩坑记录（重要）
  SERVICE-ARCHITECTURE.md 服务化架构：Session 0 限制、跨会话拉起代理的坑
  PERFORMANCE.md         性能与延迟实测数据（各环节耗时、采集方式对比）
windows/
  ScreenLink.Windows.Core/     核心库：协议、采集、编码、传输、配置
  ScreenLink.Service/          Windows 服务宿主（Session 0）
  ScreenLink.Agent/            会话代理（交互式会话，干活的那个）
  ScreenLink.Windows/          WPF 主程序（带界面 + 托盘，可选）
  MfTest/                      编码器/采集/协议/文件/认证自测程序
  publish/                     发布产物（含 adb.exe）
android/                       Android 端（Kotlin）
installer/                     Inno Setup 安装包（ScreenLink.iss + build-installer.ps1）
tools/
  install-service.ps1    安装为 Windows 服务（管理员）
  uninstall-service.ps1  卸载服务
  build-up.ps1           一键出绿色版（UP\Windows + UP\android）
  install-virtual-display.ps1  装虚拟显示器
  gen-mf-interop.ps1     从 mingw 头文件生成 COM interop
  mock-android.js        模拟安卓端，用于联调
  fake-windows.py        假 Windows（验证平板多路）
```

## 快速开始（推荐：装成服务，无需交互）

### 1. 编译 + 安装

```powershell
# 需要管理员权限的 PowerShell
powershell -ExecutionPolicy Bypass -File tools\install-service.ps1
```

脚本会：

1. 发布 `ScreenLink.Service` 与 `ScreenLink.Agent` 到 `C:\Program Files\ScreenLink`
2. 附带 `adb.exe`（platform-tools）
3. 注册为 Windows 服务（**自动启动**，崩溃自动重启）
4. 写入默认配置 `%ProgramData%\ScreenLink\screenlink.json`
5. 启动服务

卸载：

```powershell
powershell -ExecutionPolicy Bypass -File tools\uninstall-service.ps1          # 保留配置
powershell -ExecutionPolicy Bypass -File tools\uninstall-service.ps1 -RemoveFiles
```

**另外两种装法**（按需选）：

| 方式 | 命令 | 产物 |
|---|---|---|
| 绿色版（解压即用） | `powershell -File tools\build-up.ps1` | `UP\Windows\`（三件套 + adb）+ `UP\android\ScreenLink.apk` |
| 安装包（Inno Setup） | `powershell -File installer\build-installer.ps1` | `installer\output\ScreenLink-Setup-1.0.0.exe` |

绿色版是共享目录结构（三个 exe 共用一份 `ScreenLink.Windows.Core.dll`），
比三个单文件 exe **省一半体积**、启动速度一样；装包额外做服务注册 / 快捷方式 / 卸载。

### 2. 平板端准备

1. 平板「设置 → 关于平板电脑 → 连续点击版本号」开启开发者选项
2. 开发者选项里开启 **USB 调试**
3. 用 USB 连接电脑，在平板上勾选「一律允许使用这台计算机进行调试」
4. 平板端应用需先手动打开一次完成权限授权（之后 Windows 端会自动拉起它）

安装 APK（MIUI 上 `adb install` 常被安全中心拦下，改用 `pm install` 可以装上）：

```powershell
adb push android\app\build\outputs\apk\debug\app-debug.apk /data/local/tmp/screenlink.apk
adb shell pm install -r -g /data/local/tmp/screenlink.apk
```

### 3. 用起来

服务启动后自动完成一切，**不需要点任何按钮**：

- 用户登录桌面 → 服务自动在交互式会话拉起代理
- 插上 USB → 自动建立隧道、拉起平板应用、完成握手、开始推流
- 拔掉 USB → 自动断开；重新插上 → 自动恢复
- **走 WiFi 时**平板第一次会要配对码：在 Windows「连接方式」页看到 6 位数字，
  在平板上输一次即可（之后静默重连）。详见下面「配对码」一节

常用命令：

```powershell
Get-Service  ScreenLink            # 查看状态
Stop-Service ScreenLink            # 停止（同时结束代理）
Start-Service ScreenLink           # 启动
Get-Content C:\ProgramData\ScreenLink\logs\screenlink-20261201.log -Tail 50   # 服务日志
Get-Content C:\ProgramData\ScreenLink\logs\agent-20261201.log -Tail 50        # 代理日志
```

### 4. 配置

编辑 `%ProgramData%\ScreenLink\screenlink.json`（改完重启服务生效）：

```jsonc
{
  "Enabled": true,          // 关掉后服务只写日志不投屏
  "Source": "screen",       // screen | window | region | display | session0
  "AgentSession": "console",// console = 物理控制台会话（TigerVNC 式：投控制台画面，不投远程桌面）
                            // auto    = 当前活动的交互式会话（远程时就是 RDP 会话）
  "LockSession": true,    // 锁定：绝不许切到 RDP 远程桌面
                            //   - 平板端的"切换会话"请求被忽略
                            //   - 控制台没画面时也不自动回退到交互式会话
                            //   - 投给平板的会话列表只剩控制台一个（平板不显示切换入口）
  "CaptureDesktop": "input",// input = 输入桌面（屏幕当前内容）；default = 会话默认桌面
  "WindowTitle": "",        // 标题子串匹配（大小写不敏感）；留空 = 当前前台窗口
  "DisplayName": "",        // Source=display 时按名字选屏（设备名或友好名）
  "DisplayIndex": -1,       // Source=display 时按序号选屏；-1 = 自动
  "Region": { "X": 0, "Y": 0, "Width": 1280, "Height": 720 },
  "Fps": 30,
  "Bitrate": 8000000,
  "MaxWidth": 2048,         // 推流宽度上限（0 = 不限）
  "MaxHeight": 2048,        // 推流高度上限（0 = 不限）
  "TouchReturn": true,      // 是否把平板触摸注入 Windows
  "LinkMode": "auto",       // auto | usb | wifi —— 见下面「三种连接模式」
  "WifiHost": "",           // 平板的局域网 IP；留空 = 靠 UDP 广播自动发现
  "Port": 50000,
  "BroadcastMode": false,   // true = 同一画面同时发给局域网里所有平板
  "BroadcastMaxPeers": 8,
  "SharedFolders": [],      // 平板能浏览的目录（PC 端绝对路径，拒绝整盘根）
  "AutoLaunchAgent": true,  // 是否由服务自动拉起代理
  "AgentPath": "",          // 留空 = 同目录下的 ScreenLink.Agent.exe
  "LogDirectory": "",       // 留空 = %ProgramData%\ScreenLink\logs
  "AndroidPackage": "com.screenlink.android",
  "AndroidActivity": "com.screenlink.android.MainActivity",
  "PairingCode": "123456",  // WiFi 连接的配对码，首次运行自动生成（6 位数字）
  "DeviceId": "…"           // 本机 16 字节标识（32 位十六进制），首次运行自动生成
}
```

> **默认投的是物理控制台画面**（`AgentSession: "console"` + `LockSession: true`），
> 和 TigerVNC / RealVNC 服务模式一致：人远程连进来时，平板上看到的是
> 工位上那块屏，**不是远程桌面本身**。
>
> `LockSession: true` 保证**绝不会**悄悄切到 RDP 远程桌面：
> 平板端的切换请求被忽略，控制台黑屏时也不会自动回退（宁可黑屏，
> 也不投错画面 —— 黑屏能一眼看出"控制台没画面"，投错了根本看不出来）。
> 想看"用户正在用的桌面"就改成 `"AgentSession": "auto"`。

### 虚拟显示器（把程序模拟成显示器）

这台机器的 USB-C 口是 DP 输出，没接显示器时分辨率是 `0×0`，Windows 不会往上面画东西。
给会话一个真实存在的渲染目标有三条路：

| 方案 | 做法 | 代价 |
|---|---|---|
| A. 真实显示器 | USB-C 口插一块 DP 显示器 → `DISPLAY2` 立刻有分辨率 | 要一块屏，零开发量 |
| B. 虚拟显示器 | 装 IddCx 间接显示驱动（微软 `IddSampleDriver` / `spacedesk`） | 需要 WDK 编译 + 驱动签名 |
| C. 复用系统自带虚拟屏 | RDP 会话里已有 `Microsoft Remote Display Adapter` | 只在 RDP 会话里有效 |

```powershell
powershell -File tools\install-virtual-display.ps1          # 枚举/安装/验证
powershell -File tools\install-virtual-display.ps1 -Installer D:\dl\spacedeskDRIVER.exe
```

装好之后把 `Source` 改成 `"display"`、`DisplayName` 填那块屏的名字即可
（代理启动时会把所有显示设备打印到日志里）。

## 三种连接模式

`LinkMode` 决定 Windows 端怎么找平板：

| 模式 | 行为 |
|---|---|
| `auto`（默认） | 先走 USB；没插线就找 WiFi。拔掉线会自动切换到 WiFi，不用改设置 |
| `usb` | 只认 USB（adb forward 隧道），不接 WiFi |
| `wifi` | 只走 WiFi，平板不用开 USB 调试。`WifiHost` 留空就靠 UDP 广播（端口 5001）自动发现 |

平板端也有一个「网络模式」开关（默认关）。两边是**双向**的：平板要切 WiFi 得先在
Windows 端把模式改成 `auto` / `wifi`，否则平板那个开关是灰的。

## 配对码（WiFi 认证）

USB 线走的是 `adb forward` 隧道 —— 只有本机回环能进，不出来也不进去，
所以**不需要任何认证**。WiFi 不一样：5000 端口对整个局域网开放，
所以 v2 协议要求每条网络链路都过配对认证。

做法：

1. Windows 首次运行生成一个 **6 位配对码**，显示在「连接方式」页的「配对码」卡片里
   （也能在 `screenlink.json` 的 `PairingCode` 里看到）。
2. 平板第一次用 WiFi 连这台电脑时弹框，输入那 6 位数字。
3. 两端各自用 `PBKDF2-HMAC-SHA256(码, deviceId + "ScreenLink-Pair-v1", 600000 轮)`
   派生出同一把密钥 `K`，之后每次连接只做一次 HMAC 校验（微秒级，不重复跑 PBKDF2）。
4. 平板把 `K` 存进自己的 prefs —— **存的是派生密钥，不是明文配对码**。
5. 以后重连静默通过，不再问。

点「重新生成」会换一个新码，**所有用 WiFi 连过的平板都要重新输一次**
（USB 不受影响）。这是设计上的取舍：换了码就等于作废了所有旧密钥。

⚠️ **安全边界**：

- 「是不是 USB」判的是**对端地址**（回环 + 电脑连进来的），不是配置里的 `LinkMode`。
  `auto` 时插线走 USB、拔线走 WiFi，按配置判会误放行网络链路。
- 认证通过之前，除握手消息外的**一切业务消息都被丢弃** ——
  否则对端不发 `Hello` 直接推视频帧就能出画面，认证等于没有。
- **6 位数字挡不住离线穷举**：抓到一次握手就能离线跑 `1e6 × PBKDF2` 算出配对码。
  这是 6 位数方案的固有上限。要根治得用 TLS / PAKE，属于后续工作。
  在那之前，网络模式的安全边界仍然是「同一个局域网」。

细节见 `docs/PAIRING-PLAN.md`（威胁模型 / 验收矩阵）和 `docs/PROTOCOL.md`
的「配对认证」一节（payload 布局 / 握手时序）。

> ⚠️ v2 是**强制升级**：v1 没有认证，所以 `Hello.version != 2` 会被直接拒掉，
> 没有能力协商、也没有降级。两端必须一起更新。

## 界面语言

Windows 端和平板端都支持 **中文 / English**，默认跟随系统语言。

- **Windows**：顶栏右侧的语言下拉框（跟随系统 / 中文 / English），切换**立即生效**；
  选择记在 `%LOCALAPPDATA%\ScreenLink\ui.json`，下次启动沿用。
- **平板**：设置面板里的「界面语言」，切换后界面重建，投屏服务不会断。

## 带界面版本（可选）

`windows/ScreenLink.Windows/` 是一个带 UI 的 WPF 程序，适合调试与手动切换采集源：

```bash
cd windows/ScreenLink.Windows
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o ../publish
```

产物：`windows/publish/ScreenLink.exe`（自带 `tools/platform-tools/adb.exe`）。
启动后自动进入监听状态，无需点按钮；平板端应用必须已启动（Windows 端也会自动拉起它）。

## 平板端界面

平板端是**显示端 + 轻量设置**，所有画面参数在 Windows 端设置。

**首屏（等待连接时）**显示操作指引，告诉你下一步该做什么：

```
┌────────────────────────────────────────────┐
│ ○ 等待连接  |  -  |  0 fps  |  延迟 0 ms      [⚙] │ ← 点标题栏折叠详情
├────────────────────────────────────────────┤
│                                            │
│                  ○                          │
│         正在等待 Windows 端连接               │
│      服务已就绪 · 监听 127.0.0.1:5000        │
│         ─────────────────────               │
│    请在电脑上运行 ScreenLink 并点击「开始投屏」    │
│      1. 平板开启「开发者选项 → USB 调试」        │
│      2. 用 USB 连接电脑并允许调试                │
│      3. 在电脑上启动 ScreenLink，点「开始投屏」    │
│                  [ 设置 ]                     │
├────────────────────────────────────────────┤
│ Windows: -   码率: -   GOP: 0s   源: -        │
│ 设备: Pixel Tablet   等待 Windows 端连接          │
└────────────────────────────────────────────┘
```

Windows 端一连上，引导页自动隐藏，画面完整占满屏幕。

**点击顶部状态栏**即可折叠/展开下方的连接信息区。

点击右上角 **⚙ 齿轮**（或引导页的「设置」按钮）打开设置浮层：

| 开关 | 作用 |
|---|---|
| **触摸回传** | 关闭后平板不再回传点击/滑动。**两端同步**——平板关闭时 Windows 端也立即停止注入鼠标事件 |
| **屏幕常亮** | 关闭后投屏时不再强制点亮屏幕（省电） |
| **显示连接信息** | 隐藏底部详情栏，与点顶部栏折叠等效 |
| **原始分辨率** | 1:1 显示不放大，文字锐利（四周留黑边）。源分辨率小于平板时用"适应屏幕"会被放大而发虚 |

### 投屏会话选择

Windows 上可能同时存在多个交互式会话（物理控制台 + RDP）。
服务（Session 0）是唯一能枚举全部会话的进程，它把会话列表通过协议
`SessionList`(0x17) 发给平板端。

在平板的**设置浮层 → 投屏会话**里点一下即可切换：

```
设置浮层
┌────────────────────────────┐
│ 触摸回传            [ ●──]  │
│ 屏幕常亮            [ ●──]  │
│ 显示连接信息        [ ●──]  │
│ ──────────────────────────  │
│ 投屏会话                     │
│ 点一下切换要投屏的 Windows 会话│
│ ● 会话 4 · Administrator      │ ← 当前
│ ○ 会话 3 · （控制台）         │
└────────────────────────────┘
```

切换流程：平板发 `SelectSession`(0x18) → 代理把请求交给服务并退出 →
服务在目标会话里重新拉起代理 → 重新建链、继续推屏（界面会短暂断开一两秒）。

### 分辨率自适应（清晰度）

平板端在 `Ready` 消息里上报自己的**原生分辨率**；旧版本平板端则由 Windows 端
用 `adb shell wm size` 查询。Windows 端据此把视频尺寸调到与平板** 1:1 像素**
（平板是等比缩放显示的，尺寸不匹配就会拉伸发虚）。

实测（小米平板 6S Pro，2032×3048）：视频 1968×1088，平板端缩放系数 1.03，
基本没有拉伸，画质清晰。

### 左侧「连接」抽屉

顶栏最左的 **☰** 滑出 340dp 抽屉：

| 区块 | 作用 |
|---|---|
| 当前连接 | 列出正在投的电脑，点一下切换 |
| 连过的电脑 | 连接历史（**只记握手成功过的**，免得点了一直连不上）；点一下直接重连 |
| 添加电脑 | 手填地址，支持 `host` 和 `host:port`（跨网段端口转发时用得上） |
| 清空历史 | 干掉整份历史 |

历史存在**独立的 prefs 文件** `screenlink_history` 里，不和服务的 `screenlink` 混
（服务重启 / 切语言会重写那份，容易丢）。编解码是纯 Kotlin（`HistoryCodec`），能直接单测。

### 一条平板同时接多台 Windows（四宫格）

平板可以**并行**连多台电脑，每格一路：

- 顶栏 **▦** 在四宫格 / 单画面之间切（只有 ≥2 路时可点）
- 每格标题条右侧的 **⛶** 把这一路放大（其它几路缩成 1px，**不是隐藏** ——
  SurfaceView 一不可见 Surface 就销毁，切回来要等一个关键帧）
- **每格独立触摸**：在 A 那格点一下只打到 A。看着 A 的画面却操控了 B，这种错位最难察觉
- 2 路左右各半 / 3 路上排两格 + 下排整格 / 4 路 2×2，断一路立刻重排

底数实测（同一台平板）：硬解并发上限 16、8 核、7.6 GB → **4 路没问题**，
瓶颈是 WiFi 带宽（4 × 6 Mbps = 24 Mbps）。

### 文件传递

顶栏「文件」按钮打开面板，三个页签：

| 页签 | 内容 |
|---|---|
| 电脑发来的 | 落在 `getExternalFilesDir(null)` |
| 手机上的 | 本地文件 + SAF 选的目录；开了「所有文件访问」还能看整个存储 |
| 电脑上的 | **反向浏览**：看 Windows 端设置里配的共享目录，点文件就下载到平板 |

Windows 端托盘右键 →「文件传递…」是另一个方向（电脑 → 平板），支持拖拽。
两边都复用同一套 `FileBegin/Chunk/End/Ack` 消息，靠"谁先发 `FileBegin`"决定方向。

⚠️ 同一时刻**只允许一个传输** —— 协议没有传输 id，两个方向交叉时 Chunk 会串到对方的文件里。

## 设置锁（可选）：给界面加密码 + 配置加密落盘

配置里躺着**配对码**、共享目录、采集源这些东西 —— 谁拿到 `screenlink.json`
就能连上这台电脑。所以提供了一把可选的「设置锁」：

**怎么开**：托盘右键 →「设置锁…」→ 设一个密码（≥4 位）。

开了之后：

| | 效果 |
|---|---|
| **双击打开界面要密码** | 密码不对 → 界面一点都不给看（托盘图标照常在，开机不打扰） |
| **改设置要密码** | 没解锁时改的设置**保存不进去** |
| **配置加密落盘** | `screenlink.json` 用密码派生的密钥 **AES-256-GCM** 加密（带认证标签，改过就解不开） |
| **配置目录只给拥有者写** | 别的本机登录用户能看、改不动（写权限只给拥有者 + SYSTEM） |

**忘了密码怎么办**：删掉 `%ProgramData%\ScreenLink\ui-lock.dat` 即可
（配置会退回明文 —— 里面的内容还在，只是没加密了）。
服务侧另存了一份密钥副本在 `svc\key.dat`（只有 SYSTEM 能读）。

⚠️ 6 位配对码 + 无 TLS 的老问题还在（见上面「配对码（WiFi 认证）」一节）——
设置锁解决的是**本机**这一层，不解决网络层的抓包穷举。

## 已知限制

- **远程桌面 / RDP 会话下抓整个桌面比抓窗口慢**：
  屏幕 DC 的读回要走 RDP 显示驱动，实测 126~254 ms/帧（5 fps）；
  物理机上没有这个问题（屏幕 DC 读回只要 1~3 ms，能跑满 30 fps）。
  抓不到整个桌面时程序会自动退回"抓最大的可见窗口"。
- 采集分辨率上限默认 2048×2048（`MaxWidth` / `MaxHeight` 可改）。
  平板端会上报自己的原生分辨率，Windows 端据此把视频调到 **1:1 像素**（不拉伸、不发虚）。
  实测编码 2048×1280 只要 3 ms，瓶颈在采集，所以提高分辨率几乎不影响帧率。
- 使用微软**软件** H.264 编码器，CPU 占用略高；有 Intel 核显的机器可换用硬件编码器
  （需实现 D3D11 纹理输入路径，见 `docs/MF-ENCODER-NOTES.md`）。
- 服务方式下采集依赖用户已登录的交互式会话；锁屏/切换用户后画面会停，
  恢复登录后自动继续。
- 平板端应用要**全屏**运行。如果被 MIUI 放进"小窗"（悬浮窗），
  SurfaceView 的缓冲区没人消费，解码会卡住、画面延迟会涨到好几秒。
  （已在 manifest 里用 `resizeableActivity=false` 禁止小窗。）
- **触摸回传要求 Windows 会话处于「已连接」状态**：
  RDP 客户端一断开，Windows 就把该会话的输入桌面交给安全桌面（Winlogon），
  `SendInput` 会被拒（ACCESS_DENIED）—— 这是 Windows 的安全设计。
  用 `query session` 确认状态即可，详见 `docs/SERVICE-ARCHITECTURE.md`。
- **清晰度取决于源分辨率**：平板是 2032×3048，而 Windows 桌面往往只有
  1920×1080 或更小，投过去会被放大 1.5~2.4 倍而发虚。
  想又大又清晰，就让源分辨率尽量接近平板原生分辨率
  （RDP 客户端把窗口调大 / 物理机用原生分辨率）；
  否则用平板端的「原始分辨率」开关保证 1:1 锐利显示。

## 自测

```bash
cd windows/MfTest
dotnet run --                       # 编码器自检：产出 .h264 并校验 SPS/PPS/IDR
dotnet run -- sizeprobe1 1280 720   # 指定分辨率编码测试
dotnet run -- e2e 127.0.0.1 5099 60 # 端到端（需先启动 tools/mock-android.js）
dotnet run -- auto                  # 自动连接与断开感知
dotnet run -- reconnect             # 拔线重连（拔→插→恢复）
dotnet run -- opts                  # SetOptions 双向同步
dotnet run -- adb                   # ADB 隧道测试
dotnet run -- capdiag               # 采集能力诊断
dotnet run -- auth                  # 配对认证：跨语言向量 + 端到端（错码/未配对/对码/认证前丢包）
dotnet run -- ftloop 8              # 文件传输回环（含"PC 发过之后平板再发"回归用例）
dotnet run -- shloop                # 反向浏览（平板读电脑共享目录）回环
dotnet run -- fnamefix              # 文件名净化（22 个用例）
dotnet run -- hostport              # host:port 解析（19 个用例）
dotnet run -- faketablet 5001 5000 60   # 假平板：验证广播/多台平板同时收流
```

验证产出的码流是否合法（需要 ffprobe）：

```bash
ffprobe -v error -show_entries stream=codec_name,width,height,pix_fmt,profile \
        -of default=noprint_wrappers=1 test-output.h264
```

---

```diff
- 如果你觉得很有帮助，记得去 GitHub Star 一下 ⭐
```
