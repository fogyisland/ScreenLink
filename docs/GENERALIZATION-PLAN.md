# 通用化方案（2026-12-04 定）

> 目标：把 ScreenLink 从"只在这台机器上能跑"做成**通用软件** ——
> 别人的机器、别人的系统策略、别人的硬件上都装得上、用得起来。

## 0. 当前状态（暂停时的快照）

**主程序：全部验证通过**

| 项 | 状态 |
|---|---|
| Windows 5 个项目（Core / Windows / Service / Agent / MfTest） | Release **0 错误** |
| Android 单测 | **53 个，0 失败** |
| 推流 | 21~26 fps / USB / 平板接收中 |
| 崩溃 | 近 30 分钟 0 崩溃；蓝屏转储最新仍是 14:47（修复前） |
| 服务 | `StartMode=Auto`，重启后自动恢复投流 |

**UMDF2+VHF 驱动 spike（`windows/ScreenLink.VirtualHidUmdf/`）**

进度：驱动代码写完，**编译通过**，链接还差最后一个库。

```
编译：0 错误
链接：只差 memset —— 编译器把 SL_Zero 里的循环识别成了 memset
      → 把 Kits\10\Lib\10.0.26100.0\ucrt\x64\ucrt.lib 加进链接行即可
      （已确认路径存在）
```

明天第一件事：

```powershell
cd D:\Screen\windows\ScreenLink.VirtualHidUmdf
# 在 build-umdf.ps1 的 /link 行加： <Kits>\Lib\10.0.26100.0\ucrt\x64\ucrt.lib
powershell -ExecutionPolicy Bypass -File .\build-umdf.ps1 -NoSign
```

然后：签名 → `inf2cat` → `devcon.exe install ScreenLinkVhfUmdf.inf Root\ScreenLinkVhf`
→ 验证 (a) HVCI=1 下能不能装起来、(b) 从用户态 WriteFile 能不能在登录界面打出字。

**已踩过的坑（别再踩）**

1. **PowerShell 5.1 读无 BOM 的 .ps1 会按 ANSI 解码 → 中文乱码 → 语法错误。**
   写 .ps1 必须带 UTF-8 BOM（`[System.IO.File]::WriteAllText($p, $t, (New-Object System.Text.UTF8Encoding($true)))`）。
2. **UMDF2 的包含顺序**：必须 `#include <windows.h>` 在 `<wdf.h>` 之前，
   否则 wdf.h 里的 winioctl.h 会因为 DWORD 未定义而炸；
   **绝对不能** include `<ntddk.h>`（内核 wdm.h 和用户态 winioctl.h 宏冲突）。
3. **UMDF2 的 API 与老版本不同**（以 `Include\wdf\umdf\<ver>` 的头文件为准）：
   - `EvtDeviceAdd` 返回 **NTSTATUS**，签名 `(WDFDRIVER, PWDFDEVICE_INIT)`
   - `WdfDriverCreate` 是 **5 个参数**（多一个 DriverAttributes）
   - `WdfDeviceInitSetFileObjectConfig` 返回 **void**
   - 没有 `DeviceGetContext` 宏 → 直接用全局结构体更省事
4. **UMDF 导入库叫 `WdfDriverStubUm.lib`**（在 `Kits\10\Lib\wdf\umdf\x64\<ver>\`），
   不是 `wudfddi.lib`；VHF 库是 `VhfUm.lib`（`Lib\<ver>\um\x64\`）。
5. **VHF 的 INF 关键行**：`Include = hidvhf.inf` + `Needs = vhfservice.NT` +
   `Needs = WUDFRD_UpperFilter.NT`（本驱动是 VHF 服务之上的上层过滤器）。

## 1. 分层：核心能力 vs 可选增强

通用软件不能被"驱动装不上"卡死，所以必须分层：

### A. 核心（**任何** Windows 10/11 都能用，不需要管理员、不需要驱动）

- USB / WiFi 推流
- 触摸回传（SendInput）
- 画质 / 编码器 / 副屏选择
- 托盘 UI、托盘图标、开机自启
- 服务 + 代理（Session 0 → 交互会话）

**这一层已经全部验证通过，是产品的 100% 可用底线。**
驱动只是"在登录界面/UAC 里能不能打字"的增强。

### B. 可选增强（需要装驱动）

- 虚拟 HID 键盘 → 在**安全桌面**（登录界面、UAC）里打字
- 实现：UMDF 2.0 + VHF（用户态，不可能蓝屏；HVCI 不拦用户态）
- **没装 / 被策略拦 → 自动降级到 SendInput，并在 UI 里明确说明**（已实现）

## 2. 驱动分发：这是"通用软件"的关键一环

**现状**：仓库里的自签名证书（`build-msvc.ps1` 里的 pfx，密码 `screenlink`）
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

- 安装包里做成**可勾选的可选特性**（MSI Feature），默认不选
- 主程序不因为驱动缺失而有任何异常（已实现降级 + 提示）
- 卸载时可以选择保留/移除驱动

## 3. 机器专属假设审计（已做，结果如下）

| 项 | 现状 | 处理 |
|---|---|---|
| `android/local.properties` 写死 `sdk.dir=D:\Screen\tools\android-sdk` | ❌ 换机器就编不了 | **加 .gitignore + 生成脚本**（或改用 `ANDROID_HOME`） |
| `tools/install-service.ps1` 只发布 `win-x64` | ❌ ARM64 装不了 | 参数化 RID，产出 x64 + arm64 |
| 安装方式是"开发机脚本"（跑 publish + sc create） | ❌ 不算产品安装 | 做 **MSI/EXE 安装器**：装服务、代理、UI、adb、可选驱动；写 Program Files；配置写 ProgramData；支持卸载/升级 |
| 驱动用自签名 + test mode | ❌ 通用分发不可行 | attestation 签名（见上） |
| `root\ScreenLinkVirtualHid` + devcon 建 root 设备 | ⚠️ 依赖 devcon | 改成安装器里用 `SetupDiCreateDeviceInfo`（已验证 Win11 build 26300 需要重启才建出来 —— 更稳的是 SWD/root 枚举由 INF 声明） |
| adb 路径 | ✅ 已做多级回退（程序目录 → 开发目录 → ANDROID_HOME → PATH） | 正式包随附 platform-tools |
| 写死会话号 3 / IP / 设备型号 | ✅ 只出现在注释和文档里 | 保持 |
| 日志里含机器名/用户/IP | ⚠️ | 通用软件应可关日志/脱敏 |

## 4. P0 进展（2026-12-05）

| 项 | 状态 | 说明 |
|---|---|---|
| `android/local.properties` 去机器依赖 | ✅ | 加了 `android/.gitignore`（排除 local.properties / build / .gradle）；`tools/setup-android-sdk.ps1` 现在按**脚本自身位置**推算仓库根，并自动生成 local.properties |
| 发布脚本 RID 参数化 | ✅ | `tools/install-service.ps1` 加 `-Rid` 参数，默认按当前系统架构自动选（x64 → win-x64，ARM64 → win-arm64）。**注意：win-arm64 的 runtime pack 本机没装，需要联网拉一次** |
| 真正的安装器 | ✅ | 新增 `installer/ScreenLink.iss`（Inno Setup 6）+ `installer/build-installer.ps1`。**已实测**：静默安装退出码 0、服务 Running/Auto、开始菜单快捷方式已建；静默卸载退出码 0、服务删除、程序目录清空、开始菜单无残留、**用户配置和日志保留** |
| 驱动 attestation 签名 | ⏳ | 需要公司主体 + EV 证书。UMDF 用户态驱动只要 attestation（不需要 WHQL）——这正是选 UMDF 的价值 |
| 中文安装包 | ✅ | Inno 官方不带中文语言包，用社区维护的简体中译（`kira-96/Inno-Setup-Chinese-Simplified-Translation`） |

**安装器的两个关键点**（实测踩出来的）：

1. 安装前必须**停服务 + 结束 Agent/界面进程** —— 正在运行的 exe 被锁住，
   直接覆盖会失败（安装器退出码 5）。
   （`Window.InputBindings` 那个 `AppMutex` 反而不能加：静默安装时它会弹确认框并默认取消。）
2. 卸载时必须**先 `sc config start= disabled`** —— 否则"失败自动重启"策略会把刚停掉的服务又拉起来，
   导致服务删不掉、文件也因为被占用而残留。

## 5. 兼容性矩阵（发布前必须过一遍）

- Windows 11 23H2 / 24H2 / 25H2（build 26100 / 26200 / 26300）+ Windows 10 22H2
- HVCI 开 / 关（关 HVCI 时内核驱动也能装，但产品不该依赖它）
- 本地控制台 / RDP 会话 / 快速用户切换 / 锁屏 / 休眠唤醒
- 单显示器 / 多显示器（含副屏）/ 混合显卡（核显 + 独显）/ 无物理显示器
- x64 / ARM64
- 安全桌面：登录界面、UAC、锁屏、Ctrl+Alt+Del

## 6. 待办（按优先级）

**P0 —— 通用化的地基**

1. ✅ `android/local.properties` 去机器依赖（.gitignore + 生成脚本）
2. ✅ 发布脚本参数化 RID（`-Rid` 参数，自动按系统架构选）
3. ✅ 真正的安装器（Inno Setup 6，已编译并实测安装/卸载）
4. ⏳ 把 UMDF 驱动的构建/签名/安装流程固化（attestation 签名的准备 + 服务键接线）

**P1 —— 体验与可诊断**

5. Windows 端「某块显示器」下拉框列**本会话**的显示器（错）——
   应该列**代理会话**的（和采集目标一致），否则选了不生效
   （代理已经在往平板发显示器列表了，把同一份列表写进 health 文件即可）
6. 驱动状态在 UI 里说清楚（已做：显示 `（软件）` + 橙色警告）
7. 日志脱敏 / 可关闭

**P2 —— 打磨**

8. 平板端分发（APK 正式签名、图标与商店素材已备）
9. 首次运行引导（插线 → 装 adb → 连平板）

## 7. 需要决策的事

1. **attestation 签名**：有没有公司主体 / EV 证书？没有的话，虚拟 HID 只能算开发者功能，
   或者干脆砍掉（核心功能不依赖它）。
2. **安装器形态**：MSI（企业好装）还是 Inno/NSIS（轻量、用户友好）？
3. **ARM64**：现在就要，还是先只支持 x64？
4. **Windows 端显示器列表**（P1-5）：现在就改吗？它直接影响"副屏"功能对不对。
