# 通用化方案（2026-12-04 定，2026-12-14 更新状态）

> 目标：把 ScreenLink 从"只在这台机器上能跑"做成**通用软件** ——
> 别人的机器、别人的系统策略、别人的硬件上都装得上、用得起来。
>
> ⚠️ 本文同时是历史决策记录：早期段落保留了当时的判断（含已废弃的 VHF 路线），
> 状态以带「已修 / 已废」标记的行以及第 4、6 节为准。

## 0. 当前状态（2026-12-14）

| 项 | 状态 |
|---|---|
| Windows 5 个项目（Core / Windows / Service / Agent / MfTest） | Release **0 错误** |
| Android 单测 | **212 个，0 失败**（已加跨语言字节、配对、畸形帧、端口、历史等测试） |
| 推流 | 21~26 fps / USB / 平板接收中 |
| 崩溃 | 近 30 分钟 0 崩溃 |
| 服务 | `StartMode=Auto`，重启后自动恢复投流 |
| 安装包 | Inno Setup EXE（含可选驱动组件），静默安装/卸载实测通过 |
| 绿色版 | `UP\Windows`（共享目录）+ `UP\android\ScreenLink.apk` |
| 虚拟 HID | **已改走 UMDF HID miniport**（`MsHidUmdf.sys`），装/卸有程序内入口，端到端 `MfTest.exe hidkey` 通过 |

### 历史：UMDF2 + VHF 驱动 spike（已废弃）

> 下面这段是 12-04 时的进度快照。**VHF 路线已废弃**，现状见
> `windows/ScreenLink.VirtualHidUmdf/README.md` 和 `AGENTS.md` 第五节。

原计划：编译 UMDF2 上层过滤器 + `vhf.sys` 当功能驱动，链接差 `ucrt.lib`。
后来实测发现 **`vhf.sys` 要求连接句柄由内核侧持有**：UMDF 进程里拿到的 `VHF_HANDLE`
过一轮 IPC 就回绕成 `0x00000000`，调用一律 `STATUS_INVALID_HANDLE`。两轮都撞在同一处，
所以放弃了 VHF，改用微软官方的 **UMDF HID miniport（`MsHidUmdf.sys` + 自己的 UMDF 驱动）**。

已废弃的坑（仅作历史记录，**不要再照着做**）：

1. ~~VHF 的 INF 关键行：`Include = hidvhf.inf` + `Needs = vhfservice.NT` + `Needs = WUDFRD_UpperFilter.NT`~~
2. ~~VHF 库是 `VhfUm.lib`~~
3. ~~`devcon.exe install ScreenLinkVhfUmdf.inf Root\ScreenLinkVhf`~~ —— devcon 不再依赖，
   改由 `VirtualHidDriverInstaller` 走 SetupAPI 建设备 + 发布 DriverStore。

**现在的驱动路线**（已跑通，详见 AGENTS.md 第五节）：

```
Root\ScreenLinkHid  → hidclass.sys → MsHidUmdf.sys → WUDFRd（加载 ScreenLinkHidUmdf.dll）
                   → HID 键盘子设备 HID\HIDCLASS\1&<hash>&<n>&0000
```

- 设备栈和微软 `hid\vhidmini2\driver\umdf2` 完全一致，不要改
- 注入走 `HidD_SetFeature`，9 字节报告（含 1 字节 report ID 前缀）
- 装/卸唯一入口：`VirtualHidDriverInstaller`，界面按钮 / 安装器 worker / `MfTest.exe hiddrv` 三处共用
- 驱动包随程序放在 `<程序目录>\vhf\`（目录名是历史包袱，内容是 UMDF 驱动，不是 VHF）

## 1. 分层：核心能力 vs 可选增强

通用软件不能被"驱动装不上"卡死，所以必须分层：

### A. 核心（**任何** Windows 10/11 都能用，不需要管理员、不需要驱动）

- USB / WiFi 推流
- 触摸回传（SendInput）
- 画质 / 编码器 / 副屏选择
- 托盘 UI、托盘图标、开机自启
- 服务 + 代理（Session 0 → 交互会话）
- v2 配对码认证（网络链路）

**这一层已经全部验证通过，是产品的 100% 可用底线。**

### B. 可选增强（需要装驱动）

- 虚拟 HID 键盘 → 在**安全桌面**（登录界面、UAC）里打字
- 实现：**UMDF 2.0 HID miniport**（`MsHidUmdf.sys`），用户态跑在 `WUDFHost.exe`，
  不可能蓝屏；HVCI 管不到用户态。原来的 VHF 路线已废弃（见第 0 节）
- 没装 / 被策略拦 → 自动降级到 SendInput，并在 UI 里明确说明（已实现）
- 分发：当前自签名（开发机可用）；正式分发需要 attestation 签名（见第 2 节）

## 2. 驱动分发：这是"通用软件"的关键一环

**现状**：仓库里的自签名证书（`build-umdf.ps1` 里的 pfx，密码 `screenlink`）
只够开发机用（还要 `testsigning=Yes`）。**别人的机器上不可能这样装。**

正式分发必须走 **attestation 签名**：

| 步骤 | 说明 |
|---|---|
| 1 | 微软合作伙伴中心 / Hardware Dev Center 注册（需要公司主体） |
| 2 | EV 代码签名证书（用于提交 attestation） |
| 3 | 提交 UMDF 驱动包做 attestation 签名（**用户态驱动只要 attestation，不需要 WHQL**） |
| 4 | 签名后的 .cat + .inf 随安装包分发，用户双击即可装 |

对比：内核态驱动需要 **WHQL** 认证（微软实验室测试，周期长、要付费），
**UMDF 用户态驱动 attestation 签名即可** —— 这也是选 UMDF 的核心理由。

> 决策点：**要不要申请 attestation 签名？** 需要公司主体 + EV 证书。
> 在这之前，驱动只能算"开发者模式"功能。

### 驱动作为**可选组件**

- 安装包里做成了**可勾选的可选特性**（`hiddriver` task，默认不选）
- 主程序不因为驱动缺失而有任何异常（已实现降级 + 提示）
- 卸载时整个 `{app}` 目录被清掉（含驱动包）；另 `InstallDelete` 会清掉旧版 VHF 文件

## 3. 机器专属假设审计

| 项 | 现状 | 处理 |
|---|---|---|
| `android/local.properties` 写死 `sdk.dir=D:\Screen\tools\android-sdk` | ✅ 已修 | 加 `.gitignore` + `tools/setup-android-sdk.ps1` 自动生成 |
| 发布脚本只发布 `win-x64` | ✅ 已修 | `tools/install-service.ps1` / `tools/build-up.ps1` 加 `-Rid`，按系统架构自动选 |
| 安装方式是"开发机脚本" | ✅ 已修 | `installer/ScreenLink.iss` + `build-installer.ps1`，已实测装/卸 |
| 驱动用自签名 + test mode | ⏳ 待 attestation | 见第 2 节；装/卸入口已固化为 `VirtualHidDriverInstaller`，不再依赖 devcon |
| root 设备 + devcon 建节点 | ✅ 已修 | 自己实现 devcon 的两步（`DIF_REGISTERDEVICE` + `UpdateDriverForPlugAndPlayDevices`），绿色版也能装 |
| adb 路径 | ✅ 已做 | 多级回退（程序目录 → 开发目录 → ANDROID_HOME → PATH），正式包随附 platform-tools |
| 写死会话号 3 / IP / 设备型号 | ✅ | 只出现在注释和文档里 |
| 日志里含机器名/用户/IP | ⚠️ 待做 | 通用软件应可关日志/脱敏（P1-7） |
| 端口常量散落 Android 多文件 | ✅ 已修 | 统一到 `protocol/Ports.kt` 的 `ProtocolPorts`（50000/50001），`PortsTest.kt` 钉死 |

## 4. P0 进展（2026-12-14）

| 项 | 状态 | 说明 |
|---|---|---|
| `android/local.properties` 去机器依赖 | ✅ | `.gitignore` + 按脚本位置推算仓库根自动生成 |
| 发布脚本参数化 RID | ✅ | `-Rid` 参数，默认按系统架构选；win-arm64 runtime pack 需联网拉一次 |
| 真正的安装器 | ✅ | Inno Setup 6；静默安装退出码 0、服务 Running/Auto、快捷方式已建；卸载清服务/目录/快捷方式，保留用户配置和日志 |
| 驱动构建/签名/安装流程固化 | ✅ | `build-umdf.ps1` 编译+签名+catalog（DriverVer 自动递增）；装/卸统一走 `VirtualHidDriverInstaller`；`MfTest.exe hiddrv` / 界面 / 安装器 worker 三入口 |
| 驱动 attestation 签名 | ⏳ | 需要公司主体 + EV 证书；UMDF 用户态只要 attestation，不需要 WHQL |
| 中文安装包 | ✅ | 社区简体中译 `.isl`（Inno 官方不带中文包） |

**安装器的两个关键点**（实测踩出来的）：

1. 安装前必须**停服务 + 结束 Agent/界面/adb 进程** —— 正在运行的 exe 被锁住，
   直接覆盖会失败（安装器退出码 5）。
   （`Window.InputBindings` 那个 `AppMutex` 反而不能加：静默安装时它会弹确认框并默认取消。）
2. 卸载时必须**先 `sc config start= disabled`** —— 否则"失败自动重启"策略会把刚停掉的服务又拉起来，
   导致服务删不掉、文件也因为被占用而残留。

## 5. 兼容性矩阵（发布前必须过一遍）

- Windows 11 23H2 / 24H2 / 25H2（build 26100 / 26200 / 26300）+ Windows 10 22H2
- HVCI 开 / 关（本机 HVCI=1，UMDF 用户态驱动不受影响；旧的内核驱动路线已废弃）
- 本地控制台 / RDP 会话 / 快速用户切换 / 锁屏 / 休眠唤醒
- 单显示器 / 多显示器（含副屏）/ 混合显卡（核显 + 独显）/ 无物理显示器
- x64 / ARM64
- 安全桌面：登录界面、UAC、锁屏、Ctrl+Alt+Del（虚拟 HID 已端到端验证 NumLock LED 回传）

## 6. 待办（按优先级，2026-12-14）

**已完成的旧 P0/P1**

1. ✅ `android/local.properties` 去机器依赖
2. ✅ 发布脚本参数化 RID
3. ✅ 真正的安装器（Inno Setup 6）
4. ✅ 驱动构建/签名/安装流程固化（构建、DriverVer、安装入口、绿色版清理）
5. ✅ Windows 端「某块显示器」下拉列**代理会话**的显示器（读 `agent-health.txt` 的 `Displays`，
   不再列本会话的），并新增「扫描」按钮 + `RequestDisplayList`(0x26) 协议
6. ✅ 驱动状态在 UI 里说清楚（软件编码器 `（软件）` + 橙色警告；输入注入卡片三态）

**P1 —— 体验与可诊断**

7. ⏳ 日志脱敏 / 可关闭（配置里只有 `LogDirectory`，没有开关；要在所有日志调用点做脱敏）

**P2 —— 打磨**

8. ⏳ 平板端分发（APK 正式签名；图标与商店素材已备）
9. ⏳ 首次运行引导（插线 → 装 adb → 连平板）

## 7. 需要决策的事

1. **attestation 签名**：有没有公司主体 / EV 证书？没有的话，虚拟 HID 只能算开发者功能
   （核心功能不依赖它，会自动降级到 SendInput）。
2. **ARM64**：现在就要，还是先只支持 x64？（构建脚本已参数化，只差 runtime pack）
3. **日志脱敏**：要不要做？脱敏哪些字段（IP / 设备序列号 / 用户名）？开关放哪？
