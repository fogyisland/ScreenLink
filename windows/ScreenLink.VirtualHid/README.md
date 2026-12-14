# ScreenLink 虚拟 HID 键盘驱动（⚠️ 已废弃，仅作历史）

> **本项目已不再使用这个驱动。** 这条 KMDF + VHF 内核路线在 2026-12-14 正式废弃：
> 本机开了 HVCI（内存完整性），test-signed 内核镜像在 `MiVerifyImageHeader` 就被拒
> （487 / `0xC000026C`），压根进不了 `DriverEntry`；即使换了机器，内核驱动也需要 WHQL 签名，
> 不具备通用分发能力。
>
> **现在的实现**是微软官方的 **UMDF HID miniport**（`MsHidUmdf.sys` + 我们自己的
> `ScreenLinkHidUmdf.dll`），跑在用户态，HVCI 管不到、崩了只重启宿主、不可能蓝屏。
> 详见 `../ScreenLink.VirtualHidUmdf/README.md` 和 `../../AGENTS.md` 第五节。
>
> 下面保留的是 12-04 时的 VHF 方案记录，用来说明"为什么放弃了这条路"，**不要照着做**。

## 它解决什么

Windows 把**安全桌面**（Winlogon 的登录界面、UAC 弹窗）和普通桌面隔开了：
安全桌面只接受**物理键盘**的输入，程序伪造的按键（`SendInput`）会被 SAS 过滤器
直接拒掉（`err=5 ACCESS_DENIED`）。

这个驱动用 **VHF（Virtual HID Framework）** 在系统里注册一个
**真正的 HID 键盘设备**（标准启动键盘）。系统认不出它跟物理键盘的区别，
于是安全桌面也收它的输入。

| 场景 | SendInput | 虚拟 HID |
|---|---|---|
| 普通桌面（用户已登录） | 可以 | 可以 |
| **Windows 登录界面** | **不行** | **可以** |
| **UAC 弹窗** | **不行** | **可以** |

## 技术方案

驱动是一个普通的 **KMDF 驱动**，设备由 INF 以 `root\ScreenLinkVirtualHid`
枚举出来。INF 里必须把 `vhf` 加进这个设备的 `LowerFilters` ——
**vhf.sys（VHF 框架）必须挂在我们的设备下面**，因为
`vhfkm.lib` 是靠 `IoGetLowerDeviceObject()` 找到 vhf.sys 并给它发 IOCTL 的。

```
平板键盘 ──TCP──> Windows 代理 ──HidD_SetFeature──> 驱动（VHF）
                                                    │
                                    vhf.sys ──> HID 栈 ──> 系统
                                                    │
                                              安全桌面也收得到
```

### 报告描述符

**单个 collection**（键盘），里面三样东西：

| 报告 | 长度 | Report ID | 用途 |
|---|---|---|---|
| Input | 8 字节 | 无 | 键盘报告 `[修饰键][保留][键码1..6]` |
| Output | 1 字节 | 无 | 键盘指示灯 |
| Feature | 8 字节 | 无 | **注入通道**（内容就是键盘报告） |

⚠️ 启动键盘**不能**带 Report ID —— 带了就不是 boot keyboard，
Windows 的 kbdhid 不认。所以整份描述符里都没有 Report ID，
feature 报告的 ID 就是 **0**。

### 为什么注入通道用 feature 报告，而不是自定义 IOCTL

一开始设计的是**自定义 IOCTL + 设备接口**
（`WdfDeviceCreateDeviceInterface` + `IOCTL_SL_SET_KEY_REPORT`），
但定义 `WDF_DEVICE_INTERFACE_CONFIG` / `WDF_DEVICE_INTERFACE`
这两个结构体的头文件**不在 NuGet 版 WDK 里**（1.33 和 1.35 都查过了）。

改用 **HID 的 feature 报告**：驱动暴露一个标准 HID 键盘 + 一个厂商自定义的
feature 报告（8 字节），用户态只要 **SetupAPI + `HidD_SetFeature`**，
不依赖任何 KMDF 私有头文件。

## 两种输入方式并存

驱动是**可选增强**，不是必需品：

| 配置 `InputMethod` | 行为 |
|---|---|
| `auto`（默认） | 装了驱动就用虚拟 HID，没装就用 SendInput |
| `sendinput` | 强制只用 SendInput（现有方式，不需要任何驱动） |
| `virtualhid` | 强制只用虚拟 HID（驱动不可用时降级并记日志） |

**没装驱动完全不影响正常使用** —— 代理启动时探测不到就自动退回 SendInput，
而且每 10 秒会重新探一次：装上驱动之后不用重启服务就自动切过去。

## 编译

**用 MSVC + WDK**（`build-msvc.ps1`）：

```powershell
# 需要：Visual Studio 2022 Build Tools（VC 工具集）+ Windows Kits 10（含 WDK）
winget install --id Microsoft.VisualStudio.2022.BuildTools `
  --override "--quiet --wait --norestart --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"

cd windows\ScreenLink.VirtualHid
powershell -ExecutionPolicy Bypass -File build-msvc.ps1          # 编 + 签
powershell -ExecutionPolicy Bypass -File build-msvc.ps1 -Target Minimal   # 编最小探针
powershell -ExecutionPolicy Bypass -File build-msvc.ps1 -VerifyOnly        # 只校验 PE
```

产物：`out\ScreenLinkVirtualHid.sys`（约 21 KB）、
`out\ScreenLinkVirtualHid.pfx`（签名证书）、`out\ScreenLinkVirtualHid.cer`。

### ⚠️ 入口点必须是 `FxDriverEntry`

KMDF 驱动**不是**从 `DriverEntry` 启动的：

```
FxDriverEntry  →  FxDriverEntryWorker  →  WdfVersionBind  →  你的 DriverEntry
   (wdfdriverentry.lib 提供)                   ↑ 这一步会填 WdfFunctions_01033
```

`WdfVersionBind` 负责把 KMDF 的**函数表**（`WdfFunctions_01033`）填上。
如果链接时用 `/entry:DriverEntry`，内核会跳过 `FxDriverEntryWorker`，
函数表保持 **NULL**；第一次调 `WdfXxx` 就是 `call [0+offset]`
→ 读地址 `0x3a0` → **0x7E SYSTEM_THREAD_EXCEPTION_NOT_HANDLED (0xC0000005)**。

`build-msvc.ps1` 里已经写成 `/entry:FxDriverEntry`。改的时候别改回去。

### ⚠️ 不要用 zig / lld-link 那条路线

`build.ps1`（zig + lld-link）**已废弃**，脚本开头会直接抛异常拦住。
它产出的镜像有两个致命问题：

1. 入口点写成了 `DriverEntry`（同上 → 0x7E）；
2. lld-link 会产出**特性为 0 的节**（`_guard_c` / `_guard_d` / `.retplne` /
   `memset_`）和**重名的 `.data` 节**。内核加载时会在
   `MiProtectSystemImage` → `MiSetSystemCodeProtection` →
   `MiMakeDriverPagesPrivate` 阶段直接 **0x1A MEMORY_MANAGEMENT (0x101B)**。

`compat/stubs.c` 里那几个手工伪造的 `__guard_fids_*`（全零数组）也是这条
路线留下的隐患 —— 真的走 CFG 的话就是野指针。

### ⚠️ 这台机器上 HVCI 是开着的

```
VirtualizationBasedSecurityStatus : 2      ← VBS 已启用并运行
SecurityServicesRunning           : {2}    ← HVCI 正在运行
HypervisorEnforcedCodeIntegrity\Enabled = 1
```

**HVCI 只认微软认证签名的驱动**，自签名和测试签名一律拒
（表现为 `0xC000026C STATUS_DRIVER_UNABLE_TO_LOAD`）。
`bcdedit /set testsigning on` 在 HVCI 下**无效**，别再折腾它。

三条出路：

| 方案 | 说明 |
|---|---|
| A（推荐） | 微软硬件开发中心做 **attestation 签名**（不用 WHQL），正式证书重签 |
| B | 测试机关掉「Windows 安全中心 → 设备安全性 → 内核隔离 → 内存完整性」 |
| C | 投屏服务跑在虚拟机里，宿主机不受影响 |

`install-driver.ps1` 启动时会检查 HVCI 并给出对应提示，
`-EnableTestSigning` 在 HVCI 开启时会直接拒绝执行。

## 安装

```powershell
powershell -ExecutionPolicy Bypass -File install-driver.ps1
```

脚本会做这些事：

1. 把签名证书加进本机「受信任的根证书颁发机构」；
2. 用 WDK 自带的 `Inf2Cat` 生成 catalog，用 `signtool` 签掉
   （`pnputil` 要求驱动包有签名，INF 里 `CatalogFile=` 不能空）；
3. `pnputil /add-driver ... /install`；
4. 试着创建 root 设备节点（见下）。

### ⚠️ 设备节点：需要重启 Windows

`root\ScreenLinkVirtualHid` 这种 **root 枚举的软件设备**，
装完驱动包之后**不会立刻出现** —— 它由 Windows 的 **root 枚举器**
（Plug and Play Software Device Enumerator）在**开机时**创建。

本机（Windows 11 build 26300）上还有一个额外限制：
`SetupDiCreateDeviceInfo`（devcon 用的那个 API）被系统挡住了，
所有参数组合都返回 `0xE0000201`，`pnputil /add-driver` 也只报
"Unable to find any matching devices"。所以**这一步只能靠重启**。

重启之后检查：

```powershell
pnputil /enum-devices /instanceid "root\ScreenLinkVirtualHid"
pnputil /enum-devices /class HIDClass      # 里面应该多一个 ScreenLink 虚拟键盘
Get-Service ScreenLinkVirtualHid           # 应该是 Running
```

然后在 Windows 端把配置 `InputMethod` 设成 `auto` 或 `virtualhid`，
代理会在 10 秒内自动切过去（日志里会出现「输入注入方式: 虚拟 HID 驱动」）。

## 蓝屏复盘（2026-12-04）

之前开发期间反复蓝屏，转储都在 `C:\Windows\Minidump`。三个独立的根因，
都已修复，记录在这里是为了**别再踩回去**。

| 停止码 | 根因 | 状态 |
|---|---|---|
| **0x7E** SYSTEM_THREAD_EXCEPTION_NOT_HANDLED | `/entry:DriverEntry` 跳过 `WdfVersionBind` → `WdfFunctions_01033` 为 NULL → `call [0+0x3a0]` | ✅ 已改 `/entry:FxDriverEntry` |
| **0x1A** MEMORY_MANAGEMENT (0x101B) | 手改 PE 头 / lld-link 产出的镜像有**特性为 0 的节**，在 `MiMakeDriverPagesPrivate` 崩 | ✅ 改用 MSVC + WDK；畸形镜像和临时服务已清理 |
| **0x0A** IRQL_NOT_LESS_OR_EQUAL | `tools/` 里的排查脚本手改 PE 头后用 `sc create type= kernel` 直接灌内核 | ✅ 整套脚本作废 |

### 关键证据（0x7E）

```
ScreenLinkMinimal!WdfDriverCreate+0x5b:
fffff802`72f1129b 41ff1402  call qword ptr [r10+rax]   ; r10 = 0
    mov rcx, [WdfDriverGlobals]
    mov r10, [WdfFunctions_01033]     ← KMDF 函数表，值为 0
    call qword ptr [r10+rax]
```

调用栈：`WdfDriverCreate` ← `DriverEntry` ← `nt!PnpCallDriverEntry`
—— 内核**直接**调了用户的 `DriverEntry`，中间没有任何 KMDF 初始化。

### 关键证据（0x1A）

```
nt!KeBugCheckEx
nt!MiMakeDriverPagesPrivate+0x377a42
nt!MiSetSystemCodeProtection+0xc2
nt!MiProtectSystemImage+0x2b9
nt!MmLoadSystemImageEx+0x5d7
nt!IopLoadDriver+0x262
```

崩在**加载驱动镜像时**内存管理器给镜像做代码保护的环节。
当时装在 DriverStore 里的镜像节表里有四个 `Characteristics = 0` 的节：

| 节 | VirtualSize | Characteristics |
|---|---|---|
| `.retplne` | 0x424 | **0** |
| `_guard_c` | 0x24 | **0** |
| `_guard_d` | 0x24 | **0** |
| `memset_` | 0x38 | **0** |

另外还有两个都叫 `.data` 但特性不同的节（dumpbin 报 `LNK4078`）。

### 作废的排查工具

`tools/pepatch.ps1`、`tools/bisect.ps1`、`tools/morph.ps1`、
`tools/matrix.ps1`、`tools/tryvariant.ps1`、`tools/relink-probe.ps1`
—— 这套「手改 PE 头再灌进内核」的方法**本身就是蓝屏制造机**，不要再用。
要二分问题就编译正规的最简驱动（`build-msvc.ps1 -Target Minimal`）。

`morph.ps1` 最离谱 —— 它拿微软的 `errdev.sys` 改完头字段再当内核服务加载。

## 已知限制

* **只做键盘**。鼠标不归它管 —— 安全桌面本来就允许鼠标注入
  （SAS 过滤器只拦键盘），而且虚拟 HID 鼠标是"相对位移"，
  我们传的是桌面绝对坐标，对不上。
* **非 ASCII 字符（中文）没法用 HID 表达** —— 键盘只能说"按了哪个键"。
  中文要走「中文由 Windows 组合」模式（平板只推拼音按键，
  Windows 自己的输入法负责组合上屏），这正是真键盘的行为。
* 驱动装在**被控的那台工位机**上，不是平板上。
* 键盘报告最多同时 6 个键（和真键盘一样）。

## 参考

* 微软文档：[Write a HID Source Driver by Using Virtual HID Framework (VHF)](https://learn.microsoft.com/windows-hardware/drivers/hid/virtual-hid-framework--vhf-)
* VHF 头文件：`vhf.h`（Windows SDK），库：`vhfkm.lib`（WDK）
* 键盘映射（HID 用法码 ↔ VK）：`windows/ScreenLink.Windows.Core/Input/HidKeyboardMap.cs`
