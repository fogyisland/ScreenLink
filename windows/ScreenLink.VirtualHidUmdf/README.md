# 虚拟 HID 键盘驱动（UMDF 2.0 HID miniport）

> 用途：把平板的按键注入到 Windows，**包括登录界面 / UAC 安全桌面**
> （那时 `SendInput` 打不进去，只有真正的 HID 设备才行）。

## 为什么是 UMDF + `MsHidUmdf.sys`

两条历史路线都废了，别回头：

| 路线 | 为什么不行 |
|---|---|
| **内核态 KMDF + VHF** | 本机开着 **HVCI**（内存完整性），只认正式签名。test-signed 的内核镜像在 `MiVerifyImageHeader` 就被拒（487 / `0xC000026C`），压根走不到 `DriverEntry`。 |
| **UMDF 上层过滤器 + `vhf.sys` 当功能驱动** | `vhf.sys` 要求连接句柄**由内核侧持有**。UMDF 进程里拿到的 `VHF_HANDLE` 过一轮 IPC 就回绕成 `0x00000000`，调用一律 `STATUS_INVALID_HANDLE`。试了两轮都撞在同一处。 |

现在走的是**微软官方的 UMDF HID miniport**（和 WDK 里的
`hid\vhidmini2\driver\umdf2` 完全一致）：`MsHidUmdf.sys` 不需要任何句柄 ——
hidclass 的 IOCTL 由它直接转成 `DEVICE_CONTROL` 交给我们，**我们自己就是设备**。

```
Root\ScreenLinkHid              root 枚举的软件设备（Class=HIDClass）
  |- hidclass.sys               上层：HID 类驱动，向 miniport 要描述符
  |- MsHidUmdf.sys              功能驱动：把 hidclass 的 IOCTL 转成 DEVICE_CONTROL
  |- WUDFRd                     下层过滤器：宿主 WUDFHost.exe，加载我们的 DLL
  \- PDO
     => 系统里出现 HID 键盘子设备（Class=Keyboard），实例 ID 形如
        HID\HIDCLASS\1&<hash>&<n>&0000（**不含 VID/PID**）
```

## 目录

| 文件 | 作用 |
|---|---|
| `ScreenLinkHidUmdf.c` | 驱动源码（UMDF2 HID miniport，入口 `DllMain`） |
| `screenlinkhidumdf.inf` | 安装信息（**文件名必须全小写**，见下） |
| `build-umdf.ps1` | 编译 + 签名 + 打包到 `out\`（每次构建自动递增 `DriverVer`） |
| `install-umdf.ps1` | 安装 / 卸载 / 查询的**转发脚本**（真实现见下） |
| `out\` | 产物：`ScreenLinkHidUmdf.dll` + `.cat` + `screenlinkhidumdf.inf` |

## 怎么装

**不要再手动 `devcon install`**。驱动包由产品代码自己装，三个入口调的是同一份代码：

```powershell
# 1) 编译 + 签名（产物在 out\）
powershell -ExecutionPolicy Bypass -File build-umdf.ps1

# 2) 安装（会弹 UAC）/ 查询 / 卸载 / 一条龙自检
powershell -ExecutionPolicy Bypass -File install-umdf.ps1 install
powershell -ExecutionPolicy Bypass -File install-umdf.ps1 status
powershell -ExecutionPolicy Bypass -File install-umdf.ps1 remove
powershell -ExecutionPolicy Bypass -File install-umdf.ps1 cycle
```

产品里的三个入口（都走 `windows\ScreenLink.Windows.Core\Input\VirtualHidDriverInstaller.cs`）：

| 入口 | 怎么调 |
|---|---|
| 界面「输入注入」卡片 | 「安装驱动」/「卸载驱动」按钮 |
| 安装器（Inno Setup） | `ScreenLink.exe --install-hid-worker [--remove]` |
| 诊断工具 | `MfTest.exe hiddrv install\|remove\|status\|cycle` |

## 注入链路（已验证到端到端）

| 环节 | 实现 |
|---|---|
| 用户态发键 | `VirtualHidInjector.SendKey` → `HidD_SetFeature(handle, buf, **9**)` |
| 设备打开 | `GENERIC_WRITE (0x40000000)`。`GENERIC_READ` / `READ\|WRITE` 一律 `err=5` |
| 设备路径 | 接口枚举（`DIGCF_PRESENT\|DIGCF_DEVICEINTERFACE`），路径**末尾带 `\kbd`** |
| 驱动收 | `IOCTL_UMDF_HID_SET_FEATURE`，`GetXferPacketToWrite(Request, **OutputBufferLength**, &packet)` |
| 投递 | `WdfRequestRetrieveOutputMemory` 拿 9 字节 → 写 `[0]=ID 0` + 8 字节报告 |
| 系统处理 | win32k 收到按键 → 翻转 NumLock → 把新 LED 状态经 `SET_OUTPUT_REPORT` 发回 |
| **验收信号** | 驱动日志 `LED 状态回传 0x00000001` ↔ `0x00000000`（跨会话、跨安全桌面都成立）|

**为什么用 LED 回传做判据**：本机的 shell 在 RDP 会话，虚拟 HID 的输入进的是
活动控制台会话 —— `GetAsyncKeyState` / `GetLastInputInfo` 看不到按键。
LED 回传来自 win32k，是**系统侧**的确认，比"我们自己收到了请求"强得多。

## 自检

```powershell
MfTest.exe hiddrv status    # 节点在不在 / 驱动加载了没 / 注入通道通不通
MfTest.exe hidkey 3         # 按 3 次 NumLock，看驱动日志的 LED 往返
MfTest.exe hiddrv cycle     # 卸 → 装 → hidkey，一条命令跑完
```

## 坑（都以头文件和实测为准）

### 编译 / 打包

- 必须 `#include <windows.h>` 在 `<wdf.h>` 之前；**不能** include `<ntddk.h>`
- `EvtDeviceAdd` 返回 **NTSTATUS**，签名 `(WDFDRIVER, PWDFDEVICE_INIT)`
- `WdfDriverCreate` 是 **5 参数**；`WdfDeviceInitSetFileObjectConfig` 返回 **void**
- 没有 `DeviceGetContext` 宏 → 用全局结构体
- **入口点必须是 `DllMain`**（UMDF2 是主机进程加载的 DLL）
- 导入库：`WdfDriverStubUm.lib` + **`ntdll.lib kernel32.lib`**（没有 CRT）
- 编译 `/utf-8 /Od /GS-`，**`/OUT:` 必须放在 `/link` 后面**（cl 自己会吞掉它）
- 自己实现 `memset`/`memcpy`（本机 WDK 缺 `api-ms-win-crt-runtime-l1-1-0.lib`），
  记得 `#pragma function(memset, memcpy)` 防止循环被优化成对自己的递归调用
- **UMDF 版本必须钉 2.23**：本机 INF schema 只到 2.23（WDK 装了 2.35 不算数）。
  写高了 → `WUDFHost` 加载 DLL 后立刻 `0xC0000005`，设备报 `CM_PROB_FAILED_ADD` /
  `0xC0000701`。`setupapi.dev.log` 里 `! Using WDF schema version 2.23 when section
  requires version 2.35` 是**警告**，极易忽略。
- `inf2cat` / `makecat` 在本机都是坏的 → 用 `New-FileCatalog -CatalogVersion 2`
  + `signtool /pa`
- INF 文件名**全小写**；`Include` / `Needs` 是**单值键**，多值要写成一行逗号分隔
- **INF 必须纯 ASCII + CRLF**（中文注释 + LF 会让 SetupAPI 报 `0xE0000228`）
- **`DriverVer` 不递增 = 静默装不上**：`UpdateDriverForPlugAndPlayDevices` 打印成功，
  但 DriverStore 里留着旧 DLL。`build-umdf.ps1` 每次构建自动递增。

### INF 的四个 UMDF 策略（少一个 MsHidUmdf 的请求就到不了我们）

| 策略 | 为什么必须 |
|---|---|
| `UmdfKernelModeClientPolicy=AllowKernelModeClients` | MsHidUmdf 是**内核**驱动，它的请求默认被框架拒掉 |
| `UmdfMethodNeitherAction=Copy` | HID 的 IOCTL 全是 `METHOD_NEITHER`；这也是 `WdfRequestRetrieveInput/OutputMemory` 能拿到真实副本的前提 |
| `UmdfFileObjectPolicy=AllowNullAndUnknownFileObjects` | 从 hidclass / MsHidUmdf 转发来的请求可能**没有** WDFFILEOBJECT |
| `UmdfFsContextUsePolicy=CanUseFsContext2` | 同上，file object 上下文 |

### 设备 / IOCTL

- **`IOCTL_UMDF_HID_READ_REPORT` 不存在**：MsHidUmdf 只转换带内嵌指针的那几个
  （GET/SET_FEATURE、SET_OUTPUT_REPORT、GET_INPUT_REPORT），`READ_REPORT` 原样透传
  → 只 `case IOCTL_HID_READ_REPORT`
- **SET_FEATURE 的 report id 在 `OutputBufferLength` 里**（UMDF 不允许读输出缓冲区）；
  用 `WdfRequestRetrieveOutputMemory` 取它必然 `0xC0000023 STATUS_BUFFER_TOO_SMALL`
- **所有报告都带 1 字节 report ID 前缀**（描述符里没有 Report ID 指令也一样）：
  Input 9 / Feature 9 / Output 2。所以 `HidD_SetFeature` 必须传 **9** 字节
  （传 8 → `err=87`），驱动投递时也要在 `[0]` 写 ID 0、报告从 `[1]` 开始
- **描述符里 `0x19,0xE0,0x00` / `0x29,0xE7,0x00` 多写那两个 `0x00` 会被当成独立
  main item** → hidclass 解析出的 `FeatureReportByteLength` 变成 **0**，
  `SetFeature` 直接被拒 `err=1`
- `.rgs` 必须纯 ASCII
- **UMDF 服务键的位置**：`HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\<名>`，
  **不在** `HKLM\SYSTEM\CurrentControlSet\Services` 下

### 调试

**查 UMDF 驱动的崩溃，先看 WER 的 `Report.wer`**，别只看事件日志：

```
%PROGRAMDATA%\Microsoft\Windows\WER\ReportArchive\AppCrash_WUDFHost.exe_*\Report.wer
```

里面的 `Sig[3]`（故障模块）+ `Sig[7]`（异常偏移）直接给出崩在哪一行反汇编
（`dumpbin /disasm` 对着偏移一看就知道是哪次间接调用），比任何日志都准。

驱动日志：`C:\ProgramData\ScreenLink\logs\hid-driver.log`

**正常情况几乎不写日志**：只记 LED 回传（它本来就很少 —— 系统只在指示灯真的变了
才发输出报告）和异常路径。要全量调试就把源码里的 `SL_LOG_VERBOSE_REPORT` /
`SL_LOG_VERBOSE_IOCTL` 打开重编。

### 卸载的四个坑

| 坑 | 症状 | 修法 |
|---|---|---|
| DIF_REMOVE 前没设参数 | `0xE0000231`，看着像"设备不可移除" | 先 `SetupDiSetClassInstallParams(SP_REMOVEDEVICE_PARAMS)`，`Scope=DICS_FLAG_GLOBAL` |
| 父设备上有 HID 子设备 | 对 `ROOT\HIDCLASS\0000` 调 DIF_REMOVE 被 PnP 否决 | **先删 `HID\HIDCLASS\1&xx&0`，再删父设备** |
| `pnputil /delete-driver <原始名>` | "指定的文件不是安装的 OEM INF" | 它只认**发布名** `oemXX.inf` → 用 `SetupUninstallOEMInfW` |
| `Remove()` 无条件返回成功 | 界面说"已卸载"、设备还在跑 | 结束前重新探测 `IsDevicePresent()` |

### 安装时 `0xE0000201`（`ERROR_DEVINST_ALREADY_EXISTS`）

`SetupDiCreateDeviceInfo` 的参数顺序是
`(HDEVINFO, DeviceName, ClassGuid*, Description, hwndParent, flags, SP_DEVINFO_DATA*)`
—— `DeviceName` 是 **INF 里的 ClassName**，**不是**硬件 ID；硬件 ID 是下一步
`SetupDiSetDeviceRegistryProperty(SPDRP_HARDWAREID)` 才设的。

参数错位时错误码极具误导性，而且只有"设备节点已存在 → 走 update 分支"的机器
才掩盖得住 —— **干净的机器第一次装必挂**。
