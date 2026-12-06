# UMDF2 + VHF 虚拟 HID 驱动 —— 进展与续做指引

> 目标：在**开着 HVCI（内存完整性）**的机器上也能用虚拟 HID 键盘
> （登录界面 / UAC 里打字），而且**绝不可能蓝屏**。
>
> 关键性质：**UMDF 2.0 驱动跑在用户态**（`WUDFHost.exe`）→
> 驱动崩了只重启宿主进程，内核不受影响；HVCI 的内核代码完整性也管不到它。
> （这正是老内核态 KMDF 驱动 `ScreenLinkVirtualHid.sys` 装不上的原因：
> HVCI 只认正式签名，test-signed 的内核镜像在 `MiVerifyImageHeader` 就被拒，
>  返回 487 / 0xC000026C，压根走不到 DriverEntry。）

## 目录

- `ScreenLinkVhfUmdf.c` —— 驱动源码
- `screenlinkvhfumdf.inf` —— 安装信息（**文件名必须全小写**，见下）
- `ScreenLinkVhfUmdf.rgs` —— makecat 的清单（**必须纯 ASCII**）
- `build-umdf.ps1` —— 编译（MSVC + WDK）
- `install-umdf.ps1` —— 签名 / 打包 / 安装

## 2026-12-05 的进展

**已经验证可行的：**

1. ✅ 驱动**编译链接通过**（MSVC 14.44 + WDK，`/utf-8 /Od /GS-`，
   链 `WdfDriverStubUm.lib` + `VhfUm.lib` + `ntdll.lib kernel32.lib`）
2. ✅ 驱动包能装上（`pnputil` / `devcon`），设备能枚举出来
   （`ScreenLink Virtual HID Keyboard`，`ROOT\SYSTEM\xxxx`）
3. ✅ **DLL 被 `WUDFHost.exe` 加载过**（用户态宿主确实起来了 —— 架构验证通过）
   ⚠️ 注意：**"加载了"不等于"跑起来了"** —— 它是在加载后**立刻崩**的（见下）。
   之前把这条当成"架构验证通过"是乐观了：崩溃点在 `FxDriverEntryUm` 里绑 WDF 函数表的地方，
   说明宿主确实找到了 DLL、也调了入口，但 WDF 那一层没接上。
4. ✅ 报告描述符与老内核驱动**逐字节一致**（8 字节：修饰键 + 保留 + 6 键位），
   将来换注入器时上层代码不用改

**还没通的：**

- ❌ **`WUDFHost.exe` 加载我们的 DLL 后崩溃**（用户态访问违例 `0xC0000005`）
  - 故障模块：`screenlinkvhfumdf.dll`，异常偏移 **`0x2362`**
  - `C:\ProgramData\Microsoft\Windows\WER\ReportArchive\AppCrash_WUDFHost.exe_*` 下有 8 份报告
    （12:34 / 12:36 / 12:38 三批），`Sig[3]=screenlinkvhfumdf.dll`、`Sig[6]=c0000005`
  - 反汇编 `0x2362` 是一条 `call qword ptr [r9+rax]`：
    `r9` 来自 `.data` 里的 `WdfFunctions_02035` 指针槽，`rax = 索引 × 0xC0`
    → **典型的"WDF 函数表没绑定/版本对不上 → 调到空指针"**
  - 结果是设备启动失败：problem `0x1f`（`CM_PROB_FAILED_ADD`）、status `0xC0000701`，
    重试 5 次后 Windows 放弃（系统日志事件 `10115/10116/10120`）
- ❌ 符号链接 `\\.\ScreenLinkVhf` 建不出来（`WdfDeviceCreateSymbolicLink` 没成功）
- ❌ 因此**还没验证过真正的按键注入**（打开设备 → 发报告 → 目标窗口收到字符）

### ⚠️ 更正：UMDF 服务键**是建起来了的**

之前这里写的是"UMDF 服务键没建起来（`HKLM\SYSTEM\CurrentControlSet\Services\ScreenLinkVhfUmdf`
不存在）"—— **这个结论是错的，因为查错了地方的**。

UMDF 驱动的服务键在 **WUDF 自己的分支**下，不在 `Services` 下
（`Services` 下只有 `WUDFRd` 这个反射器、和 `vhf` 这种内核服务）：

```
HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\<服务名>
```

本机正常工作的 UMDF 驱动都是这么放的，比如 `RdpIdd` / `IddCx0102` / `HidCfu`。

**证据**（`C:\Windows\INF\setupapi.dev.log` 第 63621-63623 行）：

```
inf:  AddReg: HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\ScreenLinkVhfUmdf\WdfMajorVersion
inf:  AddReg: HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\ScreenLinkVhfUmdf\WdfMinorVersion
inf:  AddReg: HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\ScreenLinkVhfUmdf\ImagePath
```

说明 INF 的 `.Wdf` 段**确实被执行了**、键确实写进去了
（后来 `pnputil /delete-driver` 时又被 Unconfigure 删掉，所以现在查不到）。
"服务键没建 → 宿主找不到 DLL"这条推理链是错的：
宿主**明明把 DLL 加载起来了**（否则不会有 `dll` 当故障模块的崩溃报告），
崩在更后面的地方。

### 现在的头号嫌疑：INF 声明 WDF 2.35，本机只认 2.23

setupapi 日志里反复出现这条**警告**（不是错误，所以容易被忽略）：

```
! inf:  Using WDF schema version 2.23 when section requires version 2.35.
        Section = [ScreenLinkVhf_Install.Wdf]
```

交叉对照本机所有 UMDF INF 声明的版本（`UmdfLibraryVersion`）：

| 版本 | 谁在用 |
|---|---|
| 1.9 / 1.11 | 一票老驱动（wpdmtp / tpmvsc / sensors…）|
| 2.0 | miradisp / usbccid |
| **2.15** | 绝大多数（rdpidd / hidi3c / hidbthle / hidscanner…）|
| 2.23 | usbxhci |
| 2.25 | hidcfu / storfwupdate / usbncmum |
| **2.35** | **只有我们（oem31.inf）** |

也就是说 **2.35 在这台机器上是独一份**，而 USB xHCI 这种核心驱动都只写 2.23。
再叠加"崩溃点正是 WDF 函数表间接调用"这一条，最合理的解释是：

> INF 声明 2.35 → 但本机 WDF 的 **INF 解析 schema 只到 2.23**，
> 于是写进注册表的 `WdfMinorVersion` 跟 DLL 实际想要的
> `WdfFunctions_02035` 对不上 → 宿主给的函数表槽位错位 → 调到空指针 → 崩。

（`Wdf01000.sys` 本身是 1.35、`WUDFx02000.dll` 也在，
所以**内核平台**够新；卡的是 **INF 声明 / 函数表版本三者不一致**。）

**所以下一步不是"把服务键建起来"，而是把三处版本统一：**

1. `build-umdf.ps1` 里选 UMDF 头文件 + `WdfDriverStubUm.lib` 的版本（现在是取最大 → 2.35）
2. INF 的 `UmdfLibraryVersion`（现在写死 2.35）
3. 编译宏 `/DUMDF_VERSION_MINOR`（现在跟着头文件版本走）

三者必须**完全一致**，且落到本机支持的档位上 —— 建议先试 **2.23**（xHCI 在用，最有把握），
不行再试 2.25。改完重编 → 重装 → 立刻读一下
`HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\ScreenLinkVhfUmdf\WdfMinorVersion`
看写进去的到底是不是你要的值（这一步能直接证伪上面的推断）。

## 踩过的坑（省得再踩一遍）

| 现象 | 原因 | 解法 |
|---|---|---|
| 编译报莫名其妙的 "p 未声明" | MSVC 默认按代码页 936 读源文件，中文注释里汉字的**次字节是 0x5C（反斜杠）** → 被当续行符，把下一行吞进注释 | 编译加 **`/utf-8`** |
| `.rgs` 里 `[CatalogFiles]` 段"消失"、条目被忽略 | 同上（makecat 是 ANSI 程序，中文注释把段头吞了） | `.rgs` **只写 ASCII** |
| `No matching drivers found in single INF` | `[Manufacturer]` 的平台列表带了版本号（`NT$ARCH$.10.0.26300`），新版本 Windows 匹配不到 | 写成不带版本号的 `NTx86, ntamd64, ntarm64.10.0...22000` |
| `No associated service.` | INF 缺 `[模型.NT]` 段（模型专属的 OS 段） | 每个 NT 版本的段都要挂在模型名下 |
| coinstaller 报 **Error 87** | `UmdfLibraryVersion = $UMDFVERSION$` 是 inf2cat 的占位符，这机器的 inf2cat 坏了没人替换 | **写死版本号**（但别写成本机不认的版本，见下） |
| `WUDFHost.exe` 一加载 DLL 就崩（`c0000005` @ `0x2362`，`call [r9+rax]`）| INF 声明 `UmdfLibraryVersion = 2.35`，本机 INF schema 只到 2.23 → WDF 函数表没绑定 → 调到空指针。日志里只有一条 `! Using WDF schema version 2.23 when section requires version 2.35` 的**警告**，极易忽略 | 三处版本统一到本机支持的档位（先试 2.23），见「现在的头号嫌疑」 |
| `0xE000024B INF file hash is not present in catalog` | Windows 把 INF 发布到驱动库时**全小写**，catalog 成员名对不上 | INF 文件名改成全小写 `screenlinkvhfumdf.inf` |
| `inf2cat` 任何参数都报 "Parameter format not correct" | 这机器上的 inf2cat 是坏的 | 改用 **`makecat`**（`.rgs` 清单） |
| makecat 忽略"同一路径的第二个成员" | `[CatalogFiles]` 是 `成员名=路径`，同路径只处理一次 | 靠改 INF 文件名大小写来区分成员名 |
| `CreateFile("\\.\ScreenLinkVhf")` → win32=2 | `WdfDeviceCreateSymbolicLink` 要 **DOS 路径** `\DosDevices\Global\...` | 别传 `\Device\...` |
| `/OUT:` 无效、产物落到当前目录 | cl 把 `/OUT:` 当成废弃的 `/o` 选项 | 写成 `/link /OUT:...` |
| 链接报 `memcpy`/`memset` 未解析 | 这机器的 WDK 缺 `api-ms-win-crt-runtime-l1-1-0.lib` | 驱动里自己实现这两个（配 `#pragma function` 防递归） |

## 下一步（建议按这个顺序）

1. **统一 WDF 版本（2.35 → 2.23 或 2.25）** —— 现在真正的卡点，见上面
   「现在的头号嫌疑」一节。三处要一起改：
   `build-umdf.ps1` 选的 UMDF 头文件/导入库版本、INF 的 `UmdfLibraryVersion`、
   编译宏 `/DUMDF_VERSION_MINOR`。改完重装后**先读一次
   `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\ScreenLinkVhfUmdf`
   里的 `WdfMajorVersion`/`WdfMinorVersion`/`ImagePath`** —— 这三个值对了才说明
   版本对上了；不对的话后面全是白忙。
2. 版本对上之后，`WUDFHost` 就能正常进 `EvtDeviceAdd` → 驱动日志
   （`C:\ProgramData\ScreenLink\logs\vhf-driver.log`）能看到输出。
   如果还崩，去 `%PROGRAMDATA%\Microsoft\Windows\WER\ReportArchive\AppCrash_WUDFHost.exe_*`
   看 `Report.wer` 里的 `Sig[3]`（故障模块）和 `Sig[7]`（异常偏移）——
   **这两个值比任何日志都准**（本节的结论就是这么拿到的）。
3. 符号链接出来了 → 写个小客户端打开 `\\.\ScreenLinkVhf`，
   发 `IOCTL 0x0022A000`（`CTL_CODE(FILE_DEVICE_UNKNOWN=0x22, 0x800, METHOD_BUFFERED, FILE_WRITE_DATA)`）
   带 8 字节键盘报告，验证目标窗口能收到字符。
4. 全通了之后，再把老内核驱动 `ScreenLinkVirtualHid` 换成这个（或者两条都留：
   非 HVCI 机器用内核版，HVCI 机器用 UMDF 版）。

> ⚠️ **建议在测试机/虚拟机上做剩下的接线工作**。
> 现在这台是用户的日常机器，别拿它做内核态实验。
> UMDF 是用户态的，理论上不会蓝屏，但 PnP/驱动安装路径仍然值得在测试机上先趟一遍。
